using Microsoft.Data.Sqlite;
using System.Text.Json;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed class DataPackagePasswordRequiredException(bool hasPassword, bool wrongPassword = false)
    : InvalidOperationException(hasPassword
        ? "旧附件需要使用现有日记密码加密。"
        : "旧附件需要先设置日记密码。")
{
    public bool HasPassword { get; } = hasPassword;
    public bool WrongPassword { get; } = wrongPassword;
}

public sealed class DataPackageService(StorageOptions storage)
{
    public static FileStream LockInstallation(string directory)
    {
        Directory.CreateDirectory(directory);
        return new FileStream(Path.Combine(directory, "package-session.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>
    /// Acquires the installation lock, retrying briefly on conflict.
    /// Right after an in-place app update the previous process may
    /// still be exiting and holding the lock for a moment; that must
    /// not fail (or blank) the first launch of the new version. A
    /// conflict that outlives the retries is a genuinely running
    /// second instance and surfaces as <see cref="IOException"/> for
    /// the caller to show, never as a silent hang. Blocking: call
    /// from a background thread, not the UI thread.
    /// </summary>
    public static FileStream LockInstallationWithRetry(
        string directory, int maxAttempts = 20, int delayMilliseconds = 250)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return LockInstallation(directory);
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(delayMilliseconds);
            }
        }
    }

