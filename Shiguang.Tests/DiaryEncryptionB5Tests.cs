using System.Text;
using FuX.Core.Aot.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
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
/// Phase 3 B5 (plan §八 B5, §八验收 1–12): the acceptance batch.
/// B1–B4.5 already prove most checklist items at the service level
/// (see the per-item map in the acceptance report); this file pins
/// the B5 small fix (template save-as on an undecryptable entry),
/// the acceptance-level raw-SQL / file-residue checks, and the KDF
/// calibration wiring seam. Fast KDF (8 MiB / 1 / 1) throughout.
/// </summary>
public sealed class DiaryEncryptionB5Tests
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
        DiaryBulkEncryptionJob Job,
        DiarySearchIndexRebuildJob RebuildJob,
        DiaryLockCoordinator Coordinator);

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var path = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(path));
        var session = new DiaryEncryptionSession(repository);
        repository.EncryptionSession = session;
        var coordinator = new DiaryLockCoordinator();
        repository.LockCoordinator = coordinator;
        var job = new DiaryBulkEncryptionJob(session, repository);
        var rebuildJob = new DiarySearchIndexRebuildJob(session, repository);
        repository.SearchIndexRebuildJob = rebuildJob;
        await session.InitializeAsync();
        return new Fixture(path, repository, session, job, rebuildJob, coordinator);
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

    private static async Task TamperContentAsync(string databasePath, Guid id)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT Content FROM DiaryEntries WHERE Id = $id;";
        read.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var raw = reader.GetString(0);
        await reader.CloseAsync();
        var tampered = raw.ToCharArray();
        tampered[10] = tampered[10] == 'A' ? 'B' : 'A';
        await using var write = connection.CreateCommand();
        write.CommandText = "UPDATE DiaryEntries SET Content = $content WHERE Id = $id;";
        write.Parameters.AddWithValue("$content", new string(tampered));
        write.Parameters.AddWithValue("$id", id.ToString());
        Assert.Equal(1, await write.ExecuteNonQueryAsync());
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return false;
        }

        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private static void EnsureChineseUi()
    {
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    // --- B5 small fix: template save-as on an undecryptable entry ------

    [Fact]
    public async Task TemplateSaveAs_RefusesDecryptionFailedEntry_Mobile()
    {
        EnsureChineseUi();
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var entry = await SeedEntryAsync(fixture.Repository, "不可丢失的正文内容", "重要的一篇");
        await TamperContentAsync(fixture.DatabasePath, entry.Id);
        var failed = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(failed);
        Assert.True(failed.DecryptionFailed);

        var editor = new DiaryEditorViewModel(
            fixture.Repository,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
        editor.LoadEntry(failed);
        Assert.True(editor.IsDecryptionFailed);

        var templateService = new FakeTemplateService();
        var session = new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(fixture.Repository),
            fixture.Repository,
            new FakeFilePickerService(),
            new MobileCardActionsViewModel(
                fixture.Repository, new FakeTagRepository(),
                new RecordingShareService(), new RecordingClipboardService()),
            templateService);
        string? status = null;
        session.StatusMessageRequested += message => status = message;

        await session.SaveAsTemplateCommand.ExecuteAsync(null);

        Assert.Empty(templateService.Templates);
        Assert.Equal("该篇无法解密，未保存。请检查加密状态或重新解锁后重试。", status);
    }

    [Fact]
    public async Task TemplateSaveAs_SavesNormally_WhenEntryDecrypts()
    {
        EnsureChineseUi();
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var entry = await SeedEntryAsync(fixture.Repository, "可以另存的正文内容", "正常的一篇");
        var readable = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.NotNull(readable);
        Assert.False(readable.DecryptionFailed);

        var editor = new DiaryEditorViewModel(
            fixture.Repository,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
        editor.LoadEntry(readable);
        Assert.False(editor.IsDecryptionFailed);

        var templateService = new FakeTemplateService();
        var session = new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(fixture.Repository),
            fixture.Repository,
            new FakeFilePickerService(),
            new MobileCardActionsViewModel(
                fixture.Repository, new FakeTagRepository(),
                new RecordingShareService(), new RecordingClipboardService()),
            templateService);
        string? status = null;
        session.StatusMessageRequested += message => status = message;

        await session.SaveAsTemplateCommand.ExecuteAsync(null);

        var saved = Assert.Single(templateService.Templates);
        Assert.Contains("可以另存的正文内容", saved.Content);
        Assert.Equal("已保存为模板", status);
    }

    // --- Acceptance 1 + 6: raw SQLite + file-level residue --------------

    [Fact]
    public async Task RawSql_NoPlaintextInContentColumn_AndNoPlaintextResidueInFile()
    {
        // Acceptance 1 (direct SQLite read) and 6 (file-level抽查):
        // after the bulk job, neither the Content column nor any byte
        // of the database file (or its WAL sidecars) may contain the
        // encrypted entries' plaintext.
        const string canary = "B5CanaryQ4w8Rt1";
        var fixture = await CreateFixtureAsync();
        var first = await SeedEntryAsync(fixture.Repository, $"第一篇正文 {canary} 秘密。", "第一篇");
        var second = await SeedEntryAsync(fixture.Repository, $"第二篇正文 {canary} 秘密。", "第二篇");
        await SetupUnlockedAsync(fixture);
        var (_, bulk) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, bulk.FinalState);

        await using var connection = new SqliteConnection($"Data Source={fixture.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Content, Encryption FROM DiaryEntries;";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = 0;
        while (await reader.ReadAsync())
        {
            rows++;
            Assert.Equal(1, reader.GetInt32(1));
            Assert.DoesNotContain(canary, reader.GetString(0));
        }

        Assert.Equal(2, rows);
        Assert.Equal(0, await CountRowsAsync(fixture.DatabasePath,
            "SELECT COUNT(*) FROM DiaryEntries WHERE Encryption = 0;"));

        var needle = Encoding.UTF8.GetBytes(canary);
        Assert.False(
            ContainsSequence(await File.ReadAllBytesAsync(fixture.DatabasePath), needle),
            "the canary plaintext must not remain in the database file after bulk encryption + VACUUM");
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = fixture.DatabasePath + suffix;
            if (File.Exists(sidecar))
            {
                Assert.False(
                    ContainsSequence(await File.ReadAllBytesAsync(sidecar), needle),
                    $"the canary plaintext must not remain in the {suffix} sidecar");
            }
        }

        // The titles stay visible by design (plan §一.1) — and the
        // decrypted read still returns the original plaintext.
        var reopened = await fixture.Repository.GetByIdAsync(first.Id);
        Assert.NotNull(reopened);
        Assert.Contains(canary, reopened.Content);
        var reopenedSecond = await fixture.Repository.GetByIdAsync(second.Id);
        Assert.NotNull(reopenedSecond);
        Assert.Contains(canary, reopenedSecond.Content);
    }

    private static async Task<long> CountRowsAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // --- Acceptance 12 wiring seam: the calibration sink ----------------

    [Fact]
    public async Task UnlockTimingSink_ReceivesDerivationTime_OnUnlock()
    {
        // The AppBootstrapper wiring (B5) plugs
        // UnlockDurationStatistics.AddSample into this sink; the seam
        // itself is verified here — a successful unlock reports one
        // positive Argon2id derivation time. The verdict still waits
        // for S23 Ultra cold-start samples (n ≥ 5); VM timings are
        // not calibration evidence.
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var statistics = new UnlockDurationStatistics();
        fixture.Session.UnlockTimingSink = statistics.AddSample;

        fixture.Session.Lock();
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));

        Assert.Equal(1, statistics.SampleCount);
        Assert.False(statistics.IsReady);
        Assert.Null(statistics.Median);
    }

    [Fact]
    public void AppBootstrapper_WiresUnlockTimingSink()
    {
        // The production composition root must plug the calibration
        // sink in (B5); a null sink would silently drop every device
        // sample and leave the M16 verdict with no data.
        LocalizationTestHost.ReleaseUiObservers();
        using var provider = AppBootstrapper.BuildServiceProvider();
        var session = provider.GetRequiredService<IDiaryEncryptionSession>();
        Assert.NotNull(session.UnlockTimingSink);
        Assert.NotNull(provider.GetRequiredService<UnlockDurationStatistics>());
    }

    // --- Acceptance 9 (STJ part): meta record + KDF string -------------

    [Fact]
    public void DiaryJsonContext_MetaRecordRoundTrips_AndKdfStringRoundTrips()
    {
        // The only JSON in the encryption domain is the key-material
        // record, and it goes through DiaryJsonContext (source
        // generation, no reflection). The KDF parameter string itself
        // is a manual Serialize()/TryParse() format and never touches
        // JsonSerializer. There is no sync DTO in this batch (sync is
        // a later phase) — nothing else to put through STJ.
        var parameters = new VaultKdfParameters(
            MemorySizeKiB: 64 * 1024,
            Iterations: 3,
            DegreeOfParallelism: 4,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]);
        var serialized = parameters.Serialize();
        Assert.True(VaultKdfParameters.TryParse(serialized, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(parameters.MemorySizeKiB, parsed!.MemorySizeKiB);
        Assert.Equal(parameters.Iterations, parsed.Iterations);
        Assert.Equal(parameters.DegreeOfParallelism, parsed.DegreeOfParallelism);

        var now = DateTimeOffset.UtcNow;
        var record = new DiaryEncryptionMetaRecord(
            FormatVersion: 1,
            KeyVersion: 1,
            KdfParameters: serialized,
            WrappedDiaryKey: new byte[] { 1, 2, 3 },
            VerificationBlob: new byte[] { 4, 5, 6 },
            CreatedAt: now,
            UpdatedAt: now);
        var json = record.ToJson();
        var restored = DiaryEncryptionMetaRecord.FromJson(json);
        Assert.NotNull(restored);
        // (Record equality would compare the byte[] properties by
        // reference, so compare field by field instead.)
        Assert.Equal(record.FormatVersion, restored!.FormatVersion);
        Assert.Equal(record.KeyVersion, restored.KeyVersion);
        Assert.Equal(record.KdfParameters, restored.KdfParameters);
        Assert.Equal(record.WrappedDiaryKey, restored.WrappedDiaryKey);
        Assert.Equal(record.VerificationBlob, restored.VerificationBlob);
        Assert.Equal(record.CreatedAt, restored.CreatedAt);
        Assert.Equal(record.UpdatedAt, restored.UpdatedAt);
    }
}
