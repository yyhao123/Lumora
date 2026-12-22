using System.Globalization;

namespace Shiguang.Core.Sync;

/// <summary>
/// P2-C diary bootstrap snapshot integration. Consumption is
/// a pure download-layer byte cache consulted only when a
/// round must pull at least DiarySnapshotMinObjects
/// entry/template versions (first join / large catch-up), so
/// ordinary syncs never probe bootstrap/. Generation runs at
/// the end of a successful round, throttled by
/// DiarySnapshotPolicy, single-writing only this device's
/// bootstrap directory. Neither path can change adjudication:
/// pulls are decided from the authoritative manifest/shards
/// first, cached bytes must match the descriptor hash and
/// pass the same verification as a direct GET, and every
/// snapshot failure degrades to ordinary per-object traffic.
/// </summary>
public sealed partial class SyncEngine
{
    private const string SnapshotGeneratedAtKey = "snapshot.generatedAtUtc";
    private const string SnapshotAttemptAtKey = "snapshot.attemptAtUtc";
    private const string SnapshotChangesKey = "snapshot.changesSince";
    private const string SnapshotFingerprintKey = "snapshot.indexFingerprint";
    private const string SnapshotPackFileKey = "snapshot.packFile";
    private const string SnapshotAuthoredChangesKey = "snapshot.authoredChanges";

    private static bool IsSnapshotObject(SyncObjectDescriptor descriptor) =>
        descriptor.ObjectType is SyncObjectType.Entry or SyncObjectType.Template;

