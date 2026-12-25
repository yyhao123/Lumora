using System.Globalization;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Isolated SQLite implementation of <see cref="ISyncV4LocalStore"/> (§9.1).
/// Creates its 5 tables strictly when <see cref="EnsureSchemaAsync"/> is invoked
/// on a V4 path; never alters existing V1–V3 behavior or default startup.
/// </summary>
public sealed class SqliteSyncV4Store : ISyncV4LocalStore
{
    private readonly string _connectionString;
    private long _queryCount;

    public SqliteSyncV4Store(StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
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

    /// <summary>Diagnostic count of SQL statements executed (used by F-01 idle/single-edit tests).</summary>
    public long QueryCount => Interlocked.Read(ref _queryCount);

    public void ResetQueryCount() => Interlocked.Exchange(ref _queryCount, 0);

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS SyncRemoteDevices (
                ContextKey TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                ObservedRootRev INTEGER NOT NULL DEFAULT 0,
                ObservedRootSha256 TEXT NULL,
                ObservedDeltaSeq INTEGER NOT NULL DEFAULT 0,
                AppliedRootRev INTEGER NOT NULL DEFAULT 0,
                AppliedBaseGen INTEGER NOT NULL DEFAULT 0,
                AppliedDeltaSeq INTEGER NOT NULL DEFAULT 0,
                Retired INTEGER NOT NULL DEFAULT 0,
                UpdatedAtUtc TEXT NOT NULL,
                PRIMARY KEY (ContextKey, DeviceId)
            );

            CREATE TABLE IF NOT EXISTS SyncRemoteCandidates (
                ContextKey TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                ObjectType TEXT NOT NULL,
                ObjectId TEXT NOT NULL,
                BaseGen INTEGER NOT NULL DEFAULT 0,
                SourceDeltaSeq INTEGER NOT NULL DEFAULT 0,
                SemanticHash TEXT NOT NULL,
                ParentHash TEXT NULL,
                PublishSeq INTEGER NOT NULL DEFAULT 0,
                EditHlc INTEGER NOT NULL DEFAULT 0,
                Deleted INTEGER NOT NULL DEFAULT 0,
                IsTombstone INTEGER NOT NULL DEFAULT 0,
                LocJson TEXT NULL,
                PayloadJson TEXT NULL,
                AncJson TEXT NULL,
                ExtJson TEXT NULL,
                SnapPackSha TEXT NULL,
                SnapChunkSha TEXT NULL,
                PRIMARY KEY (ContextKey, DeviceId, ObjectType, ObjectId)
            );

            CREATE INDEX IF NOT EXISTS IX_SyncRemoteCandidates_Key
                ON SyncRemoteCandidates (ContextKey, ObjectType, ObjectId);
            CREATE INDEX IF NOT EXISTS IX_SyncRemoteCandidates_BaseGen
                ON SyncRemoteCandidates (ContextKey, DeviceId, BaseGen);

            CREATE TABLE IF NOT EXISTS SyncPendingApplies (
                ContextKey TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                ObjectType TEXT NOT NULL,
                ObjectId TEXT NOT NULL,
                SourceDeltaSeq INTEGER NOT NULL,
                TargetHash TEXT NULL,
                IsTombstone INTEGER NOT NULL DEFAULT 0,
                Status TEXT NOT NULL,
                RetryCount INTEGER NOT NULL DEFAULT 0,
                LastErrorKind TEXT NULL,
                PRIMARY KEY (ContextKey, DeviceId, ObjectType, ObjectId, SourceDeltaSeq)
            );

            CREATE INDEX IF NOT EXISTS IX_SyncPendingApplies_StatusSeq
                ON SyncPendingApplies (ContextKey, Status, SourceDeltaSeq);
            CREATE INDEX IF NOT EXISTS IX_SyncPendingApplies_DeviceSeqStatus
                ON SyncPendingApplies (ContextKey, DeviceId, SourceDeltaSeq, Status);

            CREATE TABLE IF NOT EXISTS SyncCommitIntents (
                ContextKey TEXT NOT NULL,
                IntentId TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                PrevRootRev INTEGER NOT NULL DEFAULT 0,
                PrevRootSha256 TEXT NULL,
                TargetRootRev INTEGER NOT NULL,
                TargetDeltaSeq INTEGER NOT NULL DEFAULT 0,
                BaseGen INTEGER NOT NULL DEFAULT 0,
                CommittedVersionsJson TEXT NOT NULL,
                StagedDeltaPath TEXT NULL,
                StagedRootPath TEXT NOT NULL,
                StagedBasePath TEXT NULL,
                DeltaSha256 TEXT NULL,
                RootSha256 TEXT NOT NULL,
                BaseSha256 TEXT NULL,
                Status TEXT NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                PhaseJson TEXT NULL,
                PRIMARY KEY (ContextKey, IntentId)
            );

            CREATE INDEX IF NOT EXISTS IX_SyncCommitIntents_DeviceStatus
                ON SyncCommitIntents (ContextKey, DeviceId, Status);

            CREATE TABLE IF NOT EXISTS SyncSnapshotState (
                ContextKey TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                SnapGen INTEGER NOT NULL DEFAULT 0,
                HeadRev INTEGER NOT NULL DEFAULT 0,
                HeadSha256 TEXT NULL,
                BucketCount INTEGER NOT NULL DEFAULT 1,
                CoveredCount INTEGER NOT NULL DEFAULT 0,
                PackCount INTEGER NOT NULL DEFAULT 0,
                CompactionJson TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                PRIMARY KEY (ContextKey, DeviceId)
            );

            CREATE TABLE IF NOT EXISTS SyncSnapshotUncovered (
                ContextKey TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                ObjectType TEXT NOT NULL,
                ObjectId TEXT NOT NULL,
                SemanticHash TEXT NOT NULL,
                LocJson TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                PRIMARY KEY (ContextKey, DeviceId, ObjectType, ObjectId)
            );
            """;
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // S4-D independent code review optimization: ensure a partial index on SyncState(Dirty = 1)
        // when the host database already has SyncState, turning O(N) idle/single-edit dirty checks
        // into O(dirty) lookups without touching V1–V3 schema code.
        await using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'SyncState' LIMIT 1;";
        if (await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
        {
            await using var idxCmd = connection.CreateCommand();
            idxCmd.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_SyncState_Dirty
                    ON SyncState (ObjectType, ObjectId)
                    WHERE Dirty = 1;
                """;
            Interlocked.Increment(ref _queryCount);
            await idxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // S5-A idempotent migration for existing V4 test databases: add PhaseJson column if absent.
        var hasPhaseJson = false;
        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA table_info(SyncCommitIntents);";
            Interlocked.Increment(ref _queryCount);
            await using var reader = await pragmaCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), "PhaseJson", StringComparison.OrdinalIgnoreCase))
                {
                    hasPhaseJson = true;
                    break;
                }
            }
        }

        if (!hasPhaseJson)
        {
            await using var alterCmd = connection.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE SyncCommitIntents ADD COLUMN PhaseJson TEXT NULL;";
            Interlocked.Increment(ref _queryCount);
            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<int> RecoverStuckDownloadingAsync(
        string contextKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE SyncPendingApplies
            SET Status = $pending
            WHERE ContextKey = $ctx AND Status = $downloading;
            """;
        cmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);
        Interlocked.Increment(ref _queryCount);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncV4RemoteDeviceState?> GetRemoteDeviceAsync(
        string contextKey, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ContextKey, DeviceId, ObservedRootRev, ObservedRootSha256, ObservedDeltaSeq,
                   AppliedRootRev, AppliedBaseGen, AppliedDeltaSeq, Retired, UpdatedAtUtc
            FROM SyncRemoteDevices
            WHERE ContextKey = $ctx AND DeviceId = $dev;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        Interlocked.Increment(ref _queryCount);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadRemoteDevice(reader)
            : null;
    }

    public async Task<IReadOnlyList<SyncV4RemoteDeviceState>> ListRemoteDevicesAsync(
        string contextKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ContextKey, DeviceId, ObservedRootRev, ObservedRootSha256, ObservedDeltaSeq,
                   AppliedRootRev, AppliedBaseGen, AppliedDeltaSeq, Retired, UpdatedAtUtc
            FROM SyncRemoteDevices
            WHERE ContextKey = $ctx
            ORDER BY DeviceId;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        Interlocked.Increment(ref _queryCount);
        var list = new List<SyncV4RemoteDeviceState>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadRemoteDevice(reader));
        }

        return list;
    }

    public async Task ReplaceBaseCandidatesAndEnqueueAsync(
        string contextKey,
        string deviceId,
        int baseGen,
        long baseSeq,
        long targetRootRev,
        string targetRootSha256,
        bool retired,
        IReadOnlyList<SyncV4CandidateRow> baseCandidates,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Read existing candidate hashes for this device to compute changed + vanished keys (vanished != deleted!).
        var oldHashes = new Dictionary<(string Type, string Id), (string Hash, bool IsTombstone)>();
        await using (var selectOld = connection.CreateCommand())
        {
            selectOld.Transaction = tx;
            selectOld.CommandText = """
                SELECT ObjectType, ObjectId, SemanticHash, IsTombstone
                FROM SyncRemoteCandidates
                WHERE ContextKey = $ctx AND DeviceId = $dev;
                """;
            selectOld.Parameters.AddWithValue("$ctx", contextKey);
            selectOld.Parameters.AddWithValue("$dev", deviceId);
            Interlocked.Increment(ref _queryCount);
            await using var reader = await selectOld.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                oldHashes[(reader.GetString(0), reader.GetString(1))] =
                    (reader.GetString(2), reader.GetInt32(3) != 0);
            }
        }

        var newKeys = new HashSet<(string Type, string Id)>();
        var toEnqueue = new List<(string Type, string Id, string? TargetHash, bool IsTombstone)>();

        foreach (var c in baseCandidates)
        {
            var key = (c.ObjectType, c.ObjectId);
            newKeys.Add(key);
            if (!oldHashes.TryGetValue(key, out var old)
                || old.IsTombstone != c.IsTombstone
                || !string.Equals(old.Hash, c.SemanticHash, StringComparison.Ordinal))
            {
                toEnqueue.Add((c.ObjectType, c.ObjectId, c.SemanticHash, c.IsTombstone));
            }
        }

        // Vanished candidates are NOT deletions — enqueue for re-arbitration across remaining devices.
        foreach (var (oldKey, _) in oldHashes)
        {
            if (!newKeys.Contains(oldKey))
            {
                toEnqueue.Add((oldKey.Type, oldKey.Id, TargetHash: null, IsTombstone: false));
            }
        }

        // Delete old base candidates for this device and insert new ones inside this single short transaction.
        await using (var delOld = connection.CreateCommand())
        {
            delOld.Transaction = tx;
            delOld.CommandText = """
                DELETE FROM SyncRemoteCandidates
                WHERE ContextKey = $ctx AND DeviceId = $dev;
                """;
            delOld.Parameters.AddWithValue("$ctx", contextKey);
            delOld.Parameters.AddWithValue("$dev", deviceId);
            Interlocked.Increment(ref _queryCount);
            await delOld.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var insertCmd = CreateUpsertCandidateCommand(connection, tx))
        {
            foreach (var c in baseCandidates)
            {
                BindCandidateParameters(insertCmd, c, contextKey, deviceId, baseGen, baseSeq);
                Interlocked.Increment(ref _queryCount);
                await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // Mark older pending rows for touched keys as superseded, then enqueue new ones.
        if (toEnqueue.Count > 0)
        {
            await using var supCmd = connection.CreateCommand();
            supCmd.Transaction = tx;
            supCmd.CommandText = """
                UPDATE SyncPendingApplies
                SET Status = $superseded
                WHERE ContextKey = $ctx AND DeviceId = $dev AND ObjectType = $t AND ObjectId = $id
                  AND SourceDeltaSeq < $seq AND Status IN ($pending, $downloading);
                """;
            var pSup = supCmd.Parameters.AddWithValue("$superseded", SyncV4PendingStatus.Superseded);
            supCmd.Parameters.AddWithValue("$ctx", contextKey);
            supCmd.Parameters.AddWithValue("$dev", deviceId);
            var pT = supCmd.Parameters.Add("$t", SqliteType.Text);
            var pId = supCmd.Parameters.Add("$id", SqliteType.Text);
            supCmd.Parameters.AddWithValue("$seq", baseSeq);
            supCmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
            supCmd.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);

            await using var enqCmd = CreateUpsertPendingCommand(connection, tx);
            foreach (var item in toEnqueue)
            {
                pT.Value = item.Type;
                pId.Value = item.Id;
                Interlocked.Increment(ref _queryCount);
                await supCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                BindPendingParameters(enqCmd, contextKey, deviceId, item.Type, item.Id, baseSeq, item.TargetHash, item.IsTombstone);
                Interlocked.Increment(ref _queryCount);
                await enqCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else if (baseSeq > 0)
        {
            await using var enqCmd = CreateUpsertPendingCommand(connection, tx);
            BindPendingParameters(
                enqCmd, contextKey, deviceId,
                SyncV4PendingStatus.EmptyBatchObjectType, SyncV4PendingStatus.EmptyBatchObjectId,
                baseSeq, targetHash: null, isTombstone: false);
            Interlocked.Increment(ref _queryCount);
            await enqCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpsertRemoteDeviceObservedAsync(
            connection, tx, contextKey, deviceId, targetRootRev, targetRootSha256,
            baseSeq, baseGen, retired, cancellationToken).ConfigureAwait(false);

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ApplyDeltaBatchAndEnqueueAsync(
        string contextKey,
        string deviceId,
        int baseGen,
        long deltaSeq,
        long targetRootRev,
        string targetRootSha256,
        bool retired,
        IReadOnlyList<SyncV4CandidateRow> deltaCandidates,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (deltaCandidates.Count > 0)
        {
            await using var upsertCand = CreateUpsertCandidateCommand(connection, tx);
            await using var supCmd = connection.CreateCommand();
            supCmd.Transaction = tx;
            supCmd.CommandText = """
                UPDATE SyncPendingApplies
                SET Status = $superseded
                WHERE ContextKey = $ctx AND DeviceId = $dev AND ObjectType = $t AND ObjectId = $id
                  AND SourceDeltaSeq < $seq AND Status IN ($pending, $downloading);
                """;
            supCmd.Parameters.AddWithValue("$superseded", SyncV4PendingStatus.Superseded);
            supCmd.Parameters.AddWithValue("$ctx", contextKey);
            supCmd.Parameters.AddWithValue("$dev", deviceId);
            var pT = supCmd.Parameters.Add("$t", SqliteType.Text);
            var pId = supCmd.Parameters.Add("$id", SqliteType.Text);
            supCmd.Parameters.AddWithValue("$seq", deltaSeq);
            supCmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
            supCmd.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);

            await using var enqCmd = CreateUpsertPendingCommand(connection, tx);

            foreach (var c in deltaCandidates)
            {
                BindCandidateParameters(upsertCand, c, contextKey, deviceId, baseGen, deltaSeq);
                Interlocked.Increment(ref _queryCount);
                await upsertCand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                pT.Value = c.ObjectType;
                pId.Value = c.ObjectId;
                Interlocked.Increment(ref _queryCount);
                await supCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                BindPendingParameters(enqCmd, contextKey, deviceId, c.ObjectType, c.ObjectId, deltaSeq, c.SemanticHash, c.IsTombstone);
                Interlocked.Increment(ref _queryCount);
                await enqCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            // Empty batch sentinel ensures contiguous watermark advancement still handles empty deltas.
            await using var enqCmd = CreateUpsertPendingCommand(connection, tx);
            BindPendingParameters(
                enqCmd, contextKey, deviceId,
                SyncV4PendingStatus.EmptyBatchObjectType, SyncV4PendingStatus.EmptyBatchObjectId,
                deltaSeq, targetHash: null, isTombstone: false);
            Interlocked.Increment(ref _queryCount);
            await enqCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpsertRemoteDeviceObservedAsync(
            connection, tx, contextKey, deviceId, targetRootRev, targetRootSha256,
            deltaSeq, baseGenOverride: null, retired, cancellationToken).ConfigureAwait(false);

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateObservedRootAsync(
        string contextKey,
        string deviceId,
        long rootRev,
        string rootSha256,
        bool retired,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO SyncRemoteDevices
                (ContextKey, DeviceId, ObservedRootRev, ObservedRootSha256, ObservedDeltaSeq,
                 AppliedRootRev, AppliedBaseGen, AppliedDeltaSeq, Retired, UpdatedAtUtc)
            VALUES ($ctx, $dev, $rev, $sha, 0, 0, 0, 0, $retired, $now)
            ON CONFLICT(ContextKey, DeviceId) DO UPDATE SET
                ObservedRootRev = CASE WHEN $rev > SyncRemoteDevices.ObservedRootRev THEN $rev ELSE SyncRemoteDevices.ObservedRootRev END,
                ObservedRootSha256 = CASE WHEN $rev >= SyncRemoteDevices.ObservedRootRev THEN $sha ELSE SyncRemoteDevices.ObservedRootSha256 END,
                Retired = $retired,
                UpdatedAtUtc = $now;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        cmd.Parameters.AddWithValue("$rev", rootRev);
        cmd.Parameters.AddWithValue("$sha", rootSha256);
        cmd.Parameters.AddWithValue("$retired", retired ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> HasPendingAppliesAsync(string contextKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM SyncPendingApplies
            WHERE ContextKey = $ctx AND Status IN ($pending, $downloading)
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
        cmd.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);
        Interlocked.Increment(ref _queryCount);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is not null;
    }

    public async Task<IReadOnlyList<SyncV4PendingApplyRow>> LoadPendingAppliesAsync(
        string contextKey, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ContextKey, DeviceId, ObjectType, ObjectId, SourceDeltaSeq,
                   TargetHash, IsTombstone, Status, RetryCount, LastErrorKind
            FROM SyncPendingApplies
            WHERE ContextKey = $ctx AND Status IN ($pending, $downloading)
            ORDER BY SourceDeltaSeq ASC, DeviceId ASC, ObjectType ASC, ObjectId ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
        cmd.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        Interlocked.Increment(ref _queryCount);

        var rows = new List<SyncV4PendingApplyRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new SyncV4PendingApplyRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetInt32(6) != 0,
                reader.GetString(7),
                reader.GetInt32(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return rows;
    }

    public async Task MarkPendingDownloadingAsync(
        IReadOnlyList<SyncV4PendingApplyRow> rows, CancellationToken cancellationToken = default)
    {
        if (rows.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE SyncPendingApplies
            SET Status = $downloading
            WHERE ContextKey = $ctx AND DeviceId = $dev AND ObjectType = $t
              AND ObjectId = $id AND SourceDeltaSeq = $seq AND Status = $pending;
            """;
        cmd.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);
        cmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
        var pCtx = cmd.Parameters.Add("$ctx", SqliteType.Text);
        var pDev = cmd.Parameters.Add("$dev", SqliteType.Text);
        var pT = cmd.Parameters.Add("$t", SqliteType.Text);
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pSeq = cmd.Parameters.Add("$seq", SqliteType.Integer);

        foreach (var row in rows)
        {
            pCtx.Value = row.ContextKey;
            pDev.Value = row.DeviceId;
            pT.Value = row.ObjectType;
            pId.Value = row.ObjectId;
            pSeq.Value = row.SourceDeltaSeq;
            Interlocked.Increment(ref _queryCount);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordPendingFailureAsync(
        SyncV4PendingApplyRow row, string errorKind, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE SyncPendingApplies
            SET Status = $pending,
                RetryCount = RetryCount + 1,
                LastErrorKind = $err
            WHERE ContextKey = $ctx AND DeviceId = $dev AND ObjectType = $t
              AND ObjectId = $id AND SourceDeltaSeq = $seq
              AND Status IN ($pending, $downloading);
            """;
        cmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
        cmd.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);
        cmd.Parameters.AddWithValue("$err", errorKind);
        cmd.Parameters.AddWithValue("$ctx", row.ContextKey);
        cmd.Parameters.AddWithValue("$dev", row.DeviceId);
        cmd.Parameters.AddWithValue("$t", row.ObjectType);
        cmd.Parameters.AddWithValue("$id", row.ObjectId);
        cmd.Parameters.AddWithValue("$seq", row.SourceDeltaSeq);
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompletePendingAndAdvanceWatermarkAsync(
        SyncV4PendingApplyRow row, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var markDone = connection.CreateCommand())
        {
            markDone.Transaction = tx;
            markDone.CommandText = """
                UPDATE SyncPendingApplies
                SET Status = $done, LastErrorKind = NULL
                WHERE ContextKey = $ctx AND DeviceId = $dev AND ObjectType = $t
                  AND ObjectId = $id AND SourceDeltaSeq = $seq
                  AND Status IN ($pending, $downloading);
                """;
            markDone.Parameters.AddWithValue("$done", SyncV4PendingStatus.Done);
            markDone.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
            markDone.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);
            markDone.Parameters.AddWithValue("$ctx", row.ContextKey);
            markDone.Parameters.AddWithValue("$dev", row.DeviceId);
            markDone.Parameters.AddWithValue("$t", row.ObjectType);
            markDone.Parameters.AddWithValue("$id", row.ObjectId);
            markDone.Parameters.AddWithValue("$seq", row.SourceDeltaSeq);
            Interlocked.Increment(ref _queryCount);
            await markDone.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Advance contiguous AppliedDeltaSeq ONLY across completed sequences — never skip an incomplete earlier seq.
        long observedSeq = 0;
        long observedRootRev = 0;
        long appliedSeq = 0;
        await using (var getDev = connection.CreateCommand())
        {
            getDev.Transaction = tx;
            getDev.CommandText = """
                SELECT ObservedRootRev, ObservedDeltaSeq, AppliedDeltaSeq
                FROM SyncRemoteDevices
                WHERE ContextKey = $ctx AND DeviceId = $dev;
                """;
            getDev.Parameters.AddWithValue("$ctx", row.ContextKey);
            getDev.Parameters.AddWithValue("$dev", row.DeviceId);
            Interlocked.Increment(ref _queryCount);
            await using var reader = await getDev.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            observedRootRev = reader.GetInt64(0);
            observedSeq = reader.GetInt64(1);
            appliedSeq = reader.GetInt64(2);
        }

        long? minIncompleteSeq = null;
        await using (var minCmd = connection.CreateCommand())
        {
            minCmd.Transaction = tx;
            minCmd.CommandText = """
                SELECT MIN(SourceDeltaSeq)
                FROM SyncPendingApplies
                WHERE ContextKey = $ctx AND DeviceId = $dev
                  AND Status IN ($pending, $downloading);
                """;
            minCmd.Parameters.AddWithValue("$ctx", row.ContextKey);
            minCmd.Parameters.AddWithValue("$dev", row.DeviceId);
            minCmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
            minCmd.Parameters.AddWithValue("$downloading", SyncV4PendingStatus.Downloading);
            Interlocked.Increment(ref _queryCount);
            var scalar = await minCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (scalar is long l)
            {
                minIncompleteSeq = l;
            }
            else if (scalar is int i)
            {
                minIncompleteSeq = i;
            }
        }

        var nextAppliedSeq = minIncompleteSeq is { } minSeq
            ? Math.Max(appliedSeq, Math.Min(observedSeq, minSeq - 1))
            : observedSeq;
        var nextAppliedRootRev = minIncompleteSeq is null ? observedRootRev : 0L;

        await using (var updDev = connection.CreateCommand())
        {
            updDev.Transaction = tx;
            updDev.CommandText = """
                UPDATE SyncRemoteDevices
                SET AppliedDeltaSeq = $nextSeq,
                    AppliedRootRev = CASE WHEN $nextRev > AppliedRootRev THEN $nextRev ELSE AppliedRootRev END,
                    UpdatedAtUtc = $now
                WHERE ContextKey = $ctx AND DeviceId = $dev;
                """;
            updDev.Parameters.AddWithValue("$nextSeq", nextAppliedSeq);
            updDev.Parameters.AddWithValue("$nextRev", nextAppliedRootRev);
            updDev.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            updDev.Parameters.AddWithValue("$ctx", row.ContextKey);
            updDev.Parameters.AddWithValue("$dev", row.DeviceId);
            Interlocked.Increment(ref _queryCount);
            await updDev.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SyncV4CandidateRow>> LoadCandidatesForKeysAsync(
        string contextKey,
        IReadOnlyList<(string ObjectType, string ObjectId)> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        var results = new List<SyncV4CandidateRow>(keys.Count);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ContextKey, DeviceId, ObjectType, ObjectId, BaseGen, SourceDeltaSeq,
                   SemanticHash, ParentHash, PublishSeq, EditHlc, Deleted, IsTombstone,
                   LocJson, PayloadJson, AncJson, ExtJson, SnapPackSha, SnapChunkSha
            FROM SyncRemoteCandidates
            WHERE ContextKey = $ctx AND ObjectType = $t AND ObjectId = $id;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        var pT = cmd.Parameters.Add("$t", SqliteType.Text);
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);

        foreach (var (t, id) in keys.Distinct())
        {
            pT.Value = t;
            pId.Value = id;
            Interlocked.Increment(ref _queryCount);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(ReadCandidate(reader));
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<SyncV4CandidateRow>> LoadDeviceCandidatesAsync(
        string contextKey,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ContextKey, DeviceId, ObjectType, ObjectId, BaseGen, SourceDeltaSeq,
                   SemanticHash, ParentHash, PublishSeq, EditHlc, Deleted, IsTombstone,
                   LocJson, PayloadJson, AncJson, ExtJson, SnapPackSha, SnapChunkSha
            FROM SyncRemoteCandidates
            WHERE ContextKey = $ctx AND DeviceId = $dev
            ORDER BY ObjectType, ObjectId;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        Interlocked.Increment(ref _queryCount);
        var results = new List<SyncV4CandidateRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadCandidate(reader));
        }

        return results;
    }

    public async Task<SyncV4CommitIntentRow?> LoadPendingIntentAsync(
        string contextKey, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ContextKey, IntentId, DeviceId, PrevRootRev, PrevRootSha256,
                   TargetRootRev, TargetDeltaSeq, BaseGen, CommittedVersionsJson,
                   StagedDeltaPath, StagedRootPath, StagedBasePath,
                   DeltaSha256, RootSha256, BaseSha256, Status, CreatedAtUtc, UpdatedAtUtc, PhaseJson
            FROM SyncCommitIntents
            WHERE ContextKey = $ctx AND DeviceId = $dev AND Status <> $acked
            ORDER BY CreatedAtUtc ASC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        cmd.Parameters.AddWithValue("$acked", SyncV4IntentStatus.Acked);
        Interlocked.Increment(ref _queryCount);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadCommitIntent(reader)
            : null;
    }

    public async Task SaveCommitIntentAsync(
        SyncV4CommitIntentRow intent, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO SyncCommitIntents
                (ContextKey, IntentId, DeviceId, PrevRootRev, PrevRootSha256,
                 TargetRootRev, TargetDeltaSeq, BaseGen, CommittedVersionsJson,
                 StagedDeltaPath, StagedRootPath, StagedBasePath,
                 DeltaSha256, RootSha256, BaseSha256, Status, CreatedAtUtc, UpdatedAtUtc, PhaseJson)
            VALUES ($ctx, $iid, $dev, $prevRev, $prevSha, $tgtRev, $tgtSeq, $baseGen,
                    $versions, $dPath, $rPath, $bPath, $dSha, $rSha, $bSha, $status, $created, $updated, $phase)
            ON CONFLICT(ContextKey, IntentId) DO UPDATE SET
                TargetRootRev = $tgtRev,
                TargetDeltaSeq = $tgtSeq,
                BaseGen = $baseGen,
                CommittedVersionsJson = $versions,
                StagedDeltaPath = $dPath,
                StagedRootPath = $rPath,
                StagedBasePath = $bPath,
                DeltaSha256 = $dSha,
                RootSha256 = $rSha,
                BaseSha256 = $bSha,
                Status = $status,
                UpdatedAtUtc = $updated,
                PhaseJson = $phase;
            """;
        cmd.Parameters.AddWithValue("$ctx", intent.ContextKey);
        cmd.Parameters.AddWithValue("$iid", intent.IntentId);
        cmd.Parameters.AddWithValue("$dev", intent.DeviceId);
        cmd.Parameters.AddWithValue("$prevRev", intent.PrevRootRev);
        cmd.Parameters.AddWithValue("$prevSha", (object?)intent.PrevRootSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tgtRev", intent.TargetRootRev);
        cmd.Parameters.AddWithValue("$tgtSeq", intent.TargetDeltaSeq);
        cmd.Parameters.AddWithValue("$baseGen", intent.BaseGen);
        cmd.Parameters.AddWithValue("$versions", intent.CommittedVersionsJson);
        cmd.Parameters.AddWithValue("$dPath", (object?)intent.StagedDeltaPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rPath", intent.StagedRootPath);
        cmd.Parameters.AddWithValue("$bPath", (object?)intent.StagedBasePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dSha", (object?)intent.DeltaSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rSha", intent.RootSha256);
        cmd.Parameters.AddWithValue("$bSha", (object?)intent.BaseSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", intent.Status);
        cmd.Parameters.AddWithValue("$created", intent.CreatedAtUtc);
        cmd.Parameters.AddWithValue("$updated", intent.UpdatedAtUtc);
        cmd.Parameters.AddWithValue("$phase", (object?)intent.PhaseJson ?? DBNull.Value);
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateCommitIntentPhaseAsync(
        string contextKey, string intentId, string status, string? phaseJson, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE SyncCommitIntents
            SET Status = $status, PhaseJson = $phase, UpdatedAtUtc = $now
            WHERE ContextKey = $ctx AND IntentId = $iid;
            """;
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$phase", (object?)phaseJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$iid", intentId);
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateCommitIntentStatusAsync(
        string contextKey, string intentId, string status, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE SyncCommitIntents
            SET Status = $status, UpdatedAtUtc = $now
            WHERE ContextKey = $ctx AND IntentId = $iid;
            """;
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$iid", intentId);
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearAcknowledgedIntentsAsync(
        string contextKey, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DELETE FROM SyncCommitIntents
            WHERE ContextKey = $ctx AND DeviceId = $dev AND Status = $acked;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        cmd.Parameters.AddWithValue("$acked", SyncV4IntentStatus.Acked);
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public IContentSnapshotV4StateStore CreateSnapshotStateStore(
        string contextKey, string bindingFingerprint, string keyFingerprint) =>
        new SqliteContentSnapshotV4StateStore(_connectionString, contextKey, bindingFingerprint, keyFingerprint);

    public async Task EnqueuePendingKeyAsync(
        string contextKey,
        string deviceId,
        string objectType,
        string objectId,
        long sourceDeltaSeq,
        string? targetHash,
        bool isTombstone,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = CreateUpsertPendingCommand(connection, tx);
        BindPendingParameters(cmd, contextKey, deviceId, objectType, objectId, sourceDeltaSeq, targetHash, isTombstone);
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordSnapshotUncoveredAsync(
        string contextKey,
        string deviceId,
        IReadOnlyList<SyncV4SnapshotUncoveredRow> upserts,
        IReadOnlyList<(string ObjectType, string ObjectId)> removals,
        CancellationToken cancellationToken = default)
    {
        if (upserts.Count == 0 && removals.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (removals.Count > 0)
        {
            await using var delCmd = connection.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = """
                DELETE FROM SyncSnapshotUncovered
                WHERE ContextKey = $ctx AND DeviceId = $dev AND ObjectType = $t AND ObjectId = $id;
                """;
            delCmd.Parameters.AddWithValue("$ctx", contextKey);
            delCmd.Parameters.AddWithValue("$dev", deviceId);
            var pT = delCmd.Parameters.Add("$t", SqliteType.Text);
            var pId = delCmd.Parameters.Add("$id", SqliteType.Text);
            foreach (var (t, id) in removals)
            {
                pT.Value = t;
                pId.Value = id;
                Interlocked.Increment(ref _queryCount);
                await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (upserts.Count > 0)
        {
            await using var upCmd = connection.CreateCommand();
            upCmd.Transaction = tx;
            upCmd.CommandText = """
                INSERT INTO SyncSnapshotUncovered
                    (ContextKey, DeviceId, ObjectType, ObjectId, SemanticHash, LocJson, UpdatedAtUtc)
                VALUES ($ctx, $dev, $t, $id, $h, $loc, $now)
                ON CONFLICT(ContextKey, DeviceId, ObjectType, ObjectId) DO UPDATE SET
                    SemanticHash = $h,
                    LocJson = $loc,
                    UpdatedAtUtc = $now;
                """;
            upCmd.Parameters.AddWithValue("$ctx", contextKey);
            upCmd.Parameters.AddWithValue("$dev", deviceId);
            var pT = upCmd.Parameters.Add("$t", SqliteType.Text);
            var pId = upCmd.Parameters.Add("$id", SqliteType.Text);
            var pH = upCmd.Parameters.Add("$h", SqliteType.Text);
            var pLoc = upCmd.Parameters.Add("$loc", SqliteType.Text);
            var pNow = upCmd.Parameters.Add("$now", SqliteType.Text);
            foreach (var item in upserts)
            {
                pT.Value = item.ObjectType;
                pId.Value = item.ObjectId;
                pH.Value = item.SemanticHash;
                pLoc.Value = (object?)item.LocJson ?? DBNull.Value;
                pNow.Value = item.UpdatedAtUtc;
                Interlocked.Increment(ref _queryCount);
                await upCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountSnapshotUncoveredAsync(
        string contextKey, string deviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM SyncSnapshotUncovered
            WHERE ContextKey = $ctx AND DeviceId = $dev;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        Interlocked.Increment(ref _queryCount);
        var scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(scalar);
    }

    public async Task<IReadOnlyList<SyncV4SnapshotUncoveredRow>> LoadSnapshotUncoveredAsync(
        string contextKey, string deviceId, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT ContextKey, DeviceId, ObjectType, ObjectId, SemanticHash, LocJson, UpdatedAtUtc
            FROM SyncSnapshotUncovered
            WHERE ContextKey = $ctx AND DeviceId = $dev
            ORDER BY UpdatedAtUtc ASC, ObjectType ASC, ObjectId ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        Interlocked.Increment(ref _queryCount);
        var list = new List<SyncV4SnapshotUncoveredRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new SyncV4SnapshotUncoveredRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6)));
        }

        return list;
    }

    public async Task ClearSnapshotUncoveredAsync(
        string contextKey,
        string deviceId,
        IReadOnlyList<(string ObjectType, string ObjectId, string SemanticHash)> covered,
        CancellationToken cancellationToken = default)
    {
        if (covered.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM SyncSnapshotUncovered
            WHERE ContextKey = $ctx AND DeviceId = $dev
              AND ObjectType = $t AND ObjectId = $id AND SemanticHash = $h;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        var pT = cmd.Parameters.Add("$t", SqliteType.Text);
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pH = cmd.Parameters.Add("$h", SqliteType.Text);
        foreach (var (t, id, h) in covered)
        {
            pT.Value = t;
            pId.Value = id;
            pH.Value = h;
            Interlocked.Increment(ref _queryCount);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class SqliteContentSnapshotV4StateStore(
        string connectionString,
        string contextKey,
        string bindingFingerprint,
        string keyFingerprint)
        : IContentSnapshotV4StateStore
    {
        public ContentSnapshotCoverageStateV4? LoadCoverage(string libraryId, string deviceId)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT SnapGen, HeadRev, HeadSha256, BucketCount, CoveredCount, PackCount
                FROM SyncSnapshotState
                WHERE ContextKey = $ctx AND DeviceId = $dev;
                """;
            cmd.Parameters.AddWithValue("$ctx", contextKey);
            cmd.Parameters.AddWithValue("$dev", deviceId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read() || reader.GetInt32(1) <= 0)
            {
                return null;
            }

            return new ContentSnapshotCoverageStateV4
            {
                BindingFingerprint = bindingFingerprint,
                LibraryId = libraryId,
                DeviceId = deviceId,
                KeyFingerprint = keyFingerprint,
                SnapGeneration = reader.GetInt32(0),
                HeadRevision = reader.GetInt32(1),
                HeadSha256 = reader.IsDBNull(2) ? "" : reader.GetString(2),
                BucketCount = reader.GetInt32(3),
                CoveredCount = reader.GetInt32(4),
                PackCount = reader.GetInt32(5),
            };
        }

        public void SaveCoverage(ContentSnapshotCoverageStateV4 state)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO SyncSnapshotState
                    (ContextKey, DeviceId, SnapGen, HeadRev, HeadSha256, BucketCount, CoveredCount, PackCount, UpdatedAtUtc)
                VALUES ($ctx, $dev, $gen, $rev, $sha, $buckets, $covered, $packs, $now)
                ON CONFLICT(ContextKey, DeviceId) DO UPDATE SET
                    SnapGen = $gen,
                    HeadRev = $rev,
                    HeadSha256 = $sha,
                    BucketCount = $buckets,
                    CoveredCount = $covered,
                    PackCount = $packs,
                    UpdatedAtUtc = $now;
                """;
            cmd.Parameters.AddWithValue("$ctx", contextKey);
            cmd.Parameters.AddWithValue("$dev", state.DeviceId);
            cmd.Parameters.AddWithValue("$gen", state.SnapGeneration);
            cmd.Parameters.AddWithValue("$rev", state.HeadRevision);
            cmd.Parameters.AddWithValue("$sha", state.HeadSha256);
            cmd.Parameters.AddWithValue("$buckets", state.BucketCount);
            cmd.Parameters.AddWithValue("$covered", state.CoveredCount);
            cmd.Parameters.AddWithValue("$packs", state.PackCount);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        public ContentSnapshotCompactionStateV4? LoadCompaction(string libraryId, string deviceId)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT CompactionJson FROM SyncSnapshotState
                WHERE ContextKey = $ctx AND DeviceId = $dev;
                """;
            cmd.Parameters.AddWithValue("$ctx", contextKey);
            cmd.Parameters.AddWithValue("$dev", deviceId);
            var json = cmd.ExecuteScalar() as string;
            return string.IsNullOrEmpty(json)
                ? null
                : ContentSnapshotCompactionStateV4.TryFromUtf8Json(System.Text.Encoding.UTF8.GetBytes(json));
        }

        public void SaveCompaction(ContentSnapshotCompactionStateV4 state)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO SyncSnapshotState
                    (ContextKey, DeviceId, CompactionJson, UpdatedAtUtc)
                VALUES ($ctx, $dev, $json, $now)
                ON CONFLICT(ContextKey, DeviceId) DO UPDATE SET
                    CompactionJson = $json,
                    UpdatedAtUtc = $now;
                """;
            cmd.Parameters.AddWithValue("$ctx", contextKey);
            cmd.Parameters.AddWithValue("$dev", state.DeviceId);
            cmd.Parameters.AddWithValue("$json", System.Text.Encoding.UTF8.GetString(state.ToUtf8Json()));
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        public void ClearCompaction(string libraryId, string deviceId)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                UPDATE SyncSnapshotState
                SET CompactionJson = NULL, UpdatedAtUtc = $now
                WHERE ContextKey = $ctx AND DeviceId = $dev;
                """;
            cmd.Parameters.AddWithValue("$ctx", contextKey);
            cmd.Parameters.AddWithValue("$dev", deviceId);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    // ---- Internal helpers ----

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private async Task UpsertRemoteDeviceObservedAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string contextKey,
        string deviceId,
        long targetRootRev,
        string targetRootSha256,
        long observedDeltaSeq,
        int? baseGenOverride,
        bool retired,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO SyncRemoteDevices
                (ContextKey, DeviceId, ObservedRootRev, ObservedRootSha256, ObservedDeltaSeq,
                 AppliedRootRev, AppliedBaseGen, AppliedDeltaSeq, Retired, UpdatedAtUtc)
            VALUES ($ctx, $dev, $rev, $sha, $seq, 0, COALESCE($baseGen, 0), 0, $retired, $now)
            ON CONFLICT(ContextKey, DeviceId) DO UPDATE SET
                ObservedRootRev = CASE WHEN $rev > SyncRemoteDevices.ObservedRootRev THEN $rev ELSE SyncRemoteDevices.ObservedRootRev END,
                ObservedRootSha256 = CASE WHEN $rev >= SyncRemoteDevices.ObservedRootRev THEN $sha ELSE SyncRemoteDevices.ObservedRootSha256 END,
                ObservedDeltaSeq = CASE WHEN $seq > SyncRemoteDevices.ObservedDeltaSeq THEN $seq ELSE SyncRemoteDevices.ObservedDeltaSeq END,
                AppliedBaseGen = COALESCE($baseGen, SyncRemoteDevices.AppliedBaseGen),
                Retired = $retired,
                UpdatedAtUtc = $now;
            """;
        cmd.Parameters.AddWithValue("$ctx", contextKey);
        cmd.Parameters.AddWithValue("$dev", deviceId);
        cmd.Parameters.AddWithValue("$rev", targetRootRev);
        cmd.Parameters.AddWithValue("$sha", targetRootSha256);
        cmd.Parameters.AddWithValue("$seq", observedDeltaSeq);
        cmd.Parameters.AddWithValue("$baseGen", baseGenOverride.HasValue ? baseGenOverride.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$retired", retired ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        Interlocked.Increment(ref _queryCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static SqliteCommand CreateUpsertCandidateCommand(SqliteConnection connection, SqliteTransaction tx)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO SyncRemoteCandidates
                (ContextKey, DeviceId, ObjectType, ObjectId, BaseGen, SourceDeltaSeq,
                 SemanticHash, ParentHash, PublishSeq, EditHlc, Deleted, IsTombstone,
                 LocJson, PayloadJson, AncJson, ExtJson)
            VALUES ($ctx, $dev, $t, $id, $baseGen, $seq, $h, $p, $pubSeq, $hlc, $del, $tomb, $loc, $pl, $anc, $ext)
            ON CONFLICT(ContextKey, DeviceId, ObjectType, ObjectId) DO UPDATE SET
                BaseGen = $baseGen,
                SourceDeltaSeq = $seq,
                SemanticHash = $h,
                ParentHash = $p,
                PublishSeq = $pubSeq,
                EditHlc = $hlc,
                Deleted = $del,
                IsTombstone = $tomb,
                LocJson = $loc,
                PayloadJson = $pl,
                AncJson = $anc,
                ExtJson = $ext;
            """;
        cmd.Parameters.Add("$ctx", SqliteType.Text);
        cmd.Parameters.Add("$dev", SqliteType.Text);
        cmd.Parameters.Add("$t", SqliteType.Text);
        cmd.Parameters.Add("$id", SqliteType.Text);
        cmd.Parameters.Add("$baseGen", SqliteType.Integer);
        cmd.Parameters.Add("$seq", SqliteType.Integer);
        cmd.Parameters.Add("$h", SqliteType.Text);
        cmd.Parameters.Add("$p", SqliteType.Text);
        cmd.Parameters.Add("$pubSeq", SqliteType.Integer);
        cmd.Parameters.Add("$hlc", SqliteType.Integer);
        cmd.Parameters.Add("$del", SqliteType.Integer);
        cmd.Parameters.Add("$tomb", SqliteType.Integer);
        cmd.Parameters.Add("$loc", SqliteType.Text);
        cmd.Parameters.Add("$pl", SqliteType.Text);
        cmd.Parameters.Add("$anc", SqliteType.Text);
        cmd.Parameters.Add("$ext", SqliteType.Text);
        return cmd;
    }

    private static void BindCandidateParameters(
        SqliteCommand cmd,
        SyncV4CandidateRow c,
        string contextKey,
        string deviceId,
        int baseGen,
        long seq)
    {
        cmd.Parameters["$ctx"].Value = contextKey;
        cmd.Parameters["$dev"].Value = deviceId;
        cmd.Parameters["$t"].Value = c.ObjectType;
        cmd.Parameters["$id"].Value = c.ObjectId;
        cmd.Parameters["$baseGen"].Value = baseGen;
        cmd.Parameters["$seq"].Value = seq;
        cmd.Parameters["$h"].Value = c.SemanticHash;
        cmd.Parameters["$p"].Value = (object?)c.ParentHash ?? DBNull.Value;
        cmd.Parameters["$pubSeq"].Value = c.PublishSeq;
        cmd.Parameters["$hlc"].Value = c.EditHlc;
        cmd.Parameters["$del"].Value = c.Deleted ? 1 : 0;
        cmd.Parameters["$tomb"].Value = c.IsTombstone ? 1 : 0;
        cmd.Parameters["$loc"].Value = (object?)c.LocJson ?? DBNull.Value;
        cmd.Parameters["$pl"].Value = (object?)c.PayloadJson ?? DBNull.Value;
        cmd.Parameters["$anc"].Value = (object?)c.AncJson ?? DBNull.Value;
        cmd.Parameters["$ext"].Value = (object?)c.ExtJson ?? DBNull.Value;
    }

    private static SqliteCommand CreateUpsertPendingCommand(SqliteConnection connection, SqliteTransaction tx)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO SyncPendingApplies
                (ContextKey, DeviceId, ObjectType, ObjectId, SourceDeltaSeq,
                 TargetHash, IsTombstone, Status, RetryCount, LastErrorKind)
            VALUES ($ctx, $dev, $t, $id, $seq, $hash, $tomb, $pending, 0, NULL)
            ON CONFLICT(ContextKey, DeviceId, ObjectType, ObjectId, SourceDeltaSeq) DO UPDATE SET
                TargetHash = $hash,
                IsTombstone = $tomb,
                Status = $pending,
                LastErrorKind = NULL;
            """;
        cmd.Parameters.Add("$ctx", SqliteType.Text);
        cmd.Parameters.Add("$dev", SqliteType.Text);
        cmd.Parameters.Add("$t", SqliteType.Text);
        cmd.Parameters.Add("$id", SqliteType.Text);
        cmd.Parameters.Add("$seq", SqliteType.Integer);
        cmd.Parameters.Add("$hash", SqliteType.Text);
        cmd.Parameters.Add("$tomb", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$pending", SyncV4PendingStatus.Pending);
        return cmd;
    }

    private static void BindPendingParameters(
        SqliteCommand cmd,
        string contextKey,
        string deviceId,
        string objectType,
        string objectId,
        long seq,
        string? targetHash,
        bool isTombstone)
    {
        cmd.Parameters["$ctx"].Value = contextKey;
        cmd.Parameters["$dev"].Value = deviceId;
        cmd.Parameters["$t"].Value = objectType;
        cmd.Parameters["$id"].Value = objectId;
        cmd.Parameters["$seq"].Value = seq;
        cmd.Parameters["$hash"].Value = (object?)targetHash ?? DBNull.Value;
        cmd.Parameters["$tomb"].Value = isTombstone ? 1 : 0;
    }

    private static SyncV4RemoteDeviceState ReadRemoteDevice(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetInt64(2),
        r.IsDBNull(3) ? null : r.GetString(3),
        r.GetInt64(4),
        r.GetInt64(5),
        r.GetInt32(6),
        r.GetInt64(7),
        r.GetInt32(8) != 0,
        r.GetString(9));

    private static SyncV4CandidateRow ReadCandidate(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        r.GetString(3),
        r.GetInt32(4),
        r.GetInt64(5),
        r.GetString(6),
        r.IsDBNull(7) ? null : r.GetString(7),
        r.GetInt64(8),
        r.GetInt64(9),
        r.GetInt32(10) != 0,
        r.GetInt32(11) != 0,
        r.IsDBNull(12) ? null : r.GetString(12),
        r.IsDBNull(13) ? null : r.GetString(13),
        r.IsDBNull(14) ? null : r.GetString(14),
        r.IsDBNull(15) ? null : r.GetString(15),
        r.IsDBNull(16) ? null : r.GetString(16),
        r.IsDBNull(17) ? null : r.GetString(17));

    private static SyncV4CommitIntentRow ReadCommitIntent(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        r.GetInt64(3),
        r.IsDBNull(4) ? null : r.GetString(4),
        r.GetInt64(5),
        r.GetInt64(6),
        r.GetInt32(7),
        r.GetString(8),
        r.IsDBNull(9) ? null : r.GetString(9),
        r.GetString(10),
        r.IsDBNull(11) ? null : r.GetString(11),
        r.IsDBNull(12) ? null : r.GetString(12),
        r.GetString(13),
        r.IsDBNull(14) ? null : r.GetString(14),
        r.GetString(15),
        r.GetString(16),
        r.GetString(17),
        r.FieldCount > 18 && !r.IsDBNull(18) ? r.GetString(18) : null);
}
