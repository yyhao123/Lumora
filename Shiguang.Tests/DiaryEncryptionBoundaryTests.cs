using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Phase 3 B2 (plan §八 B2, §六.1/§六.2, M8/M11/M12, L7/L8):
/// migration v13, the repository encryption boundary, the locked-read
/// contract, the metadata-only update path, and the SQL direct-read
/// points (search index updater, search service, v9 word-count
/// recompute). No UI here: the unlock page and the batch job are B3's.
///
/// Most tests use reduced KDF cost (8 MiB / 1 / 1) so the suite stays
/// fast, following <see cref="DiaryEncryptionTests"/>; the production
/// tiers are pinned by the fork vectors in
/// <see cref="Argon2idForkCompatibilityTests"/>.
/// </summary>
public sealed class DiaryEncryptionBoundaryTests
{
    private const string DiaryPassword = "correct horse battery staple";
    private const string WrongPassword = "wrong horse battery staple";

    private static VaultKdfParameters FastParameters()
    {
        return new VaultKdfParameters(
            MemorySizeKiB: 8192,
            Iterations: 1,
            DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]);
    }

    private static string NewDatabasePath()
    {
        return Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
    }

    /// <summary>
    /// A repository + session pair over one database file, with key
    /// material already stored (fast KDF) and the session locked.
    /// Mirrors what B3's setup flow will produce, minus the UI.
    /// </summary>
    private static async Task<(SqliteDiaryRepository Repository, DiaryEncryptionSession Session)> CreateLockedPairAsync(string databasePath)
    {
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var session = new DiaryEncryptionSession(repository);
        repository.EncryptionSession = session;
        var (material, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        try
        {
            var now = DateTimeOffset.UtcNow;
            await repository.SaveMetaAsync(DiaryEncryptionMetaRecord.FromMaterial(material, now));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(diaryKey);
        }

        await session.InitializeAsync();
        Assert.True(session.HasEncryption);
        Assert.False(session.IsUnlocked);
        return (repository, session);
    }

    private static async Task UnlockAsync(DiaryEncryptionSession session)
    {
        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(DiaryPassword));
        Assert.True(session.IsUnlocked);
    }

    private static async Task<long> GetUserVersionAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<HashSet<string>> GetColumnNamesAsync(string databasePath, string tableName)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName});";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task<string?> GetTableSqlAsync(string databasePath, string tableName)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", tableName);
        return (string?)await command.ExecuteScalarAsync();
    }

    private static async Task<(string Content, int Encryption, int WordCount)> ReadRawRowAsync(string databasePath, Guid id)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Content, Encryption, WordCount FROM DiaryEntries WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    private static async Task<long> CountRowsAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // --- v13 migration ------------------------------------------------

    [Fact]
    public async Task MigrationV13_FreshDatabase_HasEncryptionColumnAndEmptyMetaTable()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));

        await repository.SaveAsync(new DiaryEntry { Title = "Fresh", Content = "new database" });

        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)

        var entryColumns = await GetColumnNamesAsync(databasePath, "DiaryEntries");
        Assert.Contains("Encryption", entryColumns);

        var metaColumns = await GetColumnNamesAsync(databasePath, "DiaryEncryptionMeta");
        Assert.Equal(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Id", "FormatVersion", "KeyVersion", "KdfParameters",
                "WrappedDiaryKey", "VerificationBlob", "CreatedAt", "UpdatedAt"
            },
            metaColumns);

        // Frozen DDL (plan §三.3 / M5): single-row constraint.
        var metaSql = await GetTableSqlAsync(databasePath, "DiaryEncryptionMeta");
        Assert.NotNull(metaSql);
        Assert.Contains("CHECK(Id=1)", metaSql, StringComparison.Ordinal);

        // The migration never creates key material: the row appears
        // only when the diary password is set (B3).
        Assert.Equal(0L, await CountRowsAsync(databasePath, "SELECT COUNT(*) FROM DiaryEncryptionMeta;"));
    }

    [Fact]
    public async Task MigrationV13_FromV12Database_PreservesRowsAsPlaintext_AndIsIdempotent()
    {
        var databasePath = NewDatabasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        var entryId = Guid.NewGuid();
        var bookId = Guid.NewGuid();

        // Build a v12-shaped database: full v12 entry columns, no
        // Encryption column, no meta table, version stamped 12.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE DiaryBooks (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Name TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE DiaryEntries (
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
                    EditorMode INTEGER NOT NULL DEFAULT 0
                );

                INSERT INTO DiaryBooks (Id, Name, CreatedAt) VALUES ($bookId, 'My Diary', '2026-01-01T00:00:00.0000000+00:00');
                INSERT INTO DiaryEntries (Id, Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather, IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt, EditorMode)
                VALUES ($entryId, 'Old entry', 'plain old content', '2026-05-01', $bookId, NULL, NULL, NULL, 0, 0, NULL, 3, '2026-05-01T08:00:00.0000000+00:00', '2026-05-01T08:00:00.0000000+00:00', 0);

                PRAGMA user_version = 12;
                """;
            command.Parameters.AddWithValue("$bookId", bookId.ToString());
            command.Parameters.AddWithValue("$entryId", entryId.ToString());
            await command.ExecuteNonQueryAsync();
        }

        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var entries = await repository.ListAsync();

        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)
        var entry = Assert.Single(entries, item => item.Id == entryId);
        Assert.Equal("plain old content", entry.Content);
        Assert.False(entry.IsEncrypted);
        Assert.False(entry.DecryptionFailed);
        Assert.Equal(3, entry.WordCount);

        // v13 only adds a column and a table: the stored bytes are untouched.
        var raw = await ReadRawRowAsync(databasePath, entryId);
        Assert.Equal("plain old content", raw.Content);
        Assert.Equal(0, raw.Encryption);

        // New and migrated schemas agree on the entry columns.
        var freshPath = NewDatabasePath();
        var fresh = new SqliteDiaryRepository(new StorageOptions(freshPath));
        await fresh.SaveAsync(new DiaryEntry { Title = "Fresh", Content = "x" });
        Assert.Equal(
            await GetColumnNamesAsync(freshPath, "DiaryEntries"),
            await GetColumnNamesAsync(databasePath, "DiaryEntries"));

        // Re-running the migration (safety-net path) is a no-op.
        var reopened = new SqliteDiaryRepository(new StorageOptions(databasePath));
        Assert.Single(await reopened.ListAsync(), item => item.Id == entryId);
        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)
    }

    // --- Locked-read contract (§六.1) ---------------------------------

    [Fact]
    public async Task LockedRead_ReturnsEmptyContentAndIsEncrypted_NeverBase64()
    {
        var databasePath = NewDatabasePath();
        var (repository, session) = await CreateLockedPairAsync(databasePath);
        await UnlockAsync(session);

        var entry = new DiaryEntry { Title = "秘密日记", Content = "秘密内容中文日记 hello" };
        await repository.SaveAsync(entry);
        Assert.True(entry.IsEncrypted);

        // The stored bytes are a base64 envelope, never plaintext.
        var raw = await ReadRawRowAsync(databasePath, entry.Id);
        Assert.Equal(1, raw.Encryption);
        Assert.DoesNotContain("秘密", raw.Content);
        var envelope = Convert.FromBase64String(raw.Content);
        Assert.Equal(0x01, envelope[0]);

        session.Lock();
        var locked = await repository.GetByIdAsync(entry.Id);
        Assert.NotNull(locked);
        Assert.Equal(string.Empty, locked.Content);
        Assert.True(locked.IsEncrypted);
        Assert.False(locked.DecryptionFailed);
        Assert.DoesNotContain("秘密", locked.Content);

        var lockedList = await repository.ListAsync();
        var listed = Assert.Single(lockedList, item => item.Id == entry.Id);
        Assert.Equal(string.Empty, listed.Content);
        Assert.True(listed.IsEncrypted);
    }

    [Fact]
    public async Task UnlockedRead_ReturnsPlaintextAndKeepsWordCount()
    {
        var databasePath = NewDatabasePath();
        var (repository, session) = await CreateLockedPairAsync(databasePath);
        await UnlockAsync(session);

        // 你好世界 = 4 Han chars, hello = 1 word: WordCount 5.
        var entry = new DiaryEntry { Title = "计数", Content = "你好世界 hello" };
        await repository.SaveAsync(entry);

        // A fresh pair over the same file (new process shape): unlock
        // again from the stored material and read.
        var repository2 = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var session2 = new DiaryEncryptionSession(repository2);
        repository2.EncryptionSession = session2;
        await UnlockAsync(session2);

        var read = await repository2.GetByIdAsync(entry.Id);
        Assert.NotNull(read);
        Assert.Equal("你好世界 hello", read.Content);
        Assert.True(read.IsEncrypted);
        Assert.False(read.DecryptionFailed);
        Assert.Equal(5, read.WordCount);

        var raw = await ReadRawRowAsync(databasePath, entry.Id);
        Assert.Equal(5, raw.WordCount);
    }

    [Fact]
    public async Task UnlockedRead_DecryptionFailure_MarksPlaceholderAndPreservesCiphertext()
    {
        var databasePath = NewDatabasePath();
        var (repository, session) = await CreateLockedPairAsync(databasePath);
        await UnlockAsync(session);

        var entry = new DiaryEntry { Title = "会被篡改", Content = "不要改我" };
        await repository.SaveAsync(entry);
        var rawBefore = await ReadRawRowAsync(databasePath, entry.Id);

        // Tamper one base64 character of the stored envelope (keeps
        // it valid base64, breaks GCM authentication).
        var tampered = rawBefore.Content.ToCharArray();
        tampered[10] = tampered[10] == 'A' ? 'B' : 'A';
        var tamperedText = new string(tampered);
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE DiaryEntries SET Content = $content WHERE Id = $id;";
            command.Parameters.AddWithValue("$content", tamperedText);
            command.Parameters.AddWithValue("$id", entry.Id.ToString());
            await command.ExecuteNonQueryAsync();
        }

        var read = await repository.GetByIdAsync(entry.Id);
        Assert.NotNull(read);
        Assert.Equal(string.Empty, read.Content);
        Assert.True(read.IsEncrypted);
        Assert.True(read.DecryptionFailed);

        // The failure neither deletes nor overwrites the row: the
        // tampered bytes are still exactly what was stored.
        var rawAfter = await ReadRawRowAsync(databasePath, entry.Id);
        Assert.Equal(tamperedText, rawAfter.Content);
        Assert.Equal(1, rawAfter.Encryption);
        Assert.Contains(await repository.ListAsync(), item => item.Id == entry.Id);
    }

    // --- Content save vs. metadata path (§六.2/§六.5, M12) -----------

    [Fact]
    public async Task MetadataUpdate_Locked_LeavesCiphertextByteIdentical()
    {
        var databasePath = NewDatabasePath();
        var (repository, session) = await CreateLockedPairAsync(databasePath);
        await UnlockAsync(session);

        var entry = new DiaryEntry { Title = "置顶我", Content = "密文逐字节不变 hello" };
        await repository.SaveAsync(entry);
        var wordCount = entry.WordCount;
        session.Lock();

        var rawBefore = await ReadRawRowAsync(databasePath, entry.Id);

        // Pin and favorite through the metadata path while locked —
        // the exact operations that used to go through SaveAsync.
        var locked = await repository.GetByIdAsync(entry.Id);
        Assert.NotNull(locked);
        Assert.Equal(string.Empty, locked.Content);
        locked.IsPinned = true;
        await repository.UpdateMetadataAsync(locked);

        var locked2 = await repository.GetByIdAsync(entry.Id);
        Assert.NotNull(locked2);
        locked2.IsFavorite = true;
        await repository.UpdateMetadataAsync(locked2);

        // M12's core regression: the ciphertext is byte-identical,
        // the flag is untouched, and the word count was not recomputed
        // from the (empty) placeholder content.
        var rawAfter = await ReadRawRowAsync(databasePath, entry.Id);
        Assert.Equal(rawBefore.Content, rawAfter.Content);
        Assert.Equal(1, rawAfter.Encryption);
        Assert.Equal(wordCount, rawAfter.WordCount);

        // And the entry still decrypts afterwards, with the new flags.
        await UnlockAsync(session);
        var read = await repository.GetByIdAsync(entry.Id);
        Assert.NotNull(read);
        Assert.Equal("密文逐字节不变 hello", read.Content);
        Assert.True(read.IsPinned);
        Assert.True(read.IsFavorite);
    }

    [Fact]
    public async Task MetadataUpdate_Locked_WorksOnPlaintextRowToo()
    {
        var databasePath = NewDatabasePath();
        var (repository, session) = await CreateLockedPairAsync(databasePath);

        // A plaintext row in the intermediate state (batch job not
        // done yet, plan §五.3): metadata still works while locked.
        var plain = new SqliteDiaryRepository(new StorageOptions(databasePath));
        await plain.SaveAsync(new DiaryEntry { Title = "明文", Content = "plain content" });
        var target = Assert.Single(await plain.ListAsync());

        var locked = await repository.GetByIdAsync(target.Id);
        Assert.NotNull(locked);
        Assert.Equal("plain content", locked.Content);
        locked.IsPinned = true;
        await repository.UpdateMetadataAsync(locked);

        var raw = await ReadRawRowAsync(databasePath, target.Id);
        Assert.Equal("plain content", raw.Content);
        Assert.Equal(0, raw.Encryption);
        var reread = await repository.GetByIdAsync(target.Id);
        Assert.NotNull(reread);
        Assert.True(reread.IsPinned);
    }

    [Fact]
    public async Task ContentSave_Locked_Throws_AndLeavesRowAndEntryUntouched()
    {
        var databasePath = NewDatabasePath();
        var (repository, session) = await CreateLockedPairAsync(databasePath);
        await UnlockAsync(session);

        var entry = new DiaryEntry { Title = "锁后改", Content = "原始内容" };
        await repository.SaveAsync(entry);
        var rawBefore = await ReadRawRowAsync(databasePath, entry.Id);
        session.Lock();

        // An encrypted row: saving the locked placeholder over it
        // would have destroyed the ciphertext (M12's original defect).
        var locked = await repository.GetByIdAsync(entry.Id);
        Assert.NotNull(locked);
        var updatedAtBefore = locked.UpdatedAt;
        locked.Content = "attacker overwrite";
        await Assert.ThrowsAsync<DiaryEncryptionLockedException>(() => repository.SaveAsync(locked));

        var rawAfter = await ReadRawRowAsync(databasePath, entry.Id);
        Assert.Equal(rawBefore.Content, rawAfter.Content);
        Assert.Equal(rawBefore.WordCount, rawAfter.WordCount);
        // The refused save left the in-memory entry exactly as it was.
        Assert.Equal("attacker overwrite", locked.Content);
        Assert.Equal(updatedAtBefore, locked.UpdatedAt);

        // A plaintext row is refused while locked too (plan §六.5:
        // 正文保存上锁态一律拒绝）.
        var plain = new SqliteDiaryRepository(new StorageOptions(databasePath));
        await plain.SaveAsync(new DiaryEntry { Title = "明文行", Content = "plain" });
        var plainTarget = Assert.Single(await plain.ListAsync(), item => item.Title == "明文行");
        plainTarget.Content = "edited while locked";
        await Assert.ThrowsAsync<DiaryEncryptionLockedException>(() => repository.SaveAsync(plainTarget));
        var plainRaw = await ReadRawRowAsync(databasePath, plainTarget.Id);
        Assert.Equal("plain", plainRaw.Content);
    }

    [Fact]
    public async Task ContentSave_Unlocked_EncryptsPlaintextRow_WordCountFromPlaintext()
    {
        var databasePath = NewDatabasePath();
        var (repository, session) = await CreateLockedPairAsync(databasePath);

        // Intermediate state: the row was written as plaintext before
        // encryption was set up; editing it while unlocked encrypts it.
        var plain = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var entry = new DiaryEntry { Title = "中间态", Content = "old plain" };
        await plain.SaveAsync(entry);

        await UnlockAsync(session);
        var read = await repository.GetByIdAsync(entry.Id);
        Assert.NotNull(read);
        Assert.False(read.IsEncrypted);
        read.Content = "新内容 new";
        await repository.SaveAsync(read);

        var raw = await ReadRawRowAsync(databasePath, entry.Id);
        Assert.Equal(1, raw.Encryption);
        Assert.DoesNotContain("新内容", raw.Content);
        Assert.Equal(4, raw.WordCount); // 新内容 = 3 Han chars + new = 1 word
        Assert.Equal("新内容 new", (await repository.GetByIdAsync(entry.Id))!.Content);
    }

    [Fact]
    public async Task NoSession_PlaintextRoundTrip_Unchanged()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));

        var entry = new DiaryEntry { Title = "无加密", Content = "plain as ever" };
        await repository.SaveAsync(entry);

        var read = await repository.GetByIdAsync(entry.Id);
        Assert.NotNull(read);
        Assert.Equal("plain as ever", read.Content);
        Assert.False(read.IsEncrypted);
        Assert.False(read.DecryptionFailed);
        var raw = await ReadRawRowAsync(databasePath, entry.Id);
        Assert.Equal("plain as ever", raw.Content);
        Assert.Equal(0, raw.Encryption);
    }

    // --- Meta store + JSON context (O3) -------------------------------

    [Fact]
    public async Task MetaStore_RoundTrip_AndJsonRoundTrip()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));

        Assert.Null(await repository.GetMetaAsync());

        var (material, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        try
        {
            var now = DateTimeOffset.UtcNow;
            var record = DiaryEncryptionMetaRecord.FromMaterial(material, now);
            await repository.SaveMetaAsync(record);

            var loaded = await repository.GetMetaAsync();
            Assert.NotNull(loaded);
            Assert.Equal(record.FormatVersion, loaded.FormatVersion);
            Assert.Equal(record.KeyVersion, loaded.KeyVersion);
            Assert.Equal(record.KdfParameters, loaded.KdfParameters);
            Assert.Equal(record.WrappedDiaryKey, loaded.WrappedDiaryKey);
            Assert.Equal(record.VerificationBlob, loaded.VerificationBlob);
            Assert.Equal(record.CreatedAt, loaded.CreatedAt);
            Assert.Equal(record.UpdatedAt, loaded.UpdatedAt);

            // O3: the meta record round-trips through DiaryJsonContext
            // (the sync manifest's form), and bad JSON fails softly.
            // (Field-wise: record equality would compare the byte[]
            // properties by reference.)
            var json = record.ToJson();
            var parsed = DiaryEncryptionMetaRecord.FromJson(json);
            Assert.NotNull(parsed);
            Assert.Equal(record.FormatVersion, parsed.FormatVersion);
            Assert.Equal(record.KeyVersion, parsed.KeyVersion);
            Assert.Equal(record.KdfParameters, parsed.KdfParameters);
            Assert.Equal(record.WrappedDiaryKey, parsed.WrappedDiaryKey);
            Assert.Equal(record.VerificationBlob, parsed.VerificationBlob);
            Assert.Null(DiaryEncryptionMetaRecord.FromJson("not json"));

            await repository.DeleteMetaAsync();
            Assert.Null(await repository.GetMetaAsync());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(diaryKey);
        }
    }

    // --- SQL direct-read points (§六.1) -------------------------------

    [Fact]
    public async Task SearchService_EncryptedRow_ContentNeverMatchedAndSnippetEmpty()
    {
        var databasePath = NewDatabasePath();

        // The plaintext row is written through a session-less
        // repository (no encryption), the encrypted row through the
        // locked pair while unlocked — both live in the same database.
        var plainRepo = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var plain = new DiaryEntry { Title = "普通日记", Content = "秘密内容词句" };
        await plainRepo.SaveAsync(plain);

        var (repository, session) = await CreateLockedPairAsync(databasePath);
        await UnlockAsync(session);

        var encrypted = new DiaryEntry { Title = "旅行记录", Content = "秘密内容词句" };
        await repository.SaveAsync(encrypted);

        var search = new SqliteDiarySearchService(new StorageOptions(databasePath));

        // 2-char keyword forces the LIKE path: the encrypted row's
        // base64 must never match, the plaintext row's content must.
        var like = await search.SearchAsync("秘密");
        Assert.Contains(like, result => result.EntryId == plain.Id);
        Assert.DoesNotContain(like, result => result.EntryId == encrypted.Id);

        // The encrypted row is still findable by its (plaintext)
        // title — but its snippet is never built from ciphertext.
        var byTitle = await search.SearchAsync("旅行");
        var titleHit = Assert.Single(byTitle, result => result.EntryId == encrypted.Id);
        Assert.Equal(string.Empty, titleHit.Preview);

        // Long keyword takes the FTS path: the encrypted row has no
        // index row (B2), the plaintext row does.
        var fts = await search.SearchAsync("秘密内容词句");
        Assert.Contains(fts, result => result.EntryId == plain.Id);
        Assert.DoesNotContain(fts, result => result.EntryId == encrypted.Id);
    }

    [Fact]
    public async Task SearchIndexUpdater_EncryptedRow_HasNoIndexRow()
    {
        var databasePath = NewDatabasePath();
        var (repository, session) = await CreateLockedPairAsync(databasePath);
        await UnlockAsync(session);

        var entry = new DiaryEntry { Title = "索引", Content = "索引内容词句" };
        await repository.SaveAsync(entry);

        // The encrypted save removed (never created) the index row,
        // so the FTS table holds no row for it — and no base64 either.
        var indexCount = await CountRowsAsync(
            databasePath,
            $"SELECT COUNT(*) FROM DiaryEntrySearch WHERE EntryId = '{entry.Id}';");
        Assert.Equal(0L, indexCount);
    }

    [Fact]
    public async Task RecomputeWordCounts_SkipsEncryptedRows()
    {
        var databasePath = NewDatabasePath();
        var plain = new SqliteDiaryRepository(new StorageOptions(databasePath));

        var plainEntry = new DiaryEntry { Title = "明文", Content = "hello world" };
        await plain.SaveAsync(plainEntry);

        // A hand-built encrypted row: base64 envelope, Encryption = 1,
        // WordCount deliberately stored as 5.
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var encryptedId = Guid.NewGuid();
        var envelope = DiaryCrypto.Encrypt(diaryKey, encryptedId, Encoding.UTF8.GetBytes("tamper-proof content"));
        CryptographicOperations.ZeroMemory(diaryKey);
        var bookId = plainEntry.BookId;
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO DiaryEntries (Id, Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather, IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt, EditorMode, Encryption)
                VALUES ($id, '加密行', $content, '2026-05-02', $bookId, NULL, NULL, NULL, 0, 0, NULL, 5, '2026-05-02T08:00:00.0000000+00:00', '2026-05-02T08:00:00.0000000+00:00', 0, 1);
                UPDATE DiaryEntries SET WordCount = 999 WHERE Id = $plainId;
                PRAGMA user_version = 8;
                """;
            command.Parameters.AddWithValue("$id", encryptedId.ToString());
            command.Parameters.AddWithValue("$content", envelope);
            command.Parameters.AddWithValue("$bookId", bookId.ToString());
            command.Parameters.AddWithValue("$plainId", plainEntry.Id.ToString());
            await command.ExecuteNonQueryAsync();
        }

        // Reopening runs the v9 recompute (then v10–v13).
        var reopened = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var loadedPlain = await reopened.GetByIdAsync(plainEntry.Id);
        Assert.NotNull(loadedPlain);
        Assert.Equal(2, loadedPlain.WordCount);

        var encryptedRaw = await ReadRawRowAsync(databasePath, encryptedId);
        Assert.Equal(5, encryptedRaw.WordCount);
    }

    // --- Session: throttle + auto-lock (VaultSession mirror) ---------

    private sealed class FakeMetaStore : IDiaryEncryptionMetaStore
    {
        public DiaryEncryptionMetaRecord? Record { get; set; }

        public Task<DiaryEncryptionMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Record);
        }

        public Task SaveMetaAsync(DiaryEncryptionMetaRecord meta, CancellationToken cancellationToken = default)
        {
            Record = meta;
            return Task.CompletedTask;
        }

        public Task DeleteMetaAsync(CancellationToken cancellationToken = default)
        {
            Record = null;
            return Task.CompletedTask;
        }
    }

    private static DiaryEncryptionSession SessionWithPassword(FakeMetaStore store)
    {
        var (material, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        try
        {
            store.Record = DiaryEncryptionMetaRecord.FromMaterial(material, DateTimeOffset.UtcNow);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(diaryKey);
        }

        return new DiaryEncryptionSession(store);
    }

    [Fact]
    public async Task Session_Unlock_WrongPassword_ThrottlesAfterThreeFreeAttempts()
    {
        var session = SessionWithPassword(new FakeMetaStore());
        await session.InitializeAsync();
        Assert.True(session.HasEncryption);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(DiaryUnlockResult.WrongPassword, await session.UnlockAsync(WrongPassword));
            Assert.Equal(TimeSpan.Zero, session.Throttle.CurrentDelay);
        }

        Assert.Equal(DiaryUnlockResult.WrongPassword, await session.UnlockAsync(WrongPassword));
        Assert.Equal(TimeSpan.FromSeconds(2), session.Throttle.CurrentDelay);
        Assert.True(session.UnlockWaitRemaining(DateTimeOffset.UtcNow) > TimeSpan.Zero);

        // Even the right password is refused while throttled.
        Assert.Equal(DiaryUnlockResult.Throttled, await session.UnlockAsync(DiaryPassword));
        Assert.False(session.IsUnlocked);
    }

    [Fact]
    public async Task Session_Unlock_Success_ResetsThrottle_AndLockZeroesKey()
    {
        var session = SessionWithPassword(new FakeMetaStore());
        await session.InitializeAsync();

        Assert.Equal(DiaryUnlockResult.WrongPassword, await session.UnlockAsync(WrongPassword));
        Assert.Equal(1, session.Throttle.ConsecutiveFailures);

        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(DiaryPassword));
        Assert.True(session.IsUnlocked);
        Assert.Equal(0, session.Throttle.ConsecutiveFailures);

        session.Lock();
        Assert.False(session.IsUnlocked);
        Assert.Throws<InvalidOperationException>(() => session.EncryptContent(Guid.NewGuid(), "x"));
    }

    [Fact]
    public async Task Session_Unlock_NoEncryption_ReturnsNoEncryption()
    {
        var session = new DiaryEncryptionSession(new FakeMetaStore());
        await session.InitializeAsync();
        Assert.False(session.HasEncryption);
        Assert.Equal(DiaryUnlockResult.NoEncryption, await session.UnlockAsync(DiaryPassword));
    }

    [Fact]
    public async Task Session_Unlock_CorruptMaterial_ReturnsWrongPassword()
    {
        var store = new FakeMetaStore();
        var session = SessionWithPassword(store);
        await session.InitializeAsync();
        store.Record = store.Record! with { KdfParameters = "garbage" };
        var fresh = new DiaryEncryptionSession(store);
        await fresh.InitializeAsync();
        Assert.True(fresh.HasEncryption);
        Assert.Equal(DiaryUnlockResult.WrongPassword, await fresh.UnlockAsync(DiaryPassword));
    }

    [Fact]
    public async Task Session_Unlock_EmptyPassword_DoesNotDerive()
    {
        var session = SessionWithPassword(new FakeMetaStore());
        await session.InitializeAsync();
        var sinkCalls = 0;
        session.UnlockTimingSink = _ => sinkCalls++;

        // O2: the empty-password early return never derives, so the
        // timing sink is never invoked for it.
        Assert.Equal(DiaryUnlockResult.WrongPassword, await session.UnlockAsync(string.Empty));
        Assert.Equal(0, sinkCalls);

        Assert.Equal(DiaryUnlockResult.WrongPassword, await session.UnlockAsync(WrongPassword));
        Assert.Equal(1, sinkCalls);
    }

    [Fact]
    public async Task Session_AutoLock_IdleAndBackground()
    {
        var session = SessionWithPassword(new FakeMetaStore());
        await session.InitializeAsync();
        await UnlockAsync(session);

        var now = DateTimeOffset.UtcNow;
        session.Touch(now);
        Assert.False(session.CheckAutoLock(now.AddMinutes(4)));
        Assert.True(session.IsUnlocked);
        Assert.True(session.CheckAutoLock(now.AddMinutes(6)));
        Assert.False(session.IsUnlocked);

        await UnlockAsync(session);
        session.NotifyBackgrounded(now);
        Assert.False(session.CheckForegrounded(now.AddSeconds(30)));
        Assert.True(session.IsUnlocked);
        // The within-grace foreground clears the background marker
        // (same as VaultSession): background again to test the lock.
        session.NotifyBackgrounded(now);
        Assert.True(session.CheckForegrounded(now.AddMinutes(2)));
        Assert.False(session.IsUnlocked);
    }

    // --- Editor view-model: locked save stays dirty -------------------

    private sealed class ThrowingDiaryRepository : IDiaryRepository
    {
        private readonly FakeDiaryRepository _inner = new();

        public Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default)
        {
            return _inner.ListAsync(cancellationToken);
        }

        public Task<DiaryBook> GetDefaultBookAsync(CancellationToken cancellationToken = default)
        {
            return _inner.GetDefaultBookAsync(cancellationToken);
        }

        public Task RenameBookAsync(Guid bookId, string name, CancellationToken cancellationToken = default)
        {
            return _inner.RenameBookAsync(bookId, name, cancellationToken);
        }

        public Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default)
        {
            return _inner.ListByDateAsync(date, cancellationToken);
        }

        public Task<IReadOnlyList<DiaryEntry>> ListFilteredAsync(DiaryListFilter filter, CancellationToken cancellationToken = default)
        {
            return _inner.ListFilteredAsync(filter, cancellationToken);
        }

        public Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return _inner.GetByIdAsync(id, cancellationToken);
        }

        public Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
        {
            throw new DiaryEncryptionLockedException("The diary is locked.");
        }

        public Task UpdateMetadataAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
        {
            return _inner.UpdateMetadataAsync(entry, cancellationToken);
        }

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return _inner.DeleteAsync(id, cancellationToken);
        }

        public Task<IReadOnlyList<DiaryEntry>> ListDeletedAsync(CancellationToken cancellationToken = default)
        {
            return _inner.ListDeletedAsync(cancellationToken);
        }

        public Task RestoreAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return _inner.RestoreAsync(id, cancellationToken);
        }

        public Task DeletePermanentlyAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return _inner.DeletePermanentlyAsync(id, cancellationToken);
        }
    }

    [Fact]
    public async Task EditorViewModel_LockedSave_StaysDirty_AndFlagsUnlock()
    {
        var editor = new Shiguang.App.ViewModels.DiaryEditorViewModel(
            new ThrowingDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
        var entry = new DiaryEntry { Title = "编辑中", Content = "<p>未保存</p>" };
        editor.LoadEntry(entry);
        var savedAtBefore = editor.LastSavedAt;
        editor.Content = "<p>改过</p>";
        Assert.True(editor.IsDirty);

        // Must not throw (the manual-save path is async void in the
        // view) and must not report the entry as saved.
        await editor.SaveAsync();
        Assert.True(editor.IsDirty);
        Assert.True(editor.SaveRequiresUnlock);
        Assert.Equal(savedAtBefore, editor.LastSavedAt);
    }
}