    /// <summary>
    /// Discovers candidate snapshots (one PROPFIND + one head
    /// GET per other device, never other devices' packs),
    /// picks the head covering the most needed versions —
    /// coverage, not author sequence, so cross-device clocks
    /// are never compared — and downloads that one pack.
    /// Returns verified-structure payloads keyed by
    /// (type, id); semantic verification still happens per
    /// object in DownloadPullAsync. Any cache-side problem
    /// returns an empty cache; auth/rate-limit/cancellation
    /// follow the round's existing handling.
    /// </summary>
    private async Task<Dictionary<(string, string), (string SemanticHash, byte[] Payload)>>
        TryLoadSnapshotCacheAsync(
            IReadOnlyList<SyncObjectDescriptor> pulls,
            SyncLibraryMarker marker,
            string deviceId,
            CancellationToken cancellationToken)
    {
        var empty = new Dictionary<(string, string), (string, byte[])>();
        var needed = pulls.Where(IsSnapshotObject).ToList();
        if (!_options.DiarySnapshotEnabled
            || needed.Count < _options.DiarySnapshotMinObjects)
        {
            return empty;
        }

        try
        {
            IReadOnlyList<WebDavResourceEntry> children;
            try
            {
                children = await _client.ListAsync(
                    SyncLayout.BootstrapDirectory, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
            {
                return empty;
            }

            var neededByKey = needed.ToDictionary(
                d => (d.ObjectType, d.ObjectId), d => d.SemanticHash);
            DiarySnapshotHead? best = null;
            var bestCoverage = 0;
            foreach (var child in children
                         .Where(c => c.IsCollection
                                     && !string.Equals(c.Name, deviceId, StringComparison.Ordinal)
                                     && Guid.TryParse(c.Name, out _))
                         .OrderBy(c => c.Name, StringComparer.Ordinal)
                         .Take(16))
            {
                DiarySnapshotHead? head;
                try
                {
                    var got = await _client.GetBoundedAsync(
                        SyncLayout.BootstrapHeadPath(child.Name), DiarySnapshot.MaxHeadBytes, cancellationToken).ConfigureAwait(false);
                    head = DiarySnapshot.TryDeserializeHead(got.Content);
                }
                catch (WebDavSyncException ex) when (
                    ex.Kind is WebDavErrorKind.NotFound or WebDavErrorKind.ClientError)
                {
                    continue;
                }

                if (head is null
                    || !DiarySnapshot.IsHeadWellFormed(
                        head, marker.LibraryId, _session.SyncKeyFingerprint, child.Name)
                    || !string.Equals(
                        _session.ComputeSyncManifestHmac(
                            DiarySnapshot.CanonicalHeadBytes(head)),
                        head.Hmac, StringComparison.Ordinal))
                {
                    continue;
                }

                var coverage = head.Objects.Count(entry =>
                    neededByKey.TryGetValue((entry.ObjectType, entry.ObjectId), out var hash)
                    && string.Equals(hash, entry.SemanticHash, StringComparison.Ordinal));
                if (coverage > bestCoverage)
                {
                    best = head;
                    bestCoverage = coverage;
                }
            }

            // One pack GET must save clearly more than the
            // discovery it cost; a mostly-stale snapshot is
            // skipped and the round downloads directly.
            if (best is null || bestCoverage < Math.Max(3, needed.Count / 4))
            {
                return empty;
            }

            var pack = await _client.GetBoundedAsync(
                SyncLayout.BootstrapPackPath(best.DeviceId, best.PackFile),
                (int)best.PackBytes, cancellationToken).ConfigureAwait(false);
            if (pack.Content.LongLength != best.PackBytes
                || !string.Equals(
                    SyncKeyDerivation.Sha256Hex(pack.Content), best.PackSha256,
                    StringComparison.Ordinal))
            {
                return empty;
            }

            var parsed = DiarySnapshot.TryParsePack(pack.Content, best.Objects);
            if (parsed is null)
            {
                return empty;
            }

            // Only exact-version matches for objects this round
            // actually adjudicated as pulls may be served.
            return parsed
                .Where(pair => neededByKey.TryGetValue(pair.Key, out var hash)
                               && string.Equals(hash, pair.Value.SemanticHash,
                                   StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
        }
        catch (WebDavSizeLimitException)
        {
            return empty;
        }
        catch (WebDavSyncException ex) when (
            ex.Kind is not (WebDavErrorKind.Unauthorized
                or WebDavErrorKind.TooManyRequests
                or WebDavErrorKind.Forbidden))
        {
            // Cache discovery is best-effort; the authoritative
            // path below is unaffected. Auth and rate limits
            // keep the round's existing semantics (no storm:
            // discovery is a bounded handful of requests).
            return empty;
        }
    }

    /// <summary>
    /// End-of-round snapshot generation. Runs only after the
    /// authoritative round fully succeeded (manifest commit,
    /// tombstones, GC), so the packed set is the verified
    /// final descriptor set. Authentication, rate limits and
    /// cancellation retain normal round semantics. A device that just pulled a
    /// large library does not immediately re-upload it as a
    /// pack; its first generation waits for a later round.
    /// </summary>
    private async Task MaybeGenerateSnapshotAsync(
        IReadOnlyDictionary<(string, string), SyncObjectDescriptor> finalDescriptors,
        IReadOnlyDictionary<(string, string), LocalSyncObject> localObjects,
        IReadOnlyDictionary<(string, string), (string SemanticHash, byte[] Payload)> pulledBytes,
        SyncLibraryMarker marker,
        string deviceId,
        int changesThisRound,
        int pulledThisRound,
        int pushedThisRound,
        CancellationToken cancellationToken)
    {
        if (!_options.DiarySnapshotEnabled || !_session.IsUnlocked)
        {
            return;
        }

        var objects = finalDescriptors.Values
            .Where(IsSnapshotObject)
            .OrderBy(d => d.ObjectType, StringComparer.Ordinal)
            .ThenBy(d => d.ObjectId, StringComparer.Ordinal)
            .Take(DiarySnapshot.MaxObjects)
            .ToList();
        var storedChanges = int.TryParse(
            await _store.GetMetaAsync(SnapshotChangesKey, cancellationToken)
                .ConfigureAwait(false),
            out var parsedChanges) ? parsedChanges : 0;
        var changes = storedChanges + changesThisRound;
        var generatedAt = ParseMetaTime(
            await _store.GetMetaAsync(SnapshotGeneratedAtKey, cancellationToken)
                .ConfigureAwait(false));

        var authoredChanges = (int.TryParse(
            await _store.GetMetaAsync(SnapshotAuthoredChangesKey, cancellationToken)
                .ConfigureAwait(false),
            out var parsedAuthored) ? parsedAuthored : 0) + pushedThisRound;
        await _store.SetMetaAsync(SnapshotAuthoredChangesKey,
            authoredChanges.ToString(CultureInfo.InvariantCulture), cancellationToken)
            .ConfigureAwait(false);
        // Persist join provenance so an idle follow-up does not duplicate the source pack.
        const string joinedKey = "snapshot.joinedLibrary";
        var joining = pulledThisRound > 0 && !localObjects.Values.Any(o =>
            o.LastSyncedHash is not null && o.ObjectType is SyncObjectType.Entry or SyncObjectType.Template);
        if (generatedAt is null && joining)
        {
            await _store.SetMetaAsync(joinedKey, marker.LibraryId, cancellationToken).ConfigureAwait(false);
        }
        if (generatedAt is null
            && (joining
                || (authoredChanges < _options.DiarySnapshotMinChangedObjects
                    && await _store.GetMetaAsync(joinedKey, cancellationToken).ConfigureAwait(false) == marker.LibraryId)))
        {
            // Fresh joiner (or a device that has barely authored
            // anything): remember the changes, generate once
            // this device is a real author instead of taxing
            // the join, an ordinary no-change round, or a
            // one-entry edit with a full pack upload that
            // duplicates the source device's snapshot.
            await _store.SetMetaAsync(SnapshotChangesKey,
                changes.ToString(CultureInfo.InvariantCulture), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!DiarySnapshotPolicy.ShouldGenerate(
                objects.Count, _options.DiarySnapshotMinObjects,
                generatedAt, changes, _options.DiarySnapshotMinChangedObjects,
                Now, _options.DiarySnapshotMinInterval,
                _options.DiarySnapshotMaxStaleness))
        {
            await _store.SetMetaAsync(SnapshotChangesKey,
                changes.ToString(CultureInfo.InvariantCulture), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var attemptAt = ParseMetaTime(
            await _store.GetMetaAsync(SnapshotAttemptAtKey, cancellationToken)
                .ConfigureAwait(false));
        if (attemptAt is { } lastAttempt
            && Now - lastAttempt < _options.DiarySnapshotMinInterval)
        {
            await _store.SetMetaAsync(SnapshotChangesKey,
                changes.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await _store.SetMetaAsync(SnapshotAttemptAtKey, Now.ToString("O"),
                cancellationToken).ConfigureAwait(false);

            // Gather payload bytes: what this round pushed or
            // pulled first, then a local export for the rest.
            // Only exact descriptor-hash matches are packed.
            var payloads = new Dictionary<(string, string), byte[]>();
            foreach (var descriptor in objects)
            {
                var key = (descriptor.ObjectType, descriptor.ObjectId);
                if (localObjects.TryGetValue(key, out var local)
                    && local.VersionFileBytes is { } localBytes
                    && string.Equals(local.SemanticHash, descriptor.SemanticHash,
                        StringComparison.Ordinal))
                {
                    payloads[key] = localBytes;
                }
                else if (pulledBytes.TryGetValue(key, out var pulled)
                         && string.Equals(pulled.SemanticHash, descriptor.SemanticHash,
                             StringComparison.Ordinal))
                {
                    payloads[key] = pulled.Payload;
                }
            }

            var missing = objects
                .Where(d => !payloads.ContainsKey((d.ObjectType, d.ObjectId)))
                .ToList();
            if (missing.Count > 0)
            {
                var exported = await _store.ExportVersionFileBytesAsync(
                    missing, _session, deviceId, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var descriptor in missing)
                {
                    if (exported.TryGetValue(
                            (descriptor.ObjectType, descriptor.ObjectId), out var bytes))
                    {
                        payloads[(descriptor.ObjectType, descriptor.ObjectId)] = bytes;
                    }
                }
            }

            var packObjects = new List<(string, string, string, byte[])>();
            long totalBytes = 0;
            foreach (var descriptor in objects)
            {
                if (!payloads.TryGetValue(
                        (descriptor.ObjectType, descriptor.ObjectId), out var bytes)
                    || bytes.Length == 0
                    || bytes.Length > DiarySnapshot.MaxObjectBytes
                    || totalBytes + bytes.Length > DiarySnapshot.MaxPackBytes - 1024 * 1024)
                {
                    continue;
                }

                totalBytes += bytes.Length;
                packObjects.Add((
                    descriptor.ObjectType, descriptor.ObjectId,
                    descriptor.SemanticHash, bytes));
            }

            if (packObjects.Count < _options.DiarySnapshotMinObjects)
            {
                await _store.SetMetaAsync(SnapshotChangesKey,
                    changes.ToString(CultureInfo.InvariantCulture), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var fingerprint = DiarySnapshot.IndexFingerprint(
                packObjects.Select(o => (o.Item1, o.Item2, o.Item3)));
            var storedFingerprint = await _store.GetMetaAsync(
                SnapshotFingerprintKey, cancellationToken).ConfigureAwait(false);
            if (generatedAt is not null
                && string.Equals(fingerprint, storedFingerprint, StringComparison.Ordinal))
            {
                // Identical set already published: no re-upload.
                await _store.SetMetaAsync(SnapshotChangesKey, "0", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var (packBytes, index) = DiarySnapshot.BuildPack(packObjects);
            if (packBytes.Length > DiarySnapshot.MaxPackBytes) return;
            var packSha = SyncKeyDerivation.Sha256Hex(packBytes);
            var packFile = DiarySnapshot.PackFileName(packSha);
            var previousPackFile = await _store.GetMetaAsync(
                SnapshotPackFileKey, cancellationToken).ConfigureAwait(false);

            await EnsureCollectionAsync(
                SyncLayout.BootstrapDirectory, cancellationToken).ConfigureAwait(false);
            await EnsureCollectionAsync(
                SyncLayout.BootstrapDeviceDirectory(deviceId), cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await _client.PutAsync(
                    SyncLayout.BootstrapPackPath(deviceId, packFile), packBytes,
                    WebDavWriteCondition.CreateOnly, "application/octet-stream",
                    cancellationToken).ConfigureAwait(false);
                AddUploadedBytes(packBytes.Length);
            }
            catch (WebDavSyncException ex) when (
                ex.Kind == WebDavErrorKind.PreconditionFailed)
            {
                // Identical content-addressed pack already there.
            }

            // Confirm the pack is complete before publishing
            // the head that points at it.
            var head = await _client.HeadAsync(
                SyncLayout.BootstrapPackPath(deviceId, packFile), cancellationToken)
                .ConfigureAwait(false);
            if (head.ContentLength is { } length && length != packBytes.Length)
            {
                return;
            }

            if (head.ContentLength is null)
            {
                var readBack = await _client.GetBoundedAsync(
                    SyncLayout.BootstrapPackPath(deviceId, packFile), packBytes.Length, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.Equals(
                        SyncKeyDerivation.Sha256Hex(readBack.Content), packSha,
                        StringComparison.Ordinal))
                {
                    return;
                }
            }

            var snapshotHead = new DiarySnapshotHead
            {
                LibraryId = marker.LibraryId,
                KeyFingerprint = _session.SyncKeyFingerprint,
                DeviceId = deviceId,
                PackFile = packFile,
                PackSha256 = packSha,
                PackBytes = packBytes.Length,
                CreatedAtUtc = Now.ToString("O"),
                Objects = index,
            };
            snapshotHead = snapshotHead with
            {
                Hmac = _session.ComputeSyncManifestHmac(
                    DiarySnapshot.CanonicalHeadBytes(snapshotHead)),
            };
            var headBytes = DiarySnapshot.SerializeHead(snapshotHead);
            if (headBytes.Length > DiarySnapshot.MaxHeadBytes) return;
            await _client.PutAsync(
                SyncLayout.BootstrapHeadPath(deviceId), headBytes,
                WebDavWriteCondition.None, "application/json", cancellationToken)
                .ConfigureAwait(false);
            AddUploadedBytes(headBytes.Length);
            var headReadBack = await _client.GetBoundedAsync(
                SyncLayout.BootstrapHeadPath(deviceId), DiarySnapshot.MaxHeadBytes, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(
                    SyncKeyDerivation.Sha256Hex(headReadBack.Content),
                    SyncKeyDerivation.Sha256Hex(headBytes), StringComparison.Ordinal))
            {
                return;
            }

            await _store.SetMetaAsync(SnapshotGeneratedAtKey, Now.ToString("O"),
                cancellationToken).ConfigureAwait(false);
            await _store.SetMetaAsync(SnapshotChangesKey, "0", cancellationToken)
                .ConfigureAwait(false);
            await _store.SetMetaAsync(SnapshotFingerprintKey, fingerprint,
                cancellationToken).ConfigureAwait(false);
            await _store.SetMetaAsync(SnapshotPackFileKey, packFile, cancellationToken)
                .ConfigureAwait(false);

            await CleanupOwnSnapshotPacksAsync(
                deviceId, packFile, previousPackFile, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WebDavSyncException ex) when (ex.Kind is WebDavErrorKind.Unauthorized
            or WebDavErrorKind.Forbidden or WebDavErrorKind.TooManyRequests)
        {
            throw;
        }
        catch (Exception ex) when (ex is WebDavSyncException
                                       or SyncIntegrityException
                                       or IOException
                                       or InvalidOperationException)
        {
            // Disposable cache: authoritative sync already
            // succeeded and stays succeeded. The attempt stamp
            // above throttles retries to the generation
            // interval; changes stay counted for the next try.
            await _store.SetMetaAsync(SnapshotChangesKey,
                changes.ToString(CultureInfo.InvariantCulture), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes this device's superseded packs, keeping the
    /// current pack and the immediately previous one as a
    /// grace copy for readers that fetched the old head just
    /// before this generation. Only ever touches the own
    /// bootstrap directory, and snapshot presence is never an
    /// input to authoritative object GC.
    /// </summary>
    private async Task CleanupOwnSnapshotPacksAsync(
        string deviceId, string currentPackFile, string? previousPackFile,
        CancellationToken cancellationToken)
    {
        try
        {
            var children = await _client.ListAsync(
                SyncLayout.BootstrapDeviceDirectory(deviceId), cancellationToken)
                .ConfigureAwait(false);
            foreach (var child in children)
            {
                if (child.IsCollection
                    || !DiarySnapshot.IsPackFileName(child.Name)
                    || string.Equals(child.Name, currentPackFile, StringComparison.Ordinal)
                    || string.Equals(child.Name, previousPackFile, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    await _client.DeleteAsync(
                        SyncLayout.BootstrapPackPath(deviceId, child.Name),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (WebDavSyncException ex) when (
                    ex.Kind == WebDavErrorKind.NotFound)
                {
                    // Already gone; cleanup is best-effort.
                }
            }
        }
        catch (WebDavSyncException ex) when (ex.Kind is not (WebDavErrorKind.Unauthorized
            or WebDavErrorKind.Forbidden or WebDavErrorKind.TooManyRequests))
        {
            // Best-effort: a leftover pack is inert.
        }
    }
}
