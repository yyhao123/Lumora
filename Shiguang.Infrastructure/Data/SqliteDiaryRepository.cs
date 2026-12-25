using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite diary repository. Phase 3 B2: this class is the encryption
/// boundary (plan §二.1, §六.1) — <see cref="DiaryEntry.Content"/> is
/// plaintext in memory, always; encryption happens only in
/// <see cref="SaveAsync"/> on the way to disk, decryption only in
/// <see cref="ReadEntry"/> on the way out. The session
/// (<see cref="EncryptionSession"/>) owns the Diary Key; the repository
/// never sees it.
/// </summary>
public sealed class SqliteDiaryRepository : IDiaryRepository, IDiaryEncryptionMetaStore, IDiaryBulkEncryptionStore, IDiarySearchIndexStore
{
    private const string EntryColumns = """
        Id, Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather,
        IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt, EditorMode, Encryption, DirectoryId, Source
        """;

    // Metadata twin of EntryColumns (unlock-performance fix): identical
    // column order with Content replaced by a constant, so ReadEntry
    // can share its ordinal mapping while the body bytes are never
    // read from disk or decrypted. Rows read this way are marked
    // ContentLoaded = false by the caller.
    private const string MetadataColumns = """
        Id, Title, '' AS Content, DiaryDate, BookId, CategoryId, Mood, Weather,
        IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt, EditorMode, Encryption, DirectoryId, Source
        """;

    private readonly string _connectionString;
    private readonly bool _isPackage;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private readonly SemaphoreSlim _lockClearGate = new(1, 1);
    private int _rebuildKickActive;
    private int _rebuildKickAgain;
    private bool _schemaReady;
    private IDiaryEncryptionSession? _encryptionSession;

    /// <summary>
    /// The encryption session, wired after construction (the session
    /// reads its key material through this repository's meta store, so
    /// constructor injection would be circular — see AppBootstrapper).
    /// Null means "no encryption session": every row is treated as
    /// plaintext on read (locked contract still applies to encrypted
    /// rows: their content is never exposed) and content saves stay
    /// plaintext unless the row is already encrypted, which refuses.
    ///
    /// Setting the session also subscribes to its lock transitions:
    /// on lock the repository clears the FTS index rows of encrypted
    /// entries and VACUUMs (Phase 3 B4, plan §六.3) — see
    /// <see cref="ClearLockedSearchIndexAsync"/>.
    /// </summary>
    public IDiaryEncryptionSession? EncryptionSession
    {
        get => _encryptionSession;
        set
        {
            if (ReferenceEquals(_encryptionSession, value))
            {
                return;
            }

            if (_encryptionSession is not null)
            {
                _encryptionSession.StateChanged -= OnEncryptionSessionStateChanged;
            }

            _encryptionSession = value;
            if (_encryptionSession is not null)
            {
                _encryptionSession.StateChanged += OnEncryptionSessionStateChanged;
            }
        }
    }

    /// <summary>
    /// The FTS index rebuild job, wired after construction like
    /// <see cref="EncryptionSession"/> (the job reads its rows through
    /// this repository's index store, so constructor injection would
    /// be circular). Null means "no rebuild job": the lock-time clear
    /// runs without waiting for a rebuild to pause.
    /// </summary>
    public DiarySearchIndexRebuildJob? SearchIndexRebuildJob { get; set; }

    /// <summary>
    /// The lock-time index clear most recently triggered by a session
    /// lock transition. Tests await this to observe the fire-and-forget
    /// clear instead of racing it; production code never awaits it.
    /// </summary>
    public Task PendingLockClearTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The save ↔ lock gate (Phase 3 B3, plan §六.5). Wired after
    /// construction like <see cref="EncryptionSession"/>; null means
    /// "no gate" (tests that construct the repository directly).
    /// </summary>
    public IDiaryLockCoordinator? LockCoordinator { get; set; }

    public SqliteDiaryRepository(StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _isPackage = options.IsPackage;

        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SQLitePCL.Batteries_V2.Init();
        _connectionString = new SqliteConnectionStringBuilder { DataSource = options.DatabasePath }.ToString();
    }

