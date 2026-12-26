namespace Shiguang.Core.AiAccess;

/// <summary>
/// Local-only storage for AI access: clients, per-directory grants,
/// audit rows, idempotency keys and the master switch. Nothing here
/// ever enters WebDAV sync — authorization is a property of this
/// device and this client, and tokens must never leave the machine.
/// </summary>
public interface IAiAccessStore
{
    Task<bool> GetMasterEnabledAsync(CancellationToken cancellationToken = default);

    Task SetMasterEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AiClientRecord>> ListClientsAsync(CancellationToken cancellationToken = default);

    Task<AiClientRecord?> GetClientAsync(Guid id, CancellationToken cancellationToken = default);

    Task SaveClientAsync(AiClientRecord client, CancellationToken cancellationToken = default);

    Task TouchClientAsync(Guid id, DateTimeOffset usedAt, CancellationToken cancellationToken = default);

    /// <summary>All grants for one client (directories without a row are Off).</summary>
    Task<IReadOnlyList<AiDirectoryPermission>> ListPermissionsAsync(
        Guid clientId, CancellationToken cancellationToken = default);

    /// <summary>All grants across clients, for directory badges in the UI.</summary>
    Task<IReadOnlyList<AiDirectoryPermission>> ListAllPermissionsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets one root-directory x client grant. Grants live on
    /// top-level directories only and subdirectories inherit them:
    /// a non-Off level for a subdirectory (or a missing directory)
    /// is refused with <see cref="InvalidOperationException"/>;
    /// setting Off (clearing) is always allowed so a stale grant
    /// left on a directory that became a subdirectory can be removed.
    /// </summary>
    Task SetPermissionAsync(
        Guid directoryId, Guid clientId, AiPermissionLevel level,
        CancellationToken cancellationToken = default);

    Task AppendAuditAsync(AiAuditRecord record, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AiAuditRecord>> ListAuditAsync(
        int limit = 200, CancellationToken cancellationToken = default, int offset = 0);

    /// <summary>
    /// Read / write / denied counts since a floor (batch 3 summary
    /// strip). Read = read+search ok, write = create+append ok,
    /// denied = every non-ok result.
    /// </summary>
    Task<AiAuditSummary> AuditSummaryAsync(
        DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>Returns the entry id a previous create with this key produced, if any (24h window).</summary>
    Task<Guid?> FindIdempotentEntryAsync(
        Guid clientId, string idempotencyKey, CancellationToken cancellationToken = default);

    Task RecordIdempotentEntryAsync(
        Guid clientId, string idempotencyKey, Guid entryId,
        CancellationToken cancellationToken = default);
}
