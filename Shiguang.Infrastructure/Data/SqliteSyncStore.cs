using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite implementation of <see cref="ISyncLocalStore"/>
/// (plan §五 B2). This is the raw store of freeze 5: DTOs are
/// built from raw rows (entry envelope verbatim — push never
/// decrypts-then-re-encrypts) and pulled DTOs are applied
/// with single-transaction raw upserts that update the
/// SyncState baseline in the same transaction. Applying never
/// goes through SaveAsync, never journals (no echo loop: the
/// next round sees L = B = R and sends nothing), and never
/// writes plaintext into FTS (the index row is removed; the
/// unlock-state rebuild job re-indexes from decrypted
/// content, as with any encrypted row).
///
/// Preparation does three local-only jobs before any network
/// traffic: the lazy baseline (first enable: full scan,
/// batched with progress, interruptible and resumable —
/// SyncState rows land as it goes), attachment ContentHash
/// backfill (missing files annotated, never silently
/// skipped), and the O(N) reconciliation fingerprint scan
/// that re-dirties anything written around the journal
/// (M11). Semantic hashes are recomputed only for dirty,
/// unknown-hash, or fingerprint-changed objects; a clean
/// object whose cheap metadata fingerprint is unchanged
/// keeps its journal/baseline hash without decrypting.
/// </summary>
public sealed partial class SqliteSyncStore : ISyncLocalStore
{
    private const int BaselineBatchSize = 50;

    private readonly StorageOptions _options;
    private readonly string _connectionString;

