using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Versioned SQLite schema migrations, tracked with <c>PRAGMA user_version</c>.
///
/// History:
/// - v1 (implicit, user_version 0 with existing tables): DiaryEntries with
///   only Id/Title/Content/CreatedAt/UpdatedAt, plus DiaryTags,
///   DiaryEntryTags and DiaryAttachments. The original code created these
///   with CREATE TABLE IF NOT EXISTS and never set user_version.
/// - v2 (Phase 0): DiaryEntries gains DiaryDate, BookId, CategoryId, Mood,
///   Weather, IsPinned, IsFavorite, DeletedAt, WordCount; new tables
///   DiaryBooks, DiaryCategories, AppSettings.
/// - v3 (Phase 1): FTS5 full-text index <c>DiaryEntrySearch</c> over entry
///   title, plain-text body, tag names and mood (trigram tokenizer so CJK
///   substring search works), backfilled from all live entries. If the
///   bundled SQLite lacks FTS5 the table is skipped and search falls back
///   to LIKE queries; repositories keep the index in sync afterwards (see
///   <see cref="SearchIndexUpdater"/>).
/// - v4 (password vault MVP): PasswordVaultMeta (single row: KDF
///   parameters, wrapped vault key, verification blob) and
///   PasswordEntries (opaque AES-256-GCM cipher blobs only — no plaintext
///   content columns, and these tables are never added to the FTS index).
/// - v5 (SSH MVP B1): PasswordEntries gains an EntryType discriminator
///   column (structural bookkeeping only — 'login' for every pre-v5 row;
///   all content still lives inside the cipher blob), and the plaintext
///   SshKnownHosts table appears (host:port primary key, key type,
///   SHA256 fingerprint, first/last seen) for TOFU host-key trust. Host
///   keys are public information, so this table is deliberately NOT part
///   of the vault; it holds no user credentials.
/// - v6 (novel reader B1): the reader's four tables — ReaderBooks
///   (imported novels + the pipeline products stored with them),
///   ReaderChapterIndex (per-chapter title/length/image accounting;
///   chapter texts live in files, not in the database),
///   ReaderProgress and ReaderBookmarks (anchors in the redundant
///   title + excerpt + pipeline-version form). The reader domain is
///   fully separate from the diary/vault/SSH tables and is never
///   added to the FTS index.
/// - v7 (novel reader B4): ReaderExcerpts — saved text excerpts
///   （书摘）: book id, chapter index, start/end character offsets in
///   the same anchor system as progress/bookmarks, a verbatim
///   snapshot of the selected text, a reserved nullable Note column
///   (no note UI yet), the pipeline version and the creation time.
///   Deleted with their book, like bookmarks (v8 reverses this).
/// - v8 (excerpt-diary batch): ReaderExcerpts gains BookTitle (a
///   snapshot of the book's title, backfilled from ReaderBooks for
///   rows whose book still exists) and NoteUpdatedAt (when the
///   excerpt's note was last edited). The batch shows excerpts in
///   the diary stream with user annotations, and — by the user's
///   ruling — excerpts now OUTLIVE their book: deleting a book keeps
///   its excerpts as orphans whose jump-to-source is disabled, so
///   the stored title snapshot is what an orphan displays.
/// - v9 (word-count fix): no schema change — every DiaryEntries.WordCount
///   is recomputed with the corrected WordCounter rule (per-character
///   counting for Han text). Values stored by the old whitespace-run
///   rule understated Chinese entries (a whole sentence counted 1), so
///   statistics totals were wrong for existing rows until re-saved.
/// - v10 (Phase 2 package B): DiaryTemplates — the template library.
///   Built-in rows are seeded by the template service on first use
///   (deterministic ids), user rows are created by "save as template";
///   IsDefault marks the single template the plain new-entry action
///   applies. Templates are never part of the FTS index.
/// - v11 (Phase 2 package D): DiaryEntries gains EditorMode (0 =
///   rich text, 1 = Markdown), remembered per entry. Every existing
///   row is rich text by construction, so the column default of 0 is
///   the backfill.
/// - v12 (Phase 2 package C): DiaryAttachments gains Kind
///   (image / file / audio, derived from ContentType) and SizeBytes,
///   so generic files can share the image table. SizeBytes is
///   backfilled from the files on disk where they still exist and
///   stays NULL where they do not.
/// - v13 (Phase 3 B2, content encryption): DiaryEntries gains
///   Encryption (0 = plaintext, 1 = AES-256-GCM envelope in the
///   Content column itself) and the single-row DiaryEncryptionMeta
///   table appears (frozen definition: DiaryEncryptionMetaRecord
///   .CreateTableSql). The migration ONLY adds the column and the
///   table — it never encrypts data (the batch job is an application
///   -layer job, plan §五.1 / M8); existing rows keep Encryption = 0
///   and the meta table starts empty (the row is created when the
///   diary password is set, B3). Fresh databases get the Encryption
///   column in CreateV2SchemaAsync directly, so new and migrated
///   schemas agree.
/// - v14 (WebDAV sync B2, plan §五 B2 / M11): sync bookkeeping only —
///   SyncState / SyncTombstones / SyncConflicts / SyncMeta tables plus
///   the nullable DiaryAttachments.ContentHash column and its index.
///   Add-only: no existing table or column is altered, no hash is
///   computed inside the migration (the lazy baseline at first sync
///   enable does that, in batches), and an older build opening a v14
///   database simply ignores the new tables (the sync engine's
///   reconciliation scan catches whatever it wrote).
/// - v15 (WebDAV sync B3): SyncConflicts gains LoserTitle /
///   LoserPayload so the adjudication list renders the loser
///   title offline and small-object losers stay restorable.
///   Add-only nullable columns.
/// - v16 (vault WebDAV sync P1): VaultSyncEntryState /
///   VaultSyncConflicts / VaultSyncKv — version metadata and
///   conflict copies for the snapshot-shard merge. Holds inner
///   ciphertext only, same class as PasswordEntries; add-only.
/// - v17 (Markdown-unique format): EntrySnapshots — local-only
///   entry history (pre-conversion / pre-restore), Diary Key
///   envelope payload, never synced; add-only.
/// - v18 (accounting MVP): AccountingRecords envelope table +
///   AccountingKv — whole-payload AES-256-GCM ciphertext only
///   (HKDF from the Diary Key), plaintext columns are sync
///   bookkeeping alone; add-only, never FTS-indexed.
/// - v19 (attachment encryption stage 1): DiaryAttachments gains
///   EncryptionVersion (0 = plaintext file, 1 = SGATT ciphertext)
///   and WrappedDek (per-attachment DEK wrapped under the
///   Diary-Key-derived attachment key). Add-only; existing rows
///   stay version 0 until the background migration encrypts them
///   after unlock — the schema step itself touches no files.
/// - v20 (attachment encryption stage 2): DiaryAttachments gains
///   SyncObjectId / SyncObjectHash — the random server object id
///   the ciphertext syncs under and the plaintext hash it was
///   minted for. Add-only nullable; minted lazily at sync prepare.
/// - v21: data-package aux columns/tables (attachment payloads,
///   reader chapter text, DataPackage installation id).
/// - v22 (directories + AI access): DiaryDirectories (user
///   directories, the AI authorization unit; name is plaintext
///   metadata disclosed like titles) + DiaryEntries.DirectoryId /
///   Source, backfilled to the fixed-id life-diary directory so two
///   devices migrating concurrently converge on one logical
///   directory. Plus the local-only AI access tables (AiClients /
///   AiDirectoryPermissions / AiAuditLog / AiIdempotency /
///   AiAccessMeta) which never enter WebDAV sync.
/// - v23 (nested directories): DiaryDirectories gains ParentId
///   (TEXT NULL, null = top level, max depth 3 enforced above the
///   schema). Existing rows read as top level; the life diary
///   stays parentless. Add-only.
///
/// Rules: migrations run in place, never drop or recreate user tables, and
/// are idempotent (column existence is checked before ALTER TABLE) so a
/// half-migrated database can be migrated again safely.
///
/// Adding a schema version: write the step method and append ONE entry to
/// <see cref="Steps"/> — the dispatch loop and <see cref="CurrentVersion"/>
/// pick it up automatically; never edit the dispatch itself.
/// </summary>
internal static class DatabaseMigrator
{
    /// <summary>Name of the FTS5 virtual table created by the v3 migration.</summary>
    public const string SearchIndexTable = "DiaryEntrySearch";

