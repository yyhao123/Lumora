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
    long MaxPublishSeq = 0,
    // True when every shard in this set (or at least the own
    // shard) was checked against a live PROPFIND listing in
    // this read call; lets WriteOwnShardAsync skip a duplicate
    // GET of the own shard during the same round.
    bool OwnShardVerified = false);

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
public sealed class ShardedManifestTransport(
    IWebDavClient client,
    Func<string, CancellationToken, Task>? ensureCollection = null,
    IDiaryRemoteLayout? layout = null)
{
    private sealed record CachedShard(string ETag, long Length, RemoteManifest Manifest);

    private readonly IWebDavClient _client =
        client ?? throw new ArgumentNullException(nameof(client));
    private readonly Func<string, CancellationToken, Task>? _ensureCollection =
        ensureCollection;
    private readonly IDiaryRemoteLayout _layout =
        layout ?? CurrentDiaryRemoteLayout.Instance;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedShard>
        _shardCache = new(StringComparer.Ordinal);

    // Collections ensured once per transport instance instead
    // of two MKCOLs per shard write (2026-12-21 perf pass);
    // a PUT 404 clears the flag, rebuilds, and retries once.
    private bool _collectionsEnsured;

    /// <summary>
    /// Drops cached ETag-indexed shards and collection assumptions
    /// (called on failed rounds, integrity errors, or rebinding).
    /// </summary>
    public void ClearCache()
    {
        _shardCache.Clear();
        _collectionsEnsured = false;
    }

    private static bool IsStrongReusableETag(string? etag) =>
        !string.IsNullOrEmpty(etag)
        && !etag.StartsWith("W/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Enumerates and merges all shards. A missing
    /// <c>manifests/</c> directory is an empty library (marker
    /// written, first shard not yet). Malformed shard bytes
    /// throw <see cref="SyncManifestFormatException"/>; HMAC /
    /// watermark / library-consistency validation is the
    /// engine's gate, exactly as for the central manifest.
    /// </summary>
    public async Task<ShardSet> ReadAllAsync(
        string ownDeviceId,
        CancellationToken cancellationToken = default,
        bool bypassCache = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownDeviceId);
        IReadOnlyList<WebDavResourceEntry> children;
        try
        {
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestRead))
            {
                children = await _client.ListAsync(
                    _layout.ShardsDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            _shardCache.Clear();
            return new ShardSet([], null, null, [], OwnShardVerified: true);
        }

        // Shard GETs are independent: fetch concurrently (the
        // request gate caps in-flight HTTP), indexed slots keep
        // the deterministic name order the merge expects.
        var shardEntries = children
            .Where(c => !c.IsCollection
                        && c.Name.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ToList();
        var presentNames = shardEntries
            .Select(c => c.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var staleKey in _shardCache.Keys)
        {
            if (!presentNames.Contains(staleKey))
            {
                _shardCache.TryRemove(staleKey, out _);
            }
        }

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
                // ETag cache hit: when the server provides a
                // non-weak ETag matching a previously fetched
                // and parsed shard (and length agrees if
                // reported), skip re-downloading unchanged bytes.
                if (!bypassCache
                    && IsStrongReusableETag(child.ETag)
                    && _shardCache.TryGetValue(child.Name, out var cached)
                    && string.Equals(cached.ETag, child.ETag, StringComparison.Ordinal)
                    && (child.ContentLength is null || child.ContentLength == cached.Length))
                {
                    slots[index] = cached.Manifest;
                    return;
                }

                WebDavGetResult result;
                using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestRead))
                {
                    result = await _client.GetAsync(
                        $"{_layout.ShardsDirectory}/{child.Name}", token)
                        .ConfigureAwait(false);
                }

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

                var loaded = new RemoteManifest(
                    manifest, result.Content, result.ETag ?? child.ETag);
                // Cache only when PROPFIND supplied a strong ETag
                // and GET either omitted its ETag or agreed with
                // PROPFIND. A weak or disagreeing GET ETag means
                // the directory listing cannot be trusted for
                // cache validation — drop the entry instead.
                var canCache = IsStrongReusableETag(child.ETag)
                    && (string.IsNullOrEmpty(result.ETag)
                        || (IsStrongReusableETag(result.ETag)
                            && string.Equals(result.ETag, child.ETag, StringComparison.Ordinal)));
                if (canCache)
                {
                    _shardCache[child.Name] = new CachedShard(
                        child.ETag!, result.Content.LongLength, loaded);
                }
                else
                {
                    _shardCache.TryRemove(child.Name, out _);
                }

                slots[index] = loaded;
            }).ConfigureAwait(false);
        var shards = slots.Select(slot => slot!).ToList();

        var own = shards.FirstOrDefault(s =>
            string.Equals(s.Manifest.ShardDeviceId, ownDeviceId, StringComparison.Ordinal));
        if (shards.Count == 0)
        {
            return new ShardSet(shards, null, null, [], OwnShardVerified: true);
        }

        var (merged, losers) = Merge(shards, own);
        var maxSeq = shards
            .SelectMany(shard => shard.Manifest.Descriptors
                .Where(d => string.Equals(
                    d.DeviceId, shard.Manifest.ShardDeviceId, StringComparison.Ordinal))
                .Select(d => d.PublishSeq))
            .DefaultIfEmpty(0).Max();
        return new ShardSet(shards, own, merged, losers, maxSeq, OwnShardVerified: true);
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
        bool predecessorMayBeAbsent = false,
        bool predecessorVerifiedThisRound = false)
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

        // When predecessor already exists on the server, both
        // root and manifests/ collections already exist too —
        // skip speculative MKCOLs and only rebuild on 404 below.
        if (predecessor is null || predecessorMayBeAbsent)
        {
            await EnsureCollectionsAsync(cancellationToken).ConfigureAwait(false);
        }

        var path = _layout.ShardPath(ownDeviceId);
        var fileName = $"{ownDeviceId}.json";

        // Direct-read predecessor verification: ALWAYS re-read
        // the own shard immediately before PUT. Skipping this
        // GET based on an earlier round read allowed a remote
        // shard updated during the upload phase (e.g. rev 11)
        // to be silently rolled back to rev 2 with Completed
        // outcome. Note: on servers that ignore If-Match,
        // GET + unconditional PUT narrows rather than fully
        // eliminates the TOCTOU window; a mismatch is treated
        // as a precondition failure so the round stops, re-reads,
        // and merges instead of overwriting.
        _ = predecessorVerifiedThisRound;
        try
        {
            WebDavGetResult current;
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestRead))
            {
                current = await _client.GetAsync(path, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (predecessor is null
                || !string.Equals(
                    SyncKeyDerivation.Sha256Hex(current.Content),
                    predecessor.FileSha256Hex, StringComparison.Ordinal))
            {
                _shardCache.TryRemove(fileName, out _);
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
                _shardCache.TryRemove(fileName, out _);
                throw new WebDavSyncException(
                    WebDavErrorKind.PreconditionFailed, "PUT");
            }
        }

        var bytes = SyncManifestCodec.Serialize(manifest);
        // Unconditional by necessity (the tier exists because
        // the server ignores preconditions); single-writer plus
        // read-back verification is the guard. The named opt-out
        // keeps this grep-able next to the probe scratch writes.
        WebDavPutResult putResult;
        try
        {
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestWrite))
            {
                putResult = await _client.PutAsync(
                    path, bytes, WebDavWriteCondition.None, "application/json", cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // Collections vanished server-side while this
            // instance believed them ensured: rebuild, retry once.
            _collectionsEnsured = false;
            await EnsureCollectionsAsync(cancellationToken, force: true).ConfigureAwait(false);
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestWrite))
            {
                putResult = await _client.PutAsync(
                    path, bytes, WebDavWriteCondition.None, "application/json", cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        WebDavGetResult readBackRaw;
        try
        {
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestReadBack))
            {
                readBackRaw = await _client.GetAsync(path, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            _shardCache.TryRemove(fileName, out _);
            throw new WebDavSyncException(
                WebDavErrorKind.ConditionalWriteIgnored, "PUT");
        }

        if (!string.Equals(
                SyncKeyDerivation.Sha256Hex(readBackRaw.Content),
                SyncKeyDerivation.Sha256Hex(bytes),
                StringComparison.Ordinal))
        {
            _shardCache.TryRemove(fileName, out _);
            throw new WebDavSyncException(
                WebDavErrorKind.ConditionalWriteIgnored, "PUT");
        }

        var committed = new RemoteManifest(
            SyncManifestCodec.Deserialize(readBackRaw.Content),
            readBackRaw.Content,
            readBackRaw.ETag ?? putResult.ETag);
        var etagsDisagree = IsStrongReusableETag(readBackRaw.ETag)
            && IsStrongReusableETag(putResult.ETag)
            && !string.Equals(readBackRaw.ETag, putResult.ETag, StringComparison.Ordinal);
        var readBackWeak = !string.IsNullOrEmpty(readBackRaw.ETag)
            && !IsStrongReusableETag(readBackRaw.ETag);
        var committedETag = readBackRaw.ETag ?? putResult.ETag;
        if (!etagsDisagree && !readBackWeak && IsStrongReusableETag(committedETag))
        {
            _shardCache[fileName] = new CachedShard(
                committedETag!, readBackRaw.Content.LongLength, committed);
        }
        else
        {
            _shardCache.TryRemove(fileName, out _);
        }

        return committed;
    }

    private async Task EnsureCollectionsAsync(
        CancellationToken cancellationToken, bool force = false)
    {
        if (_ensureCollection is not null && !force)
        {
            await _ensureCollection(_layout.Root, cancellationToken)
                .ConfigureAwait(false);
            await _ensureCollection(_layout.ShardsDirectory, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (_collectionsEnsured && !force)
        {
            return;
        }

        await _client.CreateCollectionAsync(_layout.Root, cancellationToken)
            .ConfigureAwait(false);
        await _client.CreateCollectionAsync(_layout.ShardsDirectory, cancellationToken)
            .ConfigureAwait(false);
        _collectionsEnsured = true;
    }
}