    public Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default) =>
        ListCoreAsync(metadataOnly: false, cancellationToken);

    /// <summary>
    /// Metadata-only list: the Content column is never selected, so
    /// no body is read or decrypted (unlock-performance fix). Every
    /// entry carries ContentLoaded = false; hydrate via GetByIdAsync
    /// before editing.
    /// </summary>
    public Task<IReadOnlyList<DiaryEntry>> ListMetadataAsync(CancellationToken cancellationToken = default) =>
        ListCoreAsync(metadataOnly: true, cancellationToken);

    private async Task<IReadOnlyList<DiaryEntry>> ListCoreAsync(
        bool metadataOnly, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSessionInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {(metadataOnly ? MetadataColumns : EntryColumns)}
            FROM DiaryEntries
            WHERE DeletedAt IS NULL
            ORDER BY IsPinned DESC, UpdatedAt DESC;
            """;

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader, metadataOnly));
        }

        return entries;
    }

    /// <summary>
    /// Diary-kind directories only (timeline/streak/report口径).
    /// Entries pointing at a directory row this device has not
    /// received yet stay visible — a sync race must not hide writing.
    /// </summary>
    public async Task<IReadOnlyList<DiaryEntry>> ListDiaryEntriesAsync(
        CancellationToken cancellationToken = default) =>
        await FilterDiaryKindAsync(
            await ListAsync(cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Diary-kind metadata only — zero body decryption.</summary>
    public async Task<IReadOnlyList<DiaryEntry>> ListDiaryEntryMetadataAsync(
        CancellationToken cancellationToken = default) =>
        await FilterDiaryKindAsync(
            await ListMetadataAsync(cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);

    /// <summary>One metadata read, both snapshots (see interface).</summary>
    public async Task<(IReadOnlyList<DiaryEntry> All, IReadOnlyList<DiaryEntry> Diary)>
        ListMetadataSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        var all = await ListMetadataAsync(cancellationToken).ConfigureAwait(false);
        var diary = await FilterDiaryKindAsync(all, cancellationToken).ConfigureAwait(false);
        return (all, diary);
    }

    private async Task<IReadOnlyList<DiaryEntry>> FilterDiaryKindAsync(
        IReadOnlyList<DiaryEntry> entries, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var diaryIds = new HashSet<Guid>();
        var knownIds = new HashSet<Guid>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Kind FROM DiaryDirectories WHERE DeletedAt IS NULL;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Guid.TryParse(reader.GetString(0), out var id))
            {
                knownIds.Add(id);
                if (reader.GetInt32(1) == (int)DirectoryKind.Diary)
                {
                    diaryIds.Add(id);
                }
            }
        }

        if (knownIds.Count == 0)
        {
            return entries;
        }

        return entries
            .Where(e => diaryIds.Contains(e.DirectoryId) || !knownIds.Contains(e.DirectoryId))
            .ToList();
    }

    public async Task<DiaryBook> GetDefaultBookAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var bookId = await DatabaseMigrator.GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name, CreatedAt FROM DiaryBooks WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", bookId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new DiaryBook
        {
            Id = Guid.Parse(reader.GetString(0)),
            Name = reader.GetString(1),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(2))
        };
    }

    public async Task RenameBookAsync(Guid bookId, string name, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryBooks SET Name = $name WHERE Id = $id;";
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$id", bookId.ToString());
        var renamed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (renamed > 0)
        {
            await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Book,
                bookId.ToString("D").ToLowerInvariant(), "book-rename",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSessionInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE DiaryDate = $date AND DeletedAt IS NULL
            ORDER BY IsPinned DESC, UpdatedAt DESC;
            """;
        command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd"));

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public Task<IReadOnlyList<DiaryEntry>> ListFilteredAsync(DiaryListFilter filter, CancellationToken cancellationToken = default) =>
        ListFilteredCoreAsync(filter, metadataOnly: false, cancellationToken);

    /// <summary>Filtered metadata only — zero body decryption.</summary>
    public Task<IReadOnlyList<DiaryEntry>> ListFilteredMetadataAsync(DiaryListFilter filter, CancellationToken cancellationToken = default) =>
        ListFilteredCoreAsync(filter, metadataOnly: true, cancellationToken);

    private async Task<IReadOnlyList<DiaryEntry>> ListFilteredCoreAsync(
        DiaryListFilter filter, bool metadataOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSessionInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var conditions = new List<string> { "DeletedAt IS NULL" };
        if (filter.Date is { } date)
        {
            conditions.Add("DiaryDate = $date");
            command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd"));
        }

        if (filter.UncategorizedOnly)
        {
            conditions.Add("CategoryId IS NULL");
        }
        else if (filter.CategoryId is { } categoryId)
        {
            conditions.Add("CategoryId = $categoryId");
            command.Parameters.AddWithValue("$categoryId", categoryId.ToString());
        }

        if (filter.TagId is { } tagId)
        {
            conditions.Add("EXISTS (SELECT 1 FROM DiaryEntryTags et WHERE et.EntryId = DiaryEntries.Id AND et.TagId = $tagId)");
            command.Parameters.AddWithValue("$tagId", tagId.ToString());
        }

        if (!string.IsNullOrWhiteSpace(filter.Mood))
        {
            conditions.Add("Mood = $mood");
            command.Parameters.AddWithValue("$mood", filter.Mood);
        }

        if (filter.FavoritesOnly)
        {
            conditions.Add("IsFavorite = 1");
        }

        command.CommandText = $"""
            SELECT {(metadataOnly ? MetadataColumns : EntryColumns)}
            FROM DiaryEntries
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY IsPinned DESC, UpdatedAt DESC;
            """;

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader, metadataOnly));
        }

        return entries;
    }

    /// <summary>
    /// Batch hydration for first-screen snippets: one query, bodies
    /// decrypted only for the requested ids.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, DiaryEntry>> GetByIdsAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var result = new Dictionary<Guid, DiaryEntry>();
        if (ids.Count == 0)
        {
            return result;
        }

        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSessionInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var placeholders = new List<string>();
        var index = 0;
        foreach (var id in ids)
        {
            var name = $"$id{index++}";
            placeholders.Add(name);
            command.Parameters.AddWithValue(name, id.ToString());
        }

        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE DeletedAt IS NULL AND Id IN ({string.Join(", ", placeholders)});
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var entry = ReadEntry(reader);
            result[entry.Id] = entry;
        }

        return result;
    }

    public async Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSessionInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE Id = $id AND DeletedAt IS NULL;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    public async Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSessionInitializedAsync(cancellationToken).ConfigureAwait(false);

        // Phase 3 B3 (plan §六.5): a content save registers as
        // in-flight with the lock coordinator BEFORE anything is
        // touched. While a lock is draining, new saves are refused
        // outright — no draft of any kind — and the refusal leaves the
        // in-memory entry exactly as it was.
        var lockCoordinator = LockCoordinator;
        var saveRegistered = false;
        try
        {
            if (lockCoordinator is not null && !lockCoordinator.TryBeginSave())
            {
                throw new DiaryEncryptionLockedException(
                    "The diary is locking. Unlock it before saving entry content.");
            }

            saveRegistered = lockCoordinator is not null;
            await SaveCoreAsync(entry, lockCoordinator, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (saveRegistered)
            {
                lockCoordinator?.EndSave();
            }
        }
    }

    private async Task SaveCoreAsync(DiaryEntry entry, IDiaryLockCoordinator? lockCoordinator, CancellationToken cancellationToken)
    {
        // (plan §六.5): a refused save must leave the in-memory entry
        // exactly as it was — no UpdatedAt bump, no WordCount
        // recompute — so the editor can retry it after unlock.
        RequireContentSaveAllowed(entry);

        var now = DateTimeOffset.UtcNow;
        if (entry.CreatedAt == default)
        {
            entry.CreatedAt = now;
        }

        entry.UpdatedAt = now;

        if (entry.DiaryDate == default)
        {
            entry.DiaryDate = DateOnly.FromDateTime(entry.CreatedAt.LocalDateTime);
        }

        // WordCount is computed from the in-memory plaintext BEFORE
        // encryption (plan §六.1): it must never be recomputed from
        // the stored column, which holds base64 for encrypted rows.
        entry.WordCount = TextStatistics.CountWords(entry.Content, entry.EditorMode);

        // Encryption boundary (plan §二.1, §六.5): the in-memory
        // Content stays plaintext; only the bytes written to disk are
        // transformed. The lock gate ran above in
        // RequireContentSaveAllowed, before the entry was touched.
        var plaintextContent = entry.Content;
        string storedContent;
        bool storedEncrypted;
        if (EncryptionSession is { HasEncryption: true })
        {
            storedContent = EncryptionSession.EncryptContent(entry.Id, plaintextContent);
            storedEncrypted = true;
        }
        else
        {
            storedContent = plaintextContent;
            storedEncrypted = false;
        }

        entry.IsEncrypted = storedEncrypted;
        entry.DecryptionFailed = false;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        if (entry.BookId == Guid.Empty)
        {
            var defaultBookId = await DatabaseMigrator.GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);
            entry.BookId = Guid.Parse(defaultBookId);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryEntries (
                Id, Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather,
                IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt, EditorMode, Encryption, DirectoryId, Source)
            VALUES (
                $id, $title, $content, $diaryDate, $bookId, $categoryId, $mood, $weather,
                $isPinned, $isFavorite, $deletedAt, $wordCount, $createdAt, $updatedAt, $editorMode, $encryption, $directoryId, $source)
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
                Encryption = excluded.Encryption,
                DirectoryId = excluded.DirectoryId,
                Source = excluded.Source;
            """;
        command.Parameters.AddWithValue("$editorMode", (int)entry.EditorMode);
        command.Parameters.AddWithValue("$id", entry.Id.ToString());
        command.Parameters.AddWithValue("$title", entry.Title);
        command.Parameters.AddWithValue("$content", storedContent);
        command.Parameters.AddWithValue("$diaryDate", entry.DiaryDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$bookId", entry.BookId.ToString());
        command.Parameters.AddWithValue("$categoryId", entry.CategoryId is { } categoryId ? categoryId.ToString() : DBNull.Value);
        command.Parameters.AddWithValue("$mood", entry.Mood is not null ? entry.Mood : DBNull.Value);
        command.Parameters.AddWithValue("$weather", entry.Weather is not null ? entry.Weather : DBNull.Value);
        command.Parameters.AddWithValue("$isPinned", entry.IsPinned ? 1 : 0);
        command.Parameters.AddWithValue("$isFavorite", entry.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$deletedAt", entry.DeletedAt is { } deletedAt ? deletedAt.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$wordCount", entry.WordCount);
        command.Parameters.AddWithValue("$createdAt", entry.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", entry.UpdatedAt.ToString("O"));
        command.Parameters.AddWithValue("$encryption", storedEncrypted ? 1 : 0);
        command.Parameters.AddWithValue("$directoryId",
            (entry.DirectoryId == Guid.Empty ? DirectoryDefaults.LifeDiaryId : entry.DirectoryId).ToString());
        command.Parameters.AddWithValue("$source",
            string.IsNullOrWhiteSpace(entry.Source) ? EntrySources.User : entry.Source);

        // A lock request that timed out waiting for this save asks it
        // to cancel instead of landing (plan §六.5).
        lockCoordinator?.ThrowIfLockCancellationRequested();
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Keep the FTS search index in sync on the same connection.
        // The plaintext is handed over at the encryption boundary
        // (plan §六.3); an encrypted row only has its index row
        // removed — its ciphertext never enters the index.
        await SearchIndexUpdater.SyncEntryAsync(connection, entry.Id, plaintextContent, storedEncrypted, cancellationToken).ConfigureAwait(false);

        // Sync journal (plan §五 B2): the plaintext is in hand at
        // the encryption boundary, so compute the semantic hash
        // over the full aggregate (tags + attachments read back
        // on this connection) and store it with the dirty mark;
        // the engine can then suppress an unchanged push without
        // decrypting. When an attachment hash is not yet
        // backfilled the hash is left unknown (null) instead of
        // recording a value the backfill would invalidate.
        string? semanticHash = null;
        if (EncryptionSession is { IsUnlocked: true } session)
        {
            var tags = new List<string>();
            await using (var tagCommand = connection.CreateCommand())
            {
                tagCommand.CommandText = """
                    SELECT t.Name FROM DiaryEntryTags et
                    JOIN DiaryTags t ON t.Id = et.TagId
                    WHERE et.EntryId = $id;
                    """;
                tagCommand.Parameters.AddWithValue("$id", entry.Id.ToString());
                await using var tagReader = await tagCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await tagReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    tags.Add(tagReader.GetString(0));
                }
            }

            var attachments = new List<SyncAttachmentMetadata>();
            var hashesComplete = true;
            await using (var attachmentCommand = connection.CreateCommand())
            {
                attachmentCommand.CommandText = """
                    SELECT Id, ContentHash, FileName, ContentType, Kind, SizeBytes
                    FROM DiaryAttachments WHERE DiaryEntryId = $id;
                    """;
                attachmentCommand.Parameters.AddWithValue("$id", entry.Id.ToString());
                await using var attachmentReader = await attachmentCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await attachmentReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var contentHash = attachmentReader.IsDBNull(1) ? null : attachmentReader.GetString(1);
                    hashesComplete &= contentHash is not null;
                    attachments.Add(new SyncAttachmentMetadata
                    {
                        AttachmentId = Guid.Parse(attachmentReader.GetString(0))
                            .ToString("D").ToLowerInvariant(),
                        ContentHash = contentHash,
                        FileName = attachmentReader.GetString(2),
                        ContentType = attachmentReader.GetString(3),
                        Kind = attachmentReader.GetString(4),
                        SizeBytes = attachmentReader.IsDBNull(5) ? null : attachmentReader.GetInt64(5),
                    });
                }
            }

            if (hashesComplete)
            {
                semanticHash = session.ComputeSyncSemanticHash(
                    SyncKeyDerivation.EntryLabel,
                    SyncCanonicalPayloads.Entry(
                        entry.Id, entry.BookId, entry.Title, entry.EditorMode,
                        entry.DiaryDate, entry.CreatedAt, entry.CategoryId,
                        entry.Mood, entry.Weather, entry.IsPinned, entry.IsFavorite,
                        entry.DeletedAt, tags, attachments, plaintextContent,
                        entry.DirectoryId, entry.Source));
            }
        }

        await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
            entry.Id.ToString("D").ToLowerInvariant(), "entry-save", semanticHash,
            cancellationToken).ConfigureAwait(false);

        if (storedEncrypted)
        {
            // The save removed the stale index row; without a kick the
            // edited body stayed unsearchable until the next unlock /
            // sync-round rebuild (never, with sync off). The rebuild
            // re-indexes the new plaintext while unlocked; the
            // lock-time clear removes it again.
            KickSearchIndexRebuild();
        }
    }

    /// <summary>
    /// Fire-and-forget FTS rebuild after a mutation that dropped an
    /// encrypted row's index row (save / restore). Single-instance
    /// with wait-and-rerun, mirroring SyncCoordinator's post-pull
    /// rebuild: a run already in flight may have passed its scan, so
    /// wait for it and run once more. No-op when no job is wired
    /// (hand-built graphs) or while locked (the job pauses itself).
    /// Never blocks or fails the mutation that kicked it.
    /// </summary>
    private void KickSearchIndexRebuild()
    {
        var job = SearchIndexRebuildJob;
        if (job is null || EncryptionSession is not { IsUnlocked: true })
        {
            return;
        }

        // Coalesce: bulk saves kick per row, but one loop with a
        // rerun flag covers them all.
        if (Interlocked.CompareExchange(ref _rebuildKickActive, 1, 0) != 0)
        {
            Volatile.Write(ref _rebuildKickAgain, 1);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    Volatile.Write(ref _rebuildKickAgain, 0);
                    while (EncryptionSession is { IsUnlocked: true })
                    {
                        var (started, _) = await job.RunAsync().ConfigureAwait(false);
                        if (started)
                        {
                            break;
                        }

                        await job.WaitForCurrentRunAsync().ConfigureAwait(false);
                    }

                    if (Volatile.Read(ref _rebuildKickAgain) == 0)
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Index hygiene must never surface into a save; the
                // next unlock / sync round re-triggers the rebuild.
            }
            finally
            {
                Volatile.Write(ref _rebuildKickActive, 0);
                if (Volatile.Read(ref _rebuildKickAgain) == 1)
                {
                    KickSearchIndexRebuild();
                }
            }
        });
    }

    /// <summary>
    /// The content-save gate (plan §六.5): a content save is refused
    /// while the diary is locked — including for plaintext rows, which
    /// must not be writable while locked either — and when the row is
    /// ciphertext but no key material is available to decrypt or
    /// re-encrypt with. Refusing is the only safe answer there:
    /// writing the in-memory content over ciphertext (a locked
    /// placeholder, or plaintext) would destroy it.
    ///
    /// Phase 3 B4.5 (plan §六.1 / M12): a save is also refused when
    /// the entry failed to decrypt (<see
    /// cref="DiaryEntry.DecryptionFailed"/>). The in-memory
    /// <c>Content</c> is then the empty placeholder even though the
    /// diary is unlocked, and the editor's manual save, 10-second
    /// auto-save and switch/close saves all funnel through here — so
    /// without this check an auto-save tick would silently encrypt
    /// the empty placeholder over the stored ciphertext and lose the
    /// entry. A genuinely empty encrypted entry decrypts fine
    /// (<c>DecryptionFailed</c> false) and is NOT blocked: the flag,
    /// not emptiness, is the discriminator.
    /// </summary>
    private void RequireContentSaveAllowed(DiaryEntry entry)
    {
        if (!entry.ContentLoaded)
        {
            // Metadata-only instance (unlock-performance fix): its
            // Content is an empty placeholder, never the real body.
            // Saving it would overwrite the stored body/ciphertext
            // with nothing — refuse; callers hydrate via GetByIdAsync
            // first. Metadata-only updates use UpdateMetadataAsync.
            throw new InvalidOperationException(
                "This entry was loaded without its content (metadata-only). Reload it by id before saving content.");
        }

        if (entry.DecryptionFailed)
        {
            throw new DiaryDecryptionFailedException(
                "The entry failed to decrypt. Refusing to save so the stored ciphertext is not overwritten with the empty placeholder content.");
        }

        if (EncryptionSession is { HasEncryption: true } && !EncryptionSession.IsUnlocked)
        {
            throw new DiaryEncryptionLockedException(
                "The diary is locked. Unlock it before saving entry content.");
        }

        if (entry.IsEncrypted && EncryptionSession is not { HasEncryption: true })
        {
            throw new DiaryEncryptionLockedException(
                "The entry is encrypted but no diary key material is available.");
        }
    }

    /// <summary>
    /// Metadata-only update (plan §六.2 / M12): pin / favorite /
    /// category / mood / weather / delete / restore and friends go
    /// through here instead of <see cref="SaveAsync"/>. The UPDATE
    /// touches metadata columns only — it never reads or writes
    /// <c>Content</c> or <c>Encryption</c>, so it is safe on encrypted
    /// rows while locked (a locked read returns an empty Content, and
    /// a full-row save of that placeholder would have destroyed the
    /// ciphertext — the defect M12 exists to prevent). Callers must
    /// pass a freshly-read entry: every metadata column on it is
    /// written back. <c>WordCount</c> is deliberately NOT written
    /// here — it only ever changes with the content, at save time.
    /// The search index is re-synced (title/mood are indexed); for an
    /// encrypted row the indexed body is preserved and only the
    /// metadata columns refresh.
    /// </summary>
    public async Task UpdateMetadataAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        entry.UpdatedAt = DateTimeOffset.UtcNow;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DiaryEntries SET
                Title = $title,
                DiaryDate = $diaryDate,
                BookId = $bookId,
                CategoryId = $categoryId,
                Mood = $mood,
                Weather = $weather,
                IsPinned = $isPinned,
                IsFavorite = $isFavorite,
                DeletedAt = $deletedAt,
                EditorMode = $editorMode,
                DirectoryId = $directoryId,
                Source = $source,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$title", entry.Title);
        command.Parameters.AddWithValue("$diaryDate", entry.DiaryDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$bookId", entry.BookId.ToString());
        command.Parameters.AddWithValue("$categoryId", entry.CategoryId is { } categoryId ? categoryId.ToString() : DBNull.Value);
        command.Parameters.AddWithValue("$mood", entry.Mood is not null ? entry.Mood : DBNull.Value);
        command.Parameters.AddWithValue("$weather", entry.Weather is not null ? entry.Weather : DBNull.Value);
        command.Parameters.AddWithValue("$isPinned", entry.IsPinned ? 1 : 0);
        command.Parameters.AddWithValue("$isFavorite", entry.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$deletedAt", entry.DeletedAt is { } deletedAt ? deletedAt.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$editorMode", (int)entry.EditorMode);
        command.Parameters.AddWithValue("$directoryId",
            (entry.DirectoryId == Guid.Empty ? DirectoryDefaults.LifeDiaryId : entry.DirectoryId).ToString());
        command.Parameters.AddWithValue("$source",
            string.IsNullOrWhiteSpace(entry.Source) ? EntrySources.User : entry.Source);
        command.Parameters.AddWithValue("$updatedAt", entry.UpdatedAt.ToString("O"));
        command.Parameters.AddWithValue("$id", entry.Id.ToString());

        var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await SearchIndexUpdater.SyncEntryAsync(connection, entry.Id, cancellationToken).ConfigureAwait(false);
        KickSearchIndexRebuild();

        // Sync journal: metadata updates bypass SaveAsync (pin /
        // favorite / mood / weather / category / title / date),
        // so they mark dirty here; the hash is cleared because
        // the plaintext may not be available (locked metadata
        // change) and the engine recomputes it unlocked.
        if (updated > 0)
        {
            await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
                entry.Id.ToString("D").ToLowerInvariant(), "entry-metadata",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        // Soft delete (Phase 0): the row stays in the database with DeletedAt
        // set and disappears from all normal lists; the recycle-bin UI that
        // can restore it arrives in a later phase.
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryEntries SET DeletedAt = $deletedAt WHERE Id = $id AND DeletedAt IS NULL;";
        command.Parameters.AddWithValue("$deletedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id.ToString());

        var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await SearchIndexUpdater.RemoveEntryAsync(connection, id, cancellationToken).ConfigureAwait(false);

        if (deleted > 0)
        {
            await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
                id.ToString("D").ToLowerInvariant(), "entry-soft-delete",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<DiaryEntry>> ListDeletedAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSessionInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE DeletedAt IS NOT NULL
            ORDER BY DeletedAt DESC;
            """;

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task RestoreAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryEntries SET DeletedAt = NULL WHERE Id = $id AND DeletedAt IS NOT NULL;";
        command.Parameters.AddWithValue("$id", id.ToString());

        var restored = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // The entry is live again: put it back into the search index
        // (SyncEntryAsync recomputes the row and skips deleted entries;
        // an encrypted row has no index row left to preserve, so kick
        // the rebuild to re-index its body while unlocked).
        await SearchIndexUpdater.SyncEntryAsync(connection, id, cancellationToken).ConfigureAwait(false);
        if (restored > 0)
        {
            KickSearchIndexRebuild();
        }

        if (restored > 0)
        {
            await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
                id.ToString("D").ToLowerInvariant(), "entry-restore",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Permanent deletion (plan M9): ONE transaction captures
    /// the attachment paths/hashes, raises the terminal
    /// tombstone + dirty mark, and deletes the entry / tag
    /// links / attachment rows; local attachment files are
    /// deleted best-effort after commit. A live or missing
    /// entry (removed = 0) raises NO tombstone. The future
    /// recycle-bin 30-day auto-clean MUST reuse this path —
    /// deleting rows any other way would resurrect the entry
    /// from another device on the next sync.
    /// </summary>
    public async Task DeletePermanentlyAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Guard: only a recycled entry may be purged.
        var recycled = await SyncJournal.ScalarAsync(connection, null,
            "SELECT COUNT(*) FROM DiaryEntries WHERE Id = $id AND DeletedAt IS NOT NULL;",
            cancellationToken, ("$id", id.ToString())).ConfigureAwait(false);
        if (Convert.ToInt64(recycled) == 0)
        {
            return;
        }

        await SearchIndexUpdater.RemoveEntryAsync(connection, id, cancellationToken).ConfigureAwait(false);

        var attachmentPaths = new List<string>();
        var attachmentHashes = new List<string>();
        await using (var pathCommand = connection.CreateCommand())
        {
            pathCommand.CommandText =
                "SELECT LocalPath, ContentHash, SyncObjectId FROM DiaryAttachments WHERE DiaryEntryId = $id;";
            pathCommand.Parameters.AddWithValue("$id", id.ToString());
            await using var pathReader = await pathCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await pathReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                attachmentPaths.Add(pathReader.GetString(0));
                if (!pathReader.IsDBNull(2))
                {
                    attachmentHashes.Add(pathReader.GetString(2));
                }

                if (!pathReader.IsDBNull(1))
                {
                    // Pre-stage-2 plaintext object, if any.
                    attachmentHashes.Add("legacy:" + pathReader.GetString(1));
                }
            }
        }

        var objectId = id.ToString("D").ToLowerInvariant();
        var lastHash = await SyncJournal.ScalarAsync(connection, null,
            "SELECT COALESCE(SemanticHash, LastSyncedHash) FROM SyncState WHERE ObjectType = $t AND ObjectId = $id;",
            cancellationToken, ("$t", SyncObjectType.Entry), ("$id", objectId)).ConfigureAwait(false) as string;

        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var sqliteTransaction = (SqliteTransaction)transaction;
            await SyncJournal.MarkTombstoneAsync(connection, sqliteTransaction,
                SyncObjectType.Entry, objectId, lastHash, cancellationToken).ConfigureAwait(false);

            // Queue the attachment blobs for server GC (reference
            // counting at cleanup time decides what actually goes).
            if (attachmentHashes.Count > 0)
            {
                var existing = await SyncJournal.GetMetaAsync(connection, sqliteTransaction,
                    SyncMetaKeys.GcBlobCandidates, cancellationToken).ConfigureAwait(false);
                var candidates = new HashSet<string>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(existing))
                {
                    foreach (var hash in existing.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        candidates.Add(hash);
                    }
                }

                foreach (var hash in attachmentHashes)
                {
                    candidates.Add(hash);
                }

                await SyncJournal.SetMetaAsync(connection, sqliteTransaction,
                    SyncMetaKeys.GcBlobCandidates, string.Join(",", candidates),
                    cancellationToken).ConfigureAwait(false);
            }

            await using (var tagCommand = connection.CreateCommand())
            {
                tagCommand.Transaction = sqliteTransaction;
                tagCommand.CommandText = "DELETE FROM DiaryEntryTags WHERE EntryId = $id;";
                tagCommand.Parameters.AddWithValue("$id", id.ToString());
                await tagCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var attachmentCommand = connection.CreateCommand())
            {
                attachmentCommand.Transaction = sqliteTransaction;
                attachmentCommand.CommandText = "DELETE FROM DiaryAttachments WHERE DiaryEntryId = $id;";
                attachmentCommand.Parameters.AddWithValue("$id", id.ToString());
                await attachmentCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var deleteCommand = connection.CreateCommand())
            {
                deleteCommand.Transaction = sqliteTransaction;
                deleteCommand.CommandText = "DELETE FROM DiaryEntries WHERE Id = $id AND DeletedAt IS NOT NULL;";
                deleteCommand.Parameters.AddWithValue("$id", id.ToString());
                var removed = await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (removed == 0)
                {
                    // Raced with a restore: roll the tombstone back
                    // with everything else — no tombstone for a
                    // live entry, ever.
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_isPackage)
        {
            return;
        }

        string? entryFolder = null;
        foreach (var path in attachmentPaths)
        {
            entryFolder ??= Path.GetDirectoryName(path);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // A file that refuses to die must not fail the purge;
                // it stays inert without a DiaryAttachments row.
            }
        }

        if (entryFolder is not null)
        {
            try
            {
                if (Directory.Exists(entryFolder) && !Directory.EnumerateFileSystemEntries(entryFolder).Any())
                {
                    Directory.Delete(entryFolder);
                }
            }
            catch
            {
                // Folder cleanup is cosmetic; ignore failures.
            }
        }
    }

    /// <summary>
    /// Blank-draft discard (2026-12-24 写日记直达编辑页）: leaving a
    /// just-created entry untouched must not leave an empty entry
    /// behind, a recycle-bin row, or a pending-sync count. When
    /// the entry never reached the server (no synced hash, no
    /// tombstone) everything local is erased in one transaction,
    /// including the journal's dirty mark — as if 写日记 was never
    /// tapped. If it DID sync meanwhile, refuse: the caller falls
    /// back to soft-delete + permanent-delete so the deletion
    /// propagates instead of the entry resurrecting from another
    /// device.
    /// </summary>
    public async Task<bool> DiscardEntryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var objectId = id.ToString("D").ToLowerInvariant();

        if (await SyncJournal.SyncTablesExistAsync(connection, null, cancellationToken)
                .ConfigureAwait(false))
        {
            var syncedHash = await SyncJournal.ScalarAsync(connection, null,
                "SELECT LastSyncedHash FROM SyncState WHERE ObjectType = $t AND ObjectId = $id;",
                cancellationToken, ("$t", SyncObjectType.Entry), ("$id", objectId))
                .ConfigureAwait(false);
            var tombstones = await SyncJournal.ScalarAsync(connection, null,
                "SELECT COUNT(*) FROM SyncTombstones WHERE ObjectType = $t AND ObjectId = $id;",
                cancellationToken, ("$t", SyncObjectType.Entry), ("$id", objectId))
                .ConfigureAwait(false);
            if (syncedHash is string { Length: > 0 } || Convert.ToInt64(tombstones) > 0)
            {
                return false;
            }
        }

        await SearchIndexUpdater.RemoveEntryAsync(connection, id, cancellationToken)
            .ConfigureAwait(false);

        await using var transaction = await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var sqliteTransaction = (SqliteTransaction)transaction;
        foreach (var sql in new[]
                 {
                     "DELETE FROM DiaryEntryTags WHERE EntryId = $id;",
                     "DELETE FROM DiaryAttachments WHERE DiaryEntryId = $id;",
                     "DELETE FROM EntrySnapshots WHERE EntryId = $id;",
                     "DELETE FROM DiaryEntries WHERE Id = $id;",
                 })
        {
            await using var command = connection.CreateCommand();
            command.Transaction = sqliteTransaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", id.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (await SyncJournal.SyncTablesExistAsync(connection, sqliteTransaction, cancellationToken)
                .ConfigureAwait(false))
        {
            await using var journalCommand = connection.CreateCommand();
            journalCommand.Transaction = sqliteTransaction;
            journalCommand.CommandText =
                "DELETE FROM SyncState WHERE ObjectType = $t AND ObjectId = $id;";
            journalCommand.Parameters.AddWithValue("$t", SyncObjectType.Entry);
            journalCommand.Parameters.AddWithValue("$id", objectId);
            await journalCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    // ---- IDiaryBulkEncryptionStore (Phase 3 B3, plan §五.2) ----
    // The bulk job's storage surface. Every write here is a raw-SQL
    // row-level CAS that touches ONLY Content/Encryption — UpdatedAt
    // and WordCount are never rewritten by the job (M9(b)). The
    // UpdatedAt snapshot compared is the raw stored TEXT (L8(b)).

    public async Task<IReadOnlyList<DiaryBulkRow>> ListPlaintextRowsAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await ListBulkRowsAsync(0, limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DiaryBulkRow>> ListEncryptedRowsAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await ListBulkRowsAsync(1, limit, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<DiaryBulkRow>> ListBulkRowsAsync(int encryption, int limit, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Content, UpdatedAt, WordCount
            FROM DiaryEntries
            WHERE Encryption = $encryption
            ORDER BY Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$encryption", encryption);
        command.Parameters.AddWithValue("$limit", limit);

        var rows = new List<DiaryBulkRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new DiaryBulkRow(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3)));
        }

        return rows;
    }

    public async Task<bool> TryEncryptRowAsync(
        Guid id, string envelopeBase64, string rawUpdatedAt, string originalPlaintext,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DiaryEntries SET Content = $content, Encryption = 1
            WHERE Id = $id AND Encryption = 0 AND UpdatedAt = $updatedAt AND Content = $original;
            """;
        command.Parameters.AddWithValue("$content", envelopeBase64);
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$updatedAt", rawUpdatedAt);
        command.Parameters.AddWithValue("$original", originalPlaintext);

        var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (updated != 1)
        {
            return false;
        }

        // The row is ciphertext now: its old plaintext index row must
        // go (plan §六.3 — the envelope never enters FTS). Best-effort:
        // the index is rebuildable, so a failure here must not
        // un-encrypt the row.
        try
        {
            await SearchIndexUpdater.SyncEntryAsync(connection, id, originalPlaintext, isEncrypted: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Index hygiene only.
        }

        return true;
    }

    public async Task<bool> TryDecryptRowAsync(
        Guid id, string plaintext, string rawUpdatedAt, string originalEnvelope,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DiaryEntries SET Content = $content, Encryption = 0
            WHERE Id = $id AND Encryption = 1 AND UpdatedAt = $updatedAt AND Content = $original;
            """;
        command.Parameters.AddWithValue("$content", plaintext);
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$updatedAt", rawUpdatedAt);
        command.Parameters.AddWithValue("$original", originalEnvelope);

        var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (updated != 1)
        {
            return false;
        }

        // Back to plaintext: the row is searchable again, like a
        // normal save would leave it. Best-effort, as above.
        try
        {
            await SearchIndexUpdater.SyncEntryAsync(connection, id, plaintext, isEncrypted: false, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Index hygiene only.
        }

        return true;
    }

    public async Task<int> CountPlaintextRowsAsync(CancellationToken cancellationToken = default)
    {
        return await CountRowsByEncryptionAsync(0, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountEncryptedRowsAsync(CancellationToken cancellationToken = default)
    {
        return await CountRowsByEncryptionAsync(1, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> CountRowsByEncryptionAsync(int encryption, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM DiaryEntries WHERE Encryption = $encryption;";
        command.Parameters.AddWithValue("$encryption", encryption);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task VacuumAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "VACUUM;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- IDiarySearchIndexStore (Phase 3 B4, plan §六.3) ----
    // The FTS index rebuild's storage surface and the lock-time index
    // clearing. "Indexed" is derived from the index table itself, so
    // an interrupted rebuild resumes exactly where the table says it
    // stopped — the same idempotent pattern as the bulk job (§五.2).

    // NOT IN, not NOT EXISTS: EntryId is an UNINDEXED FTS5 column, so
    // the correlated NOT EXISTS rescans the whole FTS table for every
    // entry (measured 61 ms per 50-row batch at 500 indexed, growing
    // quadratically); NOT IN materializes the id set once (~1 ms).
    public async Task<IReadOnlyList<DiarySearchIndexRow>> ListUnindexedEncryptedRowsAsync(int limit, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT e.Id, e.Title, e.Content, e.Mood
            FROM DiaryEntries e
            WHERE e.Encryption = 1 AND e.DeletedAt IS NULL
                AND e.Id NOT IN (SELECT EntryId FROM {DatabaseMigrator.SearchIndexTable} WHERE EntryId IS NOT NULL)
            ORDER BY e.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);

        var rows = new List<DiarySearchIndexRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new DiarySearchIndexRow(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return rows;
    }

    public async Task<int> CountUnindexedEncryptedRowsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT COUNT(*)
            FROM DiaryEntries e
            WHERE e.Encryption = 1 AND e.DeletedAt IS NULL
                AND e.Id NOT IN (SELECT EntryId FROM {DatabaseMigrator.SearchIndexTable} WHERE EntryId IS NOT NULL);
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<int> CountLiveEncryptedRowsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM DiaryEntries WHERE Encryption = 1 AND DeletedAt IS NULL;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task UpsertIndexRowAsync(Guid entryId, string plaintextContent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plaintextContent);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // The plaintext is handed over at the encryption boundary (the
        // rebuild decrypted it through the session); the updater only
        // re-reads the row for its title/mood/tags. An encrypted row
        // is indexed with the passed plaintext — its stored base64
        // never enters the index.
        await SearchIndexUpdater.SyncEntryAsync(connection, entryId, plaintextContent, isEncrypted: false, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Batch index upsert for the FTS rebuild: single connection,
    /// single transaction for the whole batch (see
    /// SearchIndexUpdater.SyncEntriesBatchAsync).
    /// </summary>
    public async Task<IReadOnlySet<Guid>> UpsertIndexRowsAsync(
        IReadOnlyList<(Guid EntryId, string PlaintextContent)> rows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await SearchIndexUpdater.SyncEntriesBatchAsync(connection, rows, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> ClearEncryptedIndexRowsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE FROM {DatabaseMigrator.SearchIndexTable}
            WHERE EntryId IN (SELECT Id FROM DiaryEntries WHERE Encryption = 1);
            """;
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The lock-time FTS clearing (plan §六.3): when the session
    /// locks, the index rows built while unlocked — which hold
    /// plaintext of encrypted entries — are deleted, and the file is
    /// VACUUMed when anything was removed so the plaintext cannot be
    /// recovered from freed pages. Best-effort: a failure (a busy
    /// database, a torn-down test directory) is swallowed after a few
    /// retries, because a lock must never fail on index hygiene — the
    /// next lock re-attempts the clear, and the rows it missed are
    /// still unreachable through the locked search gate.
    ///
    /// The rebuild job is awaited first when wired: a rebuild that is
    /// pausing on the same lock must land its in-flight upsert before
    /// the DELETE runs, or the upsert would re-add a plaintext index
    /// row after the clear.
    /// </summary>
    public async Task ClearLockedSearchIndexAsync(CancellationToken cancellationToken = default)
    {
        await _lockClearGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var job = SearchIndexRebuildJob;
            if (job is not null)
            {
                await job.WaitForCurrentRunAsync().ConfigureAwait(false);
            }

            var removed = await ClearEncryptedIndexRowsAsync(cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                await VacuumWithRetryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Best-effort hygiene — see the doc comment.
        }
        finally
        {
            _lockClearGate.Release();
        }
    }

    private async Task VacuumWithRetryAsync(CancellationToken cancellationToken)
    {
        // VACUUM needs exclusive access; a short-lived reader (a list
        // reload racing the lock) can make one attempt fail with
        // SQLITE_BUSY. Retry briefly — then give up silently.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await VacuumAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                if (attempt == 2)
                {
                    return;
                }

                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void OnEncryptionSessionStateChanged(object? sender, EventArgs e)
    {
        var session = _encryptionSession;
        if (session is { HasEncryption: true, IsUnlocked: false })
        {
            // Fire-and-forget: a lock transition must not wait on
            // index hygiene. Tests await PendingLockClearTask.
            PendingLockClearTask = ClearLockedSearchIndexAsync();
        }
    }

    // ---- IDiaryEncryptionMetaStore (Phase 3 B2, plan §三.3) ----
    // The store only ever sees the wrapped key and the verification
    // blob; it never holds a Diary Key and never decrypts.

    public async Task<DiaryEncryptionMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT FormatVersion, KeyVersion, KdfParameters, WrappedDiaryKey, VerificationBlob, CreatedAt, UpdatedAt
            FROM DiaryEncryptionMeta
            WHERE Id = 1;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new DiaryEncryptionMetaRecord(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetString(2),
            (byte[])reader.GetValue(3),
            (byte[])reader.GetValue(4),
            DateTimeOffset.Parse(reader.GetString(5)),
            DateTimeOffset.Parse(reader.GetString(6)));
    }

    public async Task SaveMetaAsync(DiaryEncryptionMetaRecord meta, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(meta);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryEncryptionMeta (Id, FormatVersion, KeyVersion, KdfParameters, WrappedDiaryKey, VerificationBlob, CreatedAt, UpdatedAt)
            VALUES (1, $formatVersion, $keyVersion, $kdfParameters, $wrappedDiaryKey, $verificationBlob, $createdAt, $updatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                FormatVersion = excluded.FormatVersion,
                KeyVersion = excluded.KeyVersion,
                KdfParameters = excluded.KdfParameters,
                WrappedDiaryKey = excluded.WrappedDiaryKey,
                VerificationBlob = excluded.VerificationBlob,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$formatVersion", meta.FormatVersion);
        command.Parameters.AddWithValue("$keyVersion", meta.KeyVersion);
        command.Parameters.AddWithValue("$kdfParameters", meta.KdfParameters);
        command.Parameters.AddWithValue("$wrappedDiaryKey", meta.WrappedDiaryKey);
        command.Parameters.AddWithValue("$verificationBlob", meta.VerificationBlob);
        command.Parameters.AddWithValue("$createdAt", meta.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", meta.UpdatedAt.ToString("O"));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Sync journal (freeze 3): new wrapped-key material must
        // reach the manifest with an incremented
        // wrappedKeyGeneration on the next sync — but only from
        // the device that changed the password, which is this
        // write. The engine performs the increment against the
        // manifest generation and clears the flag after commit.
        var baseGeneration = await SyncJournal.GetMetaAsync(connection, null,
            SyncMetaKeys.WrappedKeyGeneration, cancellationToken).ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, null,
            SyncMetaKeys.KeyMaterialBaseGeneration, baseGeneration ?? "0",
            cancellationToken).ConfigureAwait(false);
        await SyncJournal.SetMetaAsync(connection, null,
            SyncMetaKeys.KeyMaterialDirty, "1", cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteMetaAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM DiaryEncryptionMeta WHERE Id = 1;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_schemaReady)
            {
                return;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    /// <summary>
    /// Makes the session's <c>HasEncryption</c> accurate before any
    /// content decision. No-op when no session is wired. Idempotent
    /// (the session caches its initialized state); deliberately NOT
    /// called from <see cref="EnsureSchemaAsync"/> — the session loads
    /// its meta through this repository's store, which migrates, so
    /// initializing inside the schema lock would re-enter it.
    /// </summary>
    private async Task EnsureSessionInitializedAsync(CancellationToken cancellationToken)
    {
        var session = EncryptionSession;
        if (session is null)
        {
            return;
        }

        await session.InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    // Stored formats are fixed (yyyy-MM-dd and round-trip "O"), so
    // exact parsing is several times faster than the general parser —
    // at 10000 metadata rows the two timestamp parses per row were a
    // visible share of the unlock refresh. Fall back to the general
    // parser for any legacy shape.
    private static DateOnly ParseDiaryDate(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", out var date)
            ? date
            : DateOnly.Parse(value);

    private static readonly string[] TimestampFormats =
    [
        "yyyy-MM-ddTHH:mm:ss.fffffffzzz",
        "yyyy-MM-ddTHH:mm:sszzz",
        "yyyy-MM-ddTHH:mm:ss.fffffff'Z'",
        "yyyy-MM-ddTHH:mm:ss'Z'",
    ];

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParseExact(
            value, TimestampFormats,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var timestamp)
            ? timestamp
            : DateTimeOffset.Parse(value);

    private DiaryEntry ReadEntry(SqliteDataReader reader, bool metadataOnly = false)
    {
        var storedContent = reader.GetString(2);
        var entry = new DiaryEntry
        {
            Id = Guid.Parse(reader.GetString(0)),
            Title = reader.GetString(1),
            Content = storedContent,
            DiaryDate = ParseDiaryDate(reader.GetString(3)),
            BookId = Guid.Parse(reader.GetString(4)),
            CategoryId = reader.IsDBNull(5) ? null : Guid.Parse(reader.GetString(5)),
            Mood = reader.IsDBNull(6) ? null : reader.GetString(6),
            Weather = reader.IsDBNull(7) ? null : reader.GetString(7),
            IsPinned = reader.GetInt32(8) != 0,
            IsFavorite = reader.GetInt32(9) != 0,
            DeletedAt = reader.IsDBNull(10) ? null : ParseTimestamp(reader.GetString(10)),
            WordCount = reader.GetInt32(11),
            CreatedAt = ParseTimestamp(reader.GetString(12)),
            UpdatedAt = ParseTimestamp(reader.GetString(13)),
            EditorMode = (EntryEditorMode)reader.GetInt32(14),
            IsEncrypted = reader.GetInt32(15) != 0,
            DirectoryId = reader.IsDBNull(16) || !Guid.TryParse(reader.GetString(16), out var directoryId)
                ? DirectoryDefaults.LifeDiaryId
                : directoryId,
            Source = reader.IsDBNull(17) || string.IsNullOrWhiteSpace(reader.GetString(17))
                ? EntrySources.User
                : reader.GetString(17)
        };
        if (metadataOnly)
        {
            // The Content column was a constant placeholder: the body
            // was never read or decrypted. Content stays empty and
            // ContentLoaded = false so no surface mistakes the
            // placeholder for a real (or locked) body, and a full
            // save is refused instead of overwriting the ciphertext.
            entry.Content = string.Empty;
            entry.ContentLoaded = false;
            entry.DecryptionFailed = false;
            return entry;
        }

        ApplyEncryptionRead(entry, storedContent);
        return entry;
    }

    /// <summary>
    /// The read half of the encryption boundary (plan §六.1, frozen):
    /// a plaintext row passes its content through; an encrypted row
    /// returns decrypted plaintext while unlocked, and while locked
    /// returns <c>Content = string.Empty</c> with
    /// <c>IsEncrypted = true</c> — the base64 envelope is never handed
    /// to UI/VM code. A decryption failure (tampered / moved /
    /// unknown-key-version ciphertext) leaves the stored bytes alone
    /// and marks <see cref="DiaryEntry.DecryptionFailed"/> so the UI
    /// can render the 「无法解密」 placeholder.
    /// </summary>
    private void ApplyEncryptionRead(DiaryEntry entry, string storedContent)
    {
        entry.DecryptionFailed = false;
        if (!entry.IsEncrypted)
        {
            entry.Content = storedContent;
            return;
        }

        var session = EncryptionSession;
        if (session is null || !session.HasEncryption || !session.IsUnlocked)
        {
            entry.Content = string.Empty;
            return;
        }

        try
        {
            entry.Content = session.DecryptContent(entry.Id, storedContent);
        }
        catch (CryptographicException)
        {
            entry.Content = string.Empty;
            entry.DecryptionFailed = true;
        }
    }
}
