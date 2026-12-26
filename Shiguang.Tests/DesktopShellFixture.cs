using FuX.Core.Aot.Localization;
using Shiguang.App.Navigation;
using Shiguang.App.Services;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// The desktop shell's object graph for the redesign structure
/// probes: the real <see cref="MainViewModel"/> assembled from the
/// project's existing in-memory fakes (the same ones the mobile
/// fixture uses), so the probes exercise the production wiring —
/// navigation items, entry grouping, filter chips — instead of a
/// hand-shaped stand-in.
/// </summary>
internal sealed class DesktopShellFixture
{
    public required MainViewModel Shell { get; init; }

    public required FakeDiaryRepository DiaryRepository { get; init; }

    public required FakeTagRepository TagRepository { get; init; }

    public required FakeAttachmentRepository AttachmentRepository { get; init; }

    public required FakeSearchService SearchService { get; init; }

    public required FakeSettingsService SettingsService { get; init; }

    public required FakeCategoryRepository CategoryRepository { get; init; }

    public required AppThemeService ThemeService { get; init; }

    /// <summary>The stub diary session shared by shell + sub view-models, as production DI wires it (C2).</summary>
    public required StubDiaryEncryptionSession EncryptionSession { get; init; }

    public required DiaryLockCoordinator LockCoordinator { get; init; }

    public required DiaryEncryptionViewModel DiaryEncryption { get; init; }

    /// <summary>The desktop vault view-model (Tools menu entry), on the same stub session as Servers.</summary>
    public required VaultViewModel Vault { get; init; }

    public required RecordingClipboardService ClipboardService { get; init; }

    /// <summary>The shared vault session behind Vault + Servers + Terminal.</summary>
    public required StubVaultSession VaultSession { get; init; }

    public required SshServersViewModel Servers { get; init; }

    public required SshTerminalViewModel Terminal { get; init; }

    public required ReaderShelfViewModel ReaderShelf { get; init; }

    public required ReaderSessionViewModel ReaderSession { get; init; }

    public required FakeReaderRepository ReaderRepository { get; init; }

