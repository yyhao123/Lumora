using FuX.Core.Aot.Localization;
using Shiguang.App.Bootstrap;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Reader;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// The full mobile-shell object graph for the back-chain regression
/// tests (B2 fix round 3). The shell view-model takes 21 sub
/// view-models plus platform services; until this fixture existed the
/// test project never constructed one, which is exactly why the
/// SessionClosed → IsReadingOpen link of the reader close chain was
/// only ever covered by compilation and code review (rounds 1–2).
/// Everything below the shell is the project's existing in-memory
/// fakes, plus minimal stubs for the services no other test needed
/// at shell level (vault session / vault repository / SSH connection
/// / calendar / platform seams) — those sub view-models only store
/// their dependencies and subscribe to events at construction time,
/// so the stubs never have to answer a real call in these tests.
/// </summary>
internal sealed class MobileShellFixture
{
    public required MobileMainViewModel Shell { get; init; }

    /// <summary>The shell's diary store, exposed so view-level probes can seed entries and drive a refresh through the production path.</summary>
    public required FakeDiaryRepository DiaryRepository { get; init; }

    /// <summary>The timeline service behind the diary stream (the stream is built from its Days, not from the diary repository), exposed for the same probes.</summary>
    public required FakeTimelineService TimelineService { get; init; }

    /// <summary>The theme service wired into the shell's settings view-model exactly as production DI wires it (theme-entry probes drive selection through the real views and assert on this).</summary>
    public required AppThemeService ThemeService { get; init; }

    /// <summary>The shell's settings view-model (same instance the views bind).</summary>
    public required SettingsViewModel Settings { get; init; }

    /// <summary>The settings store behind the shell, exposed so probes can assert what the theme flow persisted.</summary>
    public required FakeSettingsService SettingsService { get; init; }

    public required ReaderSessionViewModel Session { get; init; }

    public required ReaderShelfViewModel Shelf { get; init; }

    public required FakeReaderRepository ReaderRepository { get; init; }

    public required FakeReaderLibrary ReaderLibrary { get; init; }

    public static MobileShellFixture Create()
    {
        var diaryRepository = new FakeDiaryRepository();
        var attachmentRepository = new FakeAttachmentRepository();
        var tagRepository = new FakeTagRepository();
        var categoryRepository = new FakeCategoryRepository();
        var settingsService = new FakeSettingsService();
        var shareService = new RecordingShareService();
        var clipboardService = new RecordingClipboardService();
        var exportFileService = new StubExportFileService();

        var diaryList = new DiaryListViewModel(diaryRepository);
        var timelineService = new FakeTimelineService();
        var timeline = new TimelinePanelViewModel(timelineService);
        var statistics = new StatisticsPanelViewModel(new FakeStatisticsService());
        var diaryEditor = new DiaryEditorViewModel(
            diaryRepository,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            settingsService,
            categoryRepository);
        var cardActions = new MobileCardActionsViewModel(
            diaryRepository, tagRepository, shareService, clipboardService);

        var readerRepository = new FakeReaderRepository();
        var readerLibrary = new FakeReaderLibrary();
        var session = new ReaderSessionViewModel(
            readerRepository,
            readerLibrary,
            settingsService,
            new FakeBrightnessService(),
            new FakeKeepScreenOnService(),
            new FakeImmersiveService());
        var shelf = new ReaderShelfViewModel(
            readerRepository, readerLibrary, new FakeFilePickerService());

        var themeService = new AppThemeService(settingsService);
        var settingsViewModel = new SettingsViewModel(settingsService, LocalizationService.Instance, themeService);

        var vaultSession = new StubVaultSession();
        var shell = new MobileMainViewModel(
            new MobileDiaryViewModel(
                diaryList, timeline, statistics, diaryRepository, attachmentRepository, tagRepository,
                readerRepository, clipboardService),
            new MobileFavoritesViewModel(diaryList),
            new MobileSearchViewModel(new FakeSearchService()),
            new MobileEditorSessionViewModel(
                diaryEditor, diaryList, diaryRepository, new FakeFilePickerService(), cardActions),
            cardActions,
            statistics,
            new CategoryPanelViewModel(categoryRepository, diaryRepository),
            new CalendarPanelViewModel(new StubCalendarService()),
            new EditorStatusViewModel(),
            settingsViewModel,
            new AppLockViewModel(settingsService, new FakeBiometricUnlockService()),
            new MobileEntryInfoViewModel(
                diaryRepository, attachmentRepository, tagRepository,
                new FakeDocumentService(), shareService, exportFileService, diaryEditor),
            new VaultViewModel(vaultSession, new StubVaultRepository(), clipboardService),
            new SshServersViewModel(vaultSession, new StubVaultRepository(), new FakeFilePickerService()),
            new SshTerminalViewModel(new StubSshConnectionService(), vaultSession, new StubSoftKeyboardService()),
            new MobileProfileViewModel(diaryRepository, tagRepository, settingsService, exportFileService),
            new MobileRecycleBinViewModel(diaryRepository),
            new AboutViewModel(new StubAppVersionService(), new StubExternalLinkService(), clipboardService),
            shelf,
            session,
            new MobileExcerptDetailViewModel(readerRepository, clipboardService),
            new PlatformCapabilityStatus([]),
            new StubSoftKeyboardService(),
            new StubScreenProtectionService(),
            new ReminderSettingsViewModel(settingsService, new FakeNotificationService()));

        return new MobileShellFixture
        {
            Shell = shell,
            ThemeService = themeService,
            Settings = settingsViewModel,
            SettingsService = settingsService,
            DiaryRepository = diaryRepository,
            TimelineService = timelineService,
            Session = session,
            Shelf = shelf,
            ReaderRepository = readerRepository,
            ReaderLibrary = readerLibrary,
        };
    }

