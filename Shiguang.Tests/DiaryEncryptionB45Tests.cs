using FuX.Core.Aot.Localization;
using Microsoft.Data.Sqlite;
using Shiguang.App.ViewModels;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Phase 3 B4.5 (plan §六.1 / M12): the gap B4 left behind — an
/// entry whose ciphertext fails to decrypt opens in the editor with
/// the empty placeholder, and the 10-second auto-save would then
/// encrypt that empty placeholder over the stored ciphertext and
/// lose the entry. The content-save gate refuses any save of a
/// <c>DecryptionFailed</c> entry (manual, auto-save, switch/close —
/// they all funnel through the same guard), the editor says so in
/// the status bar instead of failing silently, and a fresh
/// decryptable read saves normally again. Fast KDF (8 MiB / 1 / 1)
/// throughout, following <see cref="DiaryEncryptionB4Tests"/>.
/// </summary>
public sealed class DiaryEncryptionB45Tests
{
    private const string DiaryPassword = "correct horse battery staple";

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

    private sealed record Fixture(
        string DatabasePath,
        SqliteDiaryRepository Repository,
        DiaryEncryptionSession Session,
        DiaryLockCoordinator Coordinator);

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var path = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(path));
        var session = new DiaryEncryptionSession(repository);
        repository.EncryptionSession = session;
        var coordinator = new DiaryLockCoordinator();
        repository.LockCoordinator = coordinator;
        await session.InitializeAsync();
        return new Fixture(path, repository, session, coordinator);
    }

    private static async Task<DiaryEntry> SeedEntryAsync(
        SqliteDiaryRepository repository, string content, string title = "标题")
    {
        var entry = new DiaryEntry
        {
            Title = title,
            Content = content,
            DiaryDate = DateOnly.FromDateTime(DateTime.Today),
        };
        await repository.SaveAsync(entry);
        return entry;
    }

    private static async Task SetupUnlockedAsync(Fixture fixture)
    {
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        Assert.True(fixture.Session.HasEncryption);
        Assert.True(fixture.Session.IsUnlocked);
    }

    private static async Task<(string Content, string UpdatedAt, int WordCount)> ReadRawRowAsync(string databasePath, Guid id)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Content, UpdatedAt, WordCount FROM DiaryEntries WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetString(1), reader.GetInt32(2));
    }

    private static async Task WriteRawContentAsync(string databasePath, Guid id, string content)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryEntries SET Content = $content WHERE Id = $id;";
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$id", id.ToString());
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    /// <summary>Tamper one base64 character of the stored envelope (keeps it valid base64, breaks GCM authentication).</summary>
    private static async Task TamperContentAsync(string databasePath, Guid id)
    {
        var (raw, _, _) = await ReadRawRowAsync(databasePath, id);
        var tampered = raw.ToCharArray();
        tampered[10] = tampered[10] == 'A' ? 'B' : 'A';
        await WriteRawContentAsync(databasePath, id, new string(tampered));
    }

    private static DiaryEditorViewModel CreateEditor(IDiaryRepository repository)
    {
        return new DiaryEditorViewModel(
            repository,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
    }

    /// <summary>
    /// The status text is localized: pin the process-wide localizer
    /// to zh before asserting the Chinese string (same pattern as
    /// <see cref="DesktopLocalizationTests"/>).
    /// </summary>
    private static void EnsureChineseUi()
    {
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    [Fact]
    public async Task Repository_Save_RefusesDecryptionFailedEntry_RowByteIdentical()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var entry = await SeedEntryAsync(fixture.Repository, "不可丢失的正文内容", "重要的一篇");

        // The editor's read of the tampered row: empty placeholder,
        // flagged — exactly what an auto-save tick would otherwise
        // encrypt over the ciphertext. The "before" snapshot is
        // taken AFTER tampering: the assertion is that the refused
        // save changes nothing relative to the state at refusal time.
        await TamperContentAsync(fixture.DatabasePath, entry.Id);
        var before = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        var failed = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(failed);
        Assert.True(failed.DecryptionFailed);
        Assert.Equal(string.Empty, failed.Content);
        Assert.True(failed.IsEncrypted);

        var updatedAtBefore = failed.UpdatedAt;
        var wordCountBefore = failed.WordCount;

        var refused = await Assert.ThrowsAsync<DiaryDecryptionFailedException>(
            () => fixture.Repository.SaveAsync(failed));
        Assert.Contains("failed to decrypt", refused.Message);

        // The row is byte-identical: ciphertext, UpdatedAt and
        // WordCount all untouched.
        var after = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.Equal(before.Content, after.Content);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.WordCount, after.WordCount);

        // The refused save leaves the in-memory entry exactly as it
        // was, so the editor can retry it after a fresh read.
        Assert.Equal(updatedAtBefore, failed.UpdatedAt);
        Assert.Equal(wordCountBefore, failed.WordCount);
        Assert.Equal(string.Empty, failed.Content);
        Assert.True(failed.DecryptionFailed);
    }

    [Fact]
    public async Task Editor_AutoSave_RefusesDecryptionFailedEntry_AndShowsUndecryptable()
    {
        EnsureChineseUi();
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var entry = await SeedEntryAsync(fixture.Repository, "不可丢失的正文内容", "重要的一篇");
        await TamperContentAsync(fixture.DatabasePath, entry.Id);
        // Snapshot after tampering: the refused save must change
        // nothing relative to the state at refusal time.
        var before = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        var failed = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(failed);
        Assert.True(failed.DecryptionFailed);

        var editor = CreateEditor(fixture.Repository);
        editor.LoadEntry(failed);
        Assert.True(editor.IsDecryptionFailed);

        // The status bar names the problem from the moment the entry
        // opens — no silent failure, no waiting for a save attempt.
        Assert.Equal("该篇无法解密，未保存。请检查加密状态或重新解锁后重试。", editor.GetStatus().SaveState);

        // The user types into the empty editor; the 10-second
        // auto-save tick fires. It must not throw (the tick swallows
        // failures) and must not land.
        editor.Content = "<p>新敲的字</p>";
        Assert.True(editor.IsDirty);
        var savedAtBefore = editor.LastSavedAt;
        await editor.SaveAsync(isAutoSave: true);

        Assert.True(editor.IsDirty);
        Assert.True(editor.SaveBlockedDecryptionFailed);
        Assert.Equal(savedAtBefore, editor.LastSavedAt);
        Assert.Equal("该篇无法解密，未保存。请检查加密状态或重新解锁后重试。", editor.GetStatus().SaveState);

        var after = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.Equal(before.Content, after.Content);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.WordCount, after.WordCount);
    }

    [Fact]
    public async Task Editor_ManualSave_RefusesDecryptionFailedEntry()
    {
        EnsureChineseUi();
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var entry = await SeedEntryAsync(fixture.Repository, "不可丢失的正文内容", "重要的一篇");
        await TamperContentAsync(fixture.DatabasePath, entry.Id);
        // Snapshot after tampering: the refused save must change
        // nothing relative to the state at refusal time.
        var before = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        var failed = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(failed);

        var editor = CreateEditor(fixture.Repository);
        editor.LoadEntry(failed);
        editor.Content = "<p>手动保存的尝试</p>";
        var savedAtBefore = editor.LastSavedAt;

        // Must not throw (the manual-save path is async void in the
        // view) and must not report the entry as saved.
        await editor.SaveAsync();

        Assert.True(editor.IsDirty);
        Assert.True(editor.SaveBlockedDecryptionFailed);
        Assert.Equal(savedAtBefore, editor.LastSavedAt);

        var after = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.Equal(before.Content, after.Content);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.WordCount, after.WordCount);
    }

    [Fact]
    public async Task Editor_UnlockedDecryptableSameEntry_SavesNormallyAgain()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var entry = await SeedEntryAsync(fixture.Repository, "不可丢失的正文内容", "重要的一篇");
        var original = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);

        // Tamper → the editor's save is refused and the row survives.
        await TamperContentAsync(fixture.DatabasePath, entry.Id);
        var failed = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(failed);
        Assert.True(failed.DecryptionFailed);
        var editor = CreateEditor(fixture.Repository);
        editor.LoadEntry(failed);
        editor.Content = "<p>写了也白写</p>";
        await editor.SaveAsync(isAutoSave: true);
        Assert.True(editor.SaveBlockedDecryptionFailed);

        // The stored bytes are restored (e.g. the key / backup the
        // user checked is back in place) and the diary goes through
        // a lock → unlock cycle. A fresh read decrypts again.
        await WriteRawContentAsync(fixture.DatabasePath, entry.Id, original.Content);
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));
        var recovered = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(recovered);
        Assert.False(recovered.DecryptionFailed);
        Assert.Equal("不可丢失的正文内容", recovered.Content);

        // The same editor, the same entry, now decryptable: the
        // guard is per-read-state, not sticky — saving works again.
        editor.LoadEntry(recovered);
        Assert.False(editor.IsDecryptionFailed);
        Assert.False(editor.SaveBlockedDecryptionFailed);
        editor.Content = "<p>恢复后新写的正文</p>";
        await editor.SaveAsync();

        Assert.False(editor.IsDirty);
        Assert.False(editor.SaveBlockedDecryptionFailed);
        var saved = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(saved);
        Assert.Equal("<p>恢复后新写的正文</p>", saved.Content);
        Assert.False(saved.DecryptionFailed);
        var after = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.NotEqual(original.Content, after.Content);
        Assert.True(DateTimeOffset.Parse(after.UpdatedAt) > DateTimeOffset.Parse(original.UpdatedAt));
        Assert.True(after.WordCount > 0);
    }

    [Fact]
    public async Task Repository_Save_AllowsGenuinelyEmptyEncryptedEntry()
    {
        // The discriminator is the flag, not emptiness: an encrypted
        // entry whose (empty) body decrypts fine must stay saveable —
        // otherwise clearing an entry would be impossible.
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var entry = await SeedEntryAsync(fixture.Repository, string.Empty, "空篇");
        var read = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(read);
        Assert.False(read.DecryptionFailed);
        Assert.True(read.IsEncrypted);

        read.Content = "后来补写的内容";
        await fixture.Repository.SaveAsync(read);

        var saved = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(saved);
        Assert.Equal("后来补写的内容", saved.Content);
        Assert.False(saved.DecryptionFailed);
    }
}
