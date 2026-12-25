using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuX.Core.Aot.Localization;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Sync trigger UX rework (2026-12-19 user reports): edits
/// sync after 5 s quiet / 30 s interval instead of 60 s /
/// 2 min, app-open always pulls, the status page resolves
/// one conclusion by priority (syncing &gt; pending &gt;
/// backoff &gt; synced — never 等待继续 + 待同步 2 项 +
/// 同步完成 together), and both shells carry a
/// refresh-style sync button (spin + pending badge + manual
/// three-line round; sync center/settings when unconfigured
/// or switched off).
/// </summary>
public sealed class SyncTriggerUxTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private static readonly DateTimeOffset Now =
        new(2026, 12, 19, 20, 0, 0, TimeSpan.Zero);

    // ---- status projection priority ----

    [Fact]
    public void Projection_SyncingWinsOverPendingAndBackoff()
    {
        var projection = SyncStatusProjection.Resolve(
            isSyncing: true, pendingCount: 2,
            backoffUntil: Now.AddMinutes(3),
            nextEligibleAt: Now.AddSeconds(10), Now);
        Assert.Equal(SyncStatusKind.Syncing, projection.Kind);
        Assert.Equal(2, projection.PendingCount);
        Assert.False(projection.AllowsCompletionMessage);
    }

    [Fact]
    public void Projection_PendingWithEstimate_SecondsUntilAutoSync()
    {
        var projection = SyncStatusProjection.Resolve(
            isSyncing: false, pendingCount: 2,
            backoffUntil: null,
            nextEligibleAt: Now.AddSeconds(12.2), Now);
        Assert.Equal(SyncStatusKind.Pending, projection.Kind);
        Assert.Equal(13, projection.SecondsUntilAutoSync);
        Assert.Null(projection.BackoffMinutes);
        Assert.False(projection.AllowsCompletionMessage);
    }

    [Fact]
    public void Projection_PendingWithoutEstimate_NoSeconds()
    {
        var projection = SyncStatusProjection.Resolve(
            isSyncing: false, pendingCount: 1,
            backoffUntil: null, nextEligibleAt: null, Now);
        Assert.Equal(SyncStatusKind.Pending, projection.Kind);
        Assert.Null(projection.SecondsUntilAutoSync);
    }

    [Fact]
    public void Projection_PendingInBackoff_BackoffMinutesReplaceEstimate()
    {
        // Manual sync cannot cross a backoff, so the copy
        // must name the remaining minutes, not seconds.
        var projection = SyncStatusProjection.Resolve(
            isSyncing: false, pendingCount: 2,
            backoffUntil: Now.AddMinutes(2.1),
            nextEligibleAt: Now.AddSeconds(5), Now);
        Assert.Equal(SyncStatusKind.Pending, projection.Kind);
        Assert.Equal(3, projection.BackoffMinutes);
        Assert.Null(projection.SecondsUntilAutoSync);
    }

    [Fact]
    public void Projection_BackoffOnly_ThenSynced()
    {
        var backoff = SyncStatusProjection.Resolve(
            isSyncing: false, pendingCount: 0,
            backoffUntil: Now.AddMinutes(1), nextEligibleAt: null, Now);
        Assert.Equal(SyncStatusKind.Backoff, backoff.Kind);
        Assert.Equal(1, backoff.BackoffMinutes);
        Assert.False(backoff.AllowsCompletionMessage);

        var synced = SyncStatusProjection.Resolve(
            isSyncing: false, pendingCount: 0,
            backoffUntil: Now.AddMinutes(-1), nextEligibleAt: null, Now);
        Assert.Equal(SyncStatusKind.Synced, synced.Kind);
        Assert.True(synced.AllowsCompletionMessage);
    }

    // ---- button policy ----

    [Theory]
    [InlineData(true, true, true, true, SyncButtonAction.IgnoreWhileSyncing)]
    [InlineData(false, false, false, null, SyncButtonAction.OpenSyncSettings)]
    [InlineData(false, true, false, true, SyncButtonAction.OpenSyncSettings)]
    [InlineData(false, true, true, false, SyncButtonAction.OpenSyncSettings)]
    [InlineData(false, true, true, true, SyncButtonAction.SyncNow)]
    [InlineData(false, true, true, null, SyncButtonAction.SyncNow)]
    public void ButtonPolicy_Resolve(
        bool syncing, bool configured, bool enabled, bool? joined,
        SyncButtonAction expected) =>
        Assert.Equal(expected,
            SyncButtonPolicy.Resolve(syncing, configured, enabled, joined));

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "1")]
    [InlineData(99, "99")]
    [InlineData(100, "99+")]
    public void ButtonPolicy_BadgeText(int pending, string expected) =>
        Assert.Equal(expected, SyncButtonPolicy.BadgeText(pending));

    // ---- button view-model over a real coordinator ----

    private sealed class FakeCustody : IWebDavCredentialCustodyService
    {
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default) =>
            Task.FromResult(WebDavCredentialStoreResult.Stored);

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(WebDavCredentialRetrieveResult.Fail(
                WebDavCredentialRetrieveOutcome.NotStored));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class FakeExport : IExportFileService
    {
        public Task<string?> SaveTextFileAsync(
            string fileName, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("/tmp/" + fileName);
    }

    private sealed record Harness : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required SyncCoordinator Coordinator { get; init; }
        public required SyncSettingsViewModel Settings { get; init; }
        public required SyncButtonViewModel Button { get; init; }
        public int[] OpenSettingsCount { get; } = [0];
        public List<string> Messages { get; } = [];

        public static Harness Create()
        {
            var directory = Path.Combine(
                Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
            var diary = new SqliteDiaryRepository(storage);
            var session = new DiaryEncryptionSession(diary);
            var coordinator = new SyncCoordinator(
                new SqliteSyncStore(storage), session, new FakeCustody(),
                new WebDavRequestGate(), Path.Combine(directory, "no-backup"),
                (_, _) => throw new InvalidOperationException("no client expected"),
                new SqliteSyncV4Store(storage));
            var settings = new SyncSettingsViewModel(
                coordinator, session, diary,
                new SqliteDiaryTagRepository(storage), new FakeExport());
            var harness = new Harness
            {
                DirectoryPath = directory,
                Diary = diary,
                Coordinator = coordinator,
                Settings = settings,
                Button = null!,
            };
            var button = new SyncButtonViewModel(
                coordinator, unified: null,
                LocalizationService.Instance,
                () => harness.OpenSettingsCount[0]++,
                harness.Messages.Add,
                action => action());
            return harness with { Button = button };
        }

        public void Dispose()
        {
            Button.DisposeIfDisposable();
            Settings.Dispose();
            Coordinator.Dispose();
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
            catch (IOException)
            {
                // Temp cleanup best effort.
            }
        }
    }

    [Fact]
    public async Task Button_Unconfigured_TapOpensSyncSettings_NotSilent()
    {
        using var harness = Harness.Create();
        Assert.True(harness.Button.CanTap);
        Assert.False(harness.Button.IsSyncing);

        await harness.Button.TapCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.OpenSettingsCount[0]);
        Assert.Empty(harness.Messages);
    }

    [Fact]
    public async Task Button_PendingBadge_FollowsLocalEdits()
    {
        using var harness = Harness.Create();
        await harness.Button.RefreshPendingAsync();
        Assert.Equal(0, harness.Button.PendingCount);
        Assert.False(harness.Button.HasPendingBadge);

        await harness.Diary.SaveAsync(new DiaryEntry
        {
            Title = "待同步篇",
            Content = "<p>x</p>",
            DiaryDate = new DateOnly(2026, 12, 19),
        });
        await harness.Button.RefreshPendingAsync();

        Assert.True(harness.Button.PendingCount > 0,
            $"pending={harness.Button.PendingCount}");
        Assert.True(harness.Button.HasPendingBadge);
        Assert.Equal(
            harness.Button.PendingCount.ToString(),
            harness.Button.PendingBadgeText);
    }

    // ---- status page copy cannot contradict itself ----

    [Fact]
    public async Task StatusPage_Pending_NeverShowsStaleCompletion()
    {
        using var harness = Harness.Create();
        await harness.Coordinator.SetEnabledAsync(true);
        // Pretend a joined, configured library with 2 pending
        // items and a previous round that completed: the exact
        // screenshot state （等待继续 + 待同步 2 项 + 同步完成）.
        SetPrivateField(harness.Coordinator, "_credentials",
            new WebDavCredentials("https://dav.example.com/", "user", "secret"));
        SetPrivateField(harness.Settings, "_status", new SyncStatus(
            PendingCount: 2,
            LastSyncAt: DateTimeOffset.UtcNow.AddMinutes(-5),
            BackoffUntil: null,
            WaitingForBudget: false,
            RequestsInWindow: 0,
            UploadedBytesThisMonth: 0,
            MissingAttachments: [],
            Capabilities: new SyncCapabilityInfo(null, null, null, null),
            PasswordChangedElsewhere: false,
            KeyMaterialConflict: false,
            DeviceId: "device",
            LibraryId: "library",
            Mode: SyncMode.Sharded));
        SetPrivateField(harness.Settings, "_statusMessageIsCompletion", true);
        harness.Settings.StatusMessage =
            LocalizationService.Instance.GetString("Sync.Outcome.Completed");

        Assert.Equal(SyncStatusKind.Pending, harness.Settings.StatusProjection.Kind);
        Assert.Equal(
            LocalizationService.Instance.GetString("Sync.Status.PendingHeadline"),
            harness.Settings.HeadlineText);
        Assert.Contains("2", harness.Settings.PendingText);
        Assert.False(harness.Settings.HasStatusMessage);

        // Once nothing is pending the completion line may show.
        SetPrivateField(harness.Settings, "_status", new SyncStatus(
            PendingCount: 0,
            LastSyncAt: DateTimeOffset.UtcNow,
            BackoffUntil: null,
            WaitingForBudget: false,
            RequestsInWindow: 0,
            UploadedBytesThisMonth: 0,
            MissingAttachments: [],
            Capabilities: new SyncCapabilityInfo(null, null, null, null),
            PasswordChangedElsewhere: false,
            KeyMaterialConflict: false,
            DeviceId: "device",
            LibraryId: "library",
            Mode: SyncMode.Sharded));
        Assert.Equal(
            LocalizationService.Instance.GetString("Sync.Status.Synced"),
            harness.Settings.HeadlineText);
        Assert.True(harness.Settings.HasStatusMessage);
    }

    // ---- edit-silent session (2026-12-20 user reports) ----
    // Editing syncs nothing; leaving the editor syncs. The
    // desktop bypass: autosave replaced SelectedEntry with a
    // fresh same-Id instance, the shell mistook it for an
    // entry switch, ended the session and fired EditorExit
    // on every autosave — real-time sync while writing.

    [Fact]
    public async Task EditingSession_ForegroundAndDebouncedRounds_Deferred()
    {
        using var harness = Harness.Create();
        harness.Coordinator.SetEditingSession(true);

        var foreground = await harness.Coordinator
            .SyncNowAsync(SyncTrigger.Foreground);
        Assert.Equal(SyncOutcome.Deferred, foreground!.Outcome);
        Assert.Equal("editing-session", foreground.Detail);

        var debounced = await harness.Coordinator
            .SyncNowAsync(SyncTrigger.DebouncedEdit);
        Assert.Equal(SyncOutcome.Deferred, debounced!.Outcome);

        // Deferred rounds never end the session by themselves;
        // only leaving the editor does.
        Assert.True(harness.Coordinator.IsEditingSession);
        Assert.False(harness.Coordinator.IsSyncing);
    }

    [HostedFact]
    public void DesktopAutosave_SameIdRefresh_KeepsSession_RealSwitchEndsIt()
    {
        using var harness = Harness.Create();
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create(
                syncCoordinator: harness.Coordinator);
            var entryId = Guid.NewGuid();
            var entry = new DiaryEntry
            {
                Id = entryId,
                Title = "正在写",
                Content = "正文",
                DiaryDate = new DateOnly(2026, 12, 20),
            };
            var other = new DiaryEntry
            {
                Title = "另一篇",
                Content = "正文",
                DiaryDate = new DateOnly(2026, 12, 20),
            };

            // Select, then start writing (dirty editor opens
            // the session in production).
            fixture.Shell.DiaryList.SelectedEntry = entry;
            harness.Coordinator.SetEditingSession(true);

            // Autosave refresh: fresh instance, same Id.
            fixture.Shell.DiaryList.SelectedEntry = new DiaryEntry
            {
                Id = entryId,
                Title = "正在写",
                Content = "正文改",
                DiaryDate = new DateOnly(2026, 12, 20),
            };
            Assert.True(harness.Coordinator.IsEditingSession,
                "same-Id autosave refresh must not end the session");

            // Real switch ends the session (EditorExit round;
            // sync disabled in the harness, so no request).
            fixture.Shell.DiaryList.SelectedEntry = other;
            Assert.False(harness.Coordinator.IsEditingSession);
        });
    }

    private static void SetPrivateField(object target, string name, object? value) =>
        target.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(target, value);

    // ---- mobile layout: scheme A (2026-12-19 user pick) ----
    // Sync button first in the right-hand top-bar icon group
    // （同步 / 标签 / 搜索 / ⋮), no longer left of the 日记
    // segment; double-arc icon at the tag/search optical size.

    [HostedFact]
    public void MobileTopBar_SyncButtonFirstInRightIconGroup()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            PumpDispatcher(300);

            Button Named(string name) => view.GetVisualDescendants()
                .OfType<Button>().Single(button => button.Name == name);
            var syncButton = Named("SyncNowButton");
            var tagButton = Named("TagButton");
            var searchButton = Named("SearchButton");
            var moreButton = Named("MoreButton");
            var diarySegment = view.GetVisualDescendants().OfType<Button>()
                .First(button => button.Classes.Contains("segment"));

            Assert.True(syncButton.IsVisible);
            Assert.True(syncButton.Bounds.Width >= 40,
                $"sync button width {syncButton.Bounds.Width}");
            // One icon group, left-to-right: sync, tag, search, more.
            Assert.Same(syncButton.Parent, tagButton.Parent);
            Assert.Same(tagButton.Parent, searchButton.Parent);
            Assert.Same(searchButton.Parent, moreButton.Parent);
            // Bounds are parent-relative and the segments live in
            // another panel, so compare in window coordinates.
            double XInWindow(Control control) =>
                control.TranslatePoint(new Point(0, 0), window)?.X
                ?? double.NaN;
            Assert.True(XInWindow(syncButton) < XInWindow(tagButton),
                $"sync x {XInWindow(syncButton)} vs tag x {XInWindow(tagButton)}");
            Assert.True(XInWindow(tagButton) < XInWindow(searchButton));
            Assert.True(XInWindow(searchButton) < XInWindow(moreButton));
            // Tight against the tag icon: adjacent 42px slots.
            Assert.True(
                Math.Abs(XInWindow(tagButton)
                    - (XInWindow(syncButton) + syncButton.Bounds.Width)) <= 1,
                $"sync x {XInWindow(syncButton)} w {syncButton.Bounds.Width} vs tag x {XInWindow(tagButton)}");
            // The group sits right of the 日记/目录/回顾 segments.
            Assert.True(XInWindow(syncButton) > XInWindow(diarySegment));
            Assert.Same(
                fixture.Shell.SyncButton.TapCommand, syncButton.Command);

            // Double-arc icon, same 22px box / 1.8 stroke as the
            // tag and search icons; arcs are Beziers, never the
            // deforming A command (2026-12-18 tab-icon lesson).
            var icon = syncButton.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                .Single(path => path.Classes.Contains("sync-refresh-icon"));
            Assert.Equal(22, icon.Width);
            Assert.Equal(22, icon.Height);
            Assert.Equal(1.8, icon.StrokeThickness);
            // Geometry bounds ~15.8 units square, matching the
            // tag icon's 16-unit bounds so Stretch=Uniform lands
            // both at the same optical size (the path text itself
            // is not recoverable from StreamGeometry; the Bezier-
            // only rule is documented at the style in the axaml).
            var bounds = icon.Data!.Bounds;
            Assert.InRange(bounds.Width, 15, 17);
            Assert.InRange(bounds.Height, 15, 17);

            window.Close();
        });
    }

    private static void RunSync(Action scenario)
    {
        Session.Dispatch(() =>
        {
            scenario();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void PumpDispatcher(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}

internal static class DisposableExtensions
{
    public static void DisposeIfDisposable(this object value)
    {
        if (value is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
