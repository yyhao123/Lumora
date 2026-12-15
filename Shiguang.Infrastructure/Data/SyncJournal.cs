using Microsoft.Data.Sqlite;
using Shiguang.Core.Sync;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// The sync journal: every local write path that can change a
/// synced object marks it dirty here, in the same connection
/// (and transaction, when the caller has one) as the write
/// itself (plan §五 B2 标脏全枚举 / M11). The enumeration:
/// entry save / soft-delete / restore / permanent-delete /
/// metadata update (the UPDATE paths that bypass SaveAsync
/// included), tag assign/remove, attachment add/remove/rename,
/// category create/rename/delete, template create/update/
/// delete/set-default, book rename, whitelisted settings per
/// key, password change (wrappedKeyGeneration dirty flag).
///
/// A journal mark stamps the edit HLC (persisted lastHlc in
/// SyncMeta, S3) so conflict adjudication sees edit time, not
/// sync time. When the caller already holds the plaintext it
/// may pass the semantic hash computed over the full
/// aggregate; otherwise the stored hash is cleared (unknown)
/// and the engine recomputes it in the unlocked session
/// before pushing — a stale hash is never trusted. Locked
/// metadata changes therefore only mark dirty, exactly as
/// the plan allows.
///
/// Marks are cheap no-ops before the v14 tables exist and
/// never fail the user's write: sync bookkeeping must not
/// break diary editing (the reconciliation scan at sync
/// start is the safety net for anything missed here).
/// </summary>
internal static class SyncJournal
{
    public const string ExpiredDiscardChangeKind = "expired-discard";
    public const string TombstoneChangeKind = "tombstone";

