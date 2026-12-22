namespace Shiguang.Core.Sync;

/// <summary>
/// One read of the sharded tier: every device shard found under
/// <c>manifests/</c>, this device's own shard (the write
/// predecessor), and the merged view the engine adjudicates
/// against. <see cref="Merged"/> is a synthetic manifest — it is
/// never written anywhere; each device writes only its own
/// shard. <see cref="LoserCandidates"/> carries the non-winner
/// authored candidates (S4) so the engine can garbage-collect
/// their version files once unreferenced.
/// </summary>
public sealed record ShardSet(
    IReadOnlyList<RemoteManifest> Shards,
    RemoteManifest? OwnShard,
    SyncManifest? Merged,
    IReadOnlyList<SyncObjectDescriptor> LoserCandidates,
    // Largest publishSeq among ALL authored descriptors,
    // ancestor-eliminated candidates included: a new stamp
    // must outrank every seq ever published, or an absent
    // device's high-seq ancestor could resurrect later.
    long MaxPublishSeq = 0);

/// <summary>
/// Sharded-tier manifest transport (plan §四, sign-off S4).
/// The server does not execute conditional writes （坚果云
/// device-proven 2026-12-15), so there is no single commit
/// point to CAS: each device is the single writer of
/// <c>manifests/&lt;deviceId&gt;.json</c> and readers PROPFIND
/// the directory, GET every shard, and merge. Single-writer is
/// the invariant that replaces CAS — a device must never write
/// another device's shard, and its shard carries only content
/// it authored (descriptors/tombstones) plus library-level
/// carry-forward copies (keyMaterial, horizon,
/// conflicts/resolvedConflicts) that merge by union/max/total
/// order on read.
///
/// Writes are unconditional (the server ignores preconditions
/// anyway) but read-back verified byte-for-byte, like the
/// central tier's S6② check: a mismatch means another writer
/// shares this DeviceId (cloned install) or the server
/// substituted content — sync stops instead of blind-writing.
/// The per-shard revision/prev-hash chain plus local watermarks
/// detect forks on the next read.
///
/// Enumeration races: a new shard appearing late is a benign
/// one-round delay, but a known shard missing from the
/// listing (stale PROPFIND) must never be adjudicated over —
/// the engine persists the known shard set and aborts the
/// round retryably when enumeration omits any of it. A torn
/// read (PUT atomicity is not assumed) fails format/HMAC
/// checks and stops the round with local data untouched.
/// </summary>
public sealed class ShardedManifestTransport(IWebDavClient client)
{
    private readonly IWebDavClient _client =
        client ?? throw new ArgumentNullException(nameof(client));

    // Collections ensured once per transport instance instead
    // of two MKCOLs per shard write (2026-12-21 perf pass);
    // a PUT 404 clears the flag, rebuilds, and retries once.
    private bool _collectionsEnsured;