    public SqliteSyncStore(StorageOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SQLitePCL.Batteries_V2.Init();
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
        }.ToString();
    }

    private string AttachmentsRoot =>
        Path.Combine(Path.GetDirectoryName(_options.DatabasePath)!, "attachments");

    /// <summary>
    /// Diary session for attachment decryption, wired at
    /// bootstrap like the diary repository's. Stage 2: blobs are
    /// the SGATT ciphertext verbatim under random object ids;
    /// the session verifies them (DEK unwrap + plaintext hash)
    /// before upload and on pull. Null in tests that never
    /// encrypt attachments.
    /// </summary>
    public IDiaryEncryptionSession? EncryptionSession { get; set; }

    // ---- gate / device / meta ----

    public async Task<int> CountPlaintextRowsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var count = await SyncJournal.ScalarAsync(connection, null,
            "SELECT COUNT(*) FROM DiaryEntries WHERE Encryption = 0;",
            cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(count);
    }

    public async Task<string> EnsureDeviceIdAsync(
        string noBackupDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noBackupDirectory);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var metaId = await SyncJournal.GetMetaAsync(connection, null,
            SyncMetaKeys.DeviceId, cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(noBackupDirectory);
        var copyPath = Path.Combine(noBackupDirectory, "sync-device-id.txt");
        string? copyId = null;
        try
        {
            if (File.Exists(copyPath))
            {
                copyId = (await File.ReadAllTextAsync(copyPath, cancellationToken)
                    .ConfigureAwait(false)).Trim();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Unreadable copy counts as mismatch: regenerate.
        }

        if (!string.IsNullOrEmpty(metaId)
            && string.Equals(metaId, copyId, StringComparison.Ordinal))
        {
            return metaId;
        }

        // Mismatch (M14): whole-database copy/restore to a new
        // device, wiped database on the same device, or first
        // enable. Regenerate and join as a new device; the old
        // shard/descriptors stay untouched on the server.
        var deviceId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        await SyncJournal.SetMetaAsync(connection, null, SyncMetaKeys.DeviceId,
            deviceId, cancellationToken).ConfigureAwait(false);
        var tempPath = copyPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, deviceId, cancellationToken)
            .ConfigureAwait(false);
        File.Move(tempPath, copyPath, overwrite: true);
        return deviceId;
    }

    public async Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await SyncJournal.GetMetaAsync(connection, null, key, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetMetaAsync(string key, string? value, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (key is SyncMetaKeys.LibraryId or SyncMetaKeys.ServerBindingFingerprint
            && await SyncJournal.GetMetaAsync(connection, null, key, cancellationToken).ConfigureAwait(false) != value)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var tx = (SqliteTransaction)transaction;
            await ExecuteAsync(connection, tx, ResetTransferState, cancellationToken).ConfigureAwait(false);
            await SyncJournal.SetMetaAsync(connection, tx, key, value, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        await SyncJournal.SetMetaAsync(connection, null, key, value, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> PendingCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var count = await SyncJournal.ScalarAsync(connection, null,
            "SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;",
            cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(count);
    }

    public async Task<IReadOnlyDictionary<string, int>> PendingBreakdownAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ObjectType, COALESCE(ChangeKind, 'null'), COUNT(*)
            FROM SyncState WHERE Dirty = 1
            GROUP BY ObjectType, ChangeKind ORDER BY ObjectType, ChangeKind;
            """;
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[$"{reader.GetString(0)}/{reader.GetString(1)}"] =
                Convert.ToInt32(reader.GetValue(2));
        }

        return result;
    }

    // ---- prepare: baseline + reconciliation + payloads ----

    private sealed record StateRow(
        string? SemanticHash, string? LastSyncedHash, string? ParentHash,
        long EditHlc, string? DeviceId, bool Dirty, string? ChangeKind);

    public async Task<SyncPrepareResult> PrepareAsync(
        IDiaryEncryptionSession session,
        string deviceId,
        IProgress<SyncBaselineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsUnlocked)
        {
            throw new DiaryEncryptionLockedException(
                "Sync preparation requires an unlocked diary session.");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var states = await LoadStatesAsync(connection, cancellationToken).ConfigureAwait(false);
        var tombstoned = (await LoadTombstonesAsync(connection, cancellationToken)
            .ConfigureAwait(false))
            .Select(t => (t.ObjectType, t.ObjectId)).ToHashSet();

        var missing = new List<SyncMissingAttachment>();
        var objects = new List<LocalSyncObject>();
        var reconciled = 0;

        // Enumerate current objects cheaply first for progress.
        var entryIds = await QueryIdsAsync(connection,
            "SELECT Id FROM DiaryEntries ORDER BY Id;", cancellationToken).ConfigureAwait(false);
        var categoryIds = await QueryIdsAsync(connection,
            "SELECT Id FROM DiaryCategories ORDER BY Id;", cancellationToken).ConfigureAwait(false);
        var directoryIds = await QueryIdsAsync(connection,
            "SELECT Id FROM DiaryDirectories ORDER BY Id;", cancellationToken).ConfigureAwait(false);
        var bookIds = await QueryIdsAsync(connection,
            "SELECT Id FROM DiaryBooks ORDER BY Id;", cancellationToken).ConfigureAwait(false);
        var templateIds = await QueryIdsAsync(connection,
            "SELECT Id FROM DiaryTemplates WHERE IsBuiltIn = 0 ORDER BY Id;",
            cancellationToken).ConfigureAwait(false);
        var total = entryIds.Count + categoryIds.Count + directoryIds.Count + bookIds.Count + templateIds.Count
            + SyncSettingWhitelist.Keys.Count + 1;
        var processed = 0;
        void Report(string stage) =>
            progress?.Report(new SyncBaselineProgress(processed, total, stage));

        // Stage 2: encrypt any still-plaintext attachment rows in
        // place BEFORE the prepare transaction opens — migration
        // writes through its own connection and would deadlock
        // against the transaction's write lock. Sync never uploads
        // plaintext and never invents a wire-only DEK.
        await EncryptPlaintextAttachmentsAsync(connection, session, cancellationToken)
            .ConfigureAwait(false);

        // B4: baseline/reconciliation writes (fingerprint meta,
        // HLC, state upsert per object) run in chunked
        // transactions. Autocommit-per-write made a 1,000-entry
        // first prepare spend ~184 s in this sandbox (four
        // fsyncs per entry); one commit per batch keeps the
        // baseline interruptible/resumable (a cancelled chunk
        // rolls back and is simply redone) without holding the
        // write lock for the whole scan. Commands on this
        // connection auto-enlist in the active transaction.
        var transaction = connection.BeginTransaction();

        async Task AddAsync(LocalSyncObject? obj, bool wasReconciled)
        {
            processed++;
            if (wasReconciled)
            {
                reconciled++;
            }

            if (obj is not null)
            {
                objects.Add(obj);
            }

            if (processed % BaselineBatchSize == 0)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                await transaction.DisposeAsync().ConfigureAwait(false);
                transaction = connection.BeginTransaction();
                Report("baseline");
                // Yield so a huge baseline stays interruptible
                // and the UI progress can paint.
                await Task.Yield();
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        foreach (var entryId in entryIds)
        {
            var (obj, wasReconciled) = await PrepareEntryAsync(
                connection, session, deviceId, Guid.Parse(entryId), states, tombstoned,
                missing, cancellationToken).ConfigureAwait(false);
            await AddAsync(obj, wasReconciled).ConfigureAwait(false);
        }

        foreach (var categoryId in categoryIds)
        {
            var (obj, wasReconciled) = await PrepareCategoryAsync(
                connection, session, deviceId, Guid.Parse(categoryId), states, tombstoned,
                cancellationToken).ConfigureAwait(false);
            await AddAsync(obj, wasReconciled).ConfigureAwait(false);
        }

        foreach (var directoryId in directoryIds)
        {
            var (obj, wasReconciled) = await PrepareDirectoryAsync(
                connection, session, deviceId, Guid.Parse(directoryId), states, tombstoned,
                cancellationToken).ConfigureAwait(false);
            await AddAsync(obj, wasReconciled).ConfigureAwait(false);
        }

        foreach (var bookId in bookIds)
        {
            var (obj, wasReconciled) = await PrepareBookAsync(
                connection, session, deviceId, Guid.Parse(bookId), states, tombstoned,
                cancellationToken).ConfigureAwait(false);
            await AddAsync(obj, wasReconciled).ConfigureAwait(false);
        }

        foreach (var templateId in templateIds)
        {
            var (obj, wasReconciled) = await PrepareTemplateAsync(
                connection, session, deviceId, Guid.Parse(templateId), states, tombstoned,
                cancellationToken).ConfigureAwait(false);
            await AddAsync(obj, wasReconciled).ConfigureAwait(false);
        }

        foreach (var key in SyncSettingWhitelist.Keys.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var (obj, wasReconciled) = await PrepareSettingAsync(
                connection, session, deviceId, key, states, cancellationToken)
                .ConfigureAwait(false);
            await AddAsync(obj, wasReconciled).ConfigureAwait(false);
        }

        var (pointer, pointerReconciled) = await PrepareDefaultTemplateAsync(
            connection, session, deviceId, states, cancellationToken).ConfigureAwait(false);
        await AddAsync(pointer, pointerReconciled).ConfigureAwait(false);

        Report("done");
        await SyncJournal.SetMetaAsync(connection, null, SyncMetaKeys.BaselineComplete,
            "1", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        await transaction.DisposeAsync().ConfigureAwait(false);
        return new SyncPrepareResult(objects, missing, reconciled);
    }

    /// <summary>
    /// Incremental dirty-only prepare: reads ONLY rows flagged <c>Dirty = 1</c>
    /// in <c>SyncState</c> (plus their own tags/attachments), bounded by
    /// <paramref name="maxCount"/>, so a single edit in a 100k library never
    /// performs a full-table scan.
    /// </summary>
    public async Task<SyncPrepareResult> PrepareDirtyAsync(
        IDiaryEncryptionSession session,
        string deviceId,
        int maxCount = 500,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsUnlocked)
        {
            throw new DiaryEncryptionLockedException(
                "Sync preparation requires an unlocked diary session.");
        }

        var limit = Math.Max(1, maxCount);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var dirtyKeys = new List<(string ObjectType, string ObjectId, string? ChangeKind)>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT ObjectType, ObjectId, ChangeKind
                FROM SyncState
                WHERE Dirty = 1
                ORDER BY ObjectType, ObjectId
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                dirtyKeys.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        if (dirtyKeys.Count == 0)
        {
            return new SyncPrepareResult([], [], 0);
        }

        // Load only the targeted SyncState and SyncTombstone rows for these dirty keys.
        var keyPairs = dirtyKeys.Select(k => (k.ObjectType, k.ObjectId)).ToList();
        var states = await LoadStatesForKeysInternalAsync(connection, keyPairs, cancellationToken)
            .ConfigureAwait(false);
        var tombstoned = (await LoadTombstonesForKeysInternalAsync(connection, keyPairs, cancellationToken)
            .ConfigureAwait(false))
            .Select(t => (t.ObjectType, t.ObjectId)).ToHashSet();

        // Encrypt any plaintext attachments belonging to dirty entries before opening transaction.
        var dirtyEntryIds = dirtyKeys
            .Where(k => k.ObjectType == SyncObjectType.Entry && Guid.TryParse(k.ObjectId, out _))
            .Select(k => Guid.Parse(k.ObjectId))
            .ToList();
        if (dirtyEntryIds.Count > 0)
        {
            await EncryptPlaintextAttachmentsForEntriesAsync(connection, dirtyEntryIds, session, cancellationToken)
                .ConfigureAwait(false);
        }

        var missing = new List<SyncMissingAttachment>();
        var objects = new List<LocalSyncObject>(dirtyKeys.Count);
        var reconciled = 0;

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var (objType, objId, changeKind) in dirtyKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(changeKind, "tombstone", StringComparison.Ordinal))
            {
                continue;
            }

            LocalSyncObject? obj = null;
            var wasReconciled = false;
            switch (objType)
            {
                case SyncObjectType.Entry when Guid.TryParse(objId, out var eid):
                    (obj, wasReconciled) = await PrepareEntryAsync(
                        connection, session, deviceId, eid, states, tombstoned,
                        missing, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Category when Guid.TryParse(objId, out var cid):
                    (obj, wasReconciled) = await PrepareCategoryAsync(
                        connection, session, deviceId, cid, states, tombstoned,
                        cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Directory when Guid.TryParse(objId, out var did):
                    (obj, wasReconciled) = await PrepareDirectoryAsync(
                        connection, session, deviceId, did, states, tombstoned,
                        cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Book when Guid.TryParse(objId, out var bid):
                    (obj, wasReconciled) = await PrepareBookAsync(
                        connection, session, deviceId, bid, states, tombstoned,
                        cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Template when Guid.TryParse(objId, out var tid):
                    (obj, wasReconciled) = await PrepareTemplateAsync(
                        connection, session, deviceId, tid, states, tombstoned,
                        cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Setting when objId == SyncSettingWhitelist.DefaultTemplateObjectId:
                    (obj, wasReconciled) = await PrepareDefaultTemplateAsync(
                        connection, session, deviceId, states, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Setting when SyncSettingWhitelist.Keys.ContainsKey(objId):
                    (obj, wasReconciled) = await PrepareSettingAsync(
                        connection, session, deviceId, objId, states, cancellationToken).ConfigureAwait(false);
                    break;
            }

            if (wasReconciled)
            {
                reconciled++;
            }

            if (obj is not null)
            {
                objects.Add(obj);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new SyncPrepareResult(objects, missing, reconciled);
    }

    public async Task<IReadOnlyList<SyncStateSnapshot>> LoadSyncStatesForKeysAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var states = await LoadStatesForKeysInternalAsync(connection, keys, cancellationToken)
            .ConfigureAwait(false);
        return states.Select(pair => new SyncStateSnapshot(
            pair.Key.Item1, pair.Key.Item2, pair.Value.SemanticHash,
            pair.Value.LastSyncedHash, pair.Value.Dirty, pair.Value.ChangeKind)).ToList();
    }

    public async Task<IReadOnlyList<SyncTombstoneRecord>> LoadTombstonesForKeysAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await LoadTombstonesForKeysInternalAsync(connection, keys, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<Dictionary<(string, string), StateRow>> LoadStatesForKeysInternalAsync(
        SqliteConnection connection,
        IReadOnlyList<(string ObjectType, string ObjectId)> keys,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string, string), StateRow>(keys.Count);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT SemanticHash, LastSyncedHash, ParentHash, EditHlc, DeviceId, Dirty, ChangeKind
            FROM SyncState
            WHERE ObjectType = $t AND ObjectId = $id;
            """;
        var pT = cmd.Parameters.Add("$t", SqliteType.Text);
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var (t, id) in keys.Distinct())
        {
            pT.Value = t;
            pId.Value = id;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result[(t, id)] = new StateRow(
                    reader.IsDBNull(0) ? null : reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetInt32(5) != 0,
                    reader.IsDBNull(6) ? null : reader.GetString(6));
            }
        }

        return result;
    }

    private static async Task<List<SyncTombstoneRecord>> LoadTombstonesForKeysInternalAsync(
        SqliteConnection connection,
        IReadOnlyList<(string ObjectType, string ObjectId)> keys,
        CancellationToken cancellationToken)
    {
        var result = new List<SyncTombstoneRecord>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ObjectType, ObjectId, LastSemanticHash, DeletedHlc, DeviceId
            FROM SyncTombstones
            WHERE ObjectType = $t AND ObjectId = $id;
            """;
        var pT = cmd.Parameters.Add("$t", SqliteType.Text);
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var (t, id) in keys.Distinct())
        {
            pT.Value = t;
            pId.Value = id;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(new SyncTombstoneRecord
                {
                    ObjectType = reader.GetString(0),
                    ObjectId = reader.GetString(1),
                    LastHash = reader.IsDBNull(2) ? null : reader.GetString(2),
                    DeletedHlc = reader.GetInt64(3),
                    DeviceId = reader.GetString(4),
                });
            }
        }

        return result;
    }

    private async Task EncryptPlaintextAttachmentsForEntriesAsync(
        SqliteConnection connection,
        IReadOnlyList<Guid> entryIds,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken)
    {
        var pending = new List<Guid>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Id, LocalPath FROM DiaryAttachments
                WHERE DiaryEntryId = $entryId AND EncryptionVersion = 0;
                """;
            var pEntry = command.Parameters.Add("$entryId", SqliteType.Text);
            foreach (var entryId in entryIds)
            {
                pEntry.Value = entryId.ToString();
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var attId = Guid.Parse(reader.GetString(0));
                    var path = reader.GetString(1);
                    if (AttachmentFileReader.Exists(connection, attId, path, _options.IsPackage))
                    {
                        pending.Add(attId);
                    }
                }
            }
        }

        foreach (var attachmentId in pending)
        {
            bool migrated;
            try
            {
                migrated = await new AttachmentEncryptionMigrationJob(
                        _options, session, subscribe: false)
                    .MigrateOneAsync(attachmentId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    "附件加密失败，已停止同步（不会以明文上传）。请检查该附件文件是否损坏。", ex);
            }

            if (!migrated)
            {
                throw new InvalidOperationException(
                    "附件尚未加密，已停止同步（不会以明文上传）。请解锁后重试。");
            }
        }
    }

    /// <summary>
    /// P2-C snapshot export: rebuilds version-file bytes for
    /// exactly the requested descriptors. An object is only
    /// returned when its freshly resolved local semantic hash
    /// still equals the descriptor hash — a locally edited or
    /// deleted object is omitted rather than packed under a
    /// version it no longer matches.
    /// </summary>
    public async Task<IReadOnlyDictionary<(string ObjectType, string ObjectId), byte[]>>
        ExportVersionFileBytesAsync(
            IReadOnlyList<SyncObjectDescriptor> descriptors,
            IDiaryEncryptionSession session,
            string deviceId,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(session);
        var result = new Dictionary<(string, string), byte[]>();
        if (!session.IsUnlocked || descriptors.Count == 0)
        {
            return result;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var keyPairs = descriptors.Select(d => (d.ObjectType, d.ObjectId)).ToList();
        var states = await LoadStatesForKeysInternalAsync(connection, keyPairs, cancellationToken)
            .ConfigureAwait(false);
        var tombstoned = (await LoadTombstonesForKeysInternalAsync(connection, keyPairs, cancellationToken)
            .ConfigureAwait(false))
            .Select(t => (t.ObjectType, t.ObjectId)).ToHashSet();
        var missing = new List<SyncMissingAttachment>();
        foreach (var descriptor in descriptors)
        {
            if (!Guid.TryParse(descriptor.ObjectId, out var id))
            {
                continue;
            }

            LocalSyncObject? obj = descriptor.ObjectType switch
            {
                SyncObjectType.Entry => (await PrepareEntryAsync(
                    connection, session, deviceId, id, states, tombstoned,
                    missing, cancellationToken, forceVersionBytes: true)
                    .ConfigureAwait(false)).Item1,
                SyncObjectType.Template => (await PrepareTemplateAsync(
                    connection, session, deviceId, id, states, tombstoned,
                    cancellationToken, forceVersionBytes: true)
                    .ConfigureAwait(false)).Item1,
                _ => null,
            };
            if (obj?.VersionFileBytes is { } bytes
                && string.Equals(obj.SemanticHash, descriptor.SemanticHash,
                    StringComparison.Ordinal))
            {
                result[(descriptor.ObjectType, descriptor.ObjectId)] = bytes;
            }
        }

        return result;
    }

    private async Task EncryptPlaintextAttachmentsAsync(
        SqliteConnection connection, IDiaryEncryptionSession session,
        CancellationToken cancellationToken)
    {
        var pending = new List<Guid>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Id, LocalPath FROM DiaryAttachments
                WHERE EncryptionVersion = 0;
                """;
            await using var reader = await command
                .ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var path = reader.GetString(1);
                if (AttachmentFileReader.Exists(connection, Guid.Parse(reader.GetString(0)), path, _options.IsPackage))
                {
                    pending.Add(Guid.Parse(reader.GetString(0)));
                }
            }
        }

        foreach (var attachmentId in pending)
        {
            bool migrated;
            try
            {
                migrated = await new AttachmentEncryptionMigrationJob(
                        _options, session, subscribe: false)
                    .MigrateOneAsync(attachmentId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    "附件加密失败，已停止同步（不会以明文上传）。请检查该附件文件是否损坏。", ex);
            }

            if (!migrated)
            {
                throw new InvalidOperationException(
                    "附件尚未加密，已停止同步（不会以明文上传）。请解锁后重试。");
            }
        }
    }

    private async Task<(LocalSyncObject?, bool)> PrepareEntryAsync(
        SqliteConnection connection, IDiaryEncryptionSession session, string deviceId,
        Guid entryId, Dictionary<(string, string), StateRow> states,
        HashSet<(string, string)> tombstoned, List<SyncMissingAttachment> missing,
        CancellationToken cancellationToken, bool forceVersionBytes = false)
    {
        var objectId = entryId.ToString("D").ToLowerInvariant();
        if (tombstoned.Contains((SyncObjectType.Entry, objectId)))
        {
            return (null, false);
        }

        states.TryGetValue((SyncObjectType.Entry, objectId), out var state);
        if (state?.ChangeKind == SyncJournal.ExpiredDiscardChangeKind)
        {
            return (null, false);
        }

        string title, envelope, diaryDate, bookId, updatedAt;
        string? categoryId, mood, weather, deletedAt, createdAt, directoryId, source;
        int isPinned, isFavorite, wordCount, editorMode, encryption;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather,
                       IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt,
                       EditorMode, Encryption, DirectoryId, Source
                FROM DiaryEntries WHERE Id = $id;
                """;
            command.Parameters.AddWithValue("$id", entryId.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (null, false);
            }

            title = reader.GetString(0);
            envelope = reader.GetString(1);
            diaryDate = reader.GetString(2);
            bookId = reader.GetString(3);
            categoryId = reader.IsDBNull(4) ? null : reader.GetString(4);
            mood = reader.IsDBNull(5) ? null : reader.GetString(5);
            weather = reader.IsDBNull(6) ? null : reader.GetString(6);
            isPinned = reader.GetInt32(7);
            isFavorite = reader.GetInt32(8);
            deletedAt = reader.IsDBNull(9) ? null : reader.GetString(9);
            wordCount = reader.GetInt32(10);
            createdAt = reader.GetString(11);
            updatedAt = reader.GetString(12);
            editorMode = reader.GetInt32(13);
            encryption = reader.GetInt32(14);
            directoryId = reader.IsDBNull(15) ? null : reader.GetString(15);
            source = reader.IsDBNull(16) ? null : reader.GetString(16);
        }

        if (encryption == 0)
        {
            // Gate (M4): never prepare a plaintext row for push.
            throw new InvalidOperationException(
                "Sync gate: a plaintext entry row exists; finish bulk encryption first.");
        }

        var tags = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT t.Name FROM DiaryEntryTags et
                JOIN DiaryTags t ON t.Id = et.TagId WHERE et.EntryId = $id;
                """;
            command.Parameters.AddWithValue("$id", entryId.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tags.Add(reader.GetString(0));
            }
        }

        // Stage 2: metadata stays local / inside the encrypted
        // envelope; the wire reference is only a random object id
        // plus that envelope. A still-plaintext row is encrypted
        // in place first — sync never uploads plaintext and never
        // invents a wire-only DEK the local row does not hold.
        var attachmentMetadata = new List<SyncAttachmentMetadata>();
        var attachmentRefs = new List<SyncAttachmentRef>();
        var attachmentObjects = new List<SyncAttachmentObjectRef>();
        var attachmentRows = new List<(Guid Id, string FileName, string LocalPath, string ContentType, string Kind, long? SizeBytes, string? ContentHash, int EncryptionVersion, byte[]? WrappedDek, string? SyncObjectId, string? SyncObjectHash)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Id, FileName, LocalPath, ContentType, Kind, SizeBytes, ContentHash,
                       EncryptionVersion, WrappedDek, SyncObjectId, SyncObjectHash
                FROM DiaryAttachments WHERE DiaryEntryId = $id
                ORDER BY CreatedAt, Id;
                """;
            command.Parameters.AddWithValue("$id", entryId.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                attachmentRows.Add((
                    Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt64(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : (byte[])reader.GetValue(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10)));
            }
        }

        for (var i = 0; i < attachmentRows.Count; i++)
        {
            var row = attachmentRows[i];
            var exists = AttachmentFileReader.Exists(connection, row.Id, row.LocalPath, _options.IsPackage);

            if (row.EncryptionVersion == 0 && exists)
            {
                // PrepareAsync encrypts plaintext rows before its
                // transaction; reaching here means a row appeared
                // mid-round. Stop explicitly — never upload
                // plaintext, never invent a wire-only DEK.
                throw new InvalidOperationException(
                    "附件尚未加密，已停止同步（不会以明文上传）。请重试同步。");
            }

            var contentHash = row.ContentHash;
            if (contentHash is null && exists && row.EncryptionVersion > 0)
            {
                // Hash is over plaintext; never hash the ciphertext.
                try
                {
                    using var stored = _options.IsPackage
                        ? new MemoryStream(AttachmentFileReader.ReadStoredBytes(connection, row.Id)!, writable: false)
                        : (Stream)File.OpenRead(AttachmentFileReader.ResolveExistingPath(row.LocalPath)!);
                    var plain = await AttachmentFileReader.ReadPlaintextBytesAsync(stored,
                        row.LocalPath, row.Id, entryId, row.WrappedDek,
                        row.EncryptionVersion, session, cancellationToken).ConfigureAwait(false);
                    contentHash = SyncKeyDerivation.Sha256Hex(plain);
                    await using var update = connection.CreateCommand();
                    update.CommandText =
                        "UPDATE DiaryAttachments SET ContentHash = $hash, SizeBytes = COALESCE(SizeBytes, $size) WHERE Id = $id;";
                    update.Parameters.AddWithValue("$hash", contentHash);
                    update.Parameters.AddWithValue("$size", (long)plain.Length);
                    update.Parameters.AddWithValue("$id", row.Id.ToString());
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    row = row with
                    {
                        ContentHash = contentHash,
                        SizeBytes = row.SizeBytes ?? plain.Length,
                    };
                }
                catch (AttachmentDecryptionException ex)
                {
                    // Metadata lost / tampered: explicit stop, never
                    // a silent skip or a plaintext fallback.
                    throw new InvalidOperationException(
                        "附件加密信息丢失或已损坏，已停止同步。该附件无法打开。", ex);
                }
            }

            if (exists && (row.EncryptionVersion <= 0 || row.WrappedDek is not { Length: > 0 }))
            {
                throw new InvalidOperationException(
                    "附件加密信息丢失，已停止同步。该附件无法打开。");
            }

            // Random object id: minted once, stable across rounds,
            // rotated only when the content under the row changed
            // (the superseded object is queued for GC).
            var objectIdForAttachment = row.SyncObjectId;
            if (objectIdForAttachment is null
                || !string.Equals(row.SyncObjectHash, contentHash, StringComparison.Ordinal))
            {
                if (objectIdForAttachment is not null)
                {
                    await QueueGcCandidatesCoreAsync(
                        connection, null, [objectIdForAttachment], cancellationToken)
                        .ConfigureAwait(false);
                }

                objectIdForAttachment = Guid.NewGuid().ToString("N");
                await using var update = connection.CreateCommand();
                update.CommandText =
                    "UPDATE DiaryAttachments SET SyncObjectId = $obj, SyncObjectHash = $hash WHERE Id = $id;";
                update.Parameters.AddWithValue("$obj", objectIdForAttachment);
                update.Parameters.AddWithValue("$hash",
                    (object?)contentHash ?? DBNull.Value);
                update.Parameters.AddWithValue("$id", row.Id.ToString());
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var metadata = new SyncAttachmentMetadata
            {
                AttachmentId = row.Id.ToString("D").ToLowerInvariant(),
                ContentHash = contentHash,
                FileName = row.FileName,
                ContentType = row.ContentType,
                Kind = row.Kind,
                SizeBytes = row.SizeBytes,
                EncryptionVersion = row.EncryptionVersion,
                WrappedDek = row.WrappedDek is null
                    ? null
                    : Convert.ToBase64String(row.WrappedDek),
            };
            attachmentMetadata.Add(metadata);
            attachmentRefs.Add(new SyncAttachmentRef
            {
                Obj = objectIdForAttachment,
                Enc = session.EncryptAttachmentMetadata(
                    entryId, objectIdForAttachment,
                    JsonSerializer.Serialize(
                        metadata, SyncJsonContext.Default.SyncAttachmentMetadata)),
                Missing = !exists,
            });
            if (!exists)
            {
                missing.Add(new SyncMissingAttachment(
                    entryId, row.Id, row.FileName, contentHash));
            }
            else
            {
                attachmentObjects.Add(new SyncAttachmentObjectRef(
                    objectIdForAttachment, contentHash));
            }
        }

        var fingerprint = Fingerprint(
            title, diaryDate, bookId, categoryId, mood, weather,
            isPinned.ToString(), isFavorite.ToString(), deletedAt, createdAt,
            editorMode.ToString(), SyncKeyDerivation.Sha256Hex(Encoding.UTF8.GetBytes(envelope)),
            string.Join("\n", tags.OrderBy(t => t, StringComparer.Ordinal)),
            directoryId, source,
            string.Join("\n", attachmentMetadata
                .Select(a => $"{a.AttachmentId}|{a.ContentHash}|{a.FileName}|{a.ContentType}|{a.Kind}|{a.SizeBytes}")
                .OrderBy(x => x, StringComparer.Ordinal)));

        var (hash, dirty, reconciled, editHlc) = await ResolveHashAsync(
            connection, SyncObjectType.Entry, objectId, state, fingerprint,
            () => session.ComputeSyncSemanticHash(
                SyncKeyDerivation.EntryLabel,
                SyncCanonicalPayloads.Entry(
                    entryId, Guid.Parse(bookId), title, (EntryEditorMode)editorMode,
                    DateOnly.Parse(diaryDate, CultureInfo.InvariantCulture),
                    DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture),
                    categoryId is null ? null : Guid.Parse(categoryId),
                    mood, weather, isPinned != 0, isFavorite != 0,
                    deletedAt is null
                        ? null
                        : DateTimeOffset.Parse(deletedAt, CultureInfo.InvariantCulture),
                    tags, attachmentMetadata,
                    session.DecryptContent(entryId, envelope),
                    Guid.TryParse(directoryId, out var parsedDirectory) ? parsedDirectory : null,
                    source)),
            cancellationToken).ConfigureAwait(false);

        byte[]? versionBytes = null;
        if (forceVersionBytes || dirty || !string.Equals(hash, state?.LastSyncedHash, StringComparison.Ordinal))
        {
            var payload = new SyncEntryPayload
            {
                Id = objectId,
                BookId = Guid.Parse(bookId).ToString("D").ToLowerInvariant(),
                Title = title,
                EditorMode = ((EntryEditorMode)editorMode).ToString(),
                DiaryDate = diaryDate,
                CreatedAt = SyncCanonicalPayloads.FormatTimestamp(
                    DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture)),
                CategoryId = categoryId is null
                    ? null
                    : Guid.Parse(categoryId).ToString("D").ToLowerInvariant(),
                DirectoryId = Guid.TryParse(directoryId, out var payloadDirectory)
                    ? payloadDirectory.ToString("D").ToLowerInvariant()
                    : Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryId.ToString("D").ToLowerInvariant(),
                Source = string.IsNullOrWhiteSpace(source)
                    ? Shiguang.Core.Entities.EntrySources.User
                    : source,
                Mood = mood,
                Weather = weather,
                IsPinned = isPinned != 0,
                IsFavorite = isFavorite != 0,
                DeletedAt = deletedAt is null
                    ? null
                    : SyncCanonicalPayloads.FormatTimestamp(
                        DateTimeOffset.Parse(deletedAt, CultureInfo.InvariantCulture)),
                Tags = tags.Distinct(StringComparer.Ordinal)
                    .OrderBy(t => t, StringComparer.Ordinal).ToList(),
                Attachments = attachmentRefs,
                ContentEnvelope = envelope,
                Encryption = new SyncEncryptionInfo(),
                WordCount = wordCount,
                UpdatedAt = SyncCanonicalPayloads.FormatTimestamp(
                    DateTimeOffset.Parse(updatedAt, CultureInfo.InvariantCulture)),
            };
            versionBytes = JsonSerializer.SerializeToUtf8Bytes(
                payload, SyncJsonContext.Default.SyncEntryPayload);
        }

        return (new LocalSyncObject
        {
            ObjectType = SyncObjectType.Entry,
            ObjectId = objectId,
            SemanticHash = hash,
            LastSyncedHash = state?.LastSyncedHash,
            ParentHash = dirty ? state?.ParentHash ?? state?.LastSyncedHash : state?.ParentHash,
            EditHlc = editHlc,
            DeviceId = dirty ? deviceId : state?.DeviceId ?? deviceId,
            Dirty = dirty,
            Deleted = deletedAt is not null,
            DisplayUpdatedAt = SyncCanonicalPayloads.FormatTimestamp(
                DateTimeOffset.Parse(updatedAt, CultureInfo.InvariantCulture)),
            VersionFileBytes = versionBytes,
            AttachmentObjects = attachmentObjects
                .DistinctBy(a => a.ObjectId, StringComparer.Ordinal).ToList(),
            Title = title,
        }, reconciled);
    }

    private async Task<(LocalSyncObject?, bool)> PrepareCategoryAsync(
        SqliteConnection connection, IDiaryEncryptionSession session, string deviceId,
        Guid categoryId, Dictionary<(string, string), StateRow> states,
        HashSet<(string, string)> tombstoned, CancellationToken cancellationToken)
    {
        var objectId = categoryId.ToString("D").ToLowerInvariant();
        if (tombstoned.Contains((SyncObjectType.Category, objectId)))
        {
            return (null, false);
        }

        states.TryGetValue((SyncObjectType.Category, objectId), out var state);
        string bookId, name, createdAt;
        int sortOrder;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT BookId, Name, SortOrder, CreatedAt FROM DiaryCategories WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", categoryId.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (null, false);
            }

            bookId = reader.GetString(0);
            name = reader.GetString(1);
            sortOrder = reader.GetInt32(2);
            createdAt = reader.GetString(3);
        }

        var created = DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture);
        var fingerprint = Fingerprint(bookId, name, sortOrder.ToString(), createdAt);
        var (hash, dirty, reconciled, editHlc) = await ResolveHashAsync(
            connection, SyncObjectType.Category, objectId, state, fingerprint,
            () => session.ComputeSyncSemanticHash(
                SyncKeyDerivation.CategoryLabel,
                SyncCanonicalPayloads.Category(
                    categoryId, Guid.Parse(bookId), name, sortOrder, created)),
            cancellationToken).ConfigureAwait(false);

        var payload = new SyncCategoryPayload
        {
            Id = objectId,
            BookId = Guid.Parse(bookId).ToString("D").ToLowerInvariant(),
            Name = name,
            SortOrder = sortOrder,
            CreatedAt = SyncCanonicalPayloads.FormatTimestamp(created),
        };
        return (SmallObject(SyncObjectType.Category, objectId, hash, state, dirty,
            editHlc, deviceId,
            JsonSerializer.SerializeToElement(payload, SyncJsonContext.Default.SyncCategoryPayload),
            name), reconciled);
    }

    private async Task<(LocalSyncObject?, bool)> PrepareDirectoryAsync(
        SqliteConnection connection, IDiaryEncryptionSession session, string deviceId,
        Guid directoryId, Dictionary<(string, string), StateRow> states,
        HashSet<(string, string)> tombstoned, CancellationToken cancellationToken)
    {
        var objectId = directoryId.ToString("D").ToLowerInvariant();
        if (tombstoned.Contains((SyncObjectType.Directory, objectId)))
        {
            return (null, false);
        }

        states.TryGetValue((SyncObjectType.Directory, objectId), out var state);
        string name, createdAt;
        string? purpose, icon, color, deletedAt, parentIdText;
        int kind, sortOrder, isDefault;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Name, Kind, SortOrder, IsDefault, Purpose, Icon, Color, CreatedAt, DeletedAt,
                       ParentId
                FROM DiaryDirectories WHERE Id = $id;
                """;
            command.Parameters.AddWithValue("$id", directoryId.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (null, false);
            }

            name = reader.GetString(0);
            kind = reader.GetInt32(1);
            sortOrder = reader.GetInt32(2);
            isDefault = reader.GetInt32(3);
            purpose = reader.IsDBNull(4) ? null : reader.GetString(4);
            icon = reader.IsDBNull(5) ? null : reader.GetString(5);
            color = reader.IsDBNull(6) ? null : reader.GetString(6);
            createdAt = reader.GetString(7);
            deletedAt = reader.IsDBNull(8) ? null : reader.GetString(8);
            parentIdText = reader.IsDBNull(9) ? null : reader.GetString(9);
        }

        var isLifeDiary = directoryId == DirectoryDefaults.LifeDiaryId;
        // The life diary is top-level and diary-kind by definition;
        // never propagate a stray stored pointer/kind for it.
        var parentId = !isLifeDiary && Guid.TryParse(parentIdText, out var parsedParent)
            ? parsedParent
            : (Guid?)null;
        var kindWire = isLifeDiary || kind == (int)DirectoryKind.Diary ? "diary" : "knowledge";
        var created = DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture);
        var deleted = deletedAt is null
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(deletedAt, CultureInfo.InvariantCulture);
        var fingerprint = Fingerprint(name, kindWire, sortOrder.ToString(), isDefault.ToString(),
            purpose, icon, color, createdAt, deletedAt,
            parentId?.ToString("D").ToLowerInvariant());
        var (hash, dirty, reconciled, editHlc) = await ResolveHashAsync(
            connection, SyncObjectType.Directory, objectId, state, fingerprint,
            () => session.ComputeSyncSemanticHash(
                SyncKeyDerivation.DirectoryLabel,
                SyncCanonicalPayloads.Directory(
                    directoryId, name, kindWire, sortOrder, isDefault != 0,
                    purpose, icon, color, created, deleted, parentId)),
            cancellationToken).ConfigureAwait(false);

        var payload = new SyncDirectoryPayload
        {
            Id = objectId,
            ParentId = parentId?.ToString("D").ToLowerInvariant(),
            Name = name,
            Kind = kindWire,
            SortOrder = sortOrder,
            IsDefault = isDefault != 0,
            Purpose = purpose,
            Icon = icon,
            Color = color,
            CreatedAt = SyncCanonicalPayloads.FormatTimestamp(created),
            DeletedAt = deleted is { } d ? SyncCanonicalPayloads.FormatTimestamp(d) : null,
        };
        return (SmallObject(SyncObjectType.Directory, objectId, hash, state, dirty,
            editHlc, deviceId,
            JsonSerializer.SerializeToElement(payload, SyncJsonContext.Default.SyncDirectoryPayload),
            name), reconciled);
    }

    private async Task<(LocalSyncObject?, bool)> PrepareBookAsync(
        SqliteConnection connection, IDiaryEncryptionSession session, string deviceId,
        Guid bookId, Dictionary<(string, string), StateRow> states,
        HashSet<(string, string)> tombstoned, CancellationToken cancellationToken)
    {
        var objectId = bookId.ToString("D").ToLowerInvariant();
        if (tombstoned.Contains((SyncObjectType.Book, objectId)))
        {
            return (null, false);
        }

        states.TryGetValue((SyncObjectType.Book, objectId), out var state);
        string name, createdAt;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Name, CreatedAt FROM DiaryBooks WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", bookId.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (null, false);
            }

            name = reader.GetString(0);
            createdAt = reader.GetString(1);
        }

        var created = DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture);
        var fingerprint = Fingerprint(name, createdAt);
        var (hash, dirty, reconciled, editHlc) = await ResolveHashAsync(
            connection, SyncObjectType.Book, objectId, state, fingerprint,
            () => session.ComputeSyncSemanticHash(
                SyncKeyDerivation.BookLabel,
                SyncCanonicalPayloads.Book(bookId, name, created)),
            cancellationToken).ConfigureAwait(false);

        var payload = new SyncBookPayload
        {
            Id = objectId,
            Name = name,
            CreatedAt = SyncCanonicalPayloads.FormatTimestamp(created),
        };
        return (SmallObject(SyncObjectType.Book, objectId, hash, state, dirty,
            editHlc, deviceId,
            JsonSerializer.SerializeToElement(payload, SyncJsonContext.Default.SyncBookPayload),
            name), reconciled);
    }

    private async Task<(LocalSyncObject?, bool)> PrepareTemplateAsync(
        SqliteConnection connection, IDiaryEncryptionSession session, string deviceId,
        Guid templateId, Dictionary<(string, string), StateRow> states,
        HashSet<(string, string)> tombstoned, CancellationToken cancellationToken,
        bool forceVersionBytes = false)
    {
        var objectId = templateId.ToString("D").ToLowerInvariant();
        if (tombstoned.Contains((SyncObjectType.Template, objectId)))
        {
            return (null, false);
        }

        states.TryGetValue((SyncObjectType.Template, objectId), out var state);
        string name, content, createdAt, updatedAt;
        int sortOrder;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Name, Content, SortOrder, CreatedAt, UpdatedAt
                FROM DiaryTemplates WHERE Id = $id AND IsBuiltIn = 0;
                """;
            command.Parameters.AddWithValue("$id", templateId.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (null, false);
            }

            name = reader.GetString(0);
            content = reader.GetString(1);
            sortOrder = reader.GetInt32(2);
            createdAt = reader.GetString(3);
            updatedAt = reader.GetString(4);
        }

        var created = DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture);
        var fingerprint = Fingerprint(name,
            SyncKeyDerivation.Sha256Hex(Encoding.UTF8.GetBytes(content)),
            sortOrder.ToString(), createdAt);
        var (hash, dirty, reconciled, editHlc) = await ResolveHashAsync(
            connection, SyncObjectType.Template, objectId, state, fingerprint,
            () => session.ComputeSyncSemanticHash(
                SyncKeyDerivation.TemplateLabel,
                SyncCanonicalPayloads.Template(templateId, name, content, sortOrder, created)),
            cancellationToken).ConfigureAwait(false);

        byte[]? versionBytes = null;
        if (forceVersionBytes || dirty || !string.Equals(hash, state?.LastSyncedHash, StringComparison.Ordinal))
        {
            // M7: template body encrypted inside the DTO, AAD =
            // template Id (same envelope construction as entries);
            // local storage form is unchanged plaintext.
            var payload = new SyncTemplatePayload
            {
                Id = objectId,
                Name = name,
                SortOrder = sortOrder,
                CreatedAt = SyncCanonicalPayloads.FormatTimestamp(created),
                ContentEnvelope = session.EncryptContent(templateId, content),
                Encryption = new SyncEncryptionInfo(),
                UpdatedAt = SyncCanonicalPayloads.FormatTimestamp(
                    DateTimeOffset.Parse(updatedAt, CultureInfo.InvariantCulture)),
            };
            versionBytes = JsonSerializer.SerializeToUtf8Bytes(
                payload, SyncJsonContext.Default.SyncTemplatePayload);
        }

        return (new LocalSyncObject
        {
            ObjectType = SyncObjectType.Template,
            ObjectId = objectId,
            SemanticHash = hash,
            LastSyncedHash = state?.LastSyncedHash,
            ParentHash = dirty ? state?.ParentHash ?? state?.LastSyncedHash : state?.ParentHash,
            EditHlc = editHlc,
            DeviceId = dirty ? deviceId : state?.DeviceId ?? deviceId,
            Dirty = dirty,
            DisplayUpdatedAt = SyncCanonicalPayloads.FormatTimestamp(
                DateTimeOffset.Parse(updatedAt, CultureInfo.InvariantCulture)),
            VersionFileBytes = versionBytes,
            Title = name,
        }, reconciled);
    }

    private async Task<(LocalSyncObject?, bool)> PrepareSettingAsync(
        SqliteConnection connection, IDiaryEncryptionSession session, string deviceId,
        string key, Dictionary<(string, string), StateRow> states,
        CancellationToken cancellationToken)
    {
        states.TryGetValue((SyncObjectType.Setting, key), out var state);
        var raw = await SyncJournal.ScalarAsync(connection, null,
            "SELECT Value FROM AppSettings WHERE Key = $key;",
            cancellationToken, ("$key", key)).ConfigureAwait(false) as string;
        if (raw is null && state is null)
        {
            return (null, false);
        }

        var valueType = raw is null ? "n" : SyncSettingWhitelist.Keys[key];
        JsonElement? value = raw is null
            ? null
            : valueType switch
            {
                "i" => JsonElementOf(long.Parse(raw, CultureInfo.InvariantCulture)),
                "b" => JsonElementOf(bool.Parse(raw)),
                _ => JsonElementOf(raw),
            };
        var fingerprint = Fingerprint(key, valueType, raw);
        var (hash, dirty, reconciled, editHlc) = await ResolveHashAsync(
            connection, SyncObjectType.Setting, key, state, fingerprint,
            () => session.ComputeSyncSemanticHash(
                SyncKeyDerivation.SettingLabel,
                SyncCanonicalPayloads.Setting(key, valueType, value)),
            cancellationToken).ConfigureAwait(false);

        JsonElement? inline = raw is null
            ? null
            : JsonSerializer.SerializeToElement(
                new SyncSettingPayload { Key = key, ValueType = valueType, Value = value },
                SyncJsonContext.Default.SyncSettingPayload);
        return (SmallObject(SyncObjectType.Setting, key, hash, state, dirty,
            editHlc, deviceId, inline, key), reconciled);
    }

    private async Task<(LocalSyncObject?, bool)> PrepareDefaultTemplateAsync(
        SqliteConnection connection, IDiaryEncryptionSession session, string deviceId,
        Dictionary<(string, string), StateRow> states, CancellationToken cancellationToken)
    {
        const string objectId = SyncSettingWhitelist.DefaultTemplateObjectId;
        states.TryGetValue((SyncObjectType.Setting, objectId), out var state);

        SyncDefaultTemplatePayload? payload = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT Id, Key, IsBuiltIn FROM DiaryTemplates WHERE IsDefault = 1 LIMIT 1;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                payload = reader.GetInt32(2) != 0
                    ? new SyncDefaultTemplatePayload
                    {
                        Kind = "builtInKey",
                        Key = reader.IsDBNull(1) ? null : reader.GetString(1),
                    }
                    : new SyncDefaultTemplatePayload
                    {
                        Kind = "templateId",
                        Id = Guid.Parse(reader.GetString(0)).ToString("D").ToLowerInvariant(),
                    };
            }
        }

        if (payload is null && state is null)
        {
            return (null, false);
        }

        var fingerprint = Fingerprint(payload?.Kind, payload?.Id, payload?.Key);
        var (hash, dirty, reconciled, editHlc) = await ResolveHashAsync(
            connection, SyncObjectType.Setting, objectId, state, fingerprint,
            () => session.ComputeSyncSemanticHash(
                SyncKeyDerivation.SettingLabel,
                SyncCanonicalPayloads.DefaultTemplate(payload)),
            cancellationToken).ConfigureAwait(false);

        JsonElement? inline = payload is null
            ? null
            : JsonSerializer.SerializeToElement(
                payload, SyncJsonContext.Default.SyncDefaultTemplatePayload);
        return (SmallObject(SyncObjectType.Setting, objectId, hash, state, dirty,
            editHlc, deviceId, inline, objectId), reconciled);
    }

    private static LocalSyncObject SmallObject(
        string type, string id, string hash, StateRow? state, bool dirty,
        long editHlc, string deviceId, JsonElement? inline, string? title) => new()
    {
        ObjectType = type,
        ObjectId = id,
        SemanticHash = hash,
        LastSyncedHash = state?.LastSyncedHash,
        ParentHash = dirty ? state?.ParentHash ?? state?.LastSyncedHash : state?.ParentHash,
        EditHlc = editHlc,
        DeviceId = dirty ? deviceId : state?.DeviceId ?? deviceId,
        Dirty = dirty,
        InlinePayload = inline,
        Title = title,
    };

    /// <summary>
    /// Decides dirty/reconciled and the semantic hash for one
    /// object. Clean + fingerprint unchanged + known hash:
    /// trust the stored hash (no decrypt). Otherwise recompute;
    /// a clean object whose recomputed hash moved was written
    /// around the journal — reconciliation re-dirties it with
    /// a fresh edit HLC (M11). A never-seen object is baseline
    /// dirty. The fingerprint is persisted for the next scan.
    /// </summary>
    private async Task<(string Hash, bool Dirty, bool Reconciled, long EditHlc)> ResolveHashAsync(
        SqliteConnection connection, string type, string id, StateRow? state,
        string fingerprint, Func<string> computeHash, CancellationToken cancellationToken)
    {
        var fingerprintKey = $"fp:{type}:{id}";
        var storedFingerprint = await SyncJournal.GetMetaAsync(
            connection, null, fingerprintKey, cancellationToken).ConfigureAwait(false);

        if (state is { Dirty: false, SemanticHash: not null }
            && string.Equals(storedFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return (state.SemanticHash, false, false, state.EditHlc);
        }

        var hash = computeHash();
        await SyncJournal.SetMetaAsync(connection, null, fingerprintKey, fingerprint,
            cancellationToken).ConfigureAwait(false);

        if (state is null)
        {
            // Lazy baseline: first sight = never synced.
            var hlc = await SyncJournal.NextHlcAsync(connection, null, cancellationToken)
                .ConfigureAwait(false);
            await UpsertStateAsync(connection, null, type, id, hash, null, null,
                hlc, null, dirty: true, "baseline", cancellationToken).ConfigureAwait(false);
            return (hash, true, false, hlc);
        }

        if (state.Dirty)
        {
            await UpsertStateAsync(connection, null, type, id, hash,
                state.LastSyncedHash, state.ParentHash ?? state.LastSyncedHash,
                state.EditHlc, state.DeviceId, dirty: true, state.ChangeKind,
                cancellationToken).ConfigureAwait(false);
            return (hash, true, false, state.EditHlc);
        }

        if (string.Equals(hash, state.SemanticHash, StringComparison.Ordinal))
        {
            return (hash, false, false, state.EditHlc);
        }

        // Reconciliation catch: changed without a journal mark.
        var reconciledHlc = await SyncJournal.NextHlcAsync(connection, null, cancellationToken)
            .ConfigureAwait(false);
        await UpsertStateAsync(connection, null, type, id, hash,
            state.LastSyncedHash, state.LastSyncedHash, reconciledHlc, state.DeviceId,
            dirty: true, "reconciled", cancellationToken).ConfigureAwait(false);
        return (hash, true, true, reconciledHlc);
    }

    // Primitive JsonElements without reflection serialization
    // (own-code IL2026 stays zero).
    private static JsonElement JsonElementOf(long value)
    {
        using var document = JsonDocument.Parse(
            value.ToString(CultureInfo.InvariantCulture));
        return document.RootElement.Clone();
    }

    private static JsonElement JsonElementOf(bool value)
    {
        using var document = JsonDocument.Parse(value ? "true" : "false");
        return document.RootElement.Clone();
    }

    private static JsonElement JsonElementOf(string value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStringValue(value);
        }

        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static string Fingerprint(params string?[] parts) =>
        SyncKeyDerivation.Sha256Hex(Encoding.UTF8.GetBytes(
            string.Join("\u001f", parts.Select(p => p ?? "\u0000"))));

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false))
            .ToLowerInvariant();
    }

    // ---- tombstones / conflicts / state ----

    public async Task<IReadOnlyList<SyncTombstoneRecord>> LoadTombstonesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await LoadTombstonesAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<SyncTombstoneRecord>> LoadTombstonesAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var result = new List<SyncTombstoneRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ObjectType, ObjectId, LastSemanticHash, DeletedHlc, DeviceId
            FROM SyncTombstones;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new SyncTombstoneRecord
            {
                ObjectType = reader.GetString(0),
                ObjectId = reader.GetString(1),
                LastHash = reader.IsDBNull(2) ? null : reader.GetString(2),
                DeletedHlc = reader.GetInt64(3),
                DeviceId = reader.GetString(4),
            });
        }

        return result;
    }

    public async Task RecordTombstonesAsync(
        IReadOnlyList<SyncTombstoneRecord> tombstones, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var tombstone in tombstones)
        {
            await UpsertTombstoneAsync(connection, (SqliteTransaction)transaction,
                tombstone, cancellationToken).ConfigureAwait(false);
            // The tombstone is published (this runs after the
            // manifest commit), so its dirty mark is acked.
            // A locally deleted object is gone from Prepare's
            // enumeration and never reaches ApplyTombstone, so
            // without this its SyncState row stayed Dirty=1
            // forever and 待同步 never reached zero
            // (2026-12-20 user report).
            await ExecuteAsync(connection, (SqliteTransaction)transaction,
                "DELETE FROM SyncState WHERE ObjectType = $t AND ObjectId = $id;",
                cancellationToken, ("$t", tombstone.ObjectType),
                ("$id", tombstone.ObjectId)).ConfigureAwait(false);
            await SyncJournal.SetMetaAsync(connection, (SqliteTransaction)transaction,
                $"fp:{tombstone.ObjectType}:{tombstone.ObjectId}", null,
                cancellationToken).ConfigureAwait(false);
            await SyncJournal.ObserveHlcAsync(connection, (SqliteTransaction)transaction,
                tombstone.DeletedHlc, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertTombstoneAsync(
        SqliteConnection connection, SqliteTransaction? transaction,
        SyncTombstoneRecord tombstone, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction ?? command.Transaction;
        command.CommandText = """
            INSERT INTO SyncTombstones
                (ObjectType, ObjectId, LastSemanticHash, DeletedHlc, DeviceId, ExpiresAt)
            VALUES ($t, $id, $hash, $hlc, $device, $expires)
            ON CONFLICT(ObjectType, ObjectId) DO UPDATE SET
                LastSemanticHash = COALESCE($hash, SyncTombstones.LastSemanticHash),
                DeletedHlc = MAX(SyncTombstones.DeletedHlc, $hlc),
                DeviceId = $device;
            """;
        command.Parameters.AddWithValue("$t", tombstone.ObjectType);
        command.Parameters.AddWithValue("$id", tombstone.ObjectId);
        command.Parameters.AddWithValue("$hash", (object?)tombstone.LastHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$hlc", tombstone.DeletedHlc);
        command.Parameters.AddWithValue("$device", tombstone.DeviceId);
        command.Parameters.AddWithValue("$expires",
            DateTimeOffset.UtcNow.AddDays(90).ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task PruneTombstonesAsync(
        IReadOnlyList<SyncTombstoneRecord> expired, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var tombstone in expired)
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                "DELETE FROM SyncTombstones WHERE ObjectType = $t AND ObjectId = $id;";
            command.Parameters.AddWithValue("$t", tombstone.ObjectType);
            command.Parameters.AddWithValue("$id", tombstone.ObjectId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task MarkSyncedAsync(
        IReadOnlyList<SyncObjectDescriptor> descriptors, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var sqliteTransaction = (SqliteTransaction)transaction;
        foreach (var descriptor in descriptors)
        {
            // If the object was edited again while the round was
            // in flight (dirty with a different/unknown hash),
            // advance only the baseline: the newer local version
            // stays dirty with the just-committed hash as parent.
            // Tombstone rows are exempt: the entry is gone, its
            // state hash is NULL by construction, and there is no
            // in-flight edit to protect — without the exemption a
            // published permanent deletion stayed dirty forever
            // (pending count never reached zero).
            await using var command = connection.CreateCommand();
            command.Transaction = sqliteTransaction;
            command.CommandText = """
                INSERT INTO SyncState
                    (ObjectType, ObjectId, SemanticHash, LastSyncedHash, ParentHash,
                     EditHlc, DeviceId, Dirty, ChangeKind, LastSyncAt)
                VALUES ($t, $id, $hash, $hash, $parent, $hlc, $device, 0, 'synced', $now)
                ON CONFLICT(ObjectType, ObjectId) DO UPDATE SET
                    SemanticHash = CASE
                        WHEN SyncState.Dirty = 1
                             AND COALESCE(SyncState.ChangeKind, '') <> 'tombstone'
                             AND (SyncState.SemanticHash IS NULL
                                  OR SyncState.SemanticHash <> $hash)
                        THEN SyncState.SemanticHash ELSE $hash END,
                    LastSyncedHash = $hash,
                    ParentHash = CASE
                        WHEN SyncState.Dirty = 1
                             AND COALESCE(SyncState.ChangeKind, '') <> 'tombstone'
                             AND (SyncState.SemanticHash IS NULL
                                  OR SyncState.SemanticHash <> $hash)
                        THEN $hash ELSE $parent END,
                    EditHlc = CASE
                        WHEN SyncState.Dirty = 1
                             AND COALESCE(SyncState.ChangeKind, '') <> 'tombstone'
                             AND (SyncState.SemanticHash IS NULL
                                  OR SyncState.SemanticHash <> $hash)
                        THEN SyncState.EditHlc ELSE $hlc END,
                    DeviceId = $device,
                    Dirty = CASE
                        WHEN SyncState.Dirty = 1
                             AND COALESCE(SyncState.ChangeKind, '') <> 'tombstone'
                             AND (SyncState.SemanticHash IS NULL
                                  OR SyncState.SemanticHash <> $hash)
                        THEN 1 ELSE 0 END,
                    LastSyncAt = $now;
                """;
            command.Parameters.AddWithValue("$t", descriptor.ObjectType);
            command.Parameters.AddWithValue("$id", descriptor.ObjectId);
            command.Parameters.AddWithValue("$hash", descriptor.SemanticHash);
            command.Parameters.AddWithValue("$parent",
                (object?)descriptor.ParentHash ?? DBNull.Value);
            command.Parameters.AddWithValue("$hlc", descriptor.EditHlc);
            command.Parameters.AddWithValue("$device", descriptor.DeviceId);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await SyncJournal.ObserveHlcAsync(connection, sqliteTransaction,
                descriptor.EditHlc, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordConflictsAsync(
        IReadOnlyList<SyncConflictRecord> conflicts, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var conflict in conflicts)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO SyncConflicts
                    (Id, ObjectType, ObjectId, WinnerHash, LoserHash, LoserDeviceId,
                     DetectedAt, LoserTitle, LoserPayload)
                VALUES ($id, $t, $oid, $winner, $loser, $device, $now, $title, $payload)
                ON CONFLICT(ObjectType, ObjectId, WinnerHash, LoserHash) DO UPDATE SET
                    LoserTitle = COALESCE(excluded.LoserTitle, SyncConflicts.LoserTitle),
                    LoserPayload = COALESCE(excluded.LoserPayload, SyncConflicts.LoserPayload);
                """;
            command.Parameters.AddWithValue("$id", ConflictId(conflict.Key));
            command.Parameters.AddWithValue("$t", conflict.ObjectType);
            command.Parameters.AddWithValue("$oid", conflict.ObjectId);
            command.Parameters.AddWithValue("$winner", conflict.WinnerHash);
            command.Parameters.AddWithValue("$loser", conflict.LoserHash);
            command.Parameters.AddWithValue("$device", conflict.LoserDeviceId);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$title",
                (object?)conflict.LoserTitle ?? DBNull.Value);
            command.Parameters.AddWithValue("$payload",
                conflict.LoserPayload is { } payload
                    ? payload.GetRawText()
                    : DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<SyncConflictRecord>> LoadConflictsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<SyncConflictRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ObjectType, ObjectId, WinnerHash, LoserHash, LoserDeviceId,
                   LoserTitle, LoserPayload
            FROM SyncConflicts WHERE ResolvedAt IS NULL;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new SyncConflictRecord
            {
                ObjectType = reader.GetString(0),
                ObjectId = reader.GetString(1),
                WinnerHash = reader.GetString(2),
                LoserHash = reader.GetString(3),
                LoserDeviceId = reader.GetString(4),
                LoserTitle = reader.IsDBNull(5) ? null : reader.GetString(5),
                LoserPayload = reader.IsDBNull(6)
                    ? null
                    : JsonDocument.Parse(reader.GetString(6)).RootElement.Clone(),
            });
        }

        return result;
    }

    public async Task RemoveConflictsAsync(
        IReadOnlyList<SyncResolvedConflictKey> keys, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var key in keys)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM SyncConflicts
                WHERE ObjectType = $t AND ObjectId = $id
                  AND WinnerHash = $winner AND LoserHash = $loser;
                """;
            command.Parameters.AddWithValue("$t", key.ObjectType);
            command.Parameters.AddWithValue("$id", key.ObjectId);
            command.Parameters.AddWithValue("$winner", key.WinnerHash);
            command.Parameters.AddWithValue("$loser", key.LoserHash);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static string ConflictId(SyncResolvedConflictKey key) =>
        SyncKeyDerivation.Sha256Hex(Encoding.UTF8.GetBytes(
            $"{key.ObjectType}\u001f{key.ObjectId}\u001f{key.WinnerHash}\u001f{key.LoserHash}"));

    // ---- apply pulled objects (raw, single transaction) ----

    public Task ApplyRemoteObjectAsync(
        SyncObjectDescriptor descriptor,
        byte[]? versionFileBytes,
        IReadOnlyDictionary<string, byte[]> attachmentBlobs,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default) =>
        ApplyObjectCoreAsync(descriptor, versionFileBytes, attachmentBlobs,
            session, stateOverride: null, cancellationToken);

    public Task ApplyResolutionObjectAsync(
        SyncObjectDescriptor descriptor,
        byte[]? versionFileBytes,
        IReadOnlyDictionary<string, byte[]> attachmentBlobs,
        IDiaryEncryptionSession session,
        string? baselineHash,
        string? parentHash,
        CancellationToken cancellationToken = default) =>
        ApplyObjectCoreAsync(descriptor, versionFileBytes, attachmentBlobs,
            session, (baselineHash, parentHash), cancellationToken);

    private async Task ApplyObjectCoreAsync(
        SyncObjectDescriptor descriptor,
        byte[]? versionFileBytes,
        IReadOnlyDictionary<string, byte[]> attachmentBlobs,
        IDiaryEncryptionSession session,
        (string? Baseline, string? Parent)? stateOverride,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(session);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (stateOverride is not null)
        {
            // A resolution is a fresh local edit: stamp a new
            // HLC so the pushed version orders after the winner.
            descriptor = descriptor with
            {
                EditHlc = await SyncJournal.NextHlcAsync(
                    connection, null, cancellationToken).ConfigureAwait(false),
            };
        }

        switch (descriptor.ObjectType)
        {
            case SyncObjectType.Entry:
                await ApplyEntryAsync(connection, descriptor,
                    versionFileBytes ?? throw new InvalidOperationException(
                        "Entry pull without version-file bytes."),
                    attachmentBlobs, session, stateOverride, cancellationToken).ConfigureAwait(false);
                break;
            case SyncObjectType.Template:
                await ApplyTemplateAsync(connection, descriptor,
                    versionFileBytes ?? throw new InvalidOperationException(
                        "Template pull without version-file bytes."),
                    session, stateOverride, cancellationToken).ConfigureAwait(false);
                break;
            case SyncObjectType.Category:
                await ApplyCategoryAsync(connection, descriptor, stateOverride, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case SyncObjectType.Directory:
                await ApplyDirectoryAsync(connection, descriptor, stateOverride, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case SyncObjectType.Book:
                await ApplyBookAsync(connection, descriptor, stateOverride, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case SyncObjectType.Setting:
                await ApplySettingAsync(connection, descriptor, stateOverride, cancellationToken)
                    .ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException(
                    $"Unknown sync object type '{descriptor.ObjectType}'.");
        }
    }

    private async Task ApplyEntryAsync(
        SqliteConnection connection, SyncObjectDescriptor descriptor, byte[] bytes,
        IReadOnlyDictionary<string, byte[]> blobs,
        IDiaryEncryptionSession session,
        (string? Baseline, string? Parent)? stateOverride,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize(
                bytes, SyncJsonContext.Default.SyncEntryPayload)
            ?? throw new InvalidOperationException("Entry payload is empty.");
        if (!SyncPayloadCrypto.IsAcceptable(payload.Encryption))
        {
            // Freeze 5: alg:"none" (or unknown) refused on receipt.
            throw new InvalidOperationException(
                "Refusing a non-encrypted entry payload from sync (downgrade protection).");
        }

        var entryId = Guid.Parse(payload.Id);

        // Write new attachment files before the transaction;
        // orphan files on rollback are inert.
        var existingRows = new List<(Guid Id, string? Hash, string FileName, string LocalPath, int EncryptionVersion, byte[]? WrappedDek, string? SyncObjectId)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Id, ContentHash, FileName, LocalPath, EncryptionVersion, WrappedDek, SyncObjectId
                FROM DiaryAttachments WHERE DiaryEntryId = $id;
                """;
            command.Parameters.AddWithValue("$id", entryId.ToString());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingRows.Add((Guid.Parse(reader.GetString(0)),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : (byte[])reader.GetValue(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6)));
            }
        }

        // The body references attachments by their stored relative
        // path (attachments/<entry>/<base>_<guid><ext>), but the
        // payload ref carries only the display name. Landing the
        // blob under a fresh random name (the old behaviour) left
        // every reference dangling on the receiving device: bytes
        // present, image broken. Recover the referenced names from
        // the decrypted body and land each blob at the exact path
        // the body points at, matched by the {base}_…{ext} shape
        // in body order.
        var referencedNames = new List<string>();
        try
        {
            var plaintext = session.DecryptContent(entryId, payload.ContentEnvelope);
            foreach (Match match in AttachmentReferenceRegex().Matches(plaintext))
            {
                var name = Path.GetFileName(match.Groups["path"].Value);
                if (name.Length > 0 && !referencedNames.Contains(name))
                {
                    referencedNames.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException
                                       or FormatException)
        {
            // Alignment is best-effort; the engine already verified
            // this payload before apply.
        }

        string? TakeReferencedName(string displayName)
        {
            var extension = Path.GetExtension(displayName);
            var baseName = extension.Length > 0
                ? displayName[..^extension.Length]
                : displayName;
            for (var i = 0; i < referencedNames.Count; i++)
            {
                var candidate = referencedNames[i];
                if (string.Equals(candidate, displayName, StringComparison.OrdinalIgnoreCase)
                    || (candidate.StartsWith(baseName + "_", StringComparison.OrdinalIgnoreCase)
                        && candidate.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                {
                    referencedNames.RemoveAt(i);
                    return candidate;
                }
            }

            return null;
        }

        var unmatched = existingRows.ToList();
        // Stage 2: the receiver lands ciphertext directly. The
        // metadata (inside the encrypted envelope) is adopted
        // verbatim — attachment id, wrapped DEK and random object
        // id — so the semantic hash recomputes identically here
        // and the next round is a no-op instead of a ping-pong.
        // A blob is verified (DEK unwrap + decrypt + plaintext
        // hash) before it lands; tampering stops the apply.
        var planned = new List<(Guid RowId, string LocalPath, SyncAttachmentMetadata Metadata, string ObjectId, bool IsNew, byte[]? Payload, bool Missing)>();
        var superseded = new List<(Guid Id, string? Hash, string FileName, string LocalPath, int EncryptionVersion, byte[]? WrappedDek, string? SyncObjectId)>();
        foreach (var reference in payload.Attachments)
        {
            var metadata = SyncAttachmentMetadataCodec.Decode(session, entryId, reference);
            var attachmentId = Guid.Parse(metadata.AttachmentId);
            var referencedName = TakeReferencedName(metadata.FileName);
            if (referencedName is null && metadata.Kind == AttachmentKind.Image
                && StoredImageNameRegex().IsMatch(metadata.FileName))
            {
                referencedName = metadata.FileName;
            }

            // Match by attachment id first (the stage 2 identity),
            // then by content+name for a row landed by an older
            // format under a different local id — that row is
            // replaced by the adopted identity below.
            var matchIndex = unmatched.FindIndex(row => row.Id == attachmentId);
            if (matchIndex < 0)
            {
                matchIndex = unmatched.FindIndex(row =>
                    string.Equals(row.Hash, metadata.ContentHash, StringComparison.Ordinal)
                    && string.Equals(row.FileName, metadata.FileName, StringComparison.Ordinal));
            }

            var folder = _options.IsPackage
                ? $"attachments/{entryId:N}"
                : Path.Combine(AttachmentsRoot, entryId.ToString("N"));
            string logicalPath;
            var isNew = true;
            if (matchIndex >= 0)
            {
                var row = unmatched[matchIndex];
                unmatched.RemoveAt(matchIndex);
                isNew = row.Id != attachmentId;
                logicalPath = referencedName is null
                    ? AttachmentCrypto.LogicalName(row.LocalPath)
                    : Path.Combine(folder, referencedName);
                if (isNew)
                {
                    // The superseded local row (different id) is
                    // deleted with the unmatched rows after the
                    // loop, so no later reference can match it.
                    superseded.Add(row);
                }
            }
            else
            {
                var displayName = AttachmentFileName.Sanitize(metadata.FileName);
                var extension = Path.GetExtension(displayName);
                var baseName = extension.Length > 0 ? displayName[..^extension.Length] : displayName;
                var storedName = referencedName ?? $"{baseName}_{Guid.NewGuid():N}{extension}";
                logicalPath = Path.Combine(folder, storedName);
            }

            if (_options.IsPackage)
            {
                logicalPath = logicalPath.Replace('\\', '/');
            }

            var localPath = AttachmentCrypto.IsEncryptedPath(logicalPath)
                ? logicalPath
                : logicalPath + AttachmentCrypto.EncryptedExtension;

            byte[]? payloadBytes = null;
            if (!reference.Missing
                && blobs.TryGetValue(reference.Obj!, out var blob))
            {
                await SyncAttachmentMetadataCodec.VerifyCiphertextAsync(
                    session, entryId, metadata, blob, cancellationToken)
                    .ConfigureAwait(false);
                if (_options.IsPackage)
                {
                    payloadBytes = blob;
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                    // Land ciphertext atomically-ish: temp file in the
                    // same folder, then move over. No plaintext file
                    // exists at any point.
                    var tempPath = localPath + $".tmp-{Guid.NewGuid():N}";
                    await File.WriteAllBytesAsync(tempPath, blob, cancellationToken)
                        .ConfigureAwait(false);
                    File.Move(tempPath, localPath, overwrite: true);
                    // A plaintext sibling from an older format must not
                    // survive next to the adopted ciphertext.
                    var logical = AttachmentCrypto.LogicalName(localPath);
                    if (logical != localPath)
                    {
                        TryDeleteFile(logical);
                    }
                }
            }
            else if (!reference.Missing && (_options.IsPackage
                || !File.Exists(localPath)))
            {
                // The engine downloads every non-missing object
                // before apply; reaching here means the blob was
                // not supplied — explicit error, never a silent
                // row pointing at nothing.
                throw new InvalidOperationException(
                    "同步附件密文缺失，已停止同步。请重试同步。");
            }

            planned.Add((attachmentId, localPath, metadata, reference.Obj!, isNew, payloadBytes, reference.Missing));
        }

        unmatched.AddRange(superseded);

        // Category tombstone force (S3/M9): referencing a
        // tombstoned category applies with CategoryId = null
        // whichever entry version won.
        Guid? categoryId = payload.CategoryId is null ? null : Guid.Parse(payload.CategoryId);
        if (categoryId is { } cid)
        {
            var tombstoned = Convert.ToInt64(await SyncJournal.ScalarAsync(connection, null,
                "SELECT COUNT(*) FROM SyncTombstones WHERE ObjectType = $t AND ObjectId = $id;",
                cancellationToken, ("$t", SyncObjectType.Category),
                ("$id", cid.ToString("D").ToLowerInvariant())).ConfigureAwait(false)) > 0;
            if (tombstoned)
            {
                categoryId = null;
            }
        }

        // Directory归属 (v22): older payloads carry no directoryId
        // and land in the life diary; a payload pointing at a
        // locally-deleted directory also remaps there instead of
        // orphaning the entry in an invisible directory.
        var directoryId = Guid.TryParse(payload.DirectoryId, out var parsedDirectory)
            ? parsedDirectory
            : Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryId;
        if (directoryId != Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryId)
        {
            var directoryDeleted = Convert.ToInt64(await SyncJournal.ScalarAsync(connection, null,
                "SELECT COUNT(*) FROM DiaryDirectories WHERE Id = $id AND DeletedAt IS NOT NULL;",
                cancellationToken, ("$id", directoryId.ToString())).ConfigureAwait(false)) > 0;
            if (directoryDeleted)
            {
                directoryId = Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryId;
            }
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO DiaryEntries (
                    Id, Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather,
                    IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt,
                    EditorMode, Encryption, DirectoryId, Source)
                VALUES (
                    $id, $title, $content, $diaryDate, $bookId, $categoryId, $mood, $weather,
                    $isPinned, $isFavorite, $deletedAt, $wordCount, $createdAt, $updatedAt,
                    $editorMode, 1, $directoryId, $source)
                ON CONFLICT(Id) DO UPDATE SET
                    Title = excluded.Title,
                    Content = excluded.Content,
                    DiaryDate = excluded.DiaryDate,
                    BookId = excluded.BookId,
                    CategoryId = excluded.CategoryId,
                    Mood = excluded.Mood,
                    Weather = excluded.Weather,
                    IsPinned = excluded.IsPinned,
                    IsFavorite = excluded.IsFavorite,
                    DeletedAt = excluded.DeletedAt,
                    WordCount = excluded.WordCount,
                    UpdatedAt = excluded.UpdatedAt,
                    EditorMode = excluded.EditorMode,
                    Encryption = 1,
                    DirectoryId = excluded.DirectoryId,
                    Source = excluded.Source;
                """;
            command.Parameters.AddWithValue("$id", entryId.ToString());
            command.Parameters.AddWithValue("$title", payload.Title);
            command.Parameters.AddWithValue("$content", payload.ContentEnvelope);
            command.Parameters.AddWithValue("$diaryDate", payload.DiaryDate);
            command.Parameters.AddWithValue("$bookId", Guid.Parse(payload.BookId).ToString());
            command.Parameters.AddWithValue("$categoryId",
                categoryId is { } c ? c.ToString() : DBNull.Value);
            command.Parameters.AddWithValue("$mood", (object?)payload.Mood ?? DBNull.Value);
            command.Parameters.AddWithValue("$weather", (object?)payload.Weather ?? DBNull.Value);
            command.Parameters.AddWithValue("$isPinned", payload.IsPinned ? 1 : 0);
            command.Parameters.AddWithValue("$isFavorite", payload.IsFavorite ? 1 : 0);
            command.Parameters.AddWithValue("$deletedAt",
                (object?)payload.DeletedAt ?? DBNull.Value);
            command.Parameters.AddWithValue("$wordCount", payload.WordCount);
            command.Parameters.AddWithValue("$createdAt", payload.CreatedAt);
            command.Parameters.AddWithValue("$updatedAt",
                string.IsNullOrEmpty(payload.UpdatedAt)
                    ? descriptor.DisplayUpdatedAt ?? payload.CreatedAt
                    : payload.UpdatedAt);
            command.Parameters.AddWithValue("$editorMode",
                (int)Enum.Parse<EntryEditorMode>(payload.EditorMode));
            command.Parameters.AddWithValue("$directoryId", directoryId.ToString());
            command.Parameters.AddWithValue("$source",
                string.IsNullOrWhiteSpace(payload.Source)
                    ? Shiguang.Core.Entities.EntrySources.User
                    : payload.Source);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Tags: name set replaces links; tag rows are local派生.
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "DELETE FROM DiaryEntryTags WHERE EntryId = $id;";
            command.Parameters.AddWithValue("$id", entryId.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var tagName in payload.Tags.Distinct(StringComparer.Ordinal))
        {
            await using var insertTag = connection.CreateCommand();
            insertTag.Transaction = tx;
            insertTag.CommandText =
                "INSERT OR IGNORE INTO DiaryTags (Id, Name) VALUES ($id, $name);";
            insertTag.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            insertTag.Parameters.AddWithValue("$name", tagName);
            await insertTag.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            var tagId = await SyncJournal.ScalarAsync(connection, tx,
                "SELECT Id FROM DiaryTags WHERE Name = $name;",
                cancellationToken, ("$name", tagName)).ConfigureAwait(false) as string;
            await using var link = connection.CreateCommand();
            link.Transaction = tx;
            link.CommandText =
                "INSERT OR IGNORE INTO DiaryEntryTags (EntryId, TagId) VALUES ($entryId, $tagId);";
            link.Parameters.AddWithValue("$entryId", entryId.ToString());
            link.Parameters.AddWithValue("$tagId", tagId!);
            await link.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var (rowId, localPath, metadata, objectId, isNew, payloadBytes, missing) in planned)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = isNew
                ? """
                  INSERT INTO DiaryAttachments
                      (Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, CreatedAt, ContentHash, EncryptionVersion, WrappedDek, SyncObjectId, SyncObjectHash, Payload, RemoteMissing)
                  VALUES ($id, $entryId, $fileName, $localPath, $contentType, $kind, $sizeBytes, $createdAt, $contentHash, $encryptionVersion, $wrappedDek, $syncObjectId, $syncObjectHash, $payload, $missing)
                  ON CONFLICT(Id) DO UPDATE SET
                      FileName = excluded.FileName, LocalPath = excluded.LocalPath,
                      ContentType = excluded.ContentType, Kind = excluded.Kind,
                      SizeBytes = excluded.SizeBytes, ContentHash = excluded.ContentHash,
                      EncryptionVersion = excluded.EncryptionVersion,
                      WrappedDek = excluded.WrappedDek,
                      SyncObjectId = excluded.SyncObjectId,
                      SyncObjectHash = excluded.SyncObjectHash, Payload = excluded.Payload,
                      RemoteMissing = excluded.RemoteMissing;
                  """
                : """
                  UPDATE DiaryAttachments SET
                      FileName = $fileName, LocalPath = $localPath, ContentType = $contentType,
                      Kind = $kind, SizeBytes = $sizeBytes, ContentHash = $contentHash,
                      EncryptionVersion = $encryptionVersion, WrappedDek = $wrappedDek,
                      SyncObjectId = $syncObjectId, SyncObjectHash = $syncObjectHash,
                      Payload = $payload, RemoteMissing = $missing
                  WHERE Id = $id;
                  """;
            command.Parameters.AddWithValue("$id", rowId.ToString());
            command.Parameters.AddWithValue("$localPath", localPath);
            command.Parameters.Add("$payload", SqliteType.Blob).Value = (object?)payloadBytes ?? DBNull.Value;
            command.Parameters.AddWithValue("$missing", missing ? 1 : 0);
            if (isNew)
            {
                command.Parameters.AddWithValue("$entryId", entryId.ToString());
                command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
            }

            command.Parameters.AddWithValue("$fileName", metadata.FileName);
            command.Parameters.AddWithValue("$contentType", metadata.ContentType);
            command.Parameters.AddWithValue("$kind", metadata.Kind);
            command.Parameters.AddWithValue("$sizeBytes",
                metadata.SizeBytes is { } size ? size : DBNull.Value);
            command.Parameters.AddWithValue("$contentHash",
                (object?)metadata.ContentHash ?? DBNull.Value);
            command.Parameters.AddWithValue("$encryptionVersion", metadata.EncryptionVersion);
            command.Parameters.AddWithValue("$wrappedDek",
                string.IsNullOrWhiteSpace(metadata.WrappedDek)
                    ? DBNull.Value
                    : Convert.FromBase64String(metadata.WrappedDek));
            command.Parameters.AddWithValue("$syncObjectId", objectId);
            command.Parameters.AddWithValue("$syncObjectHash",
                (object?)metadata.ContentHash ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var row in unmatched)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "DELETE FROM DiaryAttachments WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", row.Id.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpsertStateAsync(connection, tx, SyncObjectType.Entry, descriptor.ObjectId,
            string.IsNullOrEmpty(descriptor.SemanticHash) ? null : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Baseline : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Parent : descriptor.ParentHash,
            descriptor.EditHlc, descriptor.DeviceId,
            dirty: stateOverride is not null,
            stateOverride is null ? "pulled" : "conflict-resolution",
            cancellationToken).ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, tx,
            $"fp:{SyncObjectType.Entry}:{descriptor.ObjectId}", null, cancellationToken)
            .ConfigureAwait(false);
        await SyncJournal.ObserveHlcAsync(connection, tx, descriptor.EditHlc, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        // FTS hygiene only: encrypted rows carry no index row;
        // the unlock rebuild re-indexes. No journal, no echo.
        await SearchIndexUpdater.RemoveEntryAsync(connection, entryId, cancellationToken)
            .ConfigureAwait(false);
        foreach (var row in unmatched)
        {
            if (!_options.IsPackage && !planned.Any(item => item.LocalPath == row.LocalPath))
            {
                TryDeleteFile(row.LocalPath);
            }
        }
    }

    private async Task ApplyTemplateAsync(
        SqliteConnection connection, SyncObjectDescriptor descriptor, byte[] bytes,
        IDiaryEncryptionSession session,
        (string? Baseline, string? Parent)? stateOverride,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize(
                bytes, SyncJsonContext.Default.SyncTemplatePayload)
            ?? throw new InvalidOperationException("Template payload is empty.");
        if (!SyncPayloadCrypto.IsAcceptable(payload.Encryption))
        {
            throw new InvalidOperationException(
                "Refusing a non-encrypted template payload from sync (downgrade protection).");
        }

        var templateId = Guid.Parse(payload.Id);
        var plaintext = session.DecryptContent(templateId, payload.ContentEnvelope);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO DiaryTemplates
                    (Id, Key, Name, Content, IsBuiltIn, IsDefault, SortOrder, CreatedAt, UpdatedAt)
                VALUES ($id, NULL, $name, $content, 0, 0, $sortOrder, $createdAt, $updatedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    Name = excluded.Name,
                    Content = excluded.Content,
                    SortOrder = excluded.SortOrder,
                    UpdatedAt = excluded.UpdatedAt;
                """;
            command.Parameters.AddWithValue("$id", templateId.ToString());
            command.Parameters.AddWithValue("$name", payload.Name);
            command.Parameters.AddWithValue("$content", plaintext);
            command.Parameters.AddWithValue("$sortOrder", payload.SortOrder);
            command.Parameters.AddWithValue("$createdAt", payload.CreatedAt);
            command.Parameters.AddWithValue("$updatedAt",
                string.IsNullOrEmpty(payload.UpdatedAt) ? payload.CreatedAt : payload.UpdatedAt);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpsertStateAsync(connection, tx, SyncObjectType.Template, descriptor.ObjectId,
            string.IsNullOrEmpty(descriptor.SemanticHash) ? null : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Baseline : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Parent : descriptor.ParentHash,
            descriptor.EditHlc, descriptor.DeviceId,
            dirty: stateOverride is not null,
            stateOverride is null ? "pulled" : "conflict-resolution",
            cancellationToken).ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, tx,
            $"fp:{SyncObjectType.Template}:{descriptor.ObjectId}", null, cancellationToken)
            .ConfigureAwait(false);
        await SyncJournal.ObserveHlcAsync(connection, tx, descriptor.EditHlc, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyCategoryAsync(
        SqliteConnection connection, SyncObjectDescriptor descriptor,
        (string? Baseline, string? Parent)? stateOverride,
        CancellationToken cancellationToken)
    {
        var payload = descriptor.Payload is { } element
            ? element.Deserialize(SyncJsonContext.Default.SyncCategoryPayload)
            : null;
        if (payload is null)
        {
            throw new InvalidOperationException("Category descriptor without payload.");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO DiaryCategories (Id, BookId, Name, SortOrder, CreatedAt)
                VALUES ($id, $bookId, $name, $sortOrder, $createdAt)
                ON CONFLICT(Id) DO UPDATE SET
                    BookId = excluded.BookId, Name = excluded.Name,
                    SortOrder = excluded.SortOrder;
                """;
            command.Parameters.AddWithValue("$id", Guid.Parse(payload.Id).ToString());
            command.Parameters.AddWithValue("$bookId", Guid.Parse(payload.BookId).ToString());
            command.Parameters.AddWithValue("$name", payload.Name);
            command.Parameters.AddWithValue("$sortOrder", payload.SortOrder);
            command.Parameters.AddWithValue("$createdAt", payload.CreatedAt);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpsertStateAsync(connection, tx, SyncObjectType.Category, descriptor.ObjectId,
            string.IsNullOrEmpty(descriptor.SemanticHash) ? null : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Baseline : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Parent : descriptor.ParentHash,
            descriptor.EditHlc, descriptor.DeviceId,
            dirty: stateOverride is not null,
            stateOverride is null ? "pulled" : "conflict-resolution",
            cancellationToken).ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, tx,
            $"fp:{SyncObjectType.Category}:{descriptor.ObjectId}", null, cancellationToken)
            .ConfigureAwait(false);
        await SyncJournal.ObserveHlcAsync(connection, tx, descriptor.EditHlc, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyDirectoryAsync(
        SqliteConnection connection, SyncObjectDescriptor descriptor,
        (string? Baseline, string? Parent)? stateOverride,
        CancellationToken cancellationToken)
    {
        var payload = descriptor.Payload is { } element
            ? element.Deserialize(SyncJsonContext.Default.SyncDirectoryPayload)
            : null;
        if (payload is null)
        {
            throw new InvalidOperationException("Directory descriptor without payload.");
        }

        var directoryId = Guid.Parse(payload.Id);
        var isLifeDiary = directoryId == DirectoryDefaults.LifeDiaryId;
        // Older payloads carry no parentId: top level. The life
        // diary is never a child, whatever the payload claims.
        var payloadParentId = !isLifeDiary && Guid.TryParse(payload.ParentId, out var parsedParent)
            ? parsedParent
            : (Guid?)null;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;

        // Where children/entries move up to if this version deletes
        // the directory: the payload's parent (the deleter's view),
        // falling back to the locally stored parent for payloads
        // from pre-nesting clients, which carry no parentId.
        Guid? localParentId = null;
        if (!isLifeDiary && payload.DeletedAt is not null && payloadParentId is null)
        {
            var stored = await SyncJournal.ScalarAsync(connection, tx,
                "SELECT ParentId FROM DiaryDirectories WHERE Id = $id;",
                cancellationToken, ("$id", directoryId.ToString())).ConfigureAwait(false) as string;
            if (Guid.TryParse(stored, out var storedParent))
            {
                localParentId = storedParent;
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO DiaryDirectories
                    (Id, ParentId, Name, Kind, SortOrder, IsDefault, Purpose, Icon, Color,
                     CreatedAt, UpdatedAt, DeletedAt)
                VALUES ($id, $parentId, $name, $kind, $sortOrder, $isDefault, $purpose, $icon, $color,
                        $createdAt, $updatedAt, $deletedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    ParentId = excluded.ParentId,
                    Name = excluded.Name, Kind = excluded.Kind,
                    SortOrder = excluded.SortOrder, IsDefault = excluded.IsDefault,
                    Purpose = excluded.Purpose, Icon = excluded.Icon,
                    Color = excluded.Color, UpdatedAt = excluded.UpdatedAt,
                    DeletedAt = excluded.DeletedAt;
                """;
            command.Parameters.AddWithValue("$id", directoryId.ToString());
            command.Parameters.AddWithValue("$parentId",
                payloadParentId is { } parent ? parent.ToString() : DBNull.Value);
            command.Parameters.AddWithValue("$name", payload.Name);
            command.Parameters.AddWithValue("$kind",
                isLifeDiary || payload.Kind == "diary" ? 0 : 1);
            command.Parameters.AddWithValue("$sortOrder", payload.SortOrder);
            command.Parameters.AddWithValue("$isDefault", payload.IsDefault ? 1 : 0);
            command.Parameters.AddWithValue("$purpose", (object?)payload.Purpose ?? DBNull.Value);
            command.Parameters.AddWithValue("$icon", (object?)payload.Icon ?? DBNull.Value);
            command.Parameters.AddWithValue("$color", (object?)payload.Color ?? DBNull.Value);
            command.Parameters.AddWithValue("$createdAt", payload.CreatedAt);
            command.Parameters.AddWithValue("$updatedAt",
                descriptor.DisplayUpdatedAt ?? payload.CreatedAt);
            // The life diary can never be deleted, even by a
            // (buggy or hostile) remote version claiming so.
            command.Parameters.AddWithValue("$deletedAt",
                isLifeDiary ? DBNull.Value : (object?)payload.DeletedAt ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!isLifeDiary && payload.DeletedAt is not null)
        {
            // Remote directory deletion (v23 nesting): direct
            // subdirectories and entries move up one level — to
            // the deleted directory's parent, or top level / the
            // life diary when it was top-level — and re-dirty so
            // the move propagates instead of resurrecting it.
            await MoveUpDirectoryContentsAsync(
                connection, tx, directoryId, payloadParentId ?? localParentId,
                cancellationToken).ConfigureAwait(false);
        }

        await UpsertStateAsync(connection, tx, SyncObjectType.Directory, descriptor.ObjectId,
            string.IsNullOrEmpty(descriptor.SemanticHash) ? null : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Baseline : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Parent : descriptor.ParentHash,
            descriptor.EditHlc, descriptor.DeviceId,
            dirty: stateOverride is not null,
            stateOverride is null ? "pulled" : "conflict-resolution",
            cancellationToken).ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, tx,
            $"fp:{SyncObjectType.Directory}:{descriptor.ObjectId}", null, cancellationToken)
            .ConfigureAwait(false);
        await SyncJournal.ObserveHlcAsync(connection, tx, descriptor.EditHlc, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Directory deletion, shared by the payload and tombstone
    /// paths: direct subdirectories re-attach to the deleted
    /// directory's parent (top-level when it had none) and direct
    /// entries move into that parent (the life diary when it had
    /// none); both re-dirty so the move propagates. The candidate
    /// parent is validated against the local rows: the life diary,
    /// the directory itself, one of its own descendants, a deleted
    /// or tombstoned directory all degrade to "no parent". A
    /// parent row that simply has not arrived yet keeps the
    /// pointer — read-path normalization shows the children as
    /// top-level until it lands, then the tree heals — rather
    /// than scattering entries into the life diary on an apply
    /// order race. Returns the moved entry ids.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> MoveUpDirectoryContentsAsync(
        SqliteConnection connection, SqliteTransaction tx, Guid directoryId,
        Guid? candidateParentId, CancellationToken cancellationToken)
    {
        var parentId = await ValidMoveUpParentAsync(
            connection, tx, directoryId, candidateParentId, cancellationToken)
            .ConfigureAwait(false);
        var entryDestinationId = parentId ?? DirectoryDefaults.LifeDiaryId;
        var now = DateTimeOffset.UtcNow.ToString("O");

        var childIds = new List<Guid>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT Id FROM DiaryDirectories
                WHERE ParentId = $id COLLATE NOCASE AND DeletedAt IS NULL;
                """;
            select.Parameters.AddWithValue("$id", directoryId.ToString());
            await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                childIds.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        foreach (var childId in childIds)
        {
            await ExecuteAsync(connection, tx,
                "UPDATE DiaryDirectories SET ParentId = $parentId, UpdatedAt = $now WHERE Id = $id;",
                cancellationToken,
                ("$parentId", parentId is { } parent ? parent.ToString() : DBNull.Value),
                ("$now", now),
                ("$id", childId.ToString())).ConfigureAwait(false);
            await SyncJournal.MarkDirtyAsync(connection, tx, SyncObjectType.Directory,
                childId.ToString("D").ToLowerInvariant(), "directory-reparented",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var moved = new List<Guid>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = "SELECT Id FROM DiaryEntries WHERE DirectoryId = $id;";
            select.Parameters.AddWithValue("$id", directoryId.ToString());
            await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                moved.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        await ExecuteAsync(connection, tx,
            "UPDATE DiaryEntries SET DirectoryId = $destination WHERE DirectoryId = $id;",
            cancellationToken,
            ("$destination", entryDestinationId.ToString()),
            ("$id", directoryId.ToString())).ConfigureAwait(false);
        foreach (var entryId in moved)
        {
            await SyncJournal.MarkDirtyAsync(connection, tx, SyncObjectType.Entry,
                entryId.ToString("D").ToLowerInvariant(), "entry-directory-moved",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return moved;
    }

    private static async Task<Guid?> ValidMoveUpParentAsync(
        SqliteConnection connection, SqliteTransaction tx, Guid directoryId,
        Guid? candidateParentId, CancellationToken cancellationToken)
    {
        if (candidateParentId is not { } candidate
            || candidate == directoryId
            || candidate == DirectoryDefaults.LifeDiaryId)
        {
            return null;
        }

        // Load the raw parent map once: it answers both "is the
        // candidate a descendant of the deleted directory" (walk
        // its ancestors) and "does a live row exist".
        var rawParents = new Dictionary<Guid, Guid?>();
        var liveIds = new HashSet<Guid>();
        var knownIds = new HashSet<Guid>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = "SELECT Id, ParentId, DeletedAt FROM DiaryDirectories;";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!Guid.TryParse(reader.GetString(0), out var id))
                {
                    continue;
                }

                knownIds.Add(id);
                if (reader.IsDBNull(2))
                {
                    liveIds.Add(id);
                }

                rawParents[id] = !reader.IsDBNull(1)
                                 && Guid.TryParse(reader.GetString(1), out var parent)
                    ? parent
                    : null;
            }
        }

        var visited = new HashSet<Guid>();
        for (Guid? current = candidate; current is { } currentId && visited.Add(currentId);
             current = rawParents.GetValueOrDefault(currentId))
        {
            if (currentId == directoryId)
            {
                // Re-attaching children under their own descendant
                // would close a cycle; degrade to top level.
                return null;
            }
        }

        if (liveIds.Contains(candidate))
        {
            return candidate;
        }

        if (knownIds.Contains(candidate))
        {
            return null; // Row exists but is deleted.
        }

        var tombstoned = Convert.ToInt64(await SyncJournal.ScalarAsync(connection, tx,
            "SELECT COUNT(*) FROM SyncTombstones WHERE ObjectType = $t AND ObjectId = $id;",
            cancellationToken,
            ("$t", SyncObjectType.Directory),
            ("$id", candidate.ToString("D").ToLowerInvariant())).ConfigureAwait(false)) > 0;
        return tombstoned ? null : candidate;
    }

    private async Task ApplyBookAsync(
        SqliteConnection connection, SyncObjectDescriptor descriptor,
        (string? Baseline, string? Parent)? stateOverride,
        CancellationToken cancellationToken)
    {
        var payload = descriptor.Payload is { } element
            ? element.Deserialize(SyncJsonContext.Default.SyncBookPayload)
            : null;
        if (payload is null)
        {
            throw new InvalidOperationException("Book descriptor without payload.");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO DiaryBooks (Id, Name, CreatedAt)
                VALUES ($id, $name, $createdAt)
                ON CONFLICT(Id) DO UPDATE SET Name = excluded.Name;
                """;
            command.Parameters.AddWithValue("$id", Guid.Parse(payload.Id).ToString());
            command.Parameters.AddWithValue("$name", payload.Name);
            command.Parameters.AddWithValue("$createdAt", payload.CreatedAt);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpsertStateAsync(connection, tx, SyncObjectType.Book, descriptor.ObjectId,
            string.IsNullOrEmpty(descriptor.SemanticHash) ? null : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Baseline : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Parent : descriptor.ParentHash,
            descriptor.EditHlc, descriptor.DeviceId,
            dirty: stateOverride is not null,
            stateOverride is null ? "pulled" : "conflict-resolution",
            cancellationToken).ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, tx,
            $"fp:{SyncObjectType.Book}:{descriptor.ObjectId}", null, cancellationToken)
            .ConfigureAwait(false);
        await SyncJournal.ObserveHlcAsync(connection, tx, descriptor.EditHlc, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplySettingAsync(
        SqliteConnection connection, SyncObjectDescriptor descriptor,
        (string? Baseline, string? Parent)? stateOverride,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;

        if (descriptor.ObjectId == SyncSettingWhitelist.DefaultTemplateObjectId)
        {
            var payload = descriptor.Payload is { } element
                ? element.Deserialize(SyncJsonContext.Default.SyncDefaultTemplatePayload)
                : null;
            await using (var clear = connection.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "UPDATE DiaryTemplates SET IsDefault = 0 WHERE IsDefault = 1;";
                await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (payload is not null)
            {
                await using var set = connection.CreateCommand();
                set.Transaction = tx;
                if (payload.Kind == "builtInKey" && payload.Key is not null)
                {
                    set.CommandText =
                        "UPDATE DiaryTemplates SET IsDefault = 1 WHERE Key = $key AND IsBuiltIn = 1;";
                    set.Parameters.AddWithValue("$key", payload.Key);
                }
                else if (payload.Kind == "templateId" && payload.Id is not null
                         && Guid.TryParse(payload.Id, out var templateId))
                {
                    // A tombstoned/missing target leaves the
                    // pointer cleared (M9), never dangling.
                    set.CommandText = """
                        UPDATE DiaryTemplates SET IsDefault = 1 WHERE Id = $id
                        AND NOT EXISTS (SELECT 1 FROM SyncTombstones
                                        WHERE ObjectType = 'template' AND ObjectId = $objectId);
                        """;
                    set.Parameters.AddWithValue("$id", templateId.ToString());
                    set.Parameters.AddWithValue("$objectId",
                        templateId.ToString("D").ToLowerInvariant());
                }
                else
                {
                    set.CommandText = "SELECT 0;";
                }

                await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            if (!SyncSettingWhitelist.IsWhitelisted(descriptor.ObjectId))
            {
                throw new InvalidOperationException(
                    $"Refusing non-whitelisted setting '{descriptor.ObjectId}' from sync.");
            }

            var payload = descriptor.Payload is { } element
                ? element.Deserialize(SyncJsonContext.Default.SyncSettingPayload)
                : null;
            if (payload is null || payload.ValueType == "n")
            {
                await using var delete = connection.CreateCommand();
                delete.Transaction = tx;
                delete.CommandText = "DELETE FROM AppSettings WHERE Key = $key;";
                delete.Parameters.AddWithValue("$key", descriptor.ObjectId);
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var raw = payload.ValueType switch
                {
                    "i" => payload.Value!.Value.GetInt64()
                        .ToString(CultureInfo.InvariantCulture),
                    "b" => payload.Value!.Value.GetBoolean().ToString(),
                    _ => payload.Value!.Value.GetString() ?? "",
                };
                await using var upsert = connection.CreateCommand();
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO AppSettings (Key, Value) VALUES ($key, $value)
                    ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                    """;
                upsert.Parameters.AddWithValue("$key", descriptor.ObjectId);
                upsert.Parameters.AddWithValue("$value", raw);
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await UpsertStateAsync(connection, tx, SyncObjectType.Setting, descriptor.ObjectId,
            string.IsNullOrEmpty(descriptor.SemanticHash) ? null : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Baseline : descriptor.SemanticHash,
            stateOverride is not null ? stateOverride.Value.Parent : descriptor.ParentHash,
            descriptor.EditHlc, descriptor.DeviceId,
            dirty: stateOverride is not null,
            stateOverride is null ? "pulled" : "conflict-resolution",
            cancellationToken).ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, tx,
            $"fp:{SyncObjectType.Setting}:{descriptor.ObjectId}", null, cancellationToken)
            .ConfigureAwait(false);
        await SyncJournal.ObserveHlcAsync(connection, tx, descriptor.EditHlc, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- apply tombstone ----

    public async Task<IReadOnlyList<Guid>> ApplyTombstoneAsync(
        SyncTombstoneRecord tombstone, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tombstone);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var affected = new List<Guid>();
        var filesToDelete = new List<string>();

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;

        switch (tombstone.ObjectType)
        {
            case SyncObjectType.Entry when Guid.TryParse(tombstone.ObjectId, out var entryId):
            {
                var hashes = new List<string>();
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = tx;
                    command.CommandText = """
                        SELECT LocalPath, ContentHash, SyncObjectId FROM DiaryAttachments
                        WHERE DiaryEntryId = $id;
                        """;
                    command.Parameters.AddWithValue("$id", entryId.ToString());
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        filesToDelete.Add(reader.GetString(0));
                        if (!reader.IsDBNull(2))
                        {
                            hashes.Add(reader.GetString(2));
                        }

                        if (!reader.IsDBNull(1))
                        {
                            // Pre-stage-2 plaintext object, if any.
                            hashes.Add("legacy:" + reader.GetString(1));
                        }
                    }
                }

                await QueueGcCandidatesCoreAsync(connection, tx, hashes, cancellationToken)
                    .ConfigureAwait(false);
                await ExecuteAsync(connection, tx,
                    "DELETE FROM DiaryEntryTags WHERE EntryId = $id;",
                    cancellationToken, ("$id", entryId.ToString())).ConfigureAwait(false);
                await ExecuteAsync(connection, tx,
                    "DELETE FROM DiaryAttachments WHERE DiaryEntryId = $id;",
                    cancellationToken, ("$id", entryId.ToString())).ConfigureAwait(false);
                await ExecuteAsync(connection, tx,
                    "DELETE FROM DiaryEntries WHERE Id = $id;",
                    cancellationToken, ("$id", entryId.ToString())).ConfigureAwait(false);
                break;
            }
            case SyncObjectType.Category when Guid.TryParse(tombstone.ObjectId, out var categoryId):
            {
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = tx;
                    command.CommandText =
                        "SELECT Id FROM DiaryEntries WHERE CategoryId = $id;";
                    command.Parameters.AddWithValue("$id", categoryId.ToString());
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        affected.Add(Guid.Parse(reader.GetString(0)));
                    }
                }

                await ExecuteAsync(connection, tx,
                    "UPDATE DiaryEntries SET CategoryId = NULL WHERE CategoryId = $id;",
                    cancellationToken, ("$id", categoryId.ToString())).ConfigureAwait(false);
                await ExecuteAsync(connection, tx,
                    "DELETE FROM DiaryCategories WHERE Id = $id;",
                    cancellationToken, ("$id", categoryId.ToString())).ConfigureAwait(false);
                foreach (var entryId in affected)
                {
                    await SyncJournal.MarkDirtyAsync(connection, tx, SyncObjectType.Entry,
                        entryId.ToString("D").ToLowerInvariant(), "entry-category-cleared",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                break;
            }
            case SyncObjectType.Directory when Guid.TryParse(tombstone.ObjectId, out var directoryId)
                && directoryId != DirectoryDefaults.LifeDiaryId:
            {
                // Same move-up rule as a payload deletion (v23
                // nesting), judged by the locally stored parent:
                // subdirectories re-attach to it (or become
                // top-level), entries land in it (or the life
                // diary). Read the parent before the row goes.
                var storedParent = await SyncJournal.ScalarAsync(connection, tx,
                    "SELECT ParentId FROM DiaryDirectories WHERE Id = $id;",
                    cancellationToken, ("$id", directoryId.ToString()))
                    .ConfigureAwait(false) as string;
                affected.AddRange(await MoveUpDirectoryContentsAsync(
                    connection, tx, directoryId,
                    Guid.TryParse(storedParent, out var parentId) ? parentId : null,
                    cancellationToken).ConfigureAwait(false));
                await ExecuteAsync(connection, tx,
                    "DELETE FROM DiaryDirectories WHERE Id = $id;",
                    cancellationToken, ("$id", directoryId.ToString())).ConfigureAwait(false);
                break;
            }
            case SyncObjectType.Template when Guid.TryParse(tombstone.ObjectId, out var templateId):
            {
                var wasDefault = Convert.ToInt64(await SyncJournal.ScalarAsync(connection, tx,
                    "SELECT COUNT(*) FROM DiaryTemplates WHERE Id = $id AND IsDefault = 1;",
                    cancellationToken, ("$id", templateId.ToString())).ConfigureAwait(false)) > 0;
                await ExecuteAsync(connection, tx,
                    "DELETE FROM DiaryTemplates WHERE Id = $id AND IsBuiltIn = 0;",
                    cancellationToken, ("$id", templateId.ToString())).ConfigureAwait(false);
                if (wasDefault)
                {
                    await SyncJournal.MarkDirtyAsync(connection, tx, SyncObjectType.Setting,
                        SyncSettingWhitelist.DefaultTemplateObjectId,
                        "default-template-cleared", cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }

                break;
            }
        }

        await UpsertTombstoneAsync(connection, tx, tombstone, cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(connection, tx,
            "DELETE FROM SyncState WHERE ObjectType = $t AND ObjectId = $id;",
            cancellationToken, ("$t", tombstone.ObjectType), ("$id", tombstone.ObjectId))
            .ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, tx,
            $"fp:{tombstone.ObjectType}:{tombstone.ObjectId}", null, cancellationToken)
            .ConfigureAwait(false);
        await SyncJournal.ObserveHlcAsync(connection, tx, tombstone.DeletedHlc, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (tombstone.ObjectType == SyncObjectType.Entry
            && Guid.TryParse(tombstone.ObjectId, out var deletedEntryId))
        {
            await SearchIndexUpdater.RemoveEntryAsync(connection, deletedEntryId, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var file in _options.IsPackage ? [] : filesToDelete)
        {
            TryDeleteFile(file);
        }

        return affected;
    }

    // ---- key material / GC / misc ----

    public async Task<SyncKeyMaterial?> GetLocalKeyMaterialAsync(
        string deviceId, long generation, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT FormatVersion, KeyVersion, KdfParameters, WrappedDiaryKey,
                   VerificationBlob, UpdatedAt
            FROM DiaryEncryptionMeta WHERE Id = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new SyncKeyMaterial
        {
            WrappedKeyGeneration = generation,
            FormatVersion = reader.GetInt32(0),
            KeyVersion = reader.GetInt32(1),
            KdfParameters = reader.GetString(2),
            WrappedDiaryKey = Convert.ToBase64String((byte[])reader.GetValue(3)),
            VerificationBlob = Convert.ToBase64String((byte[])reader.GetValue(4)),
            ChangedByDeviceId = deviceId,
            ChangedAt = SyncCanonicalPayloads.FormatTimestamp(
                DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture)),
        };
    }

    public async Task<IReadOnlySet<string>> GetReferencedAttachmentObjectIdsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT DISTINCT SyncObjectId FROM DiaryAttachments WHERE SyncObjectId IS NOT NULL;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public async Task<IReadOnlyList<string>> GetGcBlobCandidatesAsync(
        CancellationToken cancellationToken = default)
    {
        var raw = await GetMetaAsync(SyncMetaKeys.GcBlobCandidates, cancellationToken)
            .ConfigureAwait(false);
        return string.IsNullOrEmpty(raw)
            ? []
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task ClearGcBlobCandidatesAsync(
        IReadOnlyList<string> hashes, CancellationToken cancellationToken = default)
    {
        var remaining = (await GetGcBlobCandidatesAsync(cancellationToken).ConfigureAwait(false))
            .Except(hashes, StringComparer.Ordinal).ToList();
        await SetMetaAsync(SyncMetaKeys.GcBlobCandidates,
            remaining.Count == 0 ? null : string.Join(",", remaining), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task QueueGcBlobCandidatesAsync(
        IReadOnlyList<string> candidates, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await QueueGcCandidatesCoreAsync(
            connection, null, candidates.ToList(), cancellationToken).ConfigureAwait(false);
    }

    private async Task QueueGcCandidatesCoreAsync(
        SqliteConnection connection, SqliteTransaction? tx, List<string> hashes,
        CancellationToken cancellationToken)
    {
        if (hashes.Count == 0)
        {
            return;
        }

        var existing = await SyncJournal.GetMetaAsync(connection, tx,
            SyncMetaKeys.GcBlobCandidates, cancellationToken).ConfigureAwait(false);
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(existing))
        {
            foreach (var hash in existing.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                candidates.Add(hash);
            }
        }

        foreach (var hash in hashes)
        {
            candidates.Add(hash);
        }

        await SyncJournal.SetMetaAsync(connection, tx, SyncMetaKeys.GcBlobCandidates,
            string.Join(",", candidates), cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]?> ReadAttachmentBlobAsync(
        string objectId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DiaryEntryId, LocalPath, EncryptionVersion, WrappedDek, ContentHash, FileName, ContentType, Kind, SizeBytes
            FROM DiaryAttachments WHERE SyncObjectId = $obj;
            """;
        command.Parameters.AddWithValue("$obj", objectId);
        var candidates = new List<(Guid Id, Guid EntryId, string Path, int Version, byte[]? WrappedDek, string? Hash, string FileName, string ContentType, string Kind, long? Size)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                candidates.Add((
                    Guid.Parse(reader.GetString(0)),
                    Guid.Parse(reader.GetString(1)),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : (byte[])reader.GetValue(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetString(6), reader.GetString(7), reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetInt64(9)));
            }
        }

        foreach (var candidate in candidates)
        {
            // Stage 2 wire format: the SGATT ciphertext verbatim.
            // A plaintext row or a missing file yields null, which
            // fails the upload honestly — plaintext never leaves.
            if (candidate.Version <= 0 || candidate.WrappedDek is not { Length: > 0 }
                || (!_options.IsPackage && !File.Exists(candidate.Path))
                || !AttachmentCrypto.IsEncryptedPath(candidate.Path))
            {
                continue;
            }

            var bytes = _options.IsPackage
                ? AttachmentFileReader.ReadStoredBytes(connection, candidate.Id)
                : await File.ReadAllBytesAsync(candidate.Path, cancellationToken).ConfigureAwait(false);
            if (bytes is null || !AttachmentCrypto.HasEncryptedMagic(bytes))
            {
                continue;
            }

            if (EncryptionSession is { IsUnlocked: true } session)
            {
                // Verify before upload / before trusting the local
                // copy on pull: metadata loss or tampering must not
                // propagate as a "good" object.
                try
                {
                    await SyncAttachmentMetadataCodec.VerifyCiphertextAsync(
                        session, candidate.EntryId,
                        new SyncAttachmentMetadata
                        {
                            AttachmentId = candidate.Id.ToString("D"),
                            ContentHash = candidate.Hash,
                            FileName = candidate.FileName,
                            ContentType = candidate.ContentType,
                            Kind = candidate.Kind,
                            SizeBytes = candidate.Size,
                            EncryptionVersion = candidate.Version,
                            WrappedDek = Convert.ToBase64String(candidate.WrappedDek),
                        },
                        bytes, cancellationToken).ConfigureAwait(false);
                }
                catch (AttachmentDecryptionException)
                {
                    continue;
                }
            }

            return bytes;
        }

        return null;
    }

    public async Task<IReadOnlyList<SyncMissingAttachment>> GetMissingAttachmentsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<SyncMissingAttachment>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DiaryEntryId, Id, FileName, LocalPath, ContentHash, Payload IS NOT NULL FROM DiaryAttachments;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_options.IsPackage ? !reader.GetBoolean(5) : !File.Exists(reader.GetString(3)))
            {
                result.Add(new SyncMissingAttachment(
                    Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                    reader.GetString(2),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<SyncStateSnapshot>> LoadSyncStatesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var states = await LoadStatesAsync(connection, cancellationToken).ConfigureAwait(false);
        return states.Select(pair => new SyncStateSnapshot(
            pair.Key.Item1, pair.Key.Item2, pair.Value.SemanticHash,
            pair.Value.LastSyncedHash, pair.Value.Dirty, pair.Value.ChangeKind)).ToList();
    }


    // ---- B3 join / adjudication ----

    public async Task<SyncLocalInventory> GetLocalInventoryAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        async Task<int> CountAsync(string sql, params (string, object)[] parameters) =>
            Convert.ToInt32(await SyncJournal.ScalarAsync(
                connection, null, sql, cancellationToken, parameters)
                .ConfigureAwait(false));

        var entries = await CountAsync(
            "SELECT COUNT(*) FROM DiaryEntries WHERE DeletedAt IS NULL;");
        var recycle = await CountAsync(
            "SELECT COUNT(*) FROM DiaryEntries WHERE DeletedAt IS NOT NULL;");
        var templates = await CountAsync(
            "SELECT COUNT(*) FROM DiaryTemplates WHERE IsBuiltIn = 0;");
        var categories = await CountAsync("SELECT COUNT(*) FROM DiaryCategories;");
        var whitelistKeys = string.Join(",",
            SyncSettingWhitelist.Keys.Keys.Select((_, i) => $"$k{i}"));
        var whitelistParams = SyncSettingWhitelist.Keys.Keys
            .Select((key, i) => ($"k{i}", (object)key)).ToArray();
        var settings = await CountAsync(
            $"SELECT COUNT(*) FROM AppSettings WHERE Key IN ({whitelistKeys});",
            whitelistParams);
        var defaultTemplate = await CountAsync(
            "SELECT COUNT(*) FROM DiaryTemplates WHERE IsDefault = 1;");
        return new SyncLocalInventory(
            entries, recycle, templates, categories,
            settings > 0 || defaultTemplate > 0);
    }

    public async Task<IReadOnlyList<SyncObjectSummary>> DescribeObjectsAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> objects,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(objects);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<SyncObjectSummary>();
        foreach (var (type, id) in objects)
        {
            string? title = null;
            string? detail = null;
            var guidId = Guid.TryParse(id, out var parsed) ? parsed.ToString() : id;
            switch (type)
            {
                case SyncObjectType.Entry:
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT Title, DiaryDate, DeletedAt FROM DiaryEntries WHERE Id = $id;
                        """;
                    command.Parameters.AddWithValue("$id", guidId);
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        title = reader.GetString(0);
                        detail = reader.GetString(1);
                    }

                    break;
                }
                case SyncObjectType.Template:
                    title = await ScalarStringAsync(connection,
                        "SELECT Name FROM DiaryTemplates WHERE Id = $id;",
                        guidId, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Category:
                    title = await ScalarStringAsync(connection,
                        "SELECT Name FROM DiaryCategories WHERE Id = $id;",
                        guidId, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Directory:
                    title = await ScalarStringAsync(connection,
                        "SELECT Name FROM DiaryDirectories WHERE Id = $id;",
                        guidId, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Book:
                    title = await ScalarStringAsync(connection,
                        "SELECT Name FROM DiaryBooks WHERE Id = $id;",
                        guidId, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncObjectType.Setting:
                    title = id;
                    break;
            }

            result.Add(new SyncObjectSummary(type, id, title, detail));
        }

        return result;
    }

    private static async Task<string?> ScalarStringAsync(
        SqliteConnection connection, string sql, string id,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteScalarAsync(cancellationToken)
            .ConfigureAwait(false) as string;
    }

    public async Task ClearLocalLibraryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // Attachment files first (rows go in the transaction;
        // orphan files after a rollback are inert).
        var attachmentPaths = await QueryIdsAsync(connection,
            "SELECT LocalPath FROM DiaryAttachments;", cancellationToken)
            .ConfigureAwait(false);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;
        foreach (var sql in new[]
                 {
                     "DELETE FROM DiaryEntryTags;",
                     "DELETE FROM DiaryTags;",
                     "DELETE FROM DiaryAttachments;",
                     "DELETE FROM DiaryEntries;",
                     "DELETE FROM DiaryCategories;",
                     "DELETE FROM DiaryDirectories WHERE Id <> 'd17ec70a-0000-4000-8000-000000000001';",
                     "DELETE FROM DiaryTemplates WHERE IsBuiltIn = 0;",
                     "UPDATE DiaryTemplates SET IsDefault = 0 WHERE IsDefault = 1;",
                     ResetTransferState,
                     "DELETE FROM SyncState;",
                     "DELETE FROM SyncTombstones;",
                     "DELETE FROM SyncConflicts;",
                 })
        {
            await ExecuteAsync(connection, tx, sql, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var key in SyncSettingWhitelist.Keys.Keys)
        {
            await ExecuteAsync(connection, tx,
                "DELETE FROM AppSettings WHERE Key = $key;", cancellationToken,
                ("$key", key)).ConfigureAwait(false);
        }

        // Binding/bookkeeping of the old library goes; the
        // device identity, rate window and upload counters stay.
        foreach (var key in new[]
                 {
                     SyncMetaKeys.LibraryId, SyncMetaKeys.Mode,
                     SyncMetaKeys.KeyFingerprint, SyncMetaKeys.ManifestWatermark,
                     SyncMetaKeys.TombstoneHorizon, "pendingExpiredHorizon",
                     SyncMetaKeys.WrappedKeyGeneration, SyncMetaKeys.KeyMaterialDirty,
                     SyncMetaKeys.KeyMaterialBaseGeneration,
                     SyncMetaKeys.RemoteKeyGenerationSeen,
                     SyncMetaKeys.PasswordChangedElsewhere,
                     SyncMetaKeys.KeyMaterialConflict, SyncMetaKeys.BaselineComplete,
                     "knownAttachmentBlobs", "knownAttachmentObjects",
                 })
        {
            await SyncJournal.SetMetaAsync(connection, tx, key, null, cancellationToken)
                .ConfigureAwait(false);
        }

        await ExecuteAsync(connection, tx,
            "DELETE FROM SyncMeta WHERE Key LIKE 'fp:%';", cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        // FTS rows for cleared entries (encrypted rows carry
        // none, but plaintext-era rows may).
        try
        {
            await ExecuteAsync(connection, null,
                $"DELETE FROM {DatabaseMigrator.SearchIndexTable};", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            // Index table absent on a fresh database.
        }

        foreach (var path in _options.IsPackage ? [] : attachmentPaths)
        {
            TryDeleteFile(path);
        }
    }

    // Only disposable transfer metadata. Preserve device identity, preferences and ledger rows.
    private const string ResetTransferState = """
        DELETE FROM SyncMeta WHERE Key LIKE 'snapshot.%';
        DELETE FROM AccountingKv WHERE Key LIKE 'accounting.sync.v2.%'
            OR Key LIKE 'accounting.sync.ackEtag.%' OR Key LIKE 'accounting.sync.publishHash.%'
            OR Key IN ('accounting.sync.collectionsReady', 'accounting.sync.v2Only');
        """;

    /// <summary>
    /// Rebuilds all transfer state for a confirmed new empty
    /// library (explicit initialize, or server wipe): diary
    /// baselines/tombstones, the known-attachment cache (so
    /// attachment ciphertext re-uploads instead of being
    /// assumed present), manifest watermark and tombstone
    /// horizon (the new library's revisions restart at 1 and
    /// must not trip the old library's rollback checks),
    /// publish-seq stamps and GC bookkeeping (candidates name
    /// files in the old library), accounting publish
    /// confirmation (ResetTransferState) and vault publish
    /// state. Business rows, attachment rows/keys and every
    /// device identity survive; a vault that had joined sync
    /// before is re-enabled so the unified round republishes
    /// it (publishing still waits for an unlocked vault), a
    /// never-joined vault stays off behind its
    /// master-password verification. Vault generation /
    /// meta generation+hash / entry states are kept: they are
    /// identity continuity, not server assumptions.
    /// </summary>
    public async Task ClearSyncBaselinesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;
        foreach (var sql in new[]
                 {
                     ResetTransferState,
                     "DELETE FROM SyncState;",
                     "DELETE FROM SyncTombstones;",
                     "DELETE FROM SyncConflicts;",
                     "DELETE FROM SyncMeta WHERE Key LIKE 'fp:%';",
                     """
                     DELETE FROM SyncMeta WHERE Key IN (
                         'baselineComplete', 'knownAttachmentBlobs',
                         'knownAttachmentObjects', 'manifestWatermark',
                         'tombstoneHorizon', 'pendingExpiredHorizon',
                         'publishSeqStamps', 'pendingGcHashes',
                         'gcBlobCandidates', 'gcBlobCandidatesPrevRound',
                         'gcReferenceRecheckAtUtc', 'ancestorGcSweepV1');
                     """,
                     """
                     DELETE FROM VaultSyncKv
                     WHERE Key IN ('lastPublishedHash', 'collectionsReady')
                        OR Key LIKE 'highWater:%'
                        OR Key LIKE 'shardCache:%';
                     """,
                     """
                     INSERT INTO VaultSyncKv (Key, Value)
                     SELECT 'enabled', '1'
                     WHERE EXISTS (SELECT 1 FROM VaultSyncKv WHERE Key = 'deviceId')
                       AND EXISTS (SELECT 1 FROM VaultSyncKv WHERE Key = 'metaHash')
                     ON CONFLICT(Key) DO UPDATE SET Value = '1';
                     """,
                 })
        {
            await ExecuteAsync(connection, tx, sql, cancellationToken)
                .ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- helpers ----

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        return connection;
    }

    private static async Task<Dictionary<(string, string), StateRow>> LoadStatesAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string, string), StateRow>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ObjectType, ObjectId, SemanticHash, LastSyncedHash, ParentHash,
                   EditHlc, DeviceId, Dirty, ChangeKind FROM SyncState;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[(reader.GetString(0), reader.GetString(1))] = new StateRow(
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetInt32(7) != 0,
                reader.IsDBNull(8) ? null : reader.GetString(8));
        }

        return result;
    }

    private static async Task UpsertStateAsync(
        SqliteConnection connection, SqliteTransaction? transaction,
        string type, string id, string? semanticHash, string? lastSyncedHash,
        string? parentHash, long editHlc, string? deviceId, bool dirty,
        string? changeKind, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction ?? command.Transaction;
        command.CommandText = """
            INSERT INTO SyncState
                (ObjectType, ObjectId, SemanticHash, LastSyncedHash, ParentHash,
                 EditHlc, DeviceId, Dirty, ChangeKind, LastSyncAt)
            VALUES ($t, $id, $hash, $baseline, $parent, $hlc, $device, $dirty, $kind, $now)
            ON CONFLICT(ObjectType, ObjectId) DO UPDATE SET
                SemanticHash = $hash,
                LastSyncedHash = $baseline,
                ParentHash = $parent,
                EditHlc = $hlc,
                DeviceId = COALESCE($device, SyncState.DeviceId),
                Dirty = $dirty,
                ChangeKind = $kind,
                LastSyncAt = CASE WHEN $dirty = 0 THEN $now ELSE SyncState.LastSyncAt END;
            """;
        command.Parameters.AddWithValue("$t", type);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$hash", (object?)semanticHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$baseline", (object?)lastSyncedHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$parent", (object?)parentHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$hlc", editHlc);
        command.Parameters.AddWithValue("$device", (object?)deviceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$dirty", dirty ? 1 : 0);
        command.Parameters.AddWithValue("$kind", (object?)changeKind ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<string>> QueryIdsAsync(
        SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        var result = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static async Task ExecuteAsync(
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

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [GeneratedRegex(@"\A[0-9]{8}_[0-9]{6}_[a-f0-9]{32}\.png\z")]
    private static partial Regex StoredImageNameRegex();

    [GeneratedRegex(@"\]\((?<path>attachments/[^)\s]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex AttachmentReferenceRegex();
}
