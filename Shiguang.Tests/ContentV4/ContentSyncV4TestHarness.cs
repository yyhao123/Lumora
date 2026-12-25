using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// Isolated real-SQLite + real-encryption test device for ContentSyncEngineV4.
/// Supports true close-and-reopen restart tests without reusing in-memory state.
/// </summary>
internal sealed class V4TestDevice : IDisposable
{
    public string TempRoot { get; }
    private readonly bool _ownsTempRoot;
    public string DbPath { get; }
    public string NoBackupDir { get; }
    public string Password { get; }
    public IWebDavClient Server { get; }

    public StorageOptions Storage { get; private set; }
    public SqliteDiaryRepository DiaryRepo { get; private set; }
    public SqliteDiaryCategoryRepository CategoryRepo { get; private set; }
    public SqliteSyncStore LocalStore { get; private set; }
    public SqliteSyncV4Store V4Store { get; private set; }
    public DiaryEncryptionSession Session { get; private set; }

    public static async Task<V4TestDevice> CreateAsync(
        IWebDavClient server,
        string? password = null,
        string? sharedTempRoot = null,
        V4TestDevice? joinFrom = null)
    {
        var root = sharedTempRoot ?? Path.Combine(Path.GetTempPath(), "Shiguang.S4C", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "device.db");
        var noBackup = Path.Combine(root, "no-backup");
        Directory.CreateDirectory(noBackup);
        var pwd = password ?? joinFrom?.Password ?? "s4c-synthetic-password";

        var storage = new StorageOptions(dbPath);
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;

        if (joinFrom is not null)
        {
            // Real multi-device join: copy wrapped key material (DiaryEncryptionMeta)
            // from the library creator and unlock with the shared library password.
            var meta = await joinFrom.DiaryRepo.GetMetaAsync()
                ?? throw new InvalidOperationException("Source device has no DiaryEncryptionMeta.");
            await diary.SaveMetaAsync(meta);
            var unlock = await session.UnlockAsync(pwd);
            if (unlock != DiaryUnlockResult.Success)
            {
                throw new InvalidOperationException($"Joining device failed to unlock: {unlock}");
            }
        }
        else
        {
            var kdf = new VaultKdfParameters(
                MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
                Salt: SHA256.HashData(Encoding.UTF8.GetBytes(pwd)).AsSpan(0, VaultKdfParameters.SaltSizeBytes).ToArray());
            await session.SetupAsync(pwd, kdf);
        }

        var categoryRepo = new SqliteDiaryCategoryRepository(storage);
        var localStore = new SqliteSyncStore(storage) { EncryptionSession = session };
        var v4Store = new SqliteSyncV4Store(storage);
        await v4Store.EnsureSchemaAsync();

        return new V4TestDevice(root, dbPath, noBackup, pwd, server, storage, diary, categoryRepo, localStore, v4Store, session, ownsTempRoot: sharedTempRoot is null);
    }

    private V4TestDevice(
        string root, string dbPath, string noBackup, string pwd,
        IWebDavClient server, StorageOptions storage, SqliteDiaryRepository diary,
        SqliteDiaryCategoryRepository categoryRepo, SqliteSyncStore localStore,
        SqliteSyncV4Store v4Store, DiaryEncryptionSession session, bool ownsTempRoot)
    {
        TempRoot = root;
        _ownsTempRoot = ownsTempRoot;
        DbPath = dbPath;
        NoBackupDir = noBackup;
        Password = pwd;
        Server = server;
        Storage = storage;
        DiaryRepo = diary;
        CategoryRepo = categoryRepo;
        LocalStore = localStore;
        V4Store = v4Store;
        Session = session;
    }

    /// <summary>
    /// Simulates a full process restart: destroys old repository/session/store instances
    /// and re-opens the exact SQLite database file from disk.
    /// </summary>
    public async Task ReopenAsync(string? unlockPassword = null)
    {
        Storage = new StorageOptions(DbPath);
        DiaryRepo = new SqliteDiaryRepository(Storage);
        Session = new DiaryEncryptionSession(DiaryRepo);
        DiaryRepo.EncryptionSession = Session;
        var unlockResult = await Session.UnlockAsync(unlockPassword ?? Password);
        if (unlockResult != DiaryUnlockResult.Success)
        {
            throw new InvalidOperationException($"Failed to unlock DiaryEncryptionSession after reopen: {unlockResult}");
        }

        CategoryRepo = new SqliteDiaryCategoryRepository(Storage);
        LocalStore = new SqliteSyncStore(Storage) { EncryptionSession = Session };
        V4Store = new SqliteSyncV4Store(Storage);
    }

    public ContentSyncEngineV4 CreateEngine(ContentSyncV4Options? options = null) =>
        new(
            Server,
            LocalStore,
            V4Store,
            Session,
            options ?? new ContentSyncV4Options { NoBackupDirectory = NoBackupDir });

    public async Task<string> EnsureDeviceIdAsync() =>
        await LocalStore.EnsureDeviceIdAsync(NoBackupDir);

    public async Task<DiaryEntry> SaveEntryAsync(
        string title,
        string content,
        Guid? id = null,
        DateOnly? date = null,
        Guid? categoryId = null)
    {
        var existing = id.HasValue ? await DiaryRepo.GetByIdAsync(id.Value) : null;
        var bookId = existing?.BookId ?? await GetDefaultBookIdAsync();
        var entry = existing ?? new DiaryEntry
        {
            Id = id ?? Guid.NewGuid(),
            BookId = bookId,
            DirectoryId = DirectoryDefaults.LifeDiaryId,
            DiaryDate = date ?? new DateOnly(2026, 12, 25),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        entry.Title = title;
        entry.Content = content;
        entry.CategoryId = categoryId;
        entry.UpdatedAt = DateTimeOffset.UtcNow;
        await DiaryRepo.SaveAsync(entry);
        return entry;
    }

    public async Task<DiaryCategory> SaveCategoryAsync(string name, Guid? id = null) =>
        await CategoryRepo.CreateAsync(name);

    private async Task<Guid> GetDefaultBookIdAsync()
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id FROM DiaryBooks ORDER BY CreatedAt LIMIT 1;";
        var raw = await cmd.ExecuteScalarAsync() as string;
        return Guid.TryParse(raw, out var g) ? g : Guid.Empty;
    }

    public async Task<IReadOnlyList<DiaryEntry>> GetAllEntriesAsync()
    {
        var live = await DiaryRepo.ListAsync();
        var deleted = await DiaryRepo.ListDeletedAsync();
        return live.Concat(deleted).OrderBy(e => e.Id).ToList();
    }

    public async Task<int> ExecuteNonQueryAsync(string sql)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteNonQueryAsync();
    }

    public async Task<long> ExecuteScalarLongAsync(string sql)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync();
        return value is null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
    }

    public void Dispose()
    {
        // A shared root belongs to the caller (e.g. the child-process
        // crash test reopens the same DB after Dispose): deleting it
        // here destroyed the seeded database on Linux, where open
        // SQLite files can be unlinked, and the crash test then ran
        // against a fresh empty DB.
        if (!_ownsTempRoot)
        {
            return;
        }
        try
        {
            Directory.Delete(TempRoot, recursive: true);
        }
        catch
        {
        }
    }
}
