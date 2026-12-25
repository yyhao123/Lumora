namespace Shiguang.Core.Sync;

/// <summary>A manifest as read from the server: parsed form, raw file bytes, and the ETag the next conditional write must match.</summary>
public sealed record RemoteManifest(
    SyncManifest Manifest, byte[] FileBytes, string? ETag,
    string? FileSha256Override = null)
{
    /// <summary>
    /// SHA-256 hex of the raw file bytes — the prevManifestHash /
    /// watermark value (S2). The override exists for exactly one
    /// case: a revived device whose shard was retired and
    /// deleted continues its revision chain from the retired
    /// file's recorded hash, which it no longer holds bytes for.
    /// </summary>
    public string FileSha256Hex =>
        FileSha256Override ?? SyncKeyDerivation.Sha256Hex(FileBytes);
}

/// <summary>
/// Central-tier manifest transport (plan §四/§五 B1, sign-off
/// S5/S6②). The manifest is the single commit point: writes are
/// always conditional — <c>If-None-Match: *</c> for the first
/// revision, <c>If-Match: &lt;etag&gt;</c> afterwards — so two
/// devices racing to commit serialize on the server and the
/// loser gets a 412 (<see cref="WebDavErrorKind.PreconditionFailed"/>)
/// to re-read and re-merge (bounded retry is B2 engine policy).
/// There is no unconditional manifest write anywhere in this
/// class; that is the shim contract the review checks.
///
/// After every PUT the manifest is read back and both revision
/// and file hash verified (S6②): a mismatch means the server
/// ignored the condition (or another writer raced past a broken
/// CAS), and sync stops with
/// <see cref="WebDavErrorKind.ConditionalWriteIgnored"/> instead
/// of blind-writing. The read-back is a normal gated request and
/// counts against the M12 budget.
///
/// Carry-forward (S5) is the caller's duty: the manifest handed
/// to <see cref="WriteAsync"/> must be an incremental edit of
/// the pulled current manifest (keyMaterial generation, horizon,
/// conflicts/resolvedConflicts and ext carried verbatim), never
/// a rebuild from local state alone. This class enforces the
/// mechanical half: revision must advance by exactly one from
/// the expected predecessor and prevManifestHash must link to it.
/// </summary>
public sealed class CentralManifestTransport(
    IWebDavClient client,
    IDiaryRemoteLayout? layout = null)
{
    private readonly IWebDavClient _client =
        client ?? throw new ArgumentNullException(nameof(client));
    private readonly IDiaryRemoteLayout _layout =
        layout ?? CurrentDiaryRemoteLayout.Instance;

    /// <summary>Reads the central manifest; null when none exists yet (fresh library).</summary>
    public async Task<RemoteManifest?> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            WebDavGetResult result;
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestRead))
            {
                result = await _client.GetAsync(_layout.ManifestPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            return new RemoteManifest(
                SyncManifestCodec.Deserialize(result.Content), result.Content,
                await ResolveETagAsync(result.ETag, cancellationToken)
                    .ConfigureAwait(false));
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Commits <paramref name="manifest"/> as the successor of
    /// <paramref name="predecessor"/> (null for the first
    /// revision). The manifest must already be sealed; its
    /// revision/prev-hash linkage is checked locally before any
    /// request is spent. Returns the committed remote form
    /// (read-back verified).
    /// </summary>
    public async Task<RemoteManifest> WriteAsync(
        SyncManifest manifest,
        RemoteManifest? predecessor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrEmpty(manifest.Hmac))
        {
            throw new ArgumentException(
                "Manifest must be sealed (HMAC set) before writing.", nameof(manifest));
        }

        var expectedRevision = (predecessor?.Manifest.ManifestRevision ?? 0) + 1;
        if (manifest.ManifestRevision != expectedRevision)
        {
            throw new ArgumentException(
                $"Manifest revision {manifest.ManifestRevision} does not advance " +
                $"the predecessor by one (expected {expectedRevision}).",
                nameof(manifest));
        }

        var expectedPrev = predecessor?.FileSha256Hex;
        if (!string.Equals(manifest.PrevManifestHash, expectedPrev, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Manifest prevManifestHash does not link to the predecessor file hash (S2).",
                nameof(manifest));
        }

        var bytes = SyncManifestCodec.Serialize(manifest);
        var condition = predecessor is null
            ? WebDavWriteCondition.CreateOnly
            : WebDavWriteCondition.Match(
                predecessor.ETag
                ?? throw new ArgumentException(
                    "Predecessor carries no ETag; re-read the manifest before writing.",
                    nameof(predecessor)));

        using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestWrite))
        {
            await _client.PutAsync(
                _layout.ManifestPath, bytes, condition, "application/json", cancellationToken)
                .ConfigureAwait(false);
        }

        // Read-back verification (S6②): revision + file hash must
        // be exactly what we wrote. Anything else means the
        // conditional write was not honoured — stop, do not
        // continue on a broken CAS.
        // Compare raw bytes before parsing: a corrupted or
        // substituted read-back is a conditional-write failure,
        // not a format error to debug.
        WebDavGetResult readBackRaw;
        try
        {
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ManifestReadBack))
            {
                readBackRaw = await _client.GetAsync(_layout.ManifestPath, cancellationToken)
                    .ConfigureAwait(false);
            }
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

        var readBack = new RemoteManifest(
            SyncManifestCodec.Deserialize(readBackRaw.Content),
            readBackRaw.Content,
            await ResolveETagAsync(readBackRaw.ETag, cancellationToken)
                .ConfigureAwait(false));
        if (readBack.Manifest.ManifestRevision != manifest.ManifestRevision)
        {
            throw new WebDavSyncException(
                WebDavErrorKind.ConditionalWriteIgnored, "PUT");
        }

        return readBack;
    }

    /// <summary>
    /// ETag for the next conditional write, dual-channel like
    /// the probe (2026-12-15: 坚果云 GET omits the ETag header
    /// while PROPFIND getetag carries it). Read-back
    /// verification itself is content-hash based and never
    /// depended on ETag; only the If-Match token needs this
    /// fallback, without which a GET-ETag-less central server
    /// would dead-end at the second commit. A failed listing
    /// yields null and the predecessor guard in
    /// <see cref="WriteAsync"/> stops the write honestly.
    /// </summary>
    private async Task<string?> ResolveETagAsync(
        string? getETag, CancellationToken cancellationToken)
    {
        if (getETag is not null)
        {
            return getETag;
        }

        try
        {
            var children = await _client.ListAsync(
                _layout.Root, cancellationToken).ConfigureAwait(false);
            return children.FirstOrDefault(child =>
                string.Equals(child.Name, "manifest.json", StringComparison.Ordinal))?.ETag;
        }
        catch (WebDavSyncException)
        {
            return null;
        }
    }

    /// <summary>Reads <c>library.json</c>; null when the directory is not initialized.</summary>
    public async Task<SyncLibraryMarker?> ReadLibraryMarkerAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            WebDavGetResult result;
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.Marker))
            {
                result = await _client.GetAsync(_layout.LibraryMarkerPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            return SyncManifestCodec.DeserializeLibraryMarker(result.Content);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Initializes <c>library.json</c> create-only (S5): a 412
    /// (<see cref="WebDavErrorKind.PreconditionFailed"/>) means
    /// another device won the initialization race — the caller
    /// re-reads the marker and enters the join decision instead
    /// of overwriting the library identity.
    /// </summary>
    public async Task WriteLibraryMarkerAsync(
        SyncLibraryMarker marker, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(marker);
        await _client.CreateCollectionAsync(_layout.Root, cancellationToken)
            .ConfigureAwait(false);
        await _client.PutAsync(
            _layout.LibraryMarkerPath,
            SyncManifestCodec.SerializeLibraryMarker(marker),
            WebDavWriteCondition.CreateOnly,
            "application/json",
            cancellationToken).ConfigureAwait(false);
    }
}