    /// <summary>
    /// Enumerates and merges all shards. A missing
    /// <c>manifests/</c> directory is an empty library (marker
    /// written, first shard not yet). Malformed shard bytes
    /// throw <see cref="SyncManifestFormatException"/>; HMAC /
    /// watermark / library-consistency validation is the
    /// engine's gate, exactly as for the central manifest.
    /// </summary>
    public async Task<ShardSet> ReadAllAsync(
        string ownDeviceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownDeviceId);
        IReadOnlyList<WebDavResourceEntry> children;
        try
        {
            children = await _client.ListAsync(
                SyncLayout.ShardsDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return new ShardSet([], null, null, []);
        }

        // Shard GETs are independent: fetch concurrently (the
        // request gate caps in-flight HTTP), indexed slots keep
        // the deterministic name order the merge expects.
        var shardEntries = children
            .Where(c => !c.IsCollection
                        && c.Name.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ToList();
        var slots = new RemoteManifest?[shardEntries.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, shardEntries.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var child = shardEntries[index];
                var result = await _client.GetAsync(
                    $"{SyncLayout.ShardsDirectory}/{child.Name}", token)
                    .ConfigureAwait(false);
                SyncManifest manifest;
                try
                {
                    manifest = SyncManifestCodec.Deserialize(result.Content);
                }
                catch (SyncManifestFormatException ex)
                {
                    // M2 contract: malformed remote data stops sync
                    // as an integrity outcome, never a crash — a
                    // stray .json under manifests/ or a torn read
                    // lands here.
                    throw new SyncIntegrityException(
                        $"Shard {child.Name} is malformed: {ex.Message}");
                }
                // The file name is the shard's identity: a shard
                // whose embedded shardDeviceId disagrees was written
                // by someone writing another device's file (or a
                // corrupt copy) — never merge it.
                var fileDeviceId = child.Name[..^".json".Length];
                if (!string.Equals(manifest.ShardDeviceId, fileDeviceId,
                        StringComparison.Ordinal))
                {
                    throw new SyncIntegrityException(
                        $"Shard {child.Name} carries shardDeviceId " +
                        $"'{manifest.ShardDeviceId ?? "(null)"}'; refusing to merge.");
                }

                slots[index] = new RemoteManifest(
                    manifest, result.Content, result.ETag ?? child.ETag);
            }).ConfigureAwait(false);
        var shards = slots.Select(slot => slot!).ToList();

        var own = shards.FirstOrDefault(s =>
            string.Equals(s.Manifest.ShardDeviceId, ownDeviceId, StringComparison.Ordinal));
        if (shards.Count == 0)
        {
            return new ShardSet(shards, null, null, []);
        }

        var (merged, losers) = Merge(shards, own);
        var maxSeq = shards
            .SelectMany(shard => shard.Manifest.Descriptors
                .Where(d => string.Equals(
                    d.DeviceId, shard.Manifest.ShardDeviceId, StringComparison.Ordinal))
                .Select(d => d.PublishSeq))
            .DefaultIfEmpty(0).Max();
        return new ShardSet(shards, own, merged, losers, maxSeq);
    }

    /// <summary>
    /// S4 merge: descriptors reduce per object to the
    /// total-order winner (losers retained as candidates),
    /// tombstones/conflicts/resolvedConflicts union, horizon
    /// max, keyMaterial by the freeze-3 total order. The
    /// synthetic manifest inherits library identity from the
    /// shards (the engine cross-checks every shard against
    /// library.json before trusting this view) and the
    /// extension bag from the own shard only — ext is
    /// per-shard state, never merged across writers.
    /// </summary>
    /// <summary>
    /// The S4 merged view of an explicit shard subset — shard
    /// retirement simulates the post-deletion view with the
    /// retiring shard removed and compares it against the
    /// pre-retirement view before deleting anything.
    /// </summary>
    internal static SyncManifest? MergeShards(
        IReadOnlyList<RemoteManifest> shards, RemoteManifest? own) =>
        shards.Count == 0 ? null : Merge(shards.ToList(), own).Merged;