    public static DesktopShellFixture Create(
        Action<StubDiaryEncryptionSession>? configureSession = null,
        Action<FakeCategoryRepository>? configureCategories = null,
        FakeSettingsService? settingsService = null,
        SyncCoordinator? syncCoordinator = null,
        AccountingViewModel? accounting = null,
        LocalReportViewModel? report = null,
        AiChatViewModel? aiChat = null,
        DirectoriesViewModel? directories = null,
        Shiguang.Core.Ssh.ISshConnectionService? sshConnectionService = null)
    {
        var diaryRepository = new FakeDiaryRepository();
        var tagRepository = new FakeTagRepository();
        var attachmentRepository = new FakeAttachmentRepository();
        var searchService = new FakeSearchService();
        var categoryRepository = new FakeCategoryRepository();
        configureCategories?.Invoke(categoryRepository);
        settingsService ??= new FakeSettingsService();
        var clipboardService = new RecordingClipboardService();

        var encryptionSession = new StubDiaryEncryptionSession();
        configureSession?.Invoke(encryptionSession);
        var lockCoordinator = new DiaryLockCoordinator();
        var diaryList = new DiaryListViewModel(diaryRepository, encryptionSession: encryptionSession);
        var themeService = new AppThemeService(settingsService);
        var diaryEditor = new DiaryEditorViewModel(
            diaryRepository,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            settingsService,
            categoryRepository,
            localizer: null,
            markdownRenderer: null,
            themeService: themeService,
            attachmentRepository: attachmentRepository,
            encryptionSession: encryptionSession,
            lockCoordinator: lockCoordinator,
            tagRepository: tagRepository);
        var diaryEncryption = new DiaryEncryptionViewModel(
            encryptionSession, new StubDiaryEncryptionService(encryptionSession),
            lockCoordinator: lockCoordinator, repository: diaryRepository);
        var bookLogin = new BookLoginViewModel(encryptionSession, repository: diaryRepository);

        var readerRepository = new FakeReaderRepository();
        var readerLibrary = new FakeReaderLibrary();
        var session = new ReaderSessionViewModel(
            readerRepository,
            readerLibrary,
            settingsService,
            new FakeBrightnessService(),
            new FakeKeepScreenOnService(),
            new FakeImmersiveService());
        var shelf = new ReaderShelfViewModel(readerRepository, readerLibrary, new FakeFilePickerService());

        var vaultSession = new StubVaultSession();
        var vault = new VaultViewModel(vaultSession, new StubVaultRepository(), clipboardService);
        var servers = new SshServersViewModel(vaultSession, new StubVaultRepository(), new FakeFilePickerService());
        var terminal = new SshTerminalViewModel(
            sshConnectionService ?? new StubSshConnectionService(),
            vaultSession, new StubSoftKeyboardService());
        var shell = new MainViewModel(
            diaryList,
            diaryEditor,
            new CalendarPanelViewModel(new StubCalendarService()),
            new TagPanelViewModel(tagRepository),
            new ArchivePanelViewModel(new StubArchiveService()),
            new EditorStatusViewModel(),
            new CategoryPanelViewModel(categoryRepository, diaryRepository),
            new TimelinePanelViewModel(new FakeTimelineService()),
            new StatisticsPanelViewModel(new FakeStatisticsService()),
            diaryRepository,
            searchService,
            new NavigationService(),
            settingsService,
            new FakeFilePickerService(),
            new FakeTemplateService(),
            servers,
            terminal,
            new AboutViewModel(new StubAppVersionService(), new StubExternalLinkService(), clipboardService),
            shelf,
            session,
            LocalizationService.Instance,
            new FakeDocumentService(),
            markdownRenderer: null,
            themeService,
            encryptionSession: encryptionSession,
            diaryEncryption: diaryEncryption,
            lockCoordinator: lockCoordinator,
            bookLogin: bookLogin,
            syncCoordinator: syncCoordinator,
            vault: vault,
            accounting: accounting,
            report: report,
            aiChat: aiChat,
            reminders: new ReminderSettingsViewModel(
                settingsService, new Shiguang.Infrastructure.Platform.NoopNotificationService()),
            directories: directories);

        return new DesktopShellFixture
        {
            Shell = shell,
            DiaryRepository = diaryRepository,
            TagRepository = tagRepository,
            AttachmentRepository = attachmentRepository,
            SearchService = searchService,
            SettingsService = settingsService,
            CategoryRepository = categoryRepository,
            ThemeService = themeService,
            EncryptionSession = encryptionSession,
            LockCoordinator = lockCoordinator,
            DiaryEncryption = diaryEncryption,
            Vault = vault,
            ClipboardService = clipboardService,
            VaultSession = vaultSession,
            Servers = servers,
            Terminal = terminal,
            ReaderShelf = shelf,
            ReaderSession = session,
            ReaderRepository = readerRepository
        };
    }

    /// <summary>Seeds one live entry on the given date through the fake store.</summary>
    public DiaryEntry SeedEntry(DateOnly date, string title, bool pinned = false)
    {
        var now = DateTimeOffset.Now;
        var entry = new DiaryEntry
        {
            Title = title,
            Content = "<p>正文内容，用于列表摘要。</p>",
            DiaryDate = date,
            IsPinned = pinned,
            WordCount = 12,
            CreatedAt = now,
            UpdatedAt = now
        };
        DiaryRepository.Entries.Add(entry);
        return entry;
    }
}

internal sealed class StubArchiveService : IDiaryArchiveService
{
    public Task<IReadOnlyList<DiaryArchiveNode>> GetArchiveAsync(IReadOnlyList<DiaryEntry>? snapshot = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DiaryArchiveNode>>([]);
}