    /// <summary>
    /// One migration step: brings a database from any older version to
    /// <paramref name="TargetVersion"/>. Steps run in ascending order and
    /// only when the database is below their target.
    /// </summary>
    private sealed record MigrationStep(int TargetVersion, Func<SqliteConnection, CancellationToken, Task> ApplyAsync);

    /// <summary>The migration registry, in ascending target-version order.</summary>
    private static readonly MigrationStep[] Steps =
    [
        new(2, MigrateToVersion2Async),
        new(3, MigrateToV3Async),
        new(4, MigrateToV4Async),
        new(5, MigrateToV5Async),
        new(6, MigrateToV6Async),
        new(7, MigrateToV7Async),
        new(8, MigrateToV8Async),
        new(9, MigrateToV9Async),
        new(10, MigrateToV10Async),
        new(11, MigrateToV11Async),
        new(12, MigrateToV12Async),
        new(13, MigrateToV13Async),
        new(14, MigrateToV14Async),
        new(15, MigrateToV15Async),
        new(16, MigrateToV16Async),
        new(17, MigrateToV17Async),
        new(18, MigrateToV18Async),
        new(19, MigrateToV19Async),
        new(20, MigrateToV20Async),
        new(21, MigrateToV21Async),
        new(22, MigrateToV22Async),
        new(23, MigrateToV23Async),
    ];