    /// <summary>Seeds one book with the given chapter count into the fake reader store.</summary>
    public Guid SeedBook(int chapterCount)
    {
        var bookId = Guid.NewGuid();
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < chapterCount; i++)
        {
            var text = $"第{i + 1}章正文。" + new string('字', 600);
            chapters.Add(new ReaderChapterRecord
            {
                BookId = bookId,
                Ordinal = i,
                Title = $"第{i + 1}章 风暴",
                TitleSource = ReaderTitleSources.Toc,
                CharLength = text.Length,
                TextFileName = $"{i}.txt",
            });
            ReaderLibrary.Texts[(bookId, i)] = text;
        }

        ReaderRepository.Books[bookId] = new ReaderBookRecord
        {
            Id = bookId,
            Title = "测试之书",
            Author = "测试作者",
            Format = ReaderFormats.Epub,
            TextPipelineVersion = TextPipeline.CurrentVersion,
        };
        ReaderRepository.Chapters[bookId] = chapters;
        return bookId;
    }

    /// <summary>
    /// Opens the seeded book through the exact user path: the
    /// bookshelf overlay opens (OpenReaderCommand), the book is
    /// selected (OpenBookCommand), reading starts (StartReadingCommand
    /// → ReadRequested → the shell's OnReadRequested).
    /// </summary>
    public async Task OpenBookThroughShelfAsync(Guid bookId)
    {
        await Shell.OpenReaderCommand.ExecuteAsync(null);
        var item = Shelf.Books.Single(book => book.Book.Id == bookId);
        Shelf.OpenBookCommand.Execute(item);
        Shelf.StartReadingCommand.Execute(null);
        Assert.True(Shell.IsReadingOpen);
        await WaitUntilAsync(() => Session.IsBookOpen, "the session to open the book");
    }

    /// <summary>Polls a condition that completes through fire-and-forget async work.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            await Task.Delay(10);
        }
    }
}

// ------------------------------------------------------------ stubs
// Minimal shell-level stubs: the sub view-models built on these only
// store the dependency (and subscribe to StateChanged) at
// construction time; no test in this file drives them further.

internal sealed class StubVaultSession : IVaultSession
{
    public bool HasVault => true;

    public bool IsUnlocked { get; private set; } = true;

    public UnlockThrottle Throttle { get; } = new();

    public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

    public DateTimeOffset? LastActivityAt => null;

    public event EventHandler? StateChanged;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<VaultUnlockResult> UnlockAsync(string masterPassword, CancellationToken cancellationToken = default) =>
        Task.FromResult(VaultUnlockResult.Success);

    public TimeSpan UnlockWaitRemaining(DateTimeOffset now) => TimeSpan.Zero;

    public Task<bool> ChangeMasterPasswordAsync(
        string currentMasterPassword, string newMasterPassword, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public void Lock()
    {
        IsUnlocked = false;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Touch(DateTimeOffset? now = null)
    {
    }

    public bool CheckAutoLock(DateTimeOffset now) => false;

    public void NotifyBackgrounded(DateTimeOffset now)
    {
    }

    public bool CheckForegrounded(DateTimeOffset now) => false;

    public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext) => throw new NotSupportedException();

    public byte[] DecryptPayload(ReadOnlySpan<byte> blob) => throw new NotSupportedException();
}

internal sealed class StubVaultRepository : IPasswordVaultRepository
{
    public Task<PasswordVaultMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<PasswordVaultMetaRecord?>(null);

    public Task SaveMetaAsync(PasswordVaultMetaRecord meta, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<PasswordEntryRecord>>([]);

    public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesByTypeAsync(
        string entryType, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<PasswordEntryRecord>>([]);

    public Task<PasswordEntryRecord?> GetEntryAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult<PasswordEntryRecord?>(null);

    public Task SaveEntryAsync(PasswordEntryRecord entry, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task SoftDeleteEntryAsync(Guid id, DateTimeOffset deletedAt, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

internal sealed class StubSshConnectionService : ISshConnectionService
{
    public Task<SshSessionOutcome> ConnectAsync(
        Guid entryId, int columns, int rows, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<SshSessionOutcome> AcceptTrustAndConnectAsync(
        SshHostKeyChallenge challenge, int columns, int rows, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

internal sealed class StubCalendarService : IDiaryCalendarService
{
    public DateOnly CurrentDate => DateOnly.FromDateTime(DateTime.Today);

    public Task<IReadOnlySet<DateOnly>> GetDatesWithEntriesAsync(
        int year, int month, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<DateOnly>>(new HashSet<DateOnly>());
}

internal sealed class StubExportFileService : IExportFileService
{
    public Task<string?> SaveTextFileAsync(
        string fileName, string content, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(fileName);
}

internal sealed class StubAppVersionService : IAppVersionService
{
    public string DisplayVersion => "1.0.0";
}

internal sealed class StubExternalLinkService : IExternalLinkService
{
    public Task<bool> OpenUrlAsync(string url, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public Task<bool> ComposeEmailAsync(string to, string subject, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);
}

internal sealed class StubSoftKeyboardService : ISoftKeyboardService
{
    public bool CanShowKeyboard => false;

    public void HideKeyboard()
    {
    }

    public void ShowKeyboard()
    {
    }
}

internal sealed class StubScreenProtectionService : IScreenProtectionService
{
    public void SetProtected(bool isProtected)
    {
    }
}