    public async Task PrepareStartupAsync(string? migrationPassword = null, CancellationToken cancellationToken = default)
    {
        if (!storage.IsPackage)
        {
            throw new InvalidDataException("请选择 .shiguang 数据包。");
        }

        var installation = GetInstallationId();
        if (File.Exists(storage.DatabasePath))
        {
            PrepareToOpen(storage.DatabasePath, installation, cancellationToken);
            return;
        }

        if (File.Exists(Path.Combine(storage.DataDirectory, StorageOptions.PackageSelectionFileName)))
        {
            throw new FileNotFoundException("当前数据包已移动或无法访问。请选择它的新位置。", storage.DatabasePath);
        }

        Directory.CreateDirectory(storage.DatabaseDirectory);
        var previousDefault = Path.Combine(storage.DataDirectory, StorageOptions.DefaultPackageName);
        if (string.Equals(Path.GetFullPath(storage.DatabasePath),
                Path.GetFullPath(StorageOptions.DefaultPackagePath(storage.DataDirectory)), StringComparison.Ordinal)
            && File.Exists(previousDefault))
        {
            // Recover SQLite and close the connection before renaming the
            // earlier default package. Explicit selections keep their paths.
            PrepareToOpen(previousDefault, installation, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(previousDefault, storage.DatabasePath);
            PrepareToOpen(storage.DatabasePath, installation, cancellationToken);
            return;
        }

        var legacy = Path.Combine(storage.DataDirectory, "shiguang.db");
        var pending = storage.DatabasePath + ".upgrading";
        DeleteStagingFiles(pending);
        try
        {
            // SQLite blocks legacy DB writes during the snapshot and all file reads.
            // The app calls this before constructing any repository or sync worker.
            using var legacyConnection = File.Exists(legacy) ? Open(legacy, SqliteOpenMode.ReadWrite) : null;
            using var legacyGuard = legacyConnection?.BeginTransaction(deferred: false);
            using (var target = Open(pending, SqliteOpenMode.ReadWriteCreate))
            {
                if (legacyConnection is not null)
                {
                    using var source = Open(legacy, SqliteOpenMode.ReadOnly);
                    source.BackupDatabase(target);
                }

                await DatabaseMigrator.EnsureMigratedAsync(target, cancellationToken).ConfigureAwait(false);
                SetSingleFileJournal(target);
                if (legacyConnection is not null)
                {
                    await ImportLegacyFilesAsync(target, pending, migrationPassword, cancellationToken)
                        .ConfigureAwait(false);
                    ImportLegacyLanguage(target);
                    ClearSearchCache(target);
                }

                using var mark = target.CreateCommand();
                mark.CommandText = "INSERT INTO DataPackage (Id, InstallationId) VALUES (1, $installation);";
                mark.Parameters.AddWithValue("$installation", installation);
                mark.ExecuteNonQuery();
                Validate(target, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, storage.DatabasePath);
            // Warm the migrator cache under the final path on this
            // background thread (see PrepareToOpen).
            PrepareToOpen(storage.DatabasePath, installation, cancellationToken);
        }
        finally
        {
            DeleteStagingFiles(pending);
        }
    }

    public void ValidateFile(string path, CancellationToken cancellationToken = default)
    {
        if (!new StorageOptions(path).IsPackage)
        {
            throw new InvalidDataException("请选择 .shiguang 数据包。");
        }

        using var connection = Open(path, SqliteOpenMode.ReadWrite);
        Validate(connection, cancellationToken);
    }

    public void SelectForStartup(string path)
    {
        path = Path.GetFullPath(path);
        PrepareToOpen(path, GetInstallationId(), CancellationToken.None);
        var flag = Path.Combine(storage.DataDirectory, StorageOptions.PackageSelectionFileName);
        WriteAtomic(flag, path);
    }

    public void SaveCopy(string path, CancellationToken cancellationToken = default)
    {
        path = CheckCopyDestination(path);
        var pending = StagingPath(path);
        try
        {
            using (var source = Open(storage.DatabasePath, SqliteOpenMode.ReadOnly))
            using (var target = Open(pending, SqliteOpenMode.ReadWriteCreate))
            {
                source.BackupDatabase(target);
                SetSingleFileJournal(target);
                ClearSearchCache(target);
                Validate(target, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            DeleteStagingFiles(pending);
        }
    }

    public void PublishCopy(string snapshot, string path)
    {
        path = CheckCopyDestination(path);
        var pending = StagingPath(path);
        try
        {
            using (var input = File.OpenRead(snapshot))
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }

            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            DeleteStagingFiles(pending);
        }
    }

    private string CheckCopyDestination(string path)
    {
        path = Path.GetFullPath(path);
        if (!new StorageOptions(path).IsPackage)
        {
            throw new InvalidDataException("副本文件名必须以 .shiguang 结尾。");
        }

        if (string.Equals(Path.GetFullPath(storage.DatabasePath), path,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new IOException("请选择其他文件作为副本。");
        }

        if (File.Exists(path + "-wal") || File.Exists(path + "-journal") || File.Exists(path + "-shm"))
        {
            throw new IOException("副本目标存在 SQLite 恢复文件。请选择其他位置。");
        }

        return path;
    }

    internal static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        SQLitePCL.Batteries_V2.Init();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void PrepareToOpen(string path, string installation, CancellationToken cancellationToken)
    {
        using var connection = Open(path, SqliteOpenMode.ReadWrite);
        // Startup uses LIGHT validation only (2026-12-23 black-screen
        // fix): the full Validate() runs PRAGMA integrity_check plus
        // payload scans over every attachment/book, which on a real
        // single-file package (attachment blobs now live in the DB)
        // takes long enough on a phone that the static preparing
        // text looked like a dead black screen — on EVERY launch.
        // Full validation stays on the explicit paths: opening a
        // user-picked file (ValidateFile) and writing a copy
        // (SaveCopy). SQLite still reports corrupt pages when the
        // data is actually read.
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = command.ExecuteScalar() as long? ?? 0;
        if (version > DatabaseMigrator.CurrentVersion)
        {
            throw new InvalidDataException("数据包版本与当前应用不兼容。");
        }

        // Always ensure migrated HERE, on the background startup
        // thread (2026-12-23 black screen): the first EnsureMigrated
        // of the process runs the safety-net DDL under the migrator
        // gate and populates the migrated cache. If that first call
        // instead happens on the UI thread during shell construction
        // (before the first frame), DDL busy-waiting on the database
        // write lock leaves splash → pure black. An older package
        // also migrates in place here instead of being refused.
        DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken)
            .GetAwaiter().GetResult();

        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND name IN ('DataPackage', 'DiaryEntries');
            """;
        if (!Equals(command.ExecuteScalar(), 2L))
        {
            throw new InvalidDataException("文件不是完整的时光数据包。");
        }

        SetSingleFileJournal(connection);
        command.CommandText = "SELECT InstallationId FROM DataPackage WHERE Id = 1;";
        if (Equals(command.ExecuteScalar(), installation))
        {
            return;
        }

        // Keep object ancestry, conflicts and tombstones. Drop the previous
        // installation's publish cursors and opt-in so existing join UI runs.
        // INSERT … ON CONFLICT also covers a migrated pre-v21 package
        // whose DataPackage row does not exist yet.
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM SyncMeta WHERE Key NOT IN ('lastHlc', 'wrappedKeyGeneration', 'keyMaterialDirty', 'keyMaterialBaseGeneration');
            DELETE FROM VaultSyncKv WHERE Key IN ('enabled', 'deviceId', 'lastPublishedHash', 'lastSyncAtUtc', 'collectionsReady');
            DELETE FROM AccountingKv WHERE Key = 'accounting.deviceId' OR Key LIKE 'accounting.sync.%';
            DELETE FROM AppSettings WHERE Key = 'AppLockBiometricEnabled';
            INSERT INTO DataPackage (Id, InstallationId) VALUES (1, $installation)
            ON CONFLICT(Id) DO UPDATE SET InstallationId = excluded.InstallationId;
            """;
        command.Parameters.AddWithValue("$installation", installation);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void SetSingleFileJournal(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        // Read first (2026-12-23 startup): setting the mode on
        // every launch is a write-side operation; a package
        // already in delete mode — the normal relaunch — must
        // cost one read-only PRAGMA and nothing else.
        command.CommandText = "PRAGMA journal_mode;";
        if (Equals(command.ExecuteScalar(), "delete"))
        {
            return;
        }

        command.CommandText = "PRAGMA journal_mode = DELETE;";
        if (!Equals(command.ExecuteScalar(), "delete"))
        {
            throw new IOException("无法完成 SQLite 恢复并切换到单文件日记模式。");
        }
    }

    private static void ClearSearchCache(SqliteConnection connection)
    {
        // An unlocked session can populate the FTS cache with decrypted text.
        // Rebuild the exported database so removed FTS pages are excluded as well.
        using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE IF EXISTS {DatabaseMigrator.SearchIndexTable}; VACUUM;";
        command.ExecuteNonQuery();
        DatabaseMigrator.RebuildSearchIndexAsync(connection, onlyPlaintext: true, CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    private void ImportLegacyLanguage(SqliteConnection connection)
    {
        var path = Path.Combine(storage.DataDirectory, "language.json");
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var preferences = JsonDocument.Parse(File.ReadAllText(path));
            if (preferences.RootElement.TryGetProperty("LanguageType", out var language)
                && language.ValueKind == JsonValueKind.String && language.GetString() is "zh" or "en")
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT OR IGNORE INTO AppSettings (Key, Value) VALUES ($key, $value);";
                command.Parameters.AddWithValue("$key", SettingKeys.UiLanguage);
                command.Parameters.AddWithValue("$value", language.GetString()!);
                command.ExecuteNonQuery();
            }
        }
        catch (JsonException)
        {
            // A malformed legacy preference falls back to the app default.
        }
    }

    private static void Validate(SqliteConnection connection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        if (!Equals(command.ExecuteScalar(), (long)DatabaseMigrator.CurrentVersion))
        {
            throw new InvalidDataException("数据包版本与当前应用不兼容。");
        }

        command.CommandText = "SELECT COUNT(*) FROM DataPackage WHERE Id = 1;";
        if (!Equals(command.ExecuteScalar(), 1L))
        {
            throw new InvalidDataException("文件不是完整的时光数据包。");
        }

        command.CommandText = "PRAGMA integrity_check;";
        if (!Equals(command.ExecuteScalar(), "ok"))
        {
            throw new InvalidDataException("SQLite 数据包完整性检查失败。");
        }

        command.CommandText = """
            SELECT Id FROM DiaryAttachments WHERE
                LocalPath NOT LIKE ('attachments/' || replace(lower(DiaryEntryId), '-', '') || '/_%')
                OR instr(substr(LocalPath, 46), '/') > 0 OR instr(LocalPath, char(92)) > 0
                OR instr(LocalPath, ':') > 0 OR instr(LocalPath, '/../') > 0
                OR (Payload IS NULL AND RemoteMissing = 0)
                OR (Payload IS NOT NULL AND (EncryptionVersion <= 0 OR WrappedDek IS NULL
                    OR length(WrappedDek) = 0 OR substr(Payload, 1, 5) <> x'5347415454'))
            LIMIT 1;
            """;
        if (command.ExecuteScalar() is string attachmentId)
        {
            throw new InvalidDataException($"数据包附件缺失或损坏（{attachmentId}）。");
        }

        command.CommandText = """
            SELECT Id FROM ReaderBooks b WHERE SourcePayload IS NULL OR length(SourcePayload) <> SourceBytes
                OR ChapterCount <> (SELECT COUNT(*) FROM ReaderChapterIndex c WHERE c.BookId = b.Id AND c.ChapterText IS NOT NULL)
            LIMIT 1;
            """;
        if (command.ExecuteScalar() is string bookId)
        {
            throw new InvalidDataException($"数据包缺少阅读原件或章节（{bookId}）。");
        }
    }

    private async Task ImportLegacyFilesAsync(SqliteConnection target, string pending, string? password,
        CancellationToken cancellationToken)
    {
        var attachments = ReadRows(target, """
            SELECT Id, DiaryEntryId, LocalPath, EncryptionVersion, WrappedDek, ContentHash, SizeBytes
            FROM DiaryAttachments;
            """).Select(row => (Row: row, Path: ResolveLegacyAttachment(
                (string)row[2], Guid.Parse((string)row[1]), (long)row[3] > 0))).ToList();
        var books = ReadRows(target, "SELECT Id, SourceFileName, SourceBytes, Format FROM ReaderBooks;");
        var chapters = ReadRows(target, "SELECT BookId, Ordinal, TextFileName, CharLength FROM ReaderChapterIndex;");
        DiaryEncryptionSession? session = null;
        try
        {
            if (attachments.Any(item => (long)item.Row[3] == 0))
            {
                session = new DiaryEncryptionSession(new SqliteDiaryRepository(new StorageOptions(pending)));
                await session.InitializeAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(password))
                {
                    throw new DataPackagePasswordRequiredException(session.HasEncryption);
                }

                if (!session.HasEncryption)
                {
                    await session.SetupAsync(password, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else if (await session.UnlockAsync(password, cancellationToken).ConfigureAwait(false) != DiaryUnlockResult.Success)
                {
                    throw new DataPackagePasswordRequiredException(hasPassword: true, wrongPassword: true);
                }
            }

            using var transaction = target.BeginTransaction();
            foreach (var (row, path) in attachments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = Guid.Parse((string)row[0]);
                var entryId = Guid.Parse((string)row[1]);
                var version = (long)row[3];
                var name = AttachmentCrypto.LogicalName(Path.GetFileName(path));
                var reference = AttachmentFileReader.Reference(entryId, name) + AttachmentCrypto.EncryptedExtension;
                var wrapped = row[4];
                var hash = row[5];
                var size = row[6];
                byte[] payload;
                if (version > 0)
                {
                    payload = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    using var source = File.OpenRead(path);
                    var encrypted = await AttachmentStorageService.EncryptForPackageAsync(
                        session!, id, entryId, source, null, cancellationToken).ConfigureAwait(false);
                    if (hash is string oldHash && !oldHash.Equals(encrypted.Info.PlaintextSha256Hex, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"旧附件内容与记录不一致（{path}）。");
                    }

                    payload = encrypted.Payload;
                    wrapped = encrypted.WrappedDek;
                    hash = encrypted.Info.PlaintextSha256Hex;
                    size = encrypted.Info.PlaintextLength;
                    version = AttachmentCrypto.CurrentVersion;
                }

                Execute(target, transaction, """
                    UPDATE DiaryAttachments SET LocalPath = $ref, Payload = $bytes, EncryptionVersion = $version,
                        WrappedDek = $dek, ContentHash = $hash, SizeBytes = $size WHERE Id = $id;
                    """, ("$ref", reference), ("$bytes", payload), ("$version", version),
                    ("$dek", wrapped), ("$hash", hash), ("$size", size), ("$id", row[0]));
            }

            foreach (var book in books)
            {
                var path = ReaderLegacyPath((string)book[0], (string)book[1]);
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                if (bytes.LongLength != (long)book[2])
                {
                    throw new InvalidDataException($"旧阅读原件大小与记录不一致（{path}）。");
                }

                var sourceName = (string)book[3] == "txt" ? "source.txt" : "source.epub";
                Execute(target, transaction, "UPDATE ReaderBooks SET SourcePayload = $bytes, SourceFileName = $name WHERE Id = $id;",
                    ("$bytes", bytes), ("$name", sourceName), ("$id", book[0]));
            }

            foreach (var chapter in chapters)
            {
                var path = ReaderLegacyPath((string)chapter[0], (string)chapter[2], chapter: true);
                var body = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                if (body.Length != (long)chapter[3])
                {
                    throw new InvalidDataException($"旧阅读章节大小与记录不一致（{path}）。");
                }

                Execute(target, transaction, "UPDATE ReaderChapterIndex SET ChapterText = $body WHERE BookId = $id AND Ordinal = $ordinal;",
                    ("$body", body), ("$id", chapter[0]), ("$ordinal", chapter[1]));
            }

            transaction.Commit();
        }
        finally
        {
            session?.Lock();
            using var migrationRepositoryConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = pending }.ToString());
            SqliteConnection.ClearPool(migrationRepositoryConnection);
        }
    }

    private string ResolveLegacyAttachment(string oldPath, Guid entryId, bool encrypted)
    {
        var logicalName = AttachmentCrypto.LogicalName(Path.GetFileName(oldPath.Replace('\\', '/')));
        if (logicalName is "" or "." or "..")
        {
            throw new InvalidDataException($"旧附件文件名无效（{oldPath}）。");
        }

        var suffix = encrypted ? AttachmentCrypto.EncryptedExtension : string.Empty;
        var relocated = Path.Combine(storage.DataDirectory, "attachments", entryId.ToString("N"), logicalName + suffix);
        if (File.Exists(relocated))
        {
            return relocated;
        }

        var original = AttachmentCrypto.LogicalName(oldPath) + suffix;
        if (Path.IsPathFullyQualified(original) && File.Exists(original))
        {
            return original;
        }

        if (encrypted && Path.IsPathFullyQualified(oldPath) && File.Exists(oldPath))
        {
            return oldPath;
        }

        throw new FileNotFoundException($"旧附件缺失（{oldPath}）。恢复该文件后可重试。", oldPath);
    }

    private string ReaderLegacyPath(string id, string name, bool chapter = false)
    {
        if (name is "" or "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            throw new InvalidDataException($"旧阅读库文件名无效（{name}）。");
        }

        var book = Path.Combine(storage.DataDirectory, "ReaderBooks", Guid.Parse(id).ToString("N"));
        return Path.Combine(chapter ? Path.Combine(book, "chapters") : book, name);
    }

    private static List<object[]> ReadRows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<object[]>();
        while (reader.Read())
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction,
        string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private string GetInstallationId()
    {
        var directory = Path.Combine(storage.DataDirectory, "no-backup");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "package-installation-id");
        if (File.Exists(path))
        {
            return File.ReadAllText(path);
        }

        var id = Guid.NewGuid().ToString("N");
        WriteAtomic(path, id);
        return id;
    }

    private static void WriteAtomic(string path, string value)
    {
        var pending = StagingPath(path);
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew))
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                writer.Write(value);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static string StagingPath(string path) => path + ".pending-" + Guid.NewGuid().ToString("N");

    private static void DeleteStagingFiles(string path)
    {
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            try
            {
                File.Delete(path + suffix);
            }
            catch (IOException)
            {
                // Keep the original error. Staging files are never selected.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
