using System.Security.Cryptography;
using System.Text;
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
/// Phase 3 B3 (plan §八 B3, §四/§五.2/§五.3/§六.5, M7/M9/M13, L8(b)):
/// the password flows, the bulk-encryption job (CAS, round-trip,
/// interrupt/resume, close gate), the intermediate state, and the
/// save ↔ lock mutual exclusion. No UI here beyond the mobile card
/// snippet (the unlock/setup pages are thin bindings over the service
/// covered below).
///
/// Fast KDF (8 MiB / 1 / 1) throughout, following
/// <see cref="DiaryEncryptionBoundaryTests"/>; production tiers are
/// pinned by the fork vectors in
/// <see cref="Argon2idForkCompatibilityTests"/>.
/// </summary>
public sealed class DiaryEncryptionB3Tests
{
    private const string DiaryPassword = "correct horse battery staple";
    private const string NewPassword = "another correct horse battery";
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

    private sealed record Fixture(
        string DatabasePath,
        SqliteDiaryRepository Repository,
        DiaryEncryptionSession Session,
        DiaryBulkEncryptionJob Job,
        DiarySearchIndexRebuildJob RebuildJob,
        DiaryEncryptionService Service,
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
        var service = new DiaryEncryptionService(session, repository, repository, repository, job, rebuildJob);
        await session.InitializeAsync();
        return new Fixture(path, repository, session, job, rebuildJob, service, coordinator);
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

    private static async Task<(string Content, int Encryption, string UpdatedAt, int WordCount)> ReadRawRowAsync(
        string databasePath, Guid id)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Content, Encryption, UpdatedAt, WordCount FROM DiaryEntries WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3));
    }

    private static async Task SetRawContentAsync(string databasePath, Guid id, string content)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryEntries SET Content = $content WHERE Id = $id;";
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$id", id.ToString());
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task SetupUnlockedAsync(Fixture fixture)
    {
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        Assert.True(fixture.Session.HasEncryption);
        Assert.True(fixture.Session.IsUnlocked);
    }

    // --- Password policy (§四.4 / M7) ---------------------------------

    [Fact]
    public void PasswordPolicy_MinLengthIsEight_AndStrengthIsHinted()
    {
        Assert.Equal(8, DiaryPasswordPolicy.MinLength);
        Assert.False(DiaryPasswordPolicy.IsLongEnough("1234567"));
        Assert.True(DiaryPasswordPolicy.IsLongEnough("12345678"));
        Assert.NotNull(DiaryPasswordPolicy.ValidateNewPassword("1234567", "1234567"));
        Assert.NotNull(DiaryPasswordPolicy.ValidateNewPassword("12345678", "12345679"));
        Assert.Null(DiaryPasswordPolicy.ValidateNewPassword("12345678", "12345678"));
        Assert.False(string.IsNullOrWhiteSpace(DiaryPasswordPolicy.EvaluateStrength("correct horse battery staple").Label));
    }

    [Fact]
    public void ForgetCopy_ThreeWordingsArePresentAndDistinct()
    {
        Assert.Contains("没有任何找回方式", DiaryEncryptionCopy.ForgetIsUnrecoverable);
        Assert.Contains("永久丢失", DiaryEncryptionCopy.ForgetConfirmationCheckbox);
        Assert.Contains("明文将上传", DiaryEncryptionCopy.SyncSettingsPlaceholder);
        Assert.Contains("口令相同不等于密钥相同", DiaryEncryptionCopy.ReuseIsNotSameKey);
        Assert.Contains("附件名", DiaryEncryptionCopy.TitleAndAttachmentNamesNotEncrypted);
    }

    // --- Setup / unlock / throttle (§四) -------------------------------

    [Fact]
    public async Task Setup_RejectsShortPassword_AndRequiresAcknowledgement()
    {
        var fixture = await CreateFixtureAsync();
        Assert.Equal(
            DiaryPasswordSetupResult.TooShort,
            await fixture.Service.SetupAsync("short", "short", forgetAcknowledged: true));
        Assert.Equal(
            DiaryPasswordSetupResult.NotAcknowledged,
            await fixture.Service.SetupAsync(DiaryPassword, DiaryPassword, forgetAcknowledged: false));
        Assert.False(fixture.Session.HasEncryption);
        Assert.Null(await fixture.Repository.GetMetaAsync());
    }

    [Fact]
    public async Task Setup_CreatesMetaRow_Unlocks_AndKeyVersionStaysOne()
    {
        var fixture = await CreateFixtureAsync();
        Assert.Equal(
            DiaryPasswordSetupResult.Success,
            await fixture.Service.SetupAsync(DiaryPassword, DiaryPassword, forgetAcknowledged: true));
        var meta = await fixture.Repository.GetMetaAsync();
        Assert.NotNull(meta);
        Assert.Equal(1, meta.FormatVersion);
        Assert.Equal(1, meta.KeyVersion);
        Assert.Equal(
            DiaryPasswordSetupResult.AlreadySetup,
            await fixture.Service.SetupAsync(DiaryPassword, DiaryPassword, forgetAcknowledged: true));
    }

    [Fact]
    public async Task Unlock_WrongPasswordFails_AndThrottleKicksIn()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        fixture.Session.Lock();
        Assert.False(fixture.Session.IsUnlocked);

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(DiaryUnlockResult.WrongPassword, await fixture.Session.UnlockAsync(WrongPassword));
        }

        Assert.Equal(DiaryUnlockResult.Throttled, await fixture.Session.UnlockAsync(WrongPassword));
        Assert.Equal(DiaryUnlockResult.Throttled, await fixture.Session.UnlockAsync(DiaryPassword));
        Assert.True(fixture.Session.UnlockWaitRemaining(DateTimeOffset.UtcNow) > TimeSpan.Zero);
    }

    [Fact]
    public async Task Session_SetupAsync_RejectsShortPasswordDirectly()
    {
        var fixture = await CreateFixtureAsync();
        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Session.SetupAsync("short", FastParameters()));
        Assert.False(fixture.Session.HasEncryption);
    }

    // --- Change password (§三.1/§七) -----------------------------------

    [Fact]
    public async Task ChangePassword_OldFails_NewWorks_EntriesUntouched_KeyVersionUnchanged()
    {
        var fixture = await CreateFixtureAsync();
        var entry = await SeedEntryAsync(fixture.Repository, "改口令前的内容");
        var before = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        await SetupUnlockedAsync(fixture);
        var (_, result) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, result.FinalState);

        var metaBefore = await fixture.Repository.GetMetaAsync();
        var encryptedBefore = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.Equal(1, encryptedBefore.Encryption);

        Assert.Equal(
            DiaryPasswordChangeResult.WrongCurrentPassword,
            await fixture.Service.ChangePasswordAsync(WrongPassword, NewPassword, NewPassword));
        Assert.Equal(
            DiaryPasswordChangeResult.Success,
            await fixture.Service.ChangePasswordAsync(DiaryPassword, NewPassword, NewPassword));

        var metaAfter = await fixture.Repository.GetMetaAsync();
        Assert.NotNull(metaAfter);
        Assert.Equal(1, metaAfter.KeyVersion);
        Assert.NotEqual(metaBefore!.WrappedDiaryKey, metaAfter.WrappedDiaryKey);

        // The old password is dead; the new one opens every entry.
        fixture.Session.Lock();
        Assert.Equal(DiaryUnlockResult.WrongPassword, await fixture.Session.UnlockAsync(DiaryPassword));
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(NewPassword));
        var reopened = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.Equal("改口令前的内容", reopened!.Content);

        // No entry was rewritten: UpdatedAt / WordCount / ciphertext untouched.
        var after = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.Equal(encryptedBefore.UpdatedAt, after.UpdatedAt);
        Assert.Equal(encryptedBefore.WordCount, after.WordCount);
        Assert.Equal(encryptedBefore.Content, after.Content);
        Assert.Equal(before.WordCount, after.WordCount);
    }

    // --- Bulk forward job (§五.2 / M9) ---------------------------------

    [Fact]
    public async Task BulkForward_EncryptsAll_RoundTrips_AndKeepsUpdatedAtAndWordCount()
    {
        var fixture = await CreateFixtureAsync();
        var originals = new Dictionary<Guid, (string Content, string UpdatedAt, int WordCount)>();
        for (var i = 0; i < 5; i++)
        {
            var entry = await SeedEntryAsync(fixture.Repository, $"第 {i} 篇正文，含中文与 emoji 📝");
            var raw = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
            originals[entry.Id] = (entry.Content, raw.UpdatedAt, raw.WordCount);
        }

        await SetupUnlockedAsync(fixture);
        var (started, result) = await fixture.Job.RunEncryptAsync();
        Assert.True(started);
        Assert.Equal(DiaryBulkJobState.Completed, result.FinalState);
        Assert.Equal(5, result.Processed);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, result.Remaining);

        foreach (var (id, original) in originals)
        {
            var raw = await ReadRawRowAsync(fixture.DatabasePath, id);
            Assert.Equal(1, raw.Encryption);
            Assert.Equal(original.UpdatedAt, raw.UpdatedAt);
            Assert.Equal(original.WordCount, raw.WordCount);
            var reopened = await fixture.Repository.GetByIdAsync(id);
            Assert.Equal(original.Content, reopened!.Content);
        }
    }

    [Fact]
    public async Task BulkForward_CasConflict_KeepsUserEdit_AndEncryptsItOnReRead()
    {
        var fixture = await CreateFixtureAsync();
        var edited = await SeedEntryAsync(fixture.Repository, "会被用户改掉的旧正文");
        var other = await SeedEntryAsync(fixture.Repository, "不动的另一篇");
        await SetupUnlockedAsync(fixture);

        var editedOnce = false;
        fixture.Job.OnRowReadAsync = async row =>
        {
            if (!editedOnce && row.Id == edited.Id)
            {
                editedOnce = true;
                // The user edits + saves AFTER the job read the row:
                // the job's CAS must fail and the edit must survive.
                var fresh = await fixture.Repository.GetByIdAsync(edited.Id);
                fresh!.Content = "用户在后的编辑，必须保留";
                await fixture.Repository.SaveAsync(fresh);
            }
        };

        var (started, result) = await fixture.Job.RunEncryptAsync();
        Assert.True(started);
        Assert.Equal(DiaryBulkJobState.Completed, result.FinalState);

        var reopened = await fixture.Repository.GetByIdAsync(edited.Id);
        Assert.Equal("用户在后的编辑，必须保留", reopened!.Content);
        Assert.True(reopened.IsEncrypted);
        Assert.Equal("不动的另一篇", (await fixture.Repository.GetByIdAsync(other.Id))!.Content);
    }

    [Fact]
    public async Task BulkForward_InterruptThenResume_LosesNothing_AndProcessesNothingTwice()
    {
        var fixture = await CreateFixtureAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var entry = await SeedEntryAsync(fixture.Repository, $"断点续跑第 {i} 篇");
            ids.Add(entry.Id);
        }

        await SetupUnlockedAsync(fixture);
        using var cts = new CancellationTokenSource();
        var reads = 0;
        fixture.Job.OnRowReadAsync = _ =>
        {
            if (++reads >= 3)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        };

        var (_, first) = await fixture.Job.RunEncryptAsync(cts.Token);
        Assert.Equal(DiaryBulkJobState.Paused, first.FinalState);
        Assert.True(first.Remaining > 0);
        Assert.True(first.Processed < 6);

        fixture.Job.OnRowReadAsync = null;
        var (_, second) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, second.FinalState);
        Assert.Equal(0, second.Remaining);
        Assert.Equal(2, first.Processed);
        Assert.Equal(6, second.Processed); // cumulative across the resume — no row processed twice

        foreach (var id in ids)
        {
            var reopened = await fixture.Repository.GetByIdAsync(id);
            Assert.True(reopened!.IsEncrypted);
            Assert.StartsWith("断点续跑第", reopened.Content);
        }
    }

    [Fact]
    public async Task BulkForward_NewWriteDuringJob_IsEncryptedDirectly_AndNotOverwrittenByJob()
    {
        var fixture = await CreateFixtureAsync();
        await SeedEntryAsync(fixture.Repository, "作业开始前已有的旧篇");
        await SetupUnlockedAsync(fixture);

        var wroteNew = false;
        fixture.Job.OnRowReadAsync = async _ =>
        {
            if (!wroteNew)
            {
                wroteNew = true;
                await SeedEntryAsync(fixture.Repository, "作业期间新写的日记");
            }
        };

        var (_, result) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, result.FinalState);

        var all = await fixture.Repository.ListAsync();
        Assert.Equal(2, all.Count);
        var fresh = all.First(entry => entry.Content == "作业期间新写的日记");
        Assert.True(fresh.IsEncrypted);
    }

    [Fact]
    public async Task BulkForward_PausesOnLock_AndResumesAfterUnlock()
    {
        var fixture = await CreateFixtureAsync();
        await SeedEntryAsync(fixture.Repository, "第一篇");
        await SeedEntryAsync(fixture.Repository, "第二篇");
        await SetupUnlockedAsync(fixture);

        fixture.Job.OnRowReadAsync = _ =>
        {
            // Auto-lock lands mid-run: the job must pause, not fail.
            fixture.Session.Lock();
            return Task.CompletedTask;
        };

        var (_, result) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Paused, result.FinalState);
        Assert.False(fixture.Session.IsUnlocked);

        fixture.Job.OnRowReadAsync = null;
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));
        var (_, resumed) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, resumed.FinalState);
        Assert.Equal(0, await fixture.Repository.CountPlaintextRowsAsync());
    }

    [Fact]
    public async Task BulkJobs_AreMutuallyExclusive()
    {
        var fixture = await CreateFixtureAsync();
        await SeedEntryAsync(fixture.Repository, "互斥检查");
        await SetupUnlockedAsync(fixture);

        var gate = new TaskCompletionSource();
        fixture.Job.OnRowReadAsync = _ => gate.Task;
        var running = fixture.Job.RunEncryptAsync();
        // Give the job a moment to start and block on the gate.
        await Task.Delay(200);
        var (started, _) = await fixture.Job.RunDecryptAsync();
        Assert.False(started);
        gate.TrySetResult();
        var (startedFirst, first) = await running;
        Assert.True(startedFirst);
        Assert.Equal(DiaryBulkJobState.Completed, first.FinalState);
    }

    // --- Reverse job + close gate (§五.2) -------------------------------

    [Fact]
    public async Task CloseEncryption_DecryptsAll_DeletesMeta_AndClearsHasEncryption()
    {
        var fixture = await CreateFixtureAsync();
        var entry = await SeedEntryAsync(fixture.Repository, "关闭加密后应回明文");
        var before = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        await SetupUnlockedAsync(fixture);
        var (_, forward) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, forward.FinalState);

        var result = await fixture.Service.CloseEncryptionAsync();
        Assert.True(result.Success);
        Assert.Equal(0, result.RemainingEncryptedRows);
        Assert.Null(await fixture.Repository.GetMetaAsync());
        Assert.False(fixture.Session.HasEncryption);
        Assert.False(fixture.Session.IsUnlocked);

        var raw = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.Equal(0, raw.Encryption);
        Assert.Equal("关闭加密后应回明文", raw.Content);
        Assert.Equal(before.UpdatedAt, raw.UpdatedAt);
    }

    [Fact]
    public async Task CloseEncryption_RefusesWhenACorruptRowRemains_MetaKept()
    {
        var fixture = await CreateFixtureAsync();
        var good = await SeedEntryAsync(fixture.Repository, "好的那篇");
        var corrupt = await SeedEntryAsync(fixture.Repository, "会被损坏的那篇");
        await SetupUnlockedAsync(fixture);
        var (_, forward) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, forward.FinalState);

        // Corrupt one envelope in place: the reverse job cannot decrypt
        // it, so it stays encrypted and the gate must refuse the close.
        var raw = await ReadRawRowAsync(fixture.DatabasePath, corrupt.Id);
        var bytes = Convert.FromBase64String(raw.Content);
        bytes[^1] ^= 0xFF;
        await SetRawContentAsync(fixture.DatabasePath, corrupt.Id, Convert.ToBase64String(bytes));

        var result = await fixture.Service.CloseEncryptionAsync();
        Assert.False(result.Success);
        Assert.Equal(1, result.RemainingEncryptedRows);
        Assert.NotNull(await fixture.Repository.GetMetaAsync());
        Assert.True(fixture.Session.HasEncryption);

        // The good row still decrypted back to plaintext.
        var goodRaw = await ReadRawRowAsync(fixture.DatabasePath, good.Id);
        Assert.Equal(0, goodRaw.Encryption);
        Assert.Equal("好的那篇", goodRaw.Content);
    }

    // --- Intermediate state (§五.3 / M18) -------------------------------

    [Fact]
    public async Task IntermediateState_PartialEncryption_ListShowsPlaceholders_AndResumeIsColumnDriven()
    {
        var fixture = await CreateFixtureAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add((await SeedEntryAsync(fixture.Repository, $"中间态第 {i} 篇")).Id);
        }

        await SetupUnlockedAsync(fixture);
        using var cts = new CancellationTokenSource();
        var reads = 0;
        fixture.Job.OnRowReadAsync = _ =>
        {
            if (++reads >= 2)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        };

        var (_, first) = await fixture.Job.RunEncryptAsync(cts.Token);
        Assert.Equal(DiaryBulkJobState.Paused, first.FinalState);

        // Locked: encrypted rows are placeholders, plaintext rows read normally.
        fixture.Session.Lock();
        var locked = await fixture.Repository.ListAsync();
        Assert.Equal(3, locked.Count);
        Assert.Contains(locked, entry => entry.IsEncrypted && entry.Content == string.Empty);
        Assert.Contains(locked, entry => !entry.IsEncrypted && entry.Content.StartsWith("中间态第"));

        // Timeline snippet for the locked encrypted row is 「已加密」.
        var timeline = new DiaryTimelineService(
            fixture.Repository, new SqliteDiaryTagRepository(new StorageOptions(fixture.DatabasePath)));
        var days = await timeline.GetTimelineAsync();
        Assert.Contains(days.SelectMany(day => day.Entries), entry => entry.Snippet == "已加密");

        // Mobile card snippet, same contract.
        var placeholder = locked.First(entry => entry.IsEncrypted);
        Assert.Equal("已加密", new MobileEntryCardViewModel(placeholder).Snippet);
        Assert.Equal("无法解密", new MobileEntryCardViewModel(new DiaryEntry
        {
            Id = Guid.NewGuid(),
            Title = "坏",
            Content = string.Empty,
            IsEncrypted = true,
            DecryptionFailed = true,
            DiaryDate = DateOnly.FromDateTime(DateTime.Today),
        }).Snippet);

        // "Restart": a fresh session over the same file recovers from
        // the Encryption column alone — no in-memory progress needed.
        var freshSession = new DiaryEncryptionSession(fixture.Repository);
        fixture.Repository.EncryptionSession = freshSession;
        await freshSession.InitializeAsync();
        Assert.True(freshSession.HasEncryption);
        Assert.False(freshSession.IsUnlocked);
        Assert.Equal(DiaryUnlockResult.Success, await freshSession.UnlockAsync(DiaryPassword));
        var freshJob = new DiaryBulkEncryptionJob(freshSession, fixture.Repository);
        var (_, resumed) = await freshJob.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, resumed.FinalState);

        fixture.Repository.EncryptionSession = freshSession;
        foreach (var id in ids)
        {
            Assert.StartsWith("中间态第", (await fixture.Repository.GetByIdAsync(id))!.Content);
        }
    }

    [Fact]
    public async Task Recovery_NoMetaRow_MeansNotSetUp()
    {
        var fixture = await CreateFixtureAsync();
        await fixture.Session.InitializeAsync();
        Assert.False(fixture.Session.HasEncryption);
        Assert.Equal(DiaryUnlockResult.NoEncryption, await fixture.Session.UnlockAsync(DiaryPassword));
    }

    // --- Save ↔ lock mutual exclusion (§六.5 / R9, M13) -----------------

    [Fact]
    public async Task LockCoordinator_RefusesSavesWhileLocking_AndWaitsForInFlightSave()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);

        Assert.True(fixture.Coordinator.TryBeginSave());
        var lockTask = fixture.Coordinator.RequestLockAsync(fixture.Session);
        await Task.Delay(100);
        Assert.True(fixture.Coordinator.IsLocking);
        Assert.False(fixture.Coordinator.TryBeginSave());
        fixture.Coordinator.EndSave();

        Assert.Equal(DiaryLockOutcome.Locked, await lockTask);
        Assert.False(fixture.Session.IsUnlocked);
    }

    [Fact]
    public async Task LockCoordinator_LockTimesOut_CancelsInFlightSave_AndStillLocks()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        fixture.Coordinator.SaveDrainTimeout = TimeSpan.FromMilliseconds(50);

        Assert.True(fixture.Coordinator.TryBeginSave());
        var outcome = await fixture.Coordinator.RequestLockAsync(fixture.Session);
        Assert.Equal(DiaryLockOutcome.LockedAfterSaveTimeout, outcome);
        Assert.False(fixture.Session.IsUnlocked);
        fixture.Coordinator.EndSave();
    }

    [Fact]
    public async Task LockCoordinator_DirtyEditorDefersLock_UntilSaveCompletes()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);

        var deferred = new List<string>();
        fixture.Coordinator.LockDeferred += (_, message) => deferred.Add(message);
        fixture.Coordinator.IsDirtyProvider = () => true;

        Assert.Equal(
            DiaryLockOutcome.DeferredForUnsavedContent,
            await fixture.Coordinator.RequestLockAsync(fixture.Session));
        Assert.True(fixture.Session.IsUnlocked);
        Assert.Single(deferred);
        Assert.Contains("有未保存内容，锁定已推迟", deferred[0]);

        fixture.Coordinator.IsDirtyProvider = () => false;
        fixture.Coordinator.NotifySaveCompleted();
        Assert.Equal(DiaryLockOutcome.Locked, await fixture.Coordinator.RequestLockAsync(fixture.Session));
        Assert.False(fixture.Session.IsUnlocked);
    }

    [Fact]
    public async Task RepositorySave_LockedSaveIsRefused_AndLeavesNoDraft()
    {
        var fixture = await CreateFixtureAsync();
        var entry = await SeedEntryAsync(fixture.Repository, "落锁前的内容");
        await SetupUnlockedAsync(fixture);
        var (_, forward) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, forward.FinalState);

        fixture.Session.Lock();
        var rawBefore = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);

        var edited = await fixture.Repository.GetByIdAsync(entry.Id);
        Assert.Equal(string.Empty, edited!.Content); // locked placeholder
        edited.Content = "落锁后试图保存的新内容";
        await Assert.ThrowsAsync<DiaryEncryptionLockedException>(
            () => fixture.Repository.SaveAsync(edited));

        var rawAfter = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.Equal(rawBefore.Content, rawAfter.Content);
        Assert.Equal(rawBefore.UpdatedAt, rawAfter.UpdatedAt);
        Assert.Equal(1, rawAfter.Encryption);
    }

    [Fact]
    public async Task LockCoordinator_BackgroundDue_IsDetectedWithoutLocking()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        fixture.Session.BackgroundLockAfter = TimeSpan.FromMinutes(1);
        var now = DateTimeOffset.UtcNow;
        fixture.Session.NotifyBackgrounded(now);
        Assert.False(fixture.Session.IsAutoLockDue(now.AddSeconds(30)));
        Assert.True(fixture.Session.IsAutoLockDue(now.AddMinutes(2)));
        Assert.True(fixture.Session.IsUnlocked);
    }

    // --- L8(b): UpdatedAt snapshot precision ----------------------------

    [Fact]
    public async Task UpdatedAt_StoredAsRoundTripText_SoCasSnapshotIsExact()
    {
        var fixture = await CreateFixtureAsync();
        var entry = await SeedEntryAsync(fixture.Repository, "精度检查");
        var raw = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);

        // Sub-second precision: the stored value carries a fractional
        // part (7 digits, 100 ns ticks) — it is NOT second-precision.
        Assert.Contains(".", raw.UpdatedAt, StringComparison.Ordinal);
        Assert.Equal(raw.UpdatedAt, DateTimeOffset.Parse(raw.UpdatedAt).ToString("O"));

        // And the CAS compares that exact string plus the content
        // bytes, so a same-tick edit that changed the content still
        // fails the CAS on the content predicate.
        await SetupUnlockedAsync(fixture);
        var (_, result) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, result.FinalState);
        var after = await ReadRawRowAsync(fixture.DatabasePath, entry.Id);
        Assert.Equal(raw.UpdatedAt, after.UpdatedAt);
    }

    // --- Plaintext-backup export (§四.3) --------------------------------

    [Fact]
    public async Task PlaintextBackup_RequiresUnlock_SkipsUndecryptable_AndWarns()
    {
        var fixture = await CreateFixtureAsync();
        var good = await SeedEntryAsync(fixture.Repository, "可导出的好内容");
        var bad = await SeedEntryAsync(fixture.Repository, "会被损坏的内容");
        await SetupUnlockedAsync(fixture);
        var (_, forward) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, forward.FinalState);

        fixture.Session.Lock();
        await Assert.ThrowsAsync<DiaryEncryptionLockedException>(
            () => fixture.Service.BuildPlaintextBackupAsync());

        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));

        var raw = await ReadRawRowAsync(fixture.DatabasePath, bad.Id);
        var bytes = Convert.FromBase64String(raw.Content);
        bytes[10] ^= 0x01;
        await SetRawContentAsync(fixture.DatabasePath, bad.Id, Convert.ToBase64String(bytes));

        var backup = await fixture.Service.BuildPlaintextBackupAsync();
        Assert.Contains("可导出的好内容", backup.Text, StringComparison.Ordinal);
        Assert.Contains(DiaryEncryptionCopy.PlaintextExportWarning, backup.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(raw.Content, backup.Text, StringComparison.Ordinal);
        Assert.Equal(new[] { bad.Id }, backup.SkippedEntryIds);
    }
}