    private static (SyncManifest Merged, List<SyncObjectDescriptor> Losers) Merge(
        List<RemoteManifest> shards, RemoteManifest? own)
    {
        var first = shards[0].Manifest;
        var candidatesByObject = new Dictionary<(string, string), List<SyncObjectDescriptor>>();
        foreach (var shard in shards)
        {
            foreach (var descriptor in shard.Manifest.Descriptors)
            {
                // Read-side authored filter (S4): only the shard
                // owner's own descriptors are candidates. A
                // non-authored copy (old bug, cloned install,
                // hand-copied file) must not resurrect a version
                // its author superseded or deleted, nor be
                // laundered into another device's shard. Ignored,
                // not round-stopping: one bad shard must not DoS
                // the library.
                if (!string.Equals(descriptor.DeviceId, shard.Manifest.ShardDeviceId,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                var key = (descriptor.ObjectType, descriptor.ObjectId);
                if (!candidatesByObject.TryGetValue(key, out var list))
                {
                    candidatesByObject[key] = list = [];
                }

                // Same hash authored twice (converged edit
                // republished) collapses inside ReduceCandidates
                // to the largest publishSeq it was stamped with.
                list.Add(descriptor);
            }
        }

        var winners = new List<SyncObjectDescriptor>();
        var losers = new List<SyncObjectDescriptor>();
        foreach (var candidates in candidatesByObject.Values)
        {
            var reduction = SyncMergeCore.ReduceCandidates(candidates, baselineHash: null);
            if (reduction.Remote is { } winner)
            {
                winners.Add(winner);
            }

            losers.AddRange(reduction.Losers);
        }

        var tombstones = new Dictionary<(string, string), SyncTombstoneRecord>();
        foreach (var shard in shards)
        foreach (var tombstone in shard.Manifest.Tombstones)
        {
            // Same authored filter: a copied tombstone would
            // never expire (its author never prunes it) and
            // would force shard rewrites every round.
            if (!string.Equals(tombstone.DeviceId, shard.Manifest.ShardDeviceId,
                    StringComparison.Ordinal))
            {
                continue;
            }

            var key = (tombstone.ObjectType, tombstone.ObjectId);
            if (!tombstones.TryGetValue(key, out var existing)
                || tombstone.DeletedHlc > existing.DeletedHlc)
            {
                tombstones[key] = tombstone;
            }
        }

        // Same conflict key in several shards: keep the copy
        // with the most recovery material (inline loser payload
        // > loser title > newest detection). First-wins could
        // drop a small-object loser payload an older client
        // never recorded, and carry-forward would then cement
        // the loss into every shard.
        var conflicts = shards
            .SelectMany(s => s.Manifest.Conflicts)
            .GroupBy(c => c.Key)
            .Select(g => g
                .OrderByDescending(c => c.LoserPayload is not null)
                .ThenByDescending(c => c.LoserTitle is not null)
                .ThenByDescending(c => c.DetectedHlc)
                .First())
            .ToList();
        var resolved = shards
            .SelectMany(s => s.Manifest.ResolvedConflicts)
            .Distinct()
            .ToList();
        var keyMaterial = shards
            .Select(s => s.Manifest.KeyMaterial)
            .OfType<SyncKeyMaterial>()
            .OrderBy(m => m, Comparer<SyncKeyMaterial>.Create(
                SyncMergeCore.CompareKeyMaterial))
            .LastOrDefault();

        var merged = new SyncManifest
        {
            SchemaVersion = shards.Max(s => s.Manifest.SchemaVersion),
            LibraryId = first.LibraryId,
            Mode = SyncMode.Sharded,
            KeyFingerprint = first.KeyFingerprint,
            ManifestRevision = own?.Manifest.ManifestRevision ?? 0,
            TombstoneHorizon = shards.Max(s => s.Manifest.TombstoneHorizon),
            KeyMaterial = keyMaterial,
            Descriptors = winners,
            Tombstones = tombstones.Values.ToList(),
            Conflicts = conflicts,
            ResolvedConflicts = resolved,
            Extension = own?.Manifest.Extension ?? new Dictionary<string, System.Text.Json.JsonElement>(),
        };
        return (merged, losers);
    }

    /// <summary>
    /// Writes this device's shard as the successor of
    /// <paramref name="predecessor"/> (null for the first
    /// revision). The manifest must be sealed, carry
    /// <paramref name="ownDeviceId"/> as shardDeviceId, and
    /// advance the predecessor by exactly one revision with a
    /// linked prev hash — the same mechanical contract as the
    /// central transport. Read-back must match byte-for-byte.
    /// </summary>
    public async Task<RemoteManifest> WriteOwnShardAsync(
        SyncManifest manifest,
        RemoteManifest? predecessor,
        string ownDeviceId,
        CancellationToken cancellationToken = default,
        bool predecessorMayBeAbsent = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownDeviceId);
        if (string.IsNullOrEmpty(manifest.Hmac))
        {
            throw new ArgumentException(
                "Shard must be sealed (HMAC set) before writing.", nameof(manifest));
        }

        if (!string.Equals(manifest.ShardDeviceId, ownDeviceId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Single-writer invariant: a device writes only its own shard (S4).",
                nameof(manifest));
        }

        var expectedRevision = (predecessor?.Manifest.ManifestRevision ?? 0) + 1;
        if (manifest.ManifestRevision != expectedRevision)
        {
            throw new ArgumentException(
                $"Shard revision {manifest.ManifestRevision} does not advance " +
                $"the predecessor by one (expected {expectedRevision}).",
                nameof(manifest));
        }

        if (!string.Equals(manifest.PrevManifestHash, predecessor?.FileSha256Hex,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Shard prevManifestHash does not link to the predecessor file hash (S2).",
                nameof(manifest));
        }

        await EnsureCollectionsAsync(cancellationToken).ConfigureAwait(false);

        var path = SyncLayout.ShardPath(ownDeviceId);

        // Direct-read predecessor verification: enumeration may
        // have been stale (own shard omitted or an older
        // revision listed). Writing revision 1 over an existing
        // shard, or forking from a stale predecessor, would
        // roll every other device's watermark back. A mismatch
        // is a precondition failure — the round re-reads and
        // re-merges instead of overwriting.
        try
        {
            var current = await _client.GetAsync(path, cancellationToken)
                .ConfigureAwait(false);
            if (predecessor is null
                || !string.Equals(
                    SyncKeyDerivation.Sha256Hex(current.Content),
                    predecessor.FileSha256Hex, StringComparison.Ordinal))
            {
                throw new WebDavSyncException(
                    WebDavErrorKind.PreconditionFailed, "PUT");
            }
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // predecessorMayBeAbsent is the revived-after-
            // retirement write: the predecessor file was adopted
            // and deleted, and this write continues its chain.
            // A file that reappeared in the meantime still fails
            // the hash check above.
            if (predecessor is not null && !predecessorMayBeAbsent)
            {
                throw new WebDavSyncException(
                    WebDavErrorKind.PreconditionFailed, "PUT");
            }
        }

        var bytes = SyncManifestCodec.Serialize(manifest);
        // Unconditional by necessity (the tier exists because
        // the server ignores preconditions); single-writer plus
        // read-back verification is the guard. The named opt-out
        // keeps this grep-able next to the probe scratch writes.
        try
        {
            await _client.PutAsync(
                path, bytes, WebDavWriteCondition.None, "application/json", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // Collections vanished server-side while this
            // instance believed them ensured: rebuild, retry once.
            _collectionsEnsured = false;
            await EnsureCollectionsAsync(cancellationToken).ConfigureAwait(false);
            await _client.PutAsync(
                path, bytes, WebDavWriteCondition.None, "application/json", cancellationToken)
                .ConfigureAwait(false);
        }

        WebDavGetResult readBackRaw;
        try
        {
            readBackRaw = await _client.GetAsync(path, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            throw new WebDavSyncException(
                WebDavErrorKind.ConditionalWriteIgnored, "PUT");
        }

        if (!string.Equals(
                SyncKeyDerivation.Sha256Hex(readBackRaw.Content),
                SyncKeyDerivation.Sha256Hex(bytes),
                StringComparison.Ordinal))
        {
            throw new WebDavSyncException(
                WebDavErrorKind.ConditionalWriteIgnored, "PUT");
        }

        return new RemoteManifest(
            SyncManifestCodec.Deserialize(readBackRaw.Content),
            readBackRaw.Content,
            readBackRaw.ETag);
    }

    private async Task EnsureCollectionsAsync(CancellationToken cancellationToken)
    {
        if (_collectionsEnsured)
        {
            return;
        }

        await _client.CreateCollectionAsync(SyncLayout.Root, cancellationToken)
            .ConfigureAwait(false);
        await _client.CreateCollectionAsync(SyncLayout.ShardsDirectory, cancellationToken)
            .ConfigureAwait(false);
        _collectionsEnsured = true;
    }
}
