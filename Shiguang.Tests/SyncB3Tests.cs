using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// WebDAV sync B3 (plan §五 B3): join four-way wizard paths,
/// disclosure对账， conflict adjudication, expired-device UI
/// flow, password alignment — driven through the production
/// view-model + coordinator over the fake transport, plus a
/// production-DI topology check.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncB3Tests
{
    private const string PasswordA = "library password alpha";
    private const string PasswordB = "different password beta";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class FakeCustody : IWebDavCredentialCustodyService
    {
        private WebDavCredentials? _credentials;
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default)
        {
            _credentials = credentials;
            return Task.FromResult(WebDavCredentialStoreResult.Stored);
        }

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_credentials is null
                ? WebDavCredentialRetrieveResult.Fail(
                    WebDavCredentialRetrieveOutcome.NotStored)
                : new WebDavCredentialRetrieveResult(
                    WebDavCredentialRetrieveOutcome.Retrieved, _credentials));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
        {
            _credentials = null;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeExport : IExportFileService
    {
        public string? LastContent { get; private set; }
        public Task<string?> SaveTextFileAsync(
            string fileName, string content, CancellationToken cancellationToken = default)
        {
            LastContent = content;
            return Task.FromResult<string?>("/tmp/" + fileName);
        }
    }

    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required SqliteDiaryCategoryRepository Categories { get; init; }
        public required SqliteDiaryTagRepository Tags { get; init; }
        public required SqliteTemplateService Templates { get; init; }
        public required SqliteSettingsService Settings { get; init; }
        public required DiaryEncryptionSession Session { get; init; }
        public required SqliteSyncStore Store { get; init; }
        public required SyncCoordinator Coordinator { get; init; }
        public required DiarySearchIndexRebuildJob RebuildJob { get; init; }
        public required SyncSettingsViewModel ViewModel { get; init; }
        public required FakeExport Export { get; init; }

        public async Task<DiaryEntry> WriteEntryAsync(string title, string content)
        {
            var entry = new DiaryEntry
            {
                Title = title,
                Content = content,
                DiaryDate = new DateOnly(2026, 12, 14),
            };
            await Diary.SaveAsync(entry);
            return entry;
        }

        public async Task ConfigureWizardAsync()
        {
            ViewModel.ServerUrl = "https://dav.example.com/dav/";
            ViewModel.Username = "user@example.com";
            ViewModel.AppPassword = "app-password";
            await ViewModel.ConfigureCommand.ExecuteAsync(null);
            Assert.Equal(SyncPage.Disclosure, ViewModel.Page);
            ViewModel.DisclosureAcknowledged = true;
            await ViewModel.ConfirmDisclosureCommand.ExecuteAsync(null);
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            try
            {
                System.IO.Directory.Delete(DirectoryPath, recursive: true);
            }
            catch
            {
                // Temp cleanup best-effort.
            }
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static async Task<Device> CreateDeviceAsync(
        FakeWebDavServer server, string password, Device? copyKeyFrom = null,
        bool setupBook = true, TimeProvider? timeProvider = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var rebuildJob = new DiarySearchIndexRebuildJob(session, diary);
        diary.SearchIndexRebuildJob = rebuildJob;
        var coordinator = new SyncCoordinator(
            store, session, new FakeCustody(), new WebDavRequestGate(),
            Path.Combine(directory, "no-backup"),
            (_, _) => server,
            rebuildJob,
            timeProvider);
        var export = new FakeExport();
        var device = new Device
        {
            DirectoryPath = directory,
            Diary = diary,
            Categories = new SqliteDiaryCategoryRepository(storage),
            Tags = new SqliteDiaryTagRepository(storage),
            Templates = new SqliteTemplateService(storage),
            Settings = new SqliteSettingsService(storage),
            Session = session,
            Store = store,
            Coordinator = coordinator,
            RebuildJob = rebuildJob,
            Export = export,
            ViewModel = new SyncSettingsViewModel(
                coordinator, session, diary,
                new SqliteDiaryTagRepository(storage), export),
        };

        if (!setupBook)
        {
            // Desktop first run: no book, no password, no key.
            await session.InitializeAsync();
        }
        else if (copyKeyFrom is null)
        {
            await session.SetupAsync(password, FastParameters());
        }
        else
        {
            var meta = await copyKeyFrom.Diary.GetMetaAsync();
            await diary.SaveMetaAsync(meta!);
            // Fresh device holding the same key material (not a
            // whole-database copy): the meta save journals
            // keyMaterialDirty, which a real join/align clears.
            await store.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null);
            await session.InitializeAsync();
            Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(password));
        }

        return device;
    }

    private static async Task<Device> CreateInitializedAsync(FakeWebDavServer server)
    {
        var a = await CreateDeviceAsync(server, PasswordA);
        await a.WriteEntryAsync("第一篇", "<p>正文一</p>");
        await a.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinInitialize, a.ViewModel.Page);
        await a.ViewModel.JoinInitializeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, a.ViewModel.Page);
        Assert.True(a.Coordinator.IsEnabled);
        return a;
    }

    // ---- disclosure对账 + whitelist (韩峻定稿) ----

    [Fact]
    public void Disclosure_CoversEveryDtoField_Exactly()
    {
        var dtoTypes = new[]
        {
            typeof(SyncEntryPayload), typeof(SyncTemplatePayload),
            typeof(SyncCategoryPayload), typeof(SyncBookPayload),
            typeof(SyncSettingPayload), typeof(SyncDefaultTemplatePayload),
            typeof(SyncAttachmentRef), typeof(SyncEncryptionInfo),
            typeof(SyncObjectDescriptor), typeof(SyncTombstoneRecord),
            typeof(SyncConflictRecord), typeof(SyncResolvedConflictKey),
            typeof(SyncKeyMaterial), typeof(SyncLibraryMarker),
        };
        var wireFields = dtoTypes
            .SelectMany(type => type
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(property => (
                    Type: type.Name,
                    Json: property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name))
                .Where(field => field.Json is not null)
                .Select(field => $"{field.Type}.{field.Json}"))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(wireFields, SyncDisclosure.CoveredDtoFields);
    }

    [Fact]
    public void Whitelist_IsEditorThemeSixKeys_NoUserText()
    {
        Assert.Equal(
            new[]
            {
                "AppTheme", "AutoSaveEnabled", "AutoSaveIntervalSeconds",
                "EditorFontFamily", "EditorFontSize", "NewEntryEditorMode",
            },
            SyncSettingWhitelist.Keys.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.False(SyncSettingWhitelist.IsWhitelisted(SettingKeys.ProfileNickname));
    }

    [Fact]
    public void Disclosure_SectionsInFrozenOrder()
    {
        var sections = SyncDisclosure.Items.Select(i => i.Section).ToList();
        Assert.Equal(
            sections.OrderBy(s => (int)s).ToList(), sections);
        Assert.Contains(SyncDisclosure.Items,
            i => i.Id == "attachments-ciphertext");
        Assert.Contains(SyncDisclosure.Items,
            i => i.Id == "offline-password-guessing");
        Assert.Contains(SyncDisclosure.Items,
            i => i.Id == "server-residue");
    }

    // ---- join four-way ----

    [Fact]
    public async Task Join_Initialize_DisclosureGateBlocksUntilAcknowledged()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateDeviceAsync(server, PasswordA);
        await a.WriteEntryAsync("第一篇", "<p>正文</p>");

        a.ViewModel.ServerUrl = "https://dav.example.com/dav/";
        a.ViewModel.Username = "user@example.com";
        a.ViewModel.AppPassword = "app-password";
        await a.ViewModel.ConfigureCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Disclosure, a.ViewModel.Page);

        // Gate: unacknowledged confirm does not advance.
        await a.ViewModel.ConfirmDisclosureCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Disclosure, a.ViewModel.Page);

        a.ViewModel.DisclosureAcknowledged = true;
        await a.ViewModel.ConfirmDisclosureCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinInitialize, a.ViewModel.Page);
        await a.ViewModel.JoinInitializeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, a.ViewModel.Page);
        Assert.True(server.Exists(SyncLayout.LibraryMarkerPath));
        Assert.True(server.Exists(SyncLayout.ManifestPath));
    }

    [Fact]
    public async Task PasswordChangedWhileWizardWaits_RejectsStaleGeneration()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordB);
        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);
        Assert.True(await a.Session.ChangePasswordAsync(PasswordA, "new library password", FastParameters()));
        await a.Store.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, "1");
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);

        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.True(b.ViewModel.HasError);
        Assert.False(b.ViewModel.IsJoined);
        Assert.Empty(await b.Diary.ListAsync());
        b.ViewModel.LibraryPassword = "new library password";
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.Single(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task Join_EmptyBook_WrongPasswordChangesNothing_RightPasswordJoinsAndRetains()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);

        using var b = await CreateDeviceAsync(server, PasswordB);
        // Empty book with retained objects: template/category/setting.
        var template = await b.Templates.CreateAsync("本机模板", "<p>模板体</p>");
        await b.Categories.CreateAsync("本机分类");
        await b.Settings.SetAsync(SettingKeys.EditorFontSize, 19);

        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);
        Assert.True(b.ViewModel.JoinRetainedObjects);

        b.ViewModel.LibraryPassword = "wrong password entirely";
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);
        Assert.True(b.ViewModel.HasError);
        Assert.Empty(await b.Diary.ListAsync());

        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        var pulled = Assert.Single(await b.Diary.ListAsync());
        Assert.Equal("第一篇", pulled.Title);
        Assert.Equal("<p>正文一</p>", pulled.Content);

        // Retained template uploaded and reaches A.
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        var aTemplates = await a.Templates.ListAsync();
        Assert.Contains(aTemplates, t => t.Id == template.Id);
    }

    [Fact]
    public async Task Join_NoLocalBook_FirstRunPasswordJoinsDirectly()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);

        // Desktop first run: no book at all. Configuring sync
        // must route straight to the password join page — no
        // local book creation first (2026-12-15 correction).
        using var b = await CreateDeviceAsync(server, PasswordA, setupBook: false);
        Assert.True(b.ViewModel.HasNoBook);
        Assert.False(b.ViewModel.IsLocked);

        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);

        // Wrong password: explicit error, still no local book.
        b.ViewModel.LibraryPassword = "wrong password entirely";
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);
        Assert.True(b.ViewModel.HasError);
        Assert.True(b.ViewModel.HasNoBook);
        Assert.False(b.Session.HasEncryption);
        Assert.Empty(await b.Diary.ListAsync());

        // Right password unwraps the library key, creates the
        // local book meta and pulls the entries.
        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.False(b.ViewModel.HasNoBook);
        Assert.True(b.Session.HasEncryption);
        Assert.True(b.Session.IsUnlocked);
        Assert.True(b.ViewModel.IsJoined);
        Assert.True(b.Coordinator.IsEnabled);
        var pulled = Assert.Single(await b.Diary.ListAsync());
        Assert.Equal("第一篇", pulled.Title);
        Assert.Equal("<p>正文一</p>", pulled.Content);
    }

    private static BookSetupWizardViewModel CreateWizard(Device device) =>
        new(
            device.Diary,
            device.Settings,
            device.Session,
            new StubDiaryEncryptionService(new StubDiaryEncryptionSession()),
            categories: device.Categories,
            tags: device.Tags,
            sync: device.ViewModel);

    [Fact]
    public async Task FirstRunWizard_ChooseJoin_JoinsExistingLibraryWithoutCreatingBook()
    {
        // 2026-12-19 user ruling: first entry must offer
        // 「加入已有同步库」up front — a new phone joins with the
        // other device's diary password instead of setting a
        // fresh password first and syncing afterwards.
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordA, setupBook: false);
        var wizard = CreateWizard(b);
        var completed = 0;
        wizard.Completed += (_, _) => completed++;

        Assert.True(await wizard.TryOpenAsync());
        Assert.Equal(BookSetupWizardStep.Choose, wizard.Step);
        Assert.True(wizard.ShowJoinOption);

        // Join arm lands on the WebDAV configure form.
        await wizard.ChooseJoinCommand.ExecuteAsync(null);
        Assert.Equal(BookSetupWizardStep.Join, wizard.Step);
        Assert.Equal(SyncPage.Configure, b.ViewModel.Page);

        // Configure + one-time disclosure routes by assessment:
        // server library exists, no local book -> password page.
        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);

        // Wrong diary password: honest error, wizard stays open
        // on the join step, nothing created locally.
        b.ViewModel.LibraryPassword = "wrong password entirely";
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);
        Assert.True(b.ViewModel.HasError);
        Assert.True(wizard.IsOpen);
        Assert.Equal(BookSetupWizardStep.Join, wizard.Step);
        Assert.False(b.Session.HasEncryption);
        Assert.Empty(await b.Diary.ListAsync());
        Assert.Equal(0, completed);

        // Right password: key adopted, entries pulled, wizard
        // completes into the main shell.
        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        for (var i = 0; i < 100 && wizard.IsOpen; i++)
        {
            await Task.Delay(20);
        }

        Assert.False(wizard.IsOpen);
        Assert.Equal(1, completed);
        Assert.True(await b.Settings.GetAsync(
            SettingKeys.BookSetupWizardCompleted, false));
        Assert.True(b.Session.HasEncryption);
        Assert.True(b.Session.IsUnlocked);
        Assert.True(b.ViewModel.IsJoined);
        var pulled = Assert.Single(await b.Diary.ListAsync());
        Assert.Equal("第一篇", pulled.Title);
    }

    [Fact]
    public async Task FirstRunWizard_JoinEmptyServer_ReportsAndReturnsToChoice()
    {
        // Server has no library and this device has no book:
        // say so plainly, create nothing, and let the user go
        // back to the choice and create a book instead.
        var server = new FakeWebDavServer();
        using var b = await CreateDeviceAsync(server, PasswordA, setupBook: false);
        var wizard = CreateWizard(b);

        Assert.True(await wizard.TryOpenAsync());
        await wizard.ChooseJoinCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Configure, b.ViewModel.Page);

        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.True(b.ViewModel.HasError);
        Assert.False(b.Session.HasEncryption);
        Assert.True(wizard.IsOpen);

        wizard.BackToChoiceCommand.Execute(null);
        Assert.Equal(BookSetupWizardStep.Choose, wizard.Step);

        wizard.ChooseCreateCommand.Execute(null);
        Assert.Equal(BookSetupWizardStep.Create, wizard.Step);

        // Header back steps back inside the wizard; on the choice
        // step it is a no-op — no skip into a guest main UI, the
        // wizard stays open and the flag stays unset.
        wizard.WizardBackCommand.Execute(null);
        Assert.Equal(BookSetupWizardStep.Choose, wizard.Step);
        Assert.True(wizard.IsOpen);
        wizard.WizardBackCommand.Execute(null);
        Assert.True(wizard.IsOpen);
        Assert.Equal(BookSetupWizardStep.Choose, wizard.Step);
        Assert.False(await b.Settings.GetAsync(
            SettingKeys.BookSetupWizardCompleted, false));
    }

    [Fact]
    public async Task Join_Pull_RaisesLocalDataChanged_StatisticsRefreshFromZero()
    {
        // 2026-12-15 desktop acceptance: entries pulled on join
        // but the statistics rail / category counts stayed at
        // their pre-sync 0 values — no shell reloaded surfaces
        // after a sync round. The coordinator now raises
        // LocalDataChanged and both shells reload on it; this
        // pins the event + the statistics reload it drives.
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordA, setupBook: false);

        var statistics = new StatisticsPanelViewModel(
            new DiaryStatisticsService(b.Diary));
        await statistics.LoadAsync();
        Assert.Equal(0, statistics.TotalEntries);

        var refreshes = 0;
        b.Coordinator.LocalDataChanged += (_, _) =>
        {
            refreshes++;
            _ = statistics.LoadAsync();
        };

        await b.ConfigureWizardAsync();
        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.True(refreshes >= 1);

        // The shell reload is fire-and-forget; wait for it to land.
        for (var i = 0; i < 50 && statistics.TotalEntries == 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(1, statistics.TotalEntries);
        Assert.True(statistics.TotalWords > 0);

        // A later manual round that pulls a new entry raises it too.
        await a.WriteEntryAsync("第二篇", "<p>正文二</p>");
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        var before = refreshes;
        await b.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        Assert.True(refreshes > before);
        for (var i = 0; i < 50 && statistics.TotalEntries < 2; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(2, statistics.TotalEntries);
    }


    [Fact]
    public async Task Join_AndMidSessionPull_TriggerIndexRebuild()
    {
        // 2026-12-19 Mac report: joining sync adopts the server
        // key without the book-login unlock signal, so the FTS
        // rebuild never started and "索引重建中" stayed up for the
        // whole session (restart + unlock cleared it). The
        // coordinator must trigger the rebuild when local data
        // changes — on join and on every later pull.
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordA, setupBook: false);
        Assert.Equal(DiaryBulkJobState.NotStarted, b.RebuildJob.State);

        await b.ConfigureWizardAsync();
        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.Single(await b.Diary.ListAsync());

        await WaitForRebuildAsync(b);
        Assert.True(await b.RebuildJob.IsUpToDateAsync());

        // Mid-session pull of a new encrypted entry: rebuild
        // re-runs and the new row becomes searchable.
        await a.WriteEntryAsync("第二篇", "<p>正文二</p>");
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        await b.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);

        await WaitForRebuildAsync(b);
        Assert.True(await b.RebuildJob.IsUpToDateAsync());
    }

    private static async Task WaitForRebuildAsync(Device device)
    {
        for (var i = 0; i < 100
             && device.RebuildJob.State != DiaryBulkJobState.Completed; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(DiaryBulkJobState.Completed, device.RebuildJob.State);
    }

    [Fact]
    public async Task DesktopClose_OnlySyncsPendingChanges()
    {
        var server = new FakeWebDavServer();
        using var device = await CreateInitializedAsync(server);
        Assert.Equal(0, await device.Store.PendingCountAsync());
        var before = server.RequestCount;
        await device.Coordinator.FlushPendingOnDesktopCloseAsync();
        Assert.Equal(before, server.RequestCount);

        await device.WriteEntryAsync("待上传", "<p>正文</p>");
        Assert.True(await device.Store.PendingCountAsync() > 0);
        await device.Coordinator.FlushPendingOnDesktopCloseAsync();
        Assert.True(server.RequestCount > before);
        Assert.Equal(0, await device.Store.PendingCountAsync());
    }

    [Fact]
    public async Task Foreground_PullsOtherDeviceEdit_Throttled_DeferredRetries()
    {
        // 2026-12-19 user report: phone edited a diary, desktop
        // opened afterwards and never pulled it. No polling
        // exists, so returning to the foreground must run a
        // round (throttled), and an app-open round deferred by
        // the push interval must retry itself instead of being
        // silently dropped.
        var server = new FakeWebDavServer();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordA, setupBook: false, timeProvider: clock);
        await b.ConfigureWizardAsync();
        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.Single(await b.Diary.ListAsync());

        // Phone edits + uploads while the desktop sits open.
        await a.WriteEntryAsync("手机改的", "<p>新正文</p>");
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        Assert.Single(await b.Diary.ListAsync());

        // Short window activation right after join is throttled:
        // no requests, no premature re-sync.
        var afterJoinRequests = server.RequestCount;
        await b.Coordinator.NotifyForegroundAsync();
        Assert.Equal(afterJoinRequests, server.RequestCount);

        // After staying idle beyond the freshness window (6 min),
        // returning to the foreground pulls the phone edit.
        clock.Advance(TimeSpan.FromMinutes(6));
        await b.Coordinator.NotifyForegroundAsync();
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);

        // Immediate re-activation is throttled: no requests.
        var requests = server.RequestCount;
        await b.Coordinator.NotifyForegroundAsync();
        Assert.Equal(requests, server.RequestCount);

        // A debounced round deferred by the push interval
        // retries on its own at the eligible time and pulls
        // the next edit (app-open itself now crosses the
        // interval, so it can no longer be the deferred one).
        await a.WriteEntryAsync("又一篇", "<p>三</p>");
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        await b.Store.SetMetaAsync(
            "lastPushAtUtc",
            clock.GetUtcNow().AddSeconds(-28).ToString("O"));
        var deferred = await b.Coordinator.SyncNowAsync(SyncTrigger.DebouncedEdit);
        Assert.Equal(SyncOutcome.Deferred, deferred!.Outcome);
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);
        for (var i = 0; i < 100 && (await b.Diary.ListAsync()).Count < 3; i++)
        {
            await Task.Delay(100);
        }

        Assert.Equal(3, (await b.Diary.ListAsync()).Count);
    }

    [Fact]
    public async Task Join_SameKeyMerge_DeviceIdConflictRegenerates()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        var aDeviceId = await a.Store.GetMetaAsync(SyncMetaKeys.DeviceId);

        using var b = await CreateDeviceAsync(server, PasswordA, copyKeyFrom: a);
        await b.WriteEntryAsync("B 独有", "<p>b</p>");
        // Simulate whole-database copy: B carries A's DeviceId
        // (meta + no-backup copy) but was never bound.
        await b.Store.SetMetaAsync(SyncMetaKeys.DeviceId, aDeviceId);
        var copyDir = Path.Combine(b.DirectoryPath, "no-backup");
        System.IO.Directory.CreateDirectory(copyDir);
        await File.WriteAllTextAsync(
            Path.Combine(copyDir, "sync-device-id.txt"), aDeviceId!);

        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinMerge, b.ViewModel.Page);
        Assert.True(b.ViewModel.JoinDeviceIdConflict);
        await b.ViewModel.JoinMergeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.NotEqual(aDeviceId, await b.Store.GetMetaAsync(SyncMetaKeys.DeviceId));
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);
    }

    [Fact]
    public async Task Join_DifferentKey_ExportClearJoin()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);

        using var b = await CreateDeviceAsync(server, PasswordB);
        await b.WriteEntryAsync("B 本地篇", "<p>将被导出后清空</p>");
        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinDifferent, b.ViewModel.Page);
        Assert.Equal(0, b.ViewModel.DifferentKeyChoice); // safest preselected

        b.ViewModel.DifferentKeyChoice = 1;
        await b.ViewModel.DifferentKeyContinueCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);
        Assert.NotNull(b.Export.LastContent);
        Assert.Contains("B 本地篇", b.Export.LastContent);

        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        var entries = await b.Diary.ListAsync();
        Assert.Single(entries);
        Assert.Equal("第一篇", entries[0].Title);
    }

    [Fact]
    public async Task Join_DifferentKey_LockedLocalBook_ExportClearJoin()
    {
        // Mac 2026-12-19: local book present but locked (e.g.
        // auto-locked while the wizard was open) dead-ended
        // export-clear-join with a bare "locked, sync paused".
        // The discarded local book must not need unlocking;
        // the library password is verified BEFORE clearing, so
        // a wrong password keeps the local book intact.
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);

        using var b = await CreateDeviceAsync(server, PasswordB);
        await b.WriteEntryAsync("B 本地篇", "<p>将被导出后清空</p>");
        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinDifferent, b.ViewModel.Page);

        b.ViewModel.DifferentKeyChoice = 1;
        await b.ViewModel.DifferentKeyContinueCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);
        Assert.Contains("B 本地篇", b.Export.LastContent);

        b.Session.Lock();
        Assert.False(b.Session.IsUnlocked);

        b.ViewModel.LibraryPassword = "wrong library password";
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinEmpty, b.ViewModel.Page);
        Assert.NotEqual(string.Empty, b.ViewModel.ErrorMessage);
        var kept = await b.Diary.ListAsync();
        Assert.Single(kept);
        Assert.Equal("B 本地篇", kept[0].Title);

        b.ViewModel.LibraryPassword = PasswordA;
        await b.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.True(b.Session.IsUnlocked);
        var entries = await b.Diary.ListAsync();
        Assert.Single(entries);
        Assert.Equal("第一篇", entries[0].Title);
    }

    [Fact]
    public async Task Join_DifferentKey_WipeServerNeedsExactPhrase()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);

        using var b = await CreateDeviceAsync(server, PasswordB);
        await b.WriteEntryAsync("B 本地篇", "<p>以本地为准</p>");
        await b.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinDifferent, b.ViewModel.Page);

        b.ViewModel.DifferentKeyChoice = 2;
        await b.ViewModel.DifferentKeyContinueCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.WipeConfirm, b.ViewModel.Page);
        Assert.False(b.ViewModel.CanConfirmWipe);
        b.ViewModel.WipePhrase = "清空";
        Assert.False(b.ViewModel.CanConfirmWipe);
        b.ViewModel.WipePhrase = "清空服务端";
        Assert.True(b.ViewModel.CanConfirmWipe);

        await b.ViewModel.ConfirmWipeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        var marker = SyncManifestCodec.DeserializeLibraryMarker(
            server.ReadRaw(SyncLayout.LibraryMarkerPath)!);
        Assert.Equal(b.Session.SyncKeyFingerprint, marker.KeyFingerprint);
        var manifest = SyncManifestCodec.Deserialize(
            server.ReadRaw(SyncLayout.ManifestPath)!);
        Assert.Single(manifest.Descriptors,
            d => d.ObjectType == SyncObjectType.Entry);
    }

    // ---- password change alignment ----

    [Fact]
    public async Task PasswordChangedElsewhere_OldDeviceAlignsWithNewPassword()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordA, copyKeyFrom: a);
        await b.ConfigureWizardAsync();
        await b.ViewModel.JoinMergeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);

        // A changes the diary password and syncs the new material.
        Assert.True(await a.Session.ChangePasswordAsync(
            PasswordA, "brand new password", FastParameters()));
        // ChangePassword journals keyMaterialDirty via repository
        // path in production; here set it as the journal would.
        await a.Store.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, "1");
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);

        // B syncs: sees newer generation, banner state, still works.
        var bSync = await b.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        await b.ViewModel.RefreshStatusAsync();
        var bStatus = await b.Coordinator.GetStatusAsync();
        Assert.True(b.ViewModel.PasswordChangedElsewhere,
            $"sync={bSync?.Outcome} {bSync?.Detail} elsewhere={bStatus?.PasswordChangedElsewhere} conflict={bStatus?.KeyMaterialConflict}");

        b.ViewModel.OpenAlignPasswordCommand.Execute(null);
        Assert.Equal(SyncPage.AlignPassword, b.ViewModel.Page);
        b.ViewModel.LibraryPassword = PasswordA; // old password no longer aligns
        await b.ViewModel.AlignPasswordCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.AlignPassword, b.ViewModel.Page);
        Assert.True(b.ViewModel.HasError);

        b.ViewModel.LibraryPassword = "brand new password";
        await b.ViewModel.AlignPasswordCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        await b.ViewModel.RefreshStatusAsync();
        Assert.False(b.ViewModel.PasswordChangedElsewhere);

        // B's local password is now the new one.
        b.Session.Lock();
        Assert.Equal(DiaryUnlockResult.Success,
            await b.Session.UnlockAsync("brand new password"));
    }

    // ---- publish-order overwrite (no conflict UI) ----

    [Fact]
    public async Task BothEdit_LaterSyncWins_NoConflictAnywhere()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordA, copyKeyFrom: a);
        await b.ConfigureWizardAsync();
        await b.ViewModel.JoinMergeCommand.ExecuteAsync(null);

        var aEntry = (await a.Diary.ListAsync())[0];
        aEntry.Content = "<p>A 版本</p>";
        await a.Diary.SaveAsync(aEntry);
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);

        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>B 版本</p>";
        await b.Diary.SaveAsync(bEntry);
        // B syncs later: B wins silently, nothing to adjudicate.
        await b.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);

        Assert.Contains("B 版本", Assert.Single(await a.Diary.ListAsync()).Content);
        Assert.Contains("B 版本", Assert.Single(await b.Diary.ListAsync()).Content);
        Assert.Empty(await a.Store.LoadConflictsAsync());
        Assert.Empty(await b.Store.LoadConflictsAsync());
        var manifest = SyncManifestCodec.Deserialize(
            server.ReadRaw(SyncLayout.ManifestPath)!);
        Assert.Empty(manifest.Conflicts);
    }

    [Fact]
    public async Task Tombstone_BeatsLaterPublishedEdit_NeverResurrects()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordA, copyKeyFrom: a);
        await b.ConfigureWizardAsync();
        await b.ViewModel.JoinMergeCommand.ExecuteAsync(null);
        var entry = (await a.Diary.ListAsync())[0];

        await a.Diary.DeleteAsync(entry.Id);
        await a.Diary.DeletePermanentlyAsync(entry.Id);
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);

        // B edits offline and syncs after the deletion: the
        // tombstone is terminal, the edit is overwritten.
        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>离线编辑</p>";
        await b.Diary.SaveAsync(bEntry);
        await b.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        Assert.Empty(await b.Diary.ListAsync());
        Assert.Empty(await b.Store.LoadConflictsAsync());

        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        await b.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        Assert.Empty(await a.Diary.ListAsync());
        Assert.Empty(await b.Diary.ListAsync());
    }

    // ---- expired device UI ----

    [Fact]
    public async Task Expired_SuspectedDeleted_DefaultRecycle_ConfirmContinues()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        using var b = await CreateDeviceAsync(server, PasswordA, copyKeyFrom: a);
        await b.ConfigureWizardAsync();
        await b.ViewModel.JoinMergeCommand.ExecuteAsync(null);
        var entry = (await a.Diary.ListAsync())[0];

        await a.Diary.DeleteAsync(entry.Id);
        await a.Diary.DeletePermanentlyAsync(entry.Id);
        await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);

        // Simulate 91 days: tombstone cleared, horizon advanced.
        var manifest = SyncManifestCodec.Deserialize(
            server.ReadRaw(SyncLayout.ManifestPath)!);
        var tombstone = Assert.Single(manifest.Tombstones);
        var aged = manifest with
        {
            Tombstones = [],
            TombstoneHorizon = tombstone.DeletedHlc,
            ManifestRevision = manifest.ManifestRevision + 1,
            PrevManifestHash = SyncKeyDerivation.Sha256Hex(
                server.ReadRaw(SyncLayout.ManifestPath)!),
        };
        aged = aged with
        {
            Hmac = a.Session.ComputeSyncManifestHmac(
                SyncManifestCodec.CanonicalBytesForHmac(aged)),
        };
        server.Corrupt(SyncLayout.ManifestPath, SyncManifestCodec.Serialize(aged));

        await b.ViewModel.SyncNowCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Expired, b.ViewModel.Page);
        var item = Assert.Single(b.ViewModel.ExpiredItems);
        Assert.Equal("第一篇", item.Title);
        Assert.True(item.ToRecycleBin); // safe default

        await b.ViewModel.ConfirmExpiredCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, b.ViewModel.Page);
        Assert.Empty(await b.Diary.ListAsync()); // in recycle bin, not live
    }

    // ---- triggers / locked ----

    [Fact]
    public async Task LockedSync_PausesWithPendingCount_UnlockResumes()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateInitializedAsync(server);
        await a.WriteEntryAsync("待同步篇", "<p>x</p>");
        a.Session.Lock();
        var requestsBefore = server.RequestCount;
        var locked = await a.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.LockedPaused, locked!.Outcome);
        Assert.True(locked.PendingCount > 0);
        Assert.Equal(requestsBefore, server.RequestCount); // zero network

        Assert.Equal(DiaryUnlockResult.Success,
            await a.Session.UnlockAsync(PasswordA));
        // Unlock-resume is fire-and-forget; poll the manifest.
        for (var i = 0; i < 50; i++)
        {
            var manifest = SyncManifestCodec.Deserialize(
                server.ReadRaw(SyncLayout.ManifestPath)!);
            if (manifest.Descriptors.Count(
                    d => d.ObjectType == SyncObjectType.Entry) == 2)
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("unlock-resume round did not push the pending entry");
    }

    [Fact]
    public async Task Configure_Unauthorized401_AppPasswordHintNoRetryStorm()
    {
        var server = new FakeWebDavServer();
        server.ForcedStatusByMethod["PUT"] = 401;
        server.ForcedStatusByMethod["MKCOL"] = 401;
        using var a = await CreateDeviceAsync(server, PasswordA);
        a.ViewModel.OpenConfigureCommand.Execute(null);
        a.ViewModel.ServerUrl = "https://dav.example.com/dav/";
        a.ViewModel.Username = "user@example.com";
        a.ViewModel.AppPassword = "login-password";
        await a.ViewModel.ConfigureCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Configure, a.ViewModel.Page);
        Assert.Contains("应用密码", a.ViewModel.ErrorMessage);
        Assert.False(a.Coordinator.IsConfigured);
    }

    [Fact]
    public void ProductionDi_SyncGraphResolves_SharedInstances()
    {
        LocalizationTestHost.ReleaseUiObservers();
        using var provider = AppBootstrapper.BuildServiceProvider();
        var coordinator = provider.GetRequiredService<SyncCoordinator>();
        var viewModel = provider.GetRequiredService<SyncSettingsViewModel>();
        Assert.Same(viewModel, provider.GetRequiredService<SyncSettingsViewModel>());
        Assert.Same(coordinator, provider.GetRequiredService<SyncCoordinator>());
        var mobile = provider.GetRequiredService<MobileMainViewModel>();
        Assert.Same(viewModel, mobile.SyncSettings);
        var desktop = provider.GetRequiredService<MainViewModel>();
        Assert.Same(viewModel, desktop.SyncSettings);
    }
}