    private static async Task MigrateToV22Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureDirectoryObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task MigrateToV23Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // EnsureDirectoryObjectsAsync carries the ParentId column
        // for both shapes: fresh tables are created with it, a v22
        // table gains it via the idempotent column check.
        await EnsureDirectoryObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v22 objects plus the v23 ParentId column, idempotent so the
    /// safety net can re-run it.
    /// The life-diary directory is inserted under its FIXED id:
    /// concurrent migration on two devices creates the same logical
    /// row, and sync converges instead of splitting entries between
    /// two same-named directories.
    /// </summary>
    internal static async Task EnsureDirectoryObjectsAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS DiaryDirectories (
                Id TEXT NOT NULL PRIMARY KEY,
                ParentId TEXT NULL,
                Name TEXT NOT NULL,
                Kind INTEGER NOT NULL DEFAULT 1,
                SortOrder INTEGER NOT NULL DEFAULT 0,
                IsDefault INTEGER NOT NULL DEFAULT 0,
                Purpose TEXT NULL,
                Icon TEXT NULL,
                Color TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                DeletedAt TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS AiClients (
                Id TEXT NOT NULL PRIMARY KEY,
                DisplayName TEXT NOT NULL,
                ProviderName TEXT NULL,
                TokenHash TEXT NOT NULL,
                TokenPrefix TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                ExpiresAt TEXT NULL,
                LastUsedAt TEXT NULL,
                RevokedAt TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS AiDirectoryPermissions (
                DirectoryId TEXT NOT NULL,
                ClientId TEXT NOT NULL,
                Level INTEGER NOT NULL DEFAULT 0,
                UpdatedAt TEXT NOT NULL,
                PRIMARY KEY (DirectoryId, ClientId)
            );
            CREATE TABLE IF NOT EXISTS AiAuditLog (
                Id TEXT NOT NULL PRIMARY KEY,
                ClientId TEXT NOT NULL,
                Tool TEXT NOT NULL,
                DirectoryId TEXT NULL,
                EntryId TEXT NULL,
                Action TEXT NOT NULL,
                Detail TEXT NULL,
                Result TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_AiAuditLog_CreatedAt ON AiAuditLog (CreatedAt DESC);
            CREATE TABLE IF NOT EXISTS AiIdempotency (
                ClientId TEXT NOT NULL,
                IdempotencyKey TEXT NOT NULL,
                EntryId TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                PRIMARY KEY (ClientId, IdempotencyKey)
            );
            CREATE TABLE IF NOT EXISTS AiAccessMeta (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NULL
            );
            """, cancellationToken).ConfigureAwait(false);

        // v23: a v22 DiaryDirectories table gains ParentId here
        // (existing rows stay NULL = top level); a fresh table was
        // created with the column above. Idempotent either way.
        var directoryColumns = await GetColumnNamesAsync(
            connection, "DiaryDirectories", cancellationToken).ConfigureAwait(false);
        if (!directoryColumns.Contains("ParentId"))
        {
            await ExecuteAsync(connection,
                "ALTER TABLE DiaryDirectories ADD COLUMN ParentId TEXT NULL;",
                cancellationToken).ConfigureAwait(false);
        }

        if (await TableExistsAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false))
        {
            var columns = await GetColumnNamesAsync(connection, "DiaryEntries", cancellationToken)
                .ConfigureAwait(false);
            if (!columns.Contains("DirectoryId"))
            {
                await ExecuteAsync(connection,
                    "ALTER TABLE DiaryEntries ADD COLUMN DirectoryId TEXT NULL;",
                    cancellationToken).ConfigureAwait(false);
            }

            if (!columns.Contains("Source"))
            {
                await ExecuteAsync(connection,
                    "ALTER TABLE DiaryEntries ADD COLUMN Source TEXT NOT NULL DEFAULT 'user';",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                INSERT OR IGNORE INTO DiaryDirectories
                    (Id, Name, Kind, SortOrder, IsDefault, CreatedAt, UpdatedAt)
                VALUES ($id, $name, 0, 0, 1, $now, $now);
                """;
            insert.Parameters.AddWithValue("$id",
                Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryId.ToString());
            insert.Parameters.AddWithValue("$name",
                Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryName);
            insert.Parameters.AddWithValue("$now", now);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (await TableExistsAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false))
        {
            await using var backfill = connection.CreateCommand();
            backfill.CommandText = """
                UPDATE DiaryEntries SET DirectoryId = $id
                WHERE DirectoryId IS NULL OR DirectoryId = '';
                CREATE INDEX IF NOT EXISTS IX_DiaryEntries_DirectoryId
                    ON DiaryEntries (DirectoryId, DiaryDate DESC);
                """;
            backfill.Parameters.AddWithValue("$id",
                Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryId.ToString());
            await backfill.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task MigrateToV21Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await CreateAuxTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureAttachmentColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureAttachmentEncryptionColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureAttachmentSyncObjectColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
        await CreateReaderTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        foreach (var (table, column, definition) in new (string, string, string)[]
        {
            ("DiaryAttachments", "Payload", "BLOB"),
            ("DiaryAttachments", "RemoteMissing", "INTEGER NOT NULL DEFAULT 0"),
            ("ReaderBooks", "SourcePayload", "BLOB"),
            ("ReaderChapterIndex", "ChapterText", "TEXT"),
        })
        {
            var columns = await GetColumnNamesAsync(connection, table, cancellationToken).ConfigureAwait(false);
            if (!columns.Contains(column))
            {
                await ExecuteAsync(connection, $"ALTER TABLE {table} ADD COLUMN {column} {definition};",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        await ExecuteAsync(connection, """
            CREATE INDEX IF NOT EXISTS IX_DiaryAttachments_LocalPath ON DiaryAttachments(LocalPath);
            CREATE TABLE IF NOT EXISTS DataPackage (Id INTEGER PRIMARY KEY CHECK (Id = 1), InstallationId TEXT NOT NULL);
            """, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The schema version a fully migrated database carries.</summary>
    public static int CurrentVersion => Steps[^1].TargetVersion;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    // Process-wide "already migrated" cache (2026-12-23 exit
    // freeze): every repository call opens a connection and used
    // to queue on the global gate + re-run a dozen safety-net
    // DDL groups, so one accounting sync merge (an upsert per
    // record) spent seconds here alone. Once a database file is
    // fully ensured in this process, later opens skip the gate
    // and the DDL, keeping only one cheap PRAGMA user_version
    // read as the guard: a deleted-and-recreated database at
    // the same path (factory reset, tests rebuilding a path, a
    // restored older copy) reports a lower user_version and is
    // migrated again, so the cache can never skip a real
    // migration. The first open in the process always runs the
    // full safety net, which is where a same-version database
    // missing aux tables gets repaired. In-memory databases are
    // never cached (each connection is its own database).
    private static readonly ConcurrentDictionary<string, byte> MigratedFiles = new(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

    /// <summary>
    /// Drops the migrated-cache entry for one database (or all),
    /// forcing the next open to re-run the full schema check.
    /// For paths that replace a database file in place.
    /// </summary>
    public static void InvalidateMigratedCache(string? databasePath = null)
    {
        if (databasePath is null)
        {
            MigratedFiles.Clear();
        }
        else
        {
            MigratedFiles.TryRemove(Path.GetFullPath(databasePath), out _);
        }
    }

    private static string? CachePath(SqliteConnection connection)
    {
        var dataSource = connection.DataSource;
        return string.IsNullOrWhiteSpace(dataSource)
               || dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
               || dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            ? null
            : Path.GetFullPath(dataSource);
    }

    private static async Task<bool> IsCachedCurrentAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (CachePath(connection) is not { } path || !MigratedFiles.ContainsKey(path))
        {
            return false;
        }

        return await GetUserVersionAsync(connection, cancellationToken).ConfigureAwait(false)
               >= CurrentVersion;
    }

    // Every table a fully migrated package carries. One
    // read-only count over sqlite_master decides the startup
    // fast path; keep in step with the CREATE TABLE statements
    // in this file (a missing name only costs the safety net,
    // never correctness).
    private static readonly string[] ExpectedTables =
    [
        "AccountingKv", "AccountingRecords", "AiAccessMeta", "AiAuditLog",
        "AiClients", "AiDirectoryPermissions", "AiIdempotency",
        "AppSettings", "DataPackage",
        "DiaryAttachments", "DiaryBooks", "DiaryCategories", "DiaryDirectories", "DiaryEntries",
        "DiaryEntryTags", "DiaryTags", "DiaryTemplates", "EntrySnapshots",
        "PasswordEntries", "PasswordVaultMeta", "ReaderBookmarks", "ReaderBooks",
        "ReaderChapterIndex", "ReaderExcerpts", "ReaderProgress", "SshKnownHosts",
        "SyncConflicts", "SyncMeta", "SyncState", "SyncTombstones",
        "VaultSyncConflicts", "VaultSyncEntryState", "VaultSyncKv", SearchIndexTable,
    ];

    private static async Task<bool> SchemaLooksCompleteAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT COUNT(*) FROM sqlite_master WHERE type IN ('table') AND name IN ({string.Join(",", ExpectedTables.Select((_, i) => $"$t{i}"))});";
        for (var i = 0; i < ExpectedTables.Length; i++)
        {
            command.Parameters.AddWithValue($"$t{i}", ExpectedTables[i]);
        }

        var count = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (count is not long value || value < ExpectedTables.Length)
        {
            return false;
        }

        // v23 column check: a database stamped current but missing
        // ParentId (half-migrated) must fall into the safety net,
        // whose EnsureDirectoryObjectsAsync adds the column.
        var directoryColumns = await GetColumnNamesAsync(
            connection, "DiaryDirectories", cancellationToken).ConfigureAwait(false);
        return directoryColumns.Contains("ParentId");
    }

    /// <summary>Ensures the database behind an open connection is at <see cref="CurrentVersion"/>.</summary>
    public static async Task EnsureMigratedAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        if (await IsCachedCurrentAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another caller may have migrated while we queued.
            if (await IsCachedCurrentAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var version = await GetUserVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            if (version >= CurrentVersion && await SchemaLooksCompleteAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                // Fast path (2026-12-23 startup): a current-version
                // package whose tables are all present needs no
                // repair. The safety-net DDL below used to run on
                // the first open of EVERY process — 16 DDL groups,
                // each a write transaction with fsync in
                // single-file journal mode — which made every
                // relaunch pay seconds behind a preparing
                // progress bar. One read-only sqlite_master count
                // replaces it; the full safety net still runs
                // when a table is actually missing.
            }
            else if (version >= CurrentVersion)
            {
                // Cheap safety net: aux tables added in v2 (or the FTS index
                // from v3) might be missing if the database was created by an
                // early build of the same schema version.
                await CreateAuxTablesAsync(connection, cancellationToken).ConfigureAwait(false);
                await CreateSearchIndexTableAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureV5ObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
                await CreateReaderTablesAsync(connection, cancellationToken).ConfigureAwait(false);
                await CreateReaderExcerptTableAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureV8ObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
                await CreateTemplateTableAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureEntryEditorModeColumnAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureAttachmentColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureDiaryEncryptionObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureSyncObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureVaultSyncObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureEntrySnapshotObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureAccountingObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureAttachmentEncryptionColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureAttachmentSyncObjectColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
                await EnsureDirectoryObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                foreach (var step in Steps)
                {
                    if (step.TargetVersion > version)
                    {
                        await step.ApplyAsync(connection, cancellationToken).ConfigureAwait(false);
                    }
                }

                await ExecuteAsync(connection, $"PRAGMA user_version = {CurrentVersion};", cancellationToken).ConfigureAwait(false);
            }

            if (CachePath(connection) is { } migratedPath)
            {
                MigratedFiles[migratedPath] = 0;
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// v2 step: a database that already has a DiaryEntries table is upgraded
    /// in place; a brand-new database gets the v2 schema created directly.
    /// </summary>
    private static async Task MigrateToVersion2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (await TableExistsAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false))
        {
            await MigrateToV2Async(connection, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await CreateV2SchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Convenience overload that opens (and migrates) a database file.</summary>
    public static async Task EnsureMigratedAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the id of the first diary book, creating the default book when
    /// the DiaryBooks table is empty. Used by the v1→v2 backfill and by the
    /// repository when saving an entry that has no book yet.
    /// </summary>
    public static async Task<string> GetOrCreateDefaultBookIdAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Id FROM DiaryBooks ORDER BY CreatedAt ASC LIMIT 1;";
            var existing = await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (existing is string id && !string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
        }

        var bookId = Guid.NewGuid().ToString();
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO DiaryBooks (Id, Name, CreatedAt)
            VALUES ($id, $name, $createdAt);
            """;
        insert.Parameters.AddWithValue("$id", bookId);
        insert.Parameters.AddWithValue("$name", "My Diary");
        insert.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return bookId;
    }

    private static async Task CreateV2SchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS DiaryBooks (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS DiaryEntries (
                Id TEXT NOT NULL PRIMARY KEY,
                Title TEXT NOT NULL,
                Content TEXT NOT NULL,
                DiaryDate TEXT NOT NULL,
                BookId TEXT NOT NULL,
                CategoryId TEXT NULL,
                Mood TEXT NULL,
                Weather TEXT NULL,
                IsPinned INTEGER NOT NULL DEFAULT 0,
                IsFavorite INTEGER NOT NULL DEFAULT 0,
                DeletedAt TEXT NULL,
                WordCount INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                Encryption INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS IX_DiaryEntries_DiaryDate ON DiaryEntries (DiaryDate);
            """, cancellationToken).ConfigureAwait(false);

        await CreateAuxTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        _ = await GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task MigrateToV2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS DiaryBooks (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);

        var defaultBookId = await GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);

        var columns = await GetColumnNamesAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false);
        var additions = new (string Name, string Definition)[]
        {
            ("DiaryDate", "TEXT NULL"),
            ("BookId", "TEXT NULL"),
            ("CategoryId", "TEXT NULL"),
            ("Mood", "TEXT NULL"),
            ("Weather", "TEXT NULL"),
            ("IsPinned", "INTEGER NOT NULL DEFAULT 0"),
            ("IsFavorite", "INTEGER NOT NULL DEFAULT 0"),
            ("DeletedAt", "TEXT NULL"),
            ("WordCount", "INTEGER NOT NULL DEFAULT 0")
        };

        foreach (var (name, definition) in additions)
        {
            if (!columns.Contains(name))
            {
                await ExecuteAsync(connection, $"ALTER TABLE DiaryEntries ADD COLUMN {name} {definition};", cancellationToken).ConfigureAwait(false);
            }
        }

        // Backfill DiaryDate from the entry's CreatedAt as stored (its local
        // date in its own offset — the same rule the old ListByDateAsync used
        // with substr(CreatedAt, 1, 10)).
        await ExecuteAsync(connection, """
            UPDATE DiaryEntries
            SET DiaryDate = substr(CreatedAt, 1, 10)
            WHERE DiaryDate IS NULL OR DiaryDate = '';
            """, cancellationToken).ConfigureAwait(false);

        await using (var updateBook = connection.CreateCommand())
        {
            updateBook.CommandText = """
                UPDATE DiaryEntries
                SET BookId = $bookId
                WHERE BookId IS NULL OR BookId = '';
                """;
            updateBook.Parameters.AddWithValue("$bookId", defaultBookId);
            await updateBook.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await BackfillWordCountsAsync(connection, cancellationToken).ConfigureAwait(false);

        await ExecuteAsync(connection, """
            CREATE INDEX IF NOT EXISTS IX_DiaryEntries_DiaryDate ON DiaryEntries (DiaryDate);
            """, cancellationToken).ConfigureAwait(false);

        await CreateAuxTablesAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateAuxTablesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS DiaryTags (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL UNIQUE
            );

            CREATE TABLE IF NOT EXISTS DiaryEntryTags (
                EntryId TEXT NOT NULL,
                TagId TEXT NOT NULL,
                PRIMARY KEY (EntryId, TagId)
            );

            CREATE TABLE IF NOT EXISTS DiaryAttachments (
                Id TEXT NOT NULL PRIMARY KEY,
                DiaryEntryId TEXT NOT NULL,
                FileName TEXT NOT NULL,
                LocalPath TEXT NOT NULL,
                ContentType TEXT NOT NULL,
                Kind TEXT NOT NULL DEFAULT 'image',
                SizeBytes INTEGER NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS DiaryCategories (
                Id TEXT NOT NULL PRIMARY KEY,
                BookId TEXT NOT NULL,
                Name TEXT NOT NULL,
                SortOrder INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS AppSettings (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v3: creates the FTS5 search index and backfills it from all live
    /// entries. Idempotent: the backfill rewrites the whole index, so a
    /// half-finished v3 migration can simply run again.
    /// </summary>
    private static Task MigrateToV3Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        RebuildSearchIndexAsync(connection, onlyPlaintext: false, cancellationToken);

    internal static async Task RebuildSearchIndexAsync(SqliteConnection connection, bool onlyPlaintext,
        CancellationToken cancellationToken)
    {
        if (!await CreateSearchIndexTableAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            // FTS5 is not compiled into this SQLite build; search falls back
            // to LIKE queries (see SqliteDiarySearchService).
            return;
        }

        await ExecuteAsync(connection, $"DELETE FROM {SearchIndexTable};", cancellationToken).ConfigureAwait(false);

        var tagNamesByEntry = new Dictionary<string, List<string>>();
        await using (var tagCommand = connection.CreateCommand())
        {
            tagCommand.CommandText = """
                SELECT et.EntryId, t.Name
                FROM DiaryEntryTags et
                JOIN DiaryTags t ON t.Id = et.TagId
                ORDER BY t.Name;
                """;
            await using var tagReader = await tagCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await tagReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var entryId = tagReader.GetString(0);
                if (!tagNamesByEntry.TryGetValue(entryId, out var names))
                {
                    names = [];
                    tagNamesByEntry[entryId] = names;
                }

                names.Add(tagReader.GetString(1));
            }
        }

        var entries = new List<(string Id, string Title, string Content, string? Mood)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = onlyPlaintext
                ? "SELECT Id, Title, Content, Mood FROM DiaryEntries WHERE DeletedAt IS NULL AND Encryption = 0;"
                : "SELECT Id, Title, Content, Mood FROM DiaryEntries WHERE DeletedAt IS NULL;";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
            }
        }

        foreach (var (id, title, content, mood) in entries)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = $"""
                INSERT INTO {SearchIndexTable} (EntryId, Title, ContentText, TagNames, Mood)
                VALUES ($entryId, $title, $contentText, $tagNames, $mood);
                """;
            insert.Parameters.AddWithValue("$entryId", id);
            insert.Parameters.AddWithValue("$title", title);
            insert.Parameters.AddWithValue("$contentText", TextStatistics.ToPlainText(content));
            insert.Parameters.AddWithValue("$tagNames", tagNamesByEntry.TryGetValue(id, out var names) ? string.Join(" ", names) : string.Empty);
            insert.Parameters.AddWithValue("$mood", mood ?? string.Empty);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// v4: the password vault tables. PasswordEntries deliberately has no
    /// plaintext content columns — every entry field lives inside the
    /// cipher blob, so the schema itself cannot leak metadata.
    /// </summary>
    private static async Task MigrateToV4Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS PasswordVaultMeta (
                Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
                FormatVersion INTEGER NOT NULL,
                KdfParameters TEXT NOT NULL,
                WrappedVaultKey BLOB NOT NULL,
                VerificationBlob BLOB NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS PasswordEntries (
                Id TEXT NOT NULL PRIMARY KEY,
                CipherBlob BLOB NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                DeletedAt TEXT NULL
            );
            """, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v5 step (SSH MVP B1): the entry-type discriminator on
    /// PasswordEntries plus the SshKnownHosts trust table. Both halves
    /// live in <see cref="EnsureV5ObjectsAsync"/> so the step and the
    /// already-current safety net share one idempotent implementation.
    /// </summary>
    private static async Task MigrateToV5Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureV5ObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v6 step (novel reader B1): the reader's four tables. Like the v5
    /// step, the DDL lives in one idempotent helper shared with the
    /// already-current safety net.
    /// </summary>
    private static async Task MigrateToV6Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await CreateReaderTablesAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v7 step (novel reader B4): the excerpts table. Like the v6
    /// step, the DDL lives in one idempotent helper shared with the
    /// already-current safety net.
    /// </summary>
    private static async Task MigrateToV7Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await CreateReaderExcerptTableAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v8 step (excerpt-diary batch): the excerpt table's BookTitle
    /// snapshot + NoteUpdatedAt columns and the BookTitle backfill.
    /// Like the v5 step, the work lives in <see cref="EnsureV8ObjectsAsync"/>
    /// so the step and the already-current safety net share one
    /// idempotent implementation.
    /// </summary>
    private static async Task MigrateToV8Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureV8ObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task MigrateToV9Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await RecomputeWordCountsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v10 step (Phase 2 package B): the template library table. The DDL
    /// lives in <see cref="CreateTemplateTableAsync"/> so the step and
    /// the already-current safety net share one idempotent
    /// implementation.
    /// </summary>
    private static async Task MigrateToV10Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await CreateTemplateTableAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v11 step (Phase 2 package D): the per-entry editor-mode column.
    /// Like the v8 step, the work lives in
    /// <see cref="EnsureEntryEditorModeColumnAsync"/> so the step and
    /// the already-current safety net share one idempotent
    /// implementation.
    /// </summary>
    private static async Task MigrateToV11Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureEntryEditorModeColumnAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureEntryEditorModeColumnAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // The column only exists once the base DiaryEntries table does
        // (a database below v2 reaches v11 through the earlier steps
        // first, so this is a guard, not the normal path).
        if (!await TableExistsAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var columns = await GetColumnNamesAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false);
        if (!columns.Contains("EditorMode"))
        {
            // DEFAULT 0 backfills every existing row: pre-v11 entries
            // are all rich text, which is value 0.
            await ExecuteAsync(connection, """
                ALTER TABLE DiaryEntries ADD COLUMN EditorMode INTEGER NOT NULL DEFAULT 0;
                """, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// v12 step (Phase 2 package C): the attachment kind/size columns.
    /// Like the v11 step, the work lives in
    /// <see cref="EnsureAttachmentColumnsAsync"/> so the step and the
    /// already-current safety net share one idempotent implementation.
    /// </summary>
    private static async Task MigrateToV12Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureAttachmentColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v13 step (Phase 3 B2): the encryption marker column and the
    /// key-material table. Like the v11 step, the work lives in
    /// <see cref="EnsureDiaryEncryptionObjectsAsync"/> so the step and
    /// the already-current safety net share one idempotent
    /// implementation. Column + table only — no data is encrypted here
    /// (plan §五.1 / M8); existing rows default to Encryption = 0.
    /// </summary>
    private static async Task MigrateToV13Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureDiaryEncryptionObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v14 step (WebDAV sync B2, plan M11): sync tables + the
    /// attachment content-hash column. The DDL lives in
    /// <see cref="EnsureSyncObjectsAsync"/> so the step and the
    /// already-current safety net share one idempotent
    /// implementation. Add-only — nothing existing is altered,
    /// and no semantic/content hash is computed here (lazy
    /// baseline, plan §五 B2).
    /// </summary>
    private static async Task MigrateToV14Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureSyncObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v15 step (WebDAV sync B3): conflict loser title/payload
    /// columns; DDL shared with the safety net via
    /// <see cref="EnsureSyncObjectsAsync"/>.
    /// </summary>
    private static async Task MigrateToV15Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureSyncObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v16 step (vault WebDAV sync P1): vault-sync bookkeeping
    /// tables; DDL shared with the safety net via
    /// <see cref="EnsureVaultSyncObjectsAsync"/>.
    /// </summary>
    private static async Task MigrateToV16Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureVaultSyncObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v17 step (Markdown-unique format): the local-only entry
    /// history table; DDL shared with the safety net via
    /// <see cref="EnsureEntrySnapshotObjectsAsync"/>.
    /// </summary>
    private static async Task MigrateToV17Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureEntrySnapshotObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v18 step (accounting MVP): envelope + kv tables; DDL shared
    /// with the safety net via <see cref="EnsureAccountingObjectsAsync"/>.
    /// </summary>
    private static async Task MigrateToV18Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureAccountingObjectsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v19 step (attachment encryption stage 1): metadata columns
    /// only; DDL shared with the safety net via
    /// <see cref="EnsureAttachmentEncryptionColumnsAsync"/>.
    /// </summary>
    private static async Task MigrateToV19Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureAttachmentEncryptionColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// v20 step (attachment encryption stage 2): sync object id
    /// columns only; DDL shared with the safety net via
    /// <see cref="EnsureAttachmentSyncObjectColumnsAsync"/>.
    /// </summary>
    private static async Task MigrateToV20Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureAttachmentSyncObjectColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureAttachmentSyncObjectColumnsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, "DiaryAttachments", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var columns = await GetColumnNamesAsync(connection, "DiaryAttachments", cancellationToken).ConfigureAwait(false);
        if (!columns.Contains("SyncObjectId"))
        {
            await ExecuteAsync(connection, """
                ALTER TABLE DiaryAttachments ADD COLUMN SyncObjectId TEXT NULL;
                """, cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("SyncObjectHash"))
        {
            await ExecuteAsync(connection, """
                ALTER TABLE DiaryAttachments ADD COLUMN SyncObjectHash TEXT NULL;
                """, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EnsureAttachmentEncryptionColumnsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, "DiaryAttachments", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var columns = await GetColumnNamesAsync(connection, "DiaryAttachments", cancellationToken).ConfigureAwait(false);
        if (!columns.Contains("EncryptionVersion"))
        {
            // DEFAULT 0 is the truthful backfill: every pre-v19 file
            // is plaintext until the background migration encrypts it.
            await ExecuteAsync(connection, """
                ALTER TABLE DiaryAttachments ADD COLUMN EncryptionVersion INTEGER NOT NULL DEFAULT 0;
                """, cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("WrappedDek"))
        {
            await ExecuteAsync(connection, """
                ALTER TABLE DiaryAttachments ADD COLUMN WrappedDek BLOB NULL;
                """, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EnsureAccountingObjectsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Cipher holds the whole payload (amount/category/account/
        // merchant/date) under the HKDF-derived accounting key.
        // Plaintext columns are sync bookkeeping only — there is
        // deliberately no amount/date/category column to query.
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS AccountingRecords (
                Id TEXT NOT NULL PRIMARY KEY,
                Kind INTEGER NOT NULL,
                VersionId TEXT NOT NULL,
                ParentVersionId TEXT NULL,
                AncestorsJson TEXT NOT NULL DEFAULT '[]',
                LogicalClock INTEGER NOT NULL DEFAULT 0,
                DeviceId TEXT NOT NULL DEFAULT '',
                Deleted INTEGER NOT NULL DEFAULT 0,
                UpdatedAt TEXT NOT NULL,
                Cipher TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_AccountingRecords_Kind
                ON AccountingRecords (Kind);

            CREATE TABLE IF NOT EXISTS AccountingKv (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureEntrySnapshotObjectsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Payload holds the Diary Key envelope (Encryption = 1)
        // whenever diary encryption exists — never a plaintext
        // side column beside an encrypted diary. Encryption = 0
        // only mirrors a plaintext diary, exactly like
        // DiaryEntries.Content. EditorMode/Reason are structural
        // bookkeeping; title and body live inside the payload.
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS EntrySnapshots (
                Id TEXT NOT NULL PRIMARY KEY,
                EntryId TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                Reason INTEGER NOT NULL DEFAULT 0,
                EditorMode INTEGER NOT NULL DEFAULT 0,
                Encryption INTEGER NOT NULL DEFAULT 0,
                Payload TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_EntrySnapshots_EntryId_CreatedAt
                ON EntrySnapshots (EntryId, CreatedAt DESC);
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureVaultSyncObjectsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS VaultSyncEntryState (
                EntryId TEXT NOT NULL PRIMARY KEY,
                VersionJson TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS VaultSyncConflicts (
                ConflictId TEXT NOT NULL PRIMARY KEY,
                EntryId TEXT NOT NULL,
                State INTEGER NOT NULL DEFAULT 0,
                ConflictJson TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS VaultSyncKv (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureSyncObjectsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS SyncState (
                ObjectType TEXT NOT NULL,
                ObjectId TEXT NOT NULL,
                SemanticHash TEXT NULL,
                LastSyncedHash TEXT NULL,
                ParentHash TEXT NULL,
                EditHlc INTEGER NOT NULL DEFAULT 0,
                DeviceId TEXT NULL,
                Dirty INTEGER NOT NULL DEFAULT 0,
                ChangeKind TEXT NULL,
                LastSyncAt TEXT NULL,
                PRIMARY KEY (ObjectType, ObjectId)
            );

            CREATE TABLE IF NOT EXISTS SyncTombstones (
                ObjectType TEXT NOT NULL,
                ObjectId TEXT NOT NULL,
                LastSemanticHash TEXT NULL,
                DeletedHlc INTEGER NOT NULL DEFAULT 0,
                DeviceId TEXT NOT NULL DEFAULT '',
                ExpiresAt TEXT NULL,
                PRIMARY KEY (ObjectType, ObjectId)
            );

            CREATE TABLE IF NOT EXISTS SyncConflicts (
                Id TEXT NOT NULL PRIMARY KEY,
                ObjectType TEXT NOT NULL,
                ObjectId TEXT NOT NULL,
                WinnerHash TEXT NOT NULL,
                LoserHash TEXT NOT NULL,
                LoserDeviceId TEXT NOT NULL DEFAULT '',
                DetectedAt TEXT NOT NULL,
                ResolvedAt TEXT NULL,
                Resolution TEXT NULL,
                UNIQUE (ObjectType, ObjectId, WinnerHash, LoserHash)
            );

            CREATE TABLE IF NOT EXISTS SyncMeta (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);

        // v15: loser title/payload for the adjudication UI.
        if (await TableExistsAsync(connection, "SyncConflicts", cancellationToken).ConfigureAwait(false))
        {
            var conflictColumns = await GetColumnNamesAsync(
                connection, "SyncConflicts", cancellationToken).ConfigureAwait(false);
            if (!conflictColumns.Contains("LoserTitle"))
            {
                await ExecuteAsync(connection, """
                    ALTER TABLE SyncConflicts ADD COLUMN LoserTitle TEXT NULL;
                    """, cancellationToken).ConfigureAwait(false);
            }

            if (!conflictColumns.Contains("LoserPayload"))
            {
                await ExecuteAsync(connection, """
                    ALTER TABLE SyncConflicts ADD COLUMN LoserPayload TEXT NULL;
                    """, cancellationToken).ConfigureAwait(false);
            }
        }

        // ContentHash is nullable: existing rows are backfilled
        // lazily by the sync baseline (hashing every attachment
        // file inside a migration would stall first launch and
        // fail on missing files, plan §五 B2).
        if (await TableExistsAsync(connection, "DiaryAttachments", cancellationToken).ConfigureAwait(false))
        {
            var columns = await GetColumnNamesAsync(connection, "DiaryAttachments", cancellationToken).ConfigureAwait(false);
            if (!columns.Contains("ContentHash"))
            {
                await ExecuteAsync(connection, """
                    ALTER TABLE DiaryAttachments ADD COLUMN ContentHash TEXT NULL;
                    """, cancellationToken).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, """
                CREATE INDEX IF NOT EXISTS IX_DiaryAttachments_ContentHash
                    ON DiaryAttachments (ContentHash);
                """, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EnsureDiaryEncryptionObjectsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // The column only exists once the base DiaryEntries table does
        // (a database below v2 reaches v13 through the earlier steps
        // first, so this is a guard, not the normal path).
        if (!await TableExistsAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var columns = await GetColumnNamesAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false);
        if (!columns.Contains("Encryption"))
        {
            // DEFAULT 0 backfills every existing row: pre-v13 entries
            // are all plaintext by construction.
            await ExecuteAsync(connection, """
                ALTER TABLE DiaryEntries ADD COLUMN Encryption INTEGER NOT NULL DEFAULT 0;
                """, cancellationToken).ConfigureAwait(false);
        }

        // Frozen definition (plan §三.3 / M5); IF NOT EXISTS keeps the
        // step idempotent. The single row is created by the application
        // layer when the diary password is set, never here.
        await ExecuteAsync(connection, DiaryEncryptionMetaRecord.CreateTableSql, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureAttachmentColumnsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, "DiaryAttachments", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var columns = await GetColumnNamesAsync(connection, "DiaryAttachments", cancellationToken).ConfigureAwait(false);
        if (!columns.Contains("Kind"))
        {
            // DEFAULT 'image' is the truthful backfill for every
            // pre-v12 row (only images could be stored); the UPDATE
            // below then corrects any row whose ContentType says
            // otherwise (defensive — no such rows are expected).
            await ExecuteAsync(connection, """
                ALTER TABLE DiaryAttachments ADD COLUMN Kind TEXT NOT NULL DEFAULT 'image';
                """, cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("SizeBytes"))
        {
            await ExecuteAsync(connection, """
                ALTER TABLE DiaryAttachments ADD COLUMN SizeBytes INTEGER NULL;
                """, cancellationToken).ConfigureAwait(false);
        }

        await ExecuteAsync(connection, """
            UPDATE DiaryAttachments
            SET Kind = CASE
                WHEN ContentType LIKE 'image/%' THEN 'image'
                WHEN ContentType LIKE 'audio/%' THEN 'audio'
                ELSE 'file'
            END;
            """, cancellationToken).ConfigureAwait(false);

        // Backfill sizes from the files themselves. Rows whose file
        // is gone keep NULL (tolerated by design); per-row failures
        // must never fail the migration.
        var pending = new List<(string Id, string LocalPath)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Id, LocalPath FROM DiaryAttachments WHERE SizeBytes IS NULL;";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                pending.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (id, localPath) in pending)
        {
            long size;
            try
            {
                var info = new FileInfo(localPath);
                if (!info.Exists)
                {
                    continue;
                }

                size = info.Length;
            }
            catch
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE DiaryAttachments SET SizeBytes = $size WHERE Id = $id;";
            update.Parameters.AddWithValue("$size", size);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task CreateTemplateTableAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS DiaryTemplates (
                Id TEXT NOT NULL PRIMARY KEY,
                Key TEXT NULL,
                Name TEXT NOT NULL,
                Content TEXT NOT NULL,
                IsBuiltIn INTEGER NOT NULL DEFAULT 0,
                IsDefault INTEGER NOT NULL DEFAULT 0,
                SortOrder INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureV8ObjectsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // The excerpt table only exists once the v7 step ran (a
        // diary-only database below v7 reaches v8 through v7 first,
        // so this is a guard, not the normal path).
        if (!await TableExistsAsync(connection, "ReaderExcerpts", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var columns = await GetColumnNamesAsync(connection, "ReaderExcerpts", cancellationToken).ConfigureAwait(false);
        if (!columns.Contains("BookTitle"))
        {
            // DEFAULT '' backfills every existing row; the UPDATE below
            // then fills in the real titles for books that still exist.
            await ExecuteAsync(connection, """
                ALTER TABLE ReaderExcerpts ADD COLUMN BookTitle TEXT NOT NULL DEFAULT '';
                """, cancellationToken).ConfigureAwait(false);
        }

        if (!columns.Contains("NoteUpdatedAt"))
        {
            await ExecuteAsync(connection, """
                ALTER TABLE ReaderExcerpts ADD COLUMN NoteUpdatedAt TEXT NULL;
                """, cancellationToken).ConfigureAwait(false);
        }

        // Backfill the title snapshot for rows whose book still exists.
        // Rows whose book is already gone keep '' — the excerpt is an
        // orphan and the UI renders the empty title as 《佚名》. The
        // BookTitle = '' predicate keeps the statement idempotent and
        // never overwrites a snapshot taken at excerpt time.
        await ExecuteAsync(connection, """
            UPDATE ReaderExcerpts
            SET BookTitle = (SELECT Title FROM ReaderBooks WHERE ReaderBooks.Id = ReaderExcerpts.BookId)
            WHERE BookTitle = ''
              AND EXISTS (SELECT 1 FROM ReaderBooks WHERE ReaderBooks.Id = ReaderExcerpts.BookId);
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateReaderExcerptTableAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS ReaderExcerpts (
                Id TEXT NOT NULL PRIMARY KEY,
                BookId TEXT NOT NULL,
                ChapterIndex INTEGER NOT NULL,
                StartOffset INTEGER NOT NULL,
                EndOffset INTEGER NOT NULL,
                ChapterTitle TEXT NOT NULL,
                BookTitle TEXT NOT NULL DEFAULT '',
                Text TEXT NOT NULL,
                Note TEXT NULL,
                NoteUpdatedAt TEXT NULL,
                PipelineVersion INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_ReaderExcerpts_BookId ON ReaderExcerpts (BookId);
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateReaderTablesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS ReaderBooks (
                Id TEXT NOT NULL PRIMARY KEY,
                Title TEXT NOT NULL,
                Author TEXT NOT NULL,
                Format TEXT NOT NULL,
                SourceFileName TEXT NOT NULL,
                OriginalFileName TEXT NOT NULL,
                SourceBytes INTEGER NOT NULL,
                EncodingName TEXT NULL,
                TextPipelineVersion INTEGER NOT NULL,
                MergeHardLineBreaks INTEGER NOT NULL DEFAULT 1,
                TotalChars INTEGER NOT NULL,
                ChapterCount INTEGER NOT NULL,
                TilingExact INTEGER NOT NULL DEFAULT 1,
                TocEntryCount INTEGER NULL,
                TocMatchedCount INTEGER NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                LastReadAt TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS ReaderChapterIndex (
                BookId TEXT NOT NULL,
                Ordinal INTEGER NOT NULL,
                Title TEXT NOT NULL,
                TitleSource TEXT NOT NULL,
                CharLength INTEGER NOT NULL,
                TextFileName TEXT NOT NULL,
                ImageCount INTEGER NOT NULL DEFAULT 0,
                SubstantiveImageCount INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (BookId, Ordinal)
            );

            CREATE TABLE IF NOT EXISTS ReaderProgress (
                BookId TEXT NOT NULL PRIMARY KEY,
                ChapterIndex INTEGER NOT NULL,
                CharOffset INTEGER NOT NULL,
                ChapterTitle TEXT NOT NULL,
                AnchorContext TEXT NOT NULL,
                PipelineVersion INTEGER NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ReaderBookmarks (
                Id TEXT NOT NULL PRIMARY KEY,
                BookId TEXT NOT NULL,
                ChapterIndex INTEGER NOT NULL,
                CharOffset INTEGER NOT NULL,
                ChapterTitle TEXT NOT NULL,
                AnchorContext TEXT NOT NULL,
                PipelineVersion INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_ReaderBookmarks_BookId ON ReaderBookmarks (BookId);
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureV5ObjectsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // The discriminator column only exists once the vault table does
        // (a diary-only database below v4 reaches v5 through the v4 step
        // first, so this is a guard, not the normal path).
        if (await TableExistsAsync(connection, "PasswordEntries", cancellationToken).ConfigureAwait(false))
        {
            var columns = await GetColumnNamesAsync(connection, "PasswordEntries", cancellationToken).ConfigureAwait(false);
            if (!columns.Contains("EntryType"))
            {
                // DEFAULT 'login' backfills every existing row: pre-v5
                // payloads are all login entries by construction.
                await ExecuteAsync(connection, """
                    ALTER TABLE PasswordEntries ADD COLUMN EntryType TEXT NOT NULL DEFAULT 'login';
                    """, cancellationToken).ConfigureAwait(false);
            }
        }

        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS SshKnownHosts (
                Host TEXT NOT NULL,
                Port INTEGER NOT NULL,
                KeyType TEXT NOT NULL,
                FingerprintSha256 TEXT NOT NULL,
                FirstSeenAt TEXT NOT NULL,
                LastSeenAt TEXT NOT NULL,
                PRIMARY KEY (Host, Port)
            );
            """, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the FTS5 virtual table when the bundled SQLite supports it.
    /// Returns false when FTS5 is unavailable (callers then use LIKE search).
    /// The trigram tokenizer indexes overlapping 3-character grams, which is
    /// what makes substring search work for Chinese text (the default
    /// unicode61 tokenizer treats a whole run of Han characters as one token).
    /// </summary>
    internal static async Task<bool> CreateSearchIndexTableAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(connection, $"""
                CREATE VIRTUAL TABLE IF NOT EXISTS {SearchIndexTable} USING fts5(
                    EntryId UNINDEXED,
                    Title,
                    ContentText,
                    TagNames,
                    Mood,
                    tokenize = 'trigram'
                );
                """, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static async Task BackfillWordCountsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var rows = new List<(string Id, string Content)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Id, Content FROM DiaryEntries WHERE WordCount = 0 AND Content <> '';";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (id, content) in rows)
        {
            var wordCount = TextStatistics.CountWords(content);
            if (wordCount == 0)
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE DiaryEntries SET WordCount = $wordCount WHERE Id = $id;";
            update.Parameters.AddWithValue("$wordCount", wordCount);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// v9: recomputes every stored WordCount with the current
    /// <see cref="TextStatistics.CountWords"/> rule, updating only rows
    /// whose value changes. Idempotent — running it again is a no-op.
    /// Encrypted rows are never recomputed from the <c>Content</c>
    /// column (Phase 3 B2, plan §六.1): the column holds a base64
    /// envelope there, and counting its characters would corrupt the
    /// stored WordCount. Their WordCount was computed from the memory
    /// plaintext at save time and stays as stored.
    /// </summary>
    private static async Task RecomputeWordCountsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Partial fixtures (e.g. a vault-only v4 database) may legitimately
        // have no DiaryEntries table yet; the base-schema step creates it.
        if (!await TableExistsAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // The Encryption column only exists from v13 on — a database
        // migrating through v9 in the normal chain has no encrypted
        // rows yet, but a hand-built fixture (or a future re-run) may
        // already carry the column, so the filter is conditional on
        // its existence rather than assumed.
        var columns = await GetColumnNamesAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false);
        var contentFilter = columns.Contains("Encryption")
            ? "WHERE Content <> '' AND Encryption = 0;"
            : "WHERE Content <> '';";

        var rows = new List<(string Id, string Content, int WordCount)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = $"SELECT Id, Content, WordCount FROM DiaryEntries {contentFilter}";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        foreach (var (id, content, storedCount) in rows)
        {
            var wordCount = TextStatistics.CountWords(content);
            if (wordCount == storedCount)
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE DiaryEntries SET WordCount = $wordCount WHERE Id = $id;";
            update.Parameters.AddWithValue("$wordCount", wordCount);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> GetUserVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", tableName);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result) > 0;
    }

    private static async Task<HashSet<string>> GetColumnNamesAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