    public static async Task MarkDirtyAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string objectType,
        string objectId,
        string changeKind,
        string? semanticHash = null,
        CancellationToken cancellationToken = default)
    {
        if (!await SyncTablesExistAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        // Expired-device discard suppression (M10): an object
        // the user confirmed as already-deleted-elsewhere sits
        // in the local recycle bin and must not re-upload under
        // the same id; restoring it locally does not lift the
        // suppression (另存为新篇 is the B3 path back).
        var existingKind = await ScalarAsync(connection, transaction,
            "SELECT ChangeKind FROM SyncState WHERE ObjectType = $t AND ObjectId = $id;",
            cancellationToken, ("$t", objectType), ("$id", objectId)).ConfigureAwait(false);
        if (string.Equals(existingKind as string, ExpiredDiscardChangeKind, StringComparison.Ordinal)
            && changeKind != TombstoneChangeKind)
        {
            return;
        }

        var hlc = await NextHlcAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        var deviceId = await GetMetaAsync(connection, transaction, SyncMetaKeys.DeviceId,
            cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction ?? command.Transaction;
        command.CommandText = """
            INSERT INTO SyncState
                (ObjectType, ObjectId, SemanticHash, LastSyncedHash, ParentHash,
                 EditHlc, DeviceId, Dirty, ChangeKind, LastSyncAt)
            VALUES ($t, $id, $hash, NULL, NULL, $hlc, $device, 1, $kind, NULL)
            ON CONFLICT(ObjectType, ObjectId) DO UPDATE SET
                SemanticHash = $hash,
                ParentHash = CASE WHEN SyncState.Dirty = 1
                                  THEN SyncState.ParentHash
                                  ELSE SyncState.LastSyncedHash END,
                EditHlc = $hlc,
                DeviceId = COALESCE($device, SyncState.DeviceId),
                Dirty = 1,
                ChangeKind = $kind;
            """;
        command.Parameters.AddWithValue("$t", objectType);
        command.Parameters.AddWithValue("$id", objectId);
        command.Parameters.AddWithValue("$hash", (object?)semanticHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$hlc", hlc);
        command.Parameters.AddWithValue("$device", (object?)deviceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$kind", changeKind);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await SetMetaAsync(connection, transaction, SyncMetaKeys.LastEditAtUtc,
            DateTimeOffset.UtcNow.ToString("O"), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a permanent-deletion tombstone and marks the
    /// object dirty for upload, atomically with the caller's
    /// delete transaction (M9: 同事务立碑）.
    /// </summary>
    public static async Task MarkTombstoneAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string objectType,
        string objectId,
        string? lastSemanticHash,
        CancellationToken cancellationToken = default)
    {
        if (!await SyncTablesExistAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        var hlc = await NextHlcAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        var deviceId = await GetMetaAsync(connection, transaction, SyncMetaKeys.DeviceId,
            cancellationToken).ConfigureAwait(false) ?? "";
        var expiresAt = DateTimeOffset.UtcNow.AddDays(90).ToString("O");

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction ?? command.Transaction;
            command.CommandText = """
                INSERT INTO SyncTombstones
                    (ObjectType, ObjectId, LastSemanticHash, DeletedHlc, DeviceId, ExpiresAt)
                VALUES ($t, $id, $hash, $hlc, $device, $expires)
                ON CONFLICT(ObjectType, ObjectId) DO UPDATE SET
                    LastSemanticHash = COALESCE($hash, SyncTombstones.LastSemanticHash),
                    DeletedHlc = $hlc,
                    DeviceId = $device,
                    ExpiresAt = $expires;
                """;
            command.Parameters.AddWithValue("$t", objectType);
            command.Parameters.AddWithValue("$id", objectId);
            command.Parameters.AddWithValue("$hash", (object?)lastSemanticHash ?? DBNull.Value);
            command.Parameters.AddWithValue("$hlc", hlc);
            command.Parameters.AddWithValue("$device", deviceId);
            command.Parameters.AddWithValue("$expires", expiresAt);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await MarkDirtyAsync(connection, transaction, objectType, objectId,
            TombstoneChangeKind, semanticHash: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Advances and persists the HLC watermark (S3).</summary>
    public static async Task<long> NextHlcAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken = default)
    {
        var raw = await GetMetaAsync(connection, transaction, SyncMetaKeys.LastHlc,
            cancellationToken).ConfigureAwait(false);
        var last = long.TryParse(raw, out var parsed) ? parsed : 0;
        var next = HybridLogicalClock.Next(last, DateTimeOffset.UtcNow);
        await SetMetaAsync(connection, transaction, SyncMetaKeys.LastHlc,
            next.ToString(), cancellationToken).ConfigureAwait(false);
        return next;
    }

    /// <summary>Receive rule (S3): fold a remote hlc into the local watermark.</summary>
    public static async Task ObserveHlcAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long remoteHlc,
        CancellationToken cancellationToken = default)
    {
        var raw = await GetMetaAsync(connection, transaction, SyncMetaKeys.LastHlc,
            cancellationToken).ConfigureAwait(false);
        var last = long.TryParse(raw, out var parsed) ? parsed : 0;
        var observed = HybridLogicalClock.Observe(last, remoteHlc);
        if (observed != last)
        {
            await SetMetaAsync(connection, transaction, SyncMetaKeys.LastHlc,
                observed.ToString(), cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<string?> GetMetaAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string key,
        CancellationToken cancellationToken = default)
    {
        if (!await SyncTablesExistAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false))
        {
            return null;
        }

        var value = await ScalarAsync(connection, transaction,
            "SELECT Value FROM SyncMeta WHERE Key = $key;",
            cancellationToken, ("$key", key)).ConfigureAwait(false);
        return value as string;
    }

    public static async Task SetMetaAsync(
        SqliteConnection connection, SqliteTransaction? transaction,
        string key, string? value, CancellationToken cancellationToken = default)
    {
        if (!await SyncTablesExistAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction ?? command.Transaction;
        if (value is null)
        {
            command.CommandText = "DELETE FROM SyncMeta WHERE Key = $key;";
        }
        else
        {
            command.CommandText = """
                INSERT INTO SyncMeta (Key, Value) VALUES ($key, $value)
                ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                """;
            command.Parameters.AddWithValue("$value", value);
        }

        command.Parameters.AddWithValue("$key", key);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<bool> SyncTablesExistAsync(
        SqliteConnection connection, SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var count = await ScalarAsync(connection, transaction,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SyncState';",
            cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(count) > 0;
    }

    internal static async Task<object?> ScalarAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction ?? command.Transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is DBNull ? null : result;
    }
}
