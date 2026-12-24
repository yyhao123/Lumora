using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Reader;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// C2 eDiary-style alignment: whole-book login gate convergence
/// (陆则明 review R1–R8). Shell scenarios run on the mobile/desktop
/// fixtures, whose topology mirrors production DI (one shared
/// session + lock coordinator behind every sub view-model and the
/// shell gate). View scenarios are HostedFact like the C1 shell
/// probes.
/// </summary>
public sealed class BookGateC2Tests
{
    private const string BookPassword = "book-password-1";

    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    // ---- helpers ----------------------------------------------------

    private static MobileShellFixture LockedMobile(string? pin = null)
    {
        return MobileShellFixture.Create(
            configureSession: session =>
            {
                session.HasEncryption = true;
                session.IsUnlocked = false;
                session.Password = BookPassword;
            },
            pin: pin);
    }

    private static MobileShellFixture UnlockedMobile()
    {
        return MobileShellFixture.Create(configureSession: session =>
        {
            session.HasEncryption = true;
            session.IsUnlocked = true;
            session.Password = BookPassword;
        });
    }

    private static DiaryEntry Seed(MobileShellFixture fixture, string title = "秘密日记", bool favorite = false)
    {
        var entry = new DiaryEntry
        {
            Id = Guid.NewGuid(),
            BookId = fixture.DiaryRepository.Book.Id,
            Title = title,
            Content = "<p>秘密正文</p>",
            DiaryDate = DateOnly.FromDateTime(DateTime.Today),
            IsFavorite = favorite,
            IsEncrypted = true,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };
        fixture.DiaryRepository.Entries.Add(entry);
        fixture.TimelineService.Days.Clear();
        fixture.TimelineService.Days.Add(new DiaryTimelineDay(
            entry.DiaryDate,
            [new DiaryTimelineEntry(
                entry.Id, title, "秘密正文", null, null, [], false, favorite, entry.UpdatedAt)]));
        return entry;
    }

    private static Task WaitLockedAsync(MobileShellFixture fixture) =>
        MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.BookGateState == BookGateState.Locked && fixture.Shell.IsBookLoginVisible,
            "the book login page to present");

    private static async Task UnlockAsync(MobileShellFixture fixture)
    {
        var login = fixture.Shell.BookLogin!;
        login.Password = BookPassword;
        Assert.Equal(DiaryUnlockResult.Success, await login.SubmitCoreAsync());
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.IsBookLoginVisible && fixture.Shell.BookGate.Pending is null,
            "the login round to finish");
    }

    private static void EnterPin(MobileShellFixture fixture, string pin)
    {
        foreach (var digit in pin)
        {
            fixture.Shell.AppLock.PressDigitCommand.Execute(digit.ToString());
        }

        fixture.Shell.AppLock.ConfirmCommand.Execute(null);
    }

    // ---- R1/R2/R3: gate contract ------------------------------------

    [Fact]
    public void Gate_RepeatRequestsMerge_LatestWins_OnePresentation()
    {
        var session = new StubDiaryEncryptionSession { HasEncryption = true };
        var gate = new BookGateCoordinator(session, new DiaryLockCoordinator());
        gate.MarkInitialized();
        var presentations = 0;
        gate.PresentationRequested += () => presentations++;

        var first = new BookUnlockIntent(
            BookUnlockIntentKind.OpenEntry, BookUnlockSource.DiaryTab, EntryId: Guid.NewGuid());
        var second = new BookUnlockIntent(
            BookUnlockIntentKind.CreateEntry, BookUnlockSource.DiaryTab,
            Date: new DateOnly(2026, 12, 11), NeedsTemplateChoice: true);
        Assert.True(gate.Submit(first));
        Assert.True(gate.Submit(second));

        Assert.Equal(1, presentations);
        Assert.Equal(BookUnlockIntentKind.CreateEntry, gate.Pending?.Kind);
        Assert.Equal(1, gate.Pending?.Generation);

        // Consume-before-execute: exactly once.
        var consumed = gate.ConsumePending();
        Assert.Equal(BookUnlockIntentKind.CreateEntry, consumed?.Kind);
        Assert.Null(gate.ConsumePending());
        Assert.False(gate.IsPresenting);
    }

    [Fact]
    public void Gate_SubmittingFreezesPending()
    {
        var session = new StubDiaryEncryptionSession { HasEncryption = true };
        var gate = new BookGateCoordinator(session, null);
        gate.MarkInitialized();
        gate.Submit(new BookUnlockIntent(BookUnlockIntentKind.ShowBookTab, BookUnlockSource.DiaryTab));
        Assert.True(gate.BeginSubmit());
        Assert.False(gate.Submit(new BookUnlockIntent(
            BookUnlockIntentKind.OpenEntry, BookUnlockSource.DiaryTab, EntryId: Guid.NewGuid())));
        Assert.Equal(BookUnlockIntentKind.ShowBookTab, gate.Pending?.Kind);
        gate.EndSubmit();
        Assert.True(gate.Submit(new BookUnlockIntent(
            BookUnlockIntentKind.OpenEntry, BookUnlockSource.DiaryTab, EntryId: Guid.NewGuid())));
    }

    [Fact]
    public void Gate_StateMachine_UnknownNoEncryptionLockedUnlocked()
    {
        var session = new StubDiaryEncryptionSession();
        var gate = new BookGateCoordinator(session, null);
        Assert.Equal(BookGateState.Unknown, gate.State);
        gate.MarkInitialized();
        Assert.Equal(BookGateState.NoEncryption, gate.State);
        session.HasEncryption = true;
        Assert.Equal(BookGateState.Locked, gate.State);
        session.IsUnlocked = true;
        Assert.Equal(BookGateState.Unlocked, gate.State);
        Assert.True(DiaryEntryLockGate.IsBookLocked(
            new StubDiaryEncryptionSession { HasEncryption = true }));
    }

    [Fact]
    public void Intent_ReplayClassification()
    {
        Assert.True(new BookUnlockIntent(BookUnlockIntentKind.OpenEntry, BookUnlockSource.DiaryTab).IsReplayable);
        Assert.True(new BookUnlockIntent(BookUnlockIntentKind.CreateEntry, BookUnlockSource.DiaryTab).IsReplayable);
        Assert.True(new BookUnlockIntent(BookUnlockIntentKind.DeepLinkReview, BookUnlockSource.Notification).IsReplayable);
        Assert.True(new BookUnlockIntent(BookUnlockIntentKind.CopyEntry, BookUnlockSource.DiaryTab).IsExternalSideEffect);
        Assert.True(new BookUnlockIntent(BookUnlockIntentKind.WholeBookBackup, BookUnlockSource.ProfileTab).IsExternalSideEffect);
        Assert.True(new BookUnlockIntent(BookUnlockIntentKind.ChangePassword, BookUnlockSource.ProfileTab).IsManagementOnly);
        Assert.True(new BookUnlockIntent(BookUnlockIntentKind.CloseEncryption, BookUnlockSource.ProfileTab).IsManagementOnly);
    }

    // ---- R5/R7: cold-start matrix ------------------------------------

    [Fact]
    public async Task ColdStart_BookPasswordOnly_LoginPageNoContent()
    {
        var fixture = LockedMobile();
        Seed(fixture);
        await WaitLockedAsync(fixture);

        Assert.False(fixture.Shell.ShowDiaryTabContent);
        Assert.Empty(fixture.Shell.Diary.DiaryMonths);
        Assert.False(fixture.Shell.Profile.ShowDiaryStatistics);
        Assert.Equal(BookUnlockIntentKind.ShowBookTab, fixture.Shell.BookGate.Pending?.Kind);

        await UnlockAsync(fixture);
        Assert.True(fixture.Shell.ShowDiaryTabContent);
        Assert.NotEmpty(fixture.Shell.Diary.DiaryMonths);
        Assert.True(fixture.Shell.Profile.ShowDiaryStatistics);
    }

    [Fact]
    public async Task ColdStart_NoLocks_StraightToContent()
    {
        var fixture = MobileShellFixture.Create();
        Seed(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.BookGateState == BookGateState.NoEncryption, "init");
        await fixture.Shell.Diary.RefreshDiaryAsync();
        Assert.NotEmpty(fixture.Shell.Diary.DiaryMonths);
        Assert.False(fixture.Shell.IsBookLoginVisible);
        Assert.False(fixture.Shell.AppLock.IsLocked);
    }

    [Fact]
    public async Task ColdStart_PinOnly_PinThenContent()
    {
        var fixture = MobileShellFixture.Create(pin: "135790");
        Seed(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.AppLock.IsLocked, "the PIN pad to present");
        Assert.False(fixture.Shell.IsBookLoginVisible);

        EnterPin(fixture, "135790");
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.AppLock.IsLocked, "the PIN to unlock");
        Assert.False(fixture.Shell.IsBookLoginVisible);
        Assert.True(fixture.Shell.ShowDiaryTabContent);
    }

    [Fact]
    public async Task ColdStart_BothLocks_PinFirstThenBookLogin()
    {
        var fixture = LockedMobile(pin: "135790");
        Seed(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.AppLock.IsLocked && fixture.Shell.IsBookLoginVisible,
            "PIN over the queued book login");
        // Book content is not revealed under either lock.
        Assert.False(fixture.Shell.ShowDiaryTabContent);
        Assert.Empty(fixture.Shell.Diary.DiaryMonths);

        EnterPin(fixture, "135790");
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.AppLock.IsLocked, "the PIN to unlock");
        Assert.True(fixture.Shell.IsBookLoginVisible);
        Assert.False(fixture.EncryptionSession.IsUnlocked);

        await UnlockAsync(fixture);
        Assert.True(fixture.Shell.ShowDiaryTabContent);
    }

    [Fact]
    public async Task ColdStart_InitNotReady_FailClosedLoading()
    {
        var initGate = new TaskCompletionSource();
        var fixture = MobileShellFixture.Create(configureSession: session =>
        {
            session.HasEncryption = true;
            session.Password = BookPassword;
            session.InitializeGate = initGate;
        });
        Seed(fixture);

        // Initialization unfinished: blank/loading, no content, no login.
        Assert.Equal(BookGateState.Unknown, fixture.Shell.BookGateState);
        Assert.True(fixture.Shell.ShowBookLoading);
        Assert.False(fixture.Shell.ShowDiaryTabContent);
        Assert.False(fixture.Shell.IsBookLoginVisible);

        initGate.SetResult();
        await WaitLockedAsync(fixture);
    }

    // ---- R5: central route guard --------------------------------------

    [Fact]
    public async Task DirectSelectedTabAssignment_IsGuarded()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        fixture.Shell.SelectedTab = 3;
        Assert.False(fixture.Shell.IsBookLoginVisible);
        Assert.Null(fixture.Shell.BookGate.Pending);

        fixture.Shell.SelectedTab = 2; // direct assignment, no command
        Assert.True(fixture.Shell.IsBookLoginVisible);
        Assert.Equal(2, fixture.Shell.BookGate.Pending?.TargetTab);

        await UnlockAsync(fixture);
        Assert.Equal(2, fixture.Shell.SelectedTab);
        Assert.True(fixture.Shell.ShowSearchTabContent);
    }

    [Fact]
    public async Task LockWhileStandingOnBookTab_PresentsLoginAndClears()
    {
        var fixture = UnlockedMobile();
        Seed(fixture, favorite: true);
        await fixture.Shell.Diary.RefreshDiaryAsync();
        Assert.NotEmpty(fixture.Shell.Diary.DiaryMonths);
        await fixture.Shell.Favorites.RefreshFavoritesAsync();
        Assert.NotEmpty(fixture.Shell.Favorites.FavoriteCards);

        fixture.EncryptionSession.Lock();
        await WaitLockedAsync(fixture);
        Assert.Empty(fixture.Shell.Diary.DiaryMonths);
        Assert.Empty(fixture.Shell.Favorites.FavoriteCards);
        Assert.False(fixture.Shell.ShowDiaryTabContent);
    }

    [Fact]
    public async Task SwitchToProfileCancels_SwitchBookTabRetargets()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        fixture.Shell.SelectedTab = 1;
        Assert.True(fixture.Shell.IsBookLoginVisible);
        Assert.Equal(1, fixture.Shell.BookGate.Pending?.TargetTab);

        fixture.Shell.SelectedTab = 3;
        Assert.False(fixture.Shell.IsBookLoginVisible);
        Assert.Null(fixture.Shell.BookGate.Pending);

        // Re-entering a book tab presents again (every locked entry).
        fixture.Shell.SelectedTab = 0;
        Assert.True(fixture.Shell.IsBookLoginVisible);
    }

    [Fact]
    public async Task BackFromLogin_CancelsToProfile_NeverReveals()
    {
        var fixture = LockedMobile();
        Seed(fixture);
        await WaitLockedAsync(fixture);

        Assert.True(fixture.Shell.HandleBackRequested());
        Assert.Equal(3, fixture.Shell.SelectedTab);
        Assert.Null(fixture.Shell.BookGate.Pending);
        Assert.Empty(fixture.Shell.Diary.DiaryMonths);
    }

    [Fact]
    public async Task BackgroundCancelsPending()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        fixture.Shell.NotifyBackgrounded();
        Assert.Null(fixture.Shell.BookGate.Pending);
        Assert.False(fixture.Shell.IsBookLoginVisible);
    }

    // ---- R2: pending lifecycle ----------------------------------------

    [Fact]
    public async Task WrongPasswordAndThrottle_RetainPending()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        var login = fixture.Shell.BookLogin!;

        for (var attempt = 0; attempt < 4; attempt++)
        {
            login.Password = "wrong-password";
            Assert.Equal(DiaryUnlockResult.WrongPassword, await login.SubmitCoreAsync());
            Assert.NotNull(fixture.Shell.BookGate.Pending);
            Assert.True(login.HasError);
        }

        // Throttle wait is showing and the pending intent survives it.
        Assert.True(fixture.EncryptionSession.Throttle.CurrentDelay > TimeSpan.Zero);
        login.Password = BookPassword;
        Assert.Equal(DiaryUnlockResult.Throttled, await login.SubmitCoreAsync());
        Assert.NotNull(fixture.Shell.BookGate.Pending);
    }

    [Fact]
    public async Task NewIntentReplacesOld_UnlockExecutesOnlyNew()
    {
        var fixture = LockedMobile();
        var entry = Seed(fixture);
        await WaitLockedAsync(fixture);

        await fixture.Shell.Editor.OpenEntryAsync(entry.Id);
        Assert.Equal(BookUnlockIntentKind.OpenEntry, fixture.Shell.BookGate.Pending?.Kind);
        await fixture.Shell.Editor.CreateEntryForDateAsync(new DateOnly(2026, 12, 11));
        Assert.Equal(BookUnlockIntentKind.CreateEntry, fixture.Shell.BookGate.Pending?.Kind);

        await UnlockAsync(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.Editor.IsEditorOpen, "the create replay to open the editor");
        // The replaced open intent never ran: the editor holds the new entry.
        Assert.NotEqual(entry.Id, fixture.Shell.Editor.DiaryEditor.CurrentEntryId);
    }

    [Fact]
    public async Task OpenEntry_ReplaysAfterUnlock()
    {
        var fixture = LockedMobile();
        var entry = Seed(fixture);
        await WaitLockedAsync(fixture);

        await fixture.Shell.Editor.OpenEntryAsync(entry.Id);
        Assert.False(fixture.Shell.Editor.IsEditorOpen);
        await UnlockAsync(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.Editor.IsEditorOpen, "the open replay");
        Assert.Equal(entry.Id, fixture.Shell.Editor.DiaryEditor.CurrentEntryId);
    }

    [Fact]
    public async Task CreateLocked_LoginThenDirectEditor_CancelHasNoSideEffects()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        var dateBefore = fixture.DiaryList.CurrentDate;
        var countBefore = fixture.DiaryRepository.Entries.Count;

        await fixture.Shell.Editor.NewEntryCommand.ExecuteAsync(null);
        Assert.Equal(BookUnlockIntentKind.CreateEntry, fixture.Shell.BookGate.Pending?.Kind);
        Assert.False(fixture.Shell.BookGate.Pending?.NeedsTemplateChoice);
        Assert.False(fixture.Shell.Editor.IsTemplateSheetOpen);
        Assert.Equal(dateBefore, fixture.DiaryList.CurrentDate);

        // Cancel: nothing created, no sheet, no date mutation.
        Assert.True(fixture.Shell.HandleBackRequested());
        Assert.Equal(countBefore, fixture.DiaryRepository.Entries.Count);
        Assert.False(fixture.Shell.Editor.IsTemplateSheetOpen);
        Assert.Equal(dateBefore, fixture.DiaryList.CurrentDate);

        // Again, this time unlock: straight into the editor
        // page after login, no template picker first.
        fixture.Shell.SelectedTab = 0;
        await WaitLockedAsync(fixture);
        await fixture.Shell.Editor.NewEntryCommand.ExecuteAsync(null);
        await UnlockAsync(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.Editor.IsEditorOpen, "the editor after unlock");
        Assert.False(fixture.Shell.Editor.IsTemplateSheetOpen);
    }

    [Fact]
    public async Task CopyExternalSideEffect_NoAutoReplay_ReconfirmWorks()
    {
        var fixture = LockedMobile();
        var entry = Seed(fixture);
        await WaitLockedAsync(fixture);

        fixture.Shell.CardActions.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));
        await fixture.Shell.CardActions.CopyCardContentCommand.ExecuteAsync(null);
        Assert.Equal(BookUnlockIntentKind.CopyEntry, fixture.Shell.BookGate.Pending?.Kind);

        await UnlockAsync(fixture);
        Assert.Empty(fixture.ClipboardService.PlainCopies);
        Assert.Equal(0, fixture.Shell.SelectedTab);

        // The user confirms again and the copy lands.
        fixture.Shell.CardActions.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));
        await fixture.Shell.CardActions.CopyCardContentCommand.ExecuteAsync(null);
        Assert.Single(fixture.ClipboardService.PlainCopies);
    }

    [Fact]
    public async Task WholeBookBackup_NoAutoReplay_ReturnsToBackupPage()
    {
        var fixture = LockedMobile();
        Seed(fixture);
        await WaitLockedAsync(fixture);
        fixture.Shell.SelectedTab = 3;
        fixture.Shell.Profile.GoToPage(MobileProfilePage.Backup);

        await fixture.Shell.Profile.ExportBackupCommand.ExecuteAsync(null);
        Assert.Equal(BookUnlockIntentKind.WholeBookBackup, fixture.Shell.BookGate.Pending?.Kind);
        Assert.True(fixture.Shell.IsBookLoginVisible);

        await UnlockAsync(fixture);
        Assert.Empty(fixture.ExportService.Saved);
        Assert.Equal(MobileProfilePage.Backup, fixture.Shell.Profile.CurrentPage);

        await fixture.Shell.Profile.ExportBackupCommand.ExecuteAsync(null);
        Assert.Single(fixture.ExportService.Saved);
    }

    [Fact]
    public async Task RecycleBin_GatedWhileLocked_ReplaysAfterUnlock()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        fixture.Shell.SelectedTab = 3;

        await fixture.Shell.OpenRecycleBinCommand.ExecuteAsync(null);
        Assert.Equal(BookUnlockIntentKind.OpenRecycleBin, fixture.Shell.BookGate.Pending?.Kind);
        Assert.NotEqual(MobileProfilePage.RecycleBin, fixture.Shell.Profile.CurrentPage);

        await UnlockAsync(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.Profile.CurrentPage == MobileProfilePage.RecycleBin,
            "the recycle bin replay");
    }

    [Fact]
    public async Task DeepLink_QueuesBehindBookGate_ThenLandsOnReview()
    {
        var fixture = LockedMobile();
        Seed(fixture);
        await WaitLockedAsync(fixture);

        fixture.Shell.OpenOnThisDayFromNotification();
        Assert.Equal(BookUnlockIntentKind.DeepLinkReview, fixture.Shell.BookGate.Pending?.Kind);
        Assert.False(fixture.Shell.Diary.IsReviewSegment);

        await UnlockAsync(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.Diary.IsReviewSegment, "the deep-link replay");
    }

    [Fact]
    public async Task ManagementOnlyIntent_NeverAutoExecutes()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        fixture.Shell.SubmitBookIntent(new BookUnlockIntent(
            BookUnlockIntentKind.CloseEncryption, BookUnlockSource.ProfileTab));

        await UnlockAsync(fixture);
        Assert.Equal(3, fixture.Shell.SelectedTab);
        Assert.Equal(MobileProfilePage.Book, fixture.Shell.Profile.CurrentPage);
        Assert.True(fixture.EncryptionSession.HasEncryption);
        Assert.True(fixture.EncryptionSession.IsUnlocked);
    }

    [Fact]
    public async Task LoginRound_DoesNotRewriteManagementPage()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        fixture.DiaryEncryption.Page = DiaryEncryptionPage.Unlock;
        fixture.DiaryEncryption.UnlockPassword = "typed-in-management";

        await UnlockAsync(fixture);
        // No status flash, no field rewrite from the login route.
        Assert.Equal(DiaryEncryptionPage.Unlock, fixture.DiaryEncryption.Page);
        Assert.Equal("typed-in-management", fixture.DiaryEncryption.UnlockPassword);
    }

    // ---- R4: lock cleanup matrix --------------------------------------

    [Fact]
    public async Task Lock_ClearsEveryDiaryDerivedSurface()
    {
        var fixture = UnlockedMobile();
        var entry = Seed(fixture, favorite: true);
        fixture.StatisticsService.OnThisDay.Add(entry);
        await fixture.Shell.Diary.RefreshDiaryAsync();
        Assert.NotEmpty(fixture.Shell.Diary.DiaryMonths);
        await fixture.Shell.Favorites.RefreshFavoritesAsync();
        await fixture.Shell.Diary.LoadReviewAsync();
        await fixture.Shell.Statistics.LoadAsync();
        fixture.Shell.Search.SearchKeyword = "秘密";
        fixture.SearchService.Results.Add(new DiarySearchResult(
            entry.Id, entry.Title, "秘密正文", entry.DiaryDate, null, entry.UpdatedAt, true, false));
        await fixture.Shell.Search.SearchAsync();
        await fixture.Shell.Profile.RefreshAsync();
        fixture.Shell.CardActions.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));
        await fixture.Shell.Editor.OpenEntryAsync(entry.Id);
        var excerpt = new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(),
            BookId = Guid.NewGuid(),
            BookTitle = "书",
            ChapterTitle = "章",
            Text = "书摘明文",
            Note = "批注",
            CreatedAt = DateTimeOffset.Now,
        };
        fixture.Shell.ExcerptDetail.Load(excerpt);
        fixture.Shell.IsExcerptDetailOpen = true;
        fixture.Shell.IsCalendarOpen = true;
        fixture.Shell.IsMoreSheetOpen = true;
        Assert.NotEmpty(fixture.Shell.Search.SearchResults);
        Assert.True(fixture.Shell.Editor.IsEditorOpen);
        Assert.True(fixture.Shell.Profile.TotalEntries > 0);

        fixture.EncryptionSession.Lock();
        await WaitLockedAsync(fixture);

        Assert.Empty(fixture.Shell.Diary.DiaryMonths);
        Assert.Empty(fixture.Shell.Diary.ReviewCards);
        Assert.Empty(fixture.Shell.Favorites.FavoriteCards);
        Assert.Empty(fixture.Shell.Search.SearchResults);
        Assert.Equal(string.Empty, fixture.Shell.Search.SearchKeyword);
        Assert.Empty(fixture.Shell.Statistics.OnThisDayItems);
        Assert.Equal(0, fixture.Shell.Statistics.TotalEntries);
        Assert.Null(fixture.Shell.ExcerptDetail.Excerpt);
        Assert.Equal(string.Empty, fixture.Shell.ExcerptDetail.QuoteText);
        Assert.False(fixture.Shell.IsExcerptDetailOpen);
        Assert.Null(fixture.Shell.EntryInfo.CurrentEntry);
        Assert.Null(fixture.Shell.CardActions.CurrentCard);
        Assert.False(fixture.Shell.CardActions.IsCardSheetOpen);
        Assert.False(fixture.Shell.IsCalendarOpen);
        Assert.False(fixture.Shell.IsMoreSheetOpen);
        Assert.False(fixture.Shell.Editor.IsEditorOpen);
        Assert.Equal(0, fixture.Shell.Profile.TotalEntries);
        Assert.False(fixture.Shell.Profile.ShowDiaryStatistics);
        Assert.Empty(fixture.DiaryList.Entries);
    }

    // ---- R6: deferral, retry wiring, single-flight, activity ----------

    [Fact]
    public async Task DeferredLock_NoLoginPage_RetryOnSaveLocks()
    {
        var fixture = UnlockedMobile();
        Seed(fixture);
        await fixture.Shell.Diary.RefreshDiaryAsync();
        Assert.NotEmpty(fixture.Shell.Diary.DiaryMonths);

        var dirty = true;
        fixture.LockCoordinator.IsDirtyProvider = () => dirty;
        var outcome = await fixture.LockCoordinator.RequestLockAsync(fixture.EncryptionSession);
        Assert.Equal(DiaryLockOutcome.DeferredForUnsavedContent, outcome);
        Assert.Equal(BookGateState.Deferred, fixture.Shell.BookGateState);
        Assert.False(fixture.Shell.IsBookLoginVisible);
        Assert.True(fixture.Shell.ShowDiaryTabContent);
        Assert.NotEmpty(fixture.Shell.Diary.DiaryMonths);

        // Save lands: the gate's single retry subscription locks.
        dirty = false;
        fixture.LockCoordinator.NotifySaveCompleted();
        await WaitLockedAsync(fixture);
        Assert.Empty(fixture.Shell.Diary.DiaryMonths);
    }

    [Fact]
    public async Task ConcurrentLockRequests_SingleFlight()
    {
        var session = new StubDiaryEncryptionSession { HasEncryption = true, IsUnlocked = true };
        var coordinator = new DiaryLockCoordinator { SaveDrainTimeout = TimeSpan.FromSeconds(10) };
        Assert.True(coordinator.TryBeginSave());

        var first = coordinator.RequestLockAsync(session);
        var second = coordinator.RequestLockAsync(session);
        Assert.Same(first, second);
        Assert.True(coordinator.IsLocking);

        coordinator.EndSave();
        Assert.Equal(DiaryLockOutcome.Locked, await first);
        Assert.False(session.IsUnlocked);
    }

    [Fact]
    public async Task Activity_OpenSearchTabSwitch_TouchSession()
    {
        var fixture = UnlockedMobile();
        var entry = Seed(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.BookGateState == BookGateState.Unlocked, "init");
        var before = fixture.EncryptionSession.TouchCount;

        await fixture.Shell.Editor.OpenEntryAsync(entry.Id);
        fixture.Shell.Search.SearchKeyword = "秘密";
        await fixture.Shell.Search.SearchAsync();
        fixture.Shell.SelectedTab = 1;

        Assert.True(fixture.EncryptionSession.TouchCount >= before + 3);
    }

    [Fact]
    public async Task Unlock_PendingExecutesExactlyOnce()
    {
        var fixture = LockedMobile();
        await WaitLockedAsync(fixture);
        await fixture.Shell.Editor.CreateEntryForDateAsync(new DateOnly(2026, 12, 11));
        var countBefore = fixture.DiaryRepository.Entries.Count;

        await UnlockAsync(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.Editor.IsEditorOpen, "the create replay");
        Assert.Equal(countBefore + 1, fixture.DiaryRepository.Entries.Count);

        // A second explicit success signal has no pending to re-run.
        var login = fixture.Shell.BookLogin!;
        login.Password = BookPassword;
        Assert.Equal(DiaryUnlockResult.Success, await login.SubmitCoreAsync());
        await Task.Delay(100);
        Assert.Equal(countBefore + 1, fixture.DiaryRepository.Entries.Count);
    }

    // ---- Desktop shell -------------------------------------------------

    [Fact]
    public async Task Desktop_ColdStartLocked_LoginOnce_CreateMergesAndReplays()
    {
        var fixture = DesktopShellFixture.Create(session =>
        {
            session.HasEncryption = true;
            session.Password = BookPassword;
        });
        fixture.SeedEntry(DateOnly.FromDateTime(DateTime.Today), "桌面秘密");
        var presentations = 0;
        fixture.Shell.BookLoginRequested += (_, _) => presentations++;

        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.IsBookLoginVisible, "the desktop login dialog round");
        Assert.Empty(fixture.Shell.DiaryList.Entries);
        Assert.Empty(fixture.Shell.EntryGroups);

        // Repeat gated actions merge into the one round.
        await fixture.Shell.NewDiaryCommand.ExecuteAsync(null);
        await fixture.Shell.NewDiaryCommand.ExecuteAsync(null);
        Assert.Equal(BookUnlockIntentKind.CreateEntry, fixture.Shell.BookGate.Pending?.Kind);

        var login = fixture.Shell.BookLogin!;
        login.Password = BookPassword;
        Assert.Equal(DiaryUnlockResult.Success, await login.SubmitCoreAsync());
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.IsBookLoginVisible && fixture.Shell.DiaryList.Entries.Count > 0,
            "the desktop unlock refresh + create replay");
        Assert.Equal(2, fixture.DiaryRepository.Entries.Count);
    }

    [Fact]
    public async Task Desktop_CancelLogin_ClearsPending_NextActionRepresents()
    {
        var fixture = DesktopShellFixture.Create(session =>
        {
            session.HasEncryption = true;
            session.Password = BookPassword;
        });
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.IsBookLoginVisible, "the desktop login round");

        fixture.Shell.CancelBookLogin();
        Assert.Null(fixture.Shell.BookGate.Pending);
        Assert.False(fixture.Shell.IsBookLoginVisible);

        await fixture.Shell.NewDiaryCommand.ExecuteAsync(null);
        Assert.True(fixture.Shell.IsBookLoginVisible);
        Assert.Equal(BookUnlockIntentKind.CreateEntry, fixture.Shell.BookGate.Pending?.Kind);
    }

    [HostedFact]
    public void Desktop_LockAfterHide_DefersDialogUntilShownAgain()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create(session =>
            {
                session.HasEncryption = true;
                session.IsUnlocked = true;
                session.Password = BookPassword;
            });
            var window = new Window { Content = new MainView { DataContext = fixture.Shell } };
            window.Show();
            PumpUntil(() => fixture.Shell.BookGateState == BookGateState.Unlocked, "init");
            window.Hide();
            fixture.EncryptionSession.Lock();
            PumpUntil(() => fixture.Shell.IsBookLoginVisible, "lock after hide");
            PumpDispatcher(100);
            Assert.Empty(window.OwnedWindows);

            window.Show();
            PumpUntil(() => window.OwnedWindows.Count > 0, "login after restore");
            Assert.IsType<BookLoginView>(Assert.Single(window.OwnedWindows).Content);
            window.OwnedWindows[0].Close();
            window.Close();
        });
    }

    [Fact]
    public async Task Desktop_LockWhileOpen_ClearsSurfacesAndPresentsLogin()
    {
        var fixture = DesktopShellFixture.Create(session =>
        {
            session.HasEncryption = true;
            session.IsUnlocked = true;
            session.Password = BookPassword;
        });
        fixture.SeedEntry(DateOnly.FromDateTime(DateTime.Today), "桌面秘密");
        await fixture.Shell.DiaryList.LoadAsync();
        Assert.NotEmpty(fixture.Shell.DiaryList.Entries);
        fixture.Shell.SearchKeyword = "秘密";

        fixture.EncryptionSession.Lock();
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.IsBookLoginVisible, "the login after lock");
        Assert.Empty(fixture.Shell.DiaryList.Entries);
        Assert.Empty(fixture.Shell.EntryGroups);
        Assert.Equal(string.Empty, fixture.Shell.SearchKeyword);
        Assert.Empty(fixture.Shell.SearchResults);
    }

    [Fact]
    public async Task LockingState_NoSubmittableLoginUntilDrainCompletes()
    {
        var fixture = UnlockedMobile();
        Seed(fixture);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.BookGateState == BookGateState.Unlocked, "init");

        Assert.True(fixture.LockCoordinator.TryBeginSave());
        var locking = fixture.LockCoordinator.RequestLockAsync(fixture.EncryptionSession);
        Assert.Equal(BookGateState.Locking, fixture.Shell.BookGateState);
        Assert.False(fixture.Shell.IsBookLoginVisible);

        fixture.LockCoordinator.EndSave();
        Assert.Equal(DiaryLockOutcome.Locked, await locking);
        await WaitLockedAsync(fixture);
    }

    [Fact]
    public void ProductionDi_ShellGateAndLoginWired_SingletonsShared()
    {
        LocalizationTestHost.ReleaseUiObservers();
        using var provider = AppBootstrapper.BuildServiceProvider();
        var shell = provider.GetRequiredService<MobileMainViewModel>();

        Assert.NotNull(shell.BookLogin);
        Assert.Same(provider.GetRequiredService<BookLoginViewModel>(), shell.BookLogin);
        Assert.Same(provider.GetRequiredService<DiaryEncryptionViewModel>(), shell.DiaryEncryption);
        Assert.NotSame(shell.BookLogin, shell.DiaryEncryption);
    }

    // ---- View level -----------------------------------------------------

    [HostedFact]
    public void MobileView_LockedShowsBookLoginView_HidesDiaryContent()
    {
        var fixture = LockedMobile();
        Seed(fixture);
        RunSync(() =>
        {
            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            PumpUntil(() => fixture.Shell.IsBookLoginVisible, "login visible");

            var loginView = view.GetVisualDescendants().OfType<BookLoginView>().FirstOrDefault();
            Assert.NotNull(loginView);
            Assert.True(loginView.IsEffectivelyVisible);
            var passwordBox = loginView.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
            Assert.NotNull(passwordBox);
            window.Close();
        });
    }

    [HostedFact]
    public void BookLoginView_BindsPasswordAndSubmit()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            Password = BookPassword,
        };
        var login = new BookLoginViewModel(session);
        RunSync(() =>
        {
            var view = new BookLoginView { DataContext = login };
            var window = new Window { Content = view, Width = 400, Height = 700 };
            window.Show();
            PumpDispatcher(200);

            var passwordBox = view.GetVisualDescendants().OfType<TextBox>().First();
            passwordBox.Text = BookPassword;
            Assert.Equal(BookPassword, login.Password);
            var submit = view.GetVisualDescendants().OfType<Button>()
                .First(button => ReferenceEquals(button.Command, login.SubmitCommand));
            submit.Command!.Execute(null);
            PumpUntil(() => session.IsUnlocked, "unlock via the view button");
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

    private static void PumpUntil(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
