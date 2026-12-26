using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Navigation;
using FuX.Core.Aot.Localization;
using Shiguang.App.Services;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Desktop batch 1, final two-column form (the three-column
/// workspace was rejected on device): 62px rail with 写今天 on
/// top, 320px list column with 列表/归档/时间线/目录 tabs (existing
/// mode-tab style), 「只看日记」 switch scoping list/archive/
/// timeline/calendar/counts, directory list + drilled-in detail
/// (permission card, direct entries) in the same column, editor
/// on the right labelling its directory. Real headless mouse
/// clicks drive the tab / directory row / entry / switch / life
/// diary paths — not command calls. Screenshots land in
/// SHIGUANG_SCREENSHOT_DIR when set. Headless limits: no real
/// window chrome hit-testing and no WebView2 body.
/// </summary>
public sealed class DesktopDirectoryWorkspaceTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void TwoColumn_DirectoryTab_DiaryOnlySwitch_RealClicks_Render()
    {
        Session.Dispatch((Func<Task>)(async () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "shiguang-desktop-dirs-" + Guid.NewGuid().ToString("N")));
            try
            {
                var options = new StorageOptions(Path.Combine(dir.FullName, "shiguang.db"));
                var entries = new SqliteDiaryRepository(options);
                var directories = new SqliteDirectoryRepository(options, entries);
                var aiStore = new SqliteAiAccessStore(options);
                var today = DateOnly.FromDateTime(DateTime.Now);

                var docs = await directories.CreateAsync(
                    "文档", DirectoryKind.Knowledge, null, "folder", "blue");
                var stm = await directories.CreateAsync(
                    "STM32", DirectoryKind.Knowledge, null, "folder", "blue", docs.Id);
                var usb = await directories.CreateAsync(
                    "USB", DirectoryKind.Knowledge, null, "folder", "blue", stm.Id);
                var travel = await directories.CreateAsync(
                    "旅行日记", DirectoryKind.Diary, null, "book", "amber");
                var codex = await SeedClient(aiStore, "Codex");
                var claude = await SeedClient(aiStore, "Claude Code");
                await aiStore.SetMasterEnabledAsync(true);
                await aiStore.SetPermissionAsync(
                    docs.Id, codex.Id, AiPermissionLevel.ReadWrite);
                await aiStore.SetPermissionAsync(
                    docs.Id, claude.Id, AiPermissionLevel.Read);

                await Seed(entries, docs.Id, "文档总览",
                    "技术文档都放这里，子目录按主题分。", today);
                var bulk = await Seed(entries, stm.Id,
                    "STM32 USB Bulk 通信方案与性能优化",
                    "USB Bulk 传输的吞吐、延迟与稳定性优化记录。", today,
                    EntrySources.ForAiClient(codex.Id));
                await Seed(entries, stm.Id, "USB 描述符与枚举流程笔记",
                    "设备描述符、配置描述符与主机枚举时序整理。", today);
                await Seed(entries, usb.Id, "端点配置一", "端点配置正文。", today);
                await Seed(entries, travel.Id, "大理三天", "洱海边骑行。", today);
                await Seed(entries, DirectoryDefaults.LifeDiaryId,
                    "今天去江边走了走", "江边散步。", today);
                await Seed(entries, DirectoryDefaults.LifeDiaryId,
                    "昨天把阳台收拾了", "阳台整理。", today.AddDays(-1));

                var directoriesVm = new DirectoriesViewModel(
                    directories, aiStore, dir.FullName);
                await directoriesVm.LoadAsync(); 
                var settings = new FakeSettingsService();
                var (shell, session) = CreateShell(
                    options, entries, directories, directoriesVm, settings);

                var view = new MainView { DataContext = shell };
                var window = new Window
                {
                    Content = view,
                    Width = 1280,
                    Height = 800,
                };
                window.Show(); 
                PumpUntil(() => shell.DiaryList.Entries.Count == 3,
                    "diary-only first list (life 2 + travel 1)");
                PumpDispatcher(600);

                // Two columns only: no tree / inspector / drawer panes.
                Assert.DoesNotContain(view.GetVisualDescendants().OfType<Border>(),
                    b => b.Name is "DirectoryTreePane" or "InspectorPane" or "InspectorDrawer");
                var entryPane = Pane(view, "EntryListPane");
                Assert.Equal(320, entryPane.Bounds.Width, 1);
                var editor = view.GetVisualDescendants()
                    .OfType<DiaryEditorView>().Single();
                Assert.True(editor.IsEffectivelyVisible);

                // 写今天 resident at the rail top, above the modules.
                var writeToday = Named<Button>(view, "WriteTodayRailButton");
                var diaryModule = Named<Button>(view, "ModuleDiaryButton");
                Assert.True(writeToday.IsEffectivelyVisible);
                Assert.True(
                    writeToday.TranslatePoint(new Point(0, 0), window)!.Value.Y
                    < diaryModule.TranslatePoint(new Point(0, 0), window)!.Value.Y);

                // Tabs: 列表/归档/时间线/目录 in order, existing
                // mode-tab style (no container, grey text; selected
                // dark rounded block) — asserted, not eyeballed.
                var tabs = view.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Classes.Contains("mode-tab")
                                && b.IsEffectivelyVisible)
                    .OrderBy(b => b.TranslatePoint(new Point(0, 0), window)!.Value.X)
                    .ToList();
                Assert.Equal(["列表", "归档", "时间线", "目录"],
                    tabs.Select(t => (string)t.Content!).ToArray());
                Assert.Contains("active", tabs[0].Classes);
                Assert.Equal(Colors.Transparent,
                    ((ISolidColorBrush)tabs[1].Background!).Color);
                Assert.NotEqual(Colors.Transparent,
                    ((ISolidColorBrush)tabs[0].Background!).Color);
                Assert.Equal(8, tabs[0].CornerRadius.TopLeft);

                // 只看日记 default on; counts are diary-kind only.
                var diaryOnlySwitch = Named<ToggleSwitch>(view, "DiaryOnlySwitch");
                Assert.True(shell.IsDiaryOnly);
                Assert.True(diaryOnlySwitch.IsChecked);
                Assert.Equal(3, shell.EntryGroups.Sum(g => g.Items.Count));
                Assert.Equal(3, shell.Statistics.TotalEntries);
                Assert.Equal(2, shell.Statistics.CurrentStreak);
                Assert.DoesNotContain(Texts(window), t => t.Contains("文档总览"));
                Shot(window, "desktop-list-1280x800.png");

                // Header positions in list mode; directory tab must
                // keep them fixed (no collapse/jump).
                double HeaderY(Control c) =>
                    c.TranslatePoint(new Point(0, 0), window)!.Value.Y;
                var headerY = HeaderY(Named<StackPanel>(view, "ListColumnHeader"));
                var filterY = HeaderY(Named<Grid>(view, "FilterRow"));
                var calendarY = HeaderY(Named<Border>(view, "CalendarStrip"));
                var tabsY = HeaderY(Named<Button>(view, "DirectoriesTabButton"));

                // --- Real click: 目录 tab ---
                Click(window, Named<Button>(view, "DirectoriesTabButton"));
                PumpUntil(() => shell.IsDirectoriesMode
                                && directoriesVm.LifeDiaryRow is not null,
                    "directory tab");
                PumpDispatcher(500);
                Assert.True(Named<StackPanel>(view, "DirectoryListPage")
                    .IsEffectivelyVisible);
                var texts = Texts(window);
                Assert.Contains(texts, t => t == "生活日记");
                Assert.Contains(texts, t => t == "旅行日记");
                Assert.Contains(texts, t => t == "文档");
                // No group titles; header/search/filter/calendar stay
                // visible at the exact list-mode positions — only the
                // content below the tab row changes.
                Assert.DoesNotContain(texts, t => t == "日记目录");
                Assert.DoesNotContain(texts, t => t == "知识目录");
                Assert.True(Named<StackPanel>(view, "ListColumnHeader")
                    .IsEffectivelyVisible);
                Assert.True(Named<Grid>(view, "FilterRow")
                    .IsEffectivelyVisible);
                Assert.True(Named<Border>(view, "CalendarStrip")
                    .IsEffectivelyVisible);
                Assert.Equal(headerY,
                    HeaderY(Named<StackPanel>(view, "ListColumnHeader")), 1);
                Assert.Equal(filterY,
                    HeaderY(Named<Grid>(view, "FilterRow")), 1);
                Assert.Equal(calendarY,
                    HeaderY(Named<Border>(view, "CalendarStrip")), 1);
                Assert.Equal(tabsY,
                    HeaderY(Named<Button>(view, "DirectoriesTabButton")), 1);
                Assert.True(Named<TextBox>(view, "SearchTextBox")
                    .IsEffectivelyVisible);
                // One-line 46px rows, same density as entry rows.
                var docsRow = RowButton(view, "文档");
                Assert.Equal(46, docsRow.Bounds.Height, 1);
                Assert.Equal(46, RowButton(view, "生活日记").Bounds.Height, 1);
                // Multi-grant badge summarised and not clipped.
                var badge = view.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Text == "2个AI·读写" && t.IsEffectivelyVisible);
                Assert.Equal(Avalonia.Media.TextTrimming.None, badge.TextTrimming);
                Assert.True(badge.Bounds.Width >= badge.DesiredSize.Width - 1,
                    $"badge clipped: {badge.Bounds.Width} < {badge.DesiredSize.Width}");
                Assert.Contains(texts, t => t == "共 4 篇");
                Shot(window, "desktop-directories-1280x800.png");

                // --- Real click: 文档 row drills into the detail ---
                Click(window, RowButton(view, "文档"));
                PumpUntil(() => directoriesVm.IsEntriesOpen
                                && directoriesVm.Entries.Count == 1,
                    "docs detail");
                PumpDispatcher(600);
                Assert.True(Named<StackPanel>(view, "DirectoryDetailPage")
                    .IsEffectivelyVisible);
                Assert.Equal(["目录", "文档"],
                    directoriesVm.BreadcrumbItems.Select(b => b.Name).ToArray());
                Assert.Equal(3, directoriesVm.ClientGrants.Count);
                Assert.Contains(directoriesVm.ClientGrants, g => g.IsBuiltin);
                Assert.True(directoriesVm.ClientGrants
                    .Single(g => g.Name == "Codex").IsReadWrite);
                texts = Texts(window);
                Assert.Contains(texts, t => t.Contains("文档总览"));
                Assert.Contains(texts, t => t.Contains("在此目录新建"));
                Assert.Contains(texts, t => t.Contains("子目录「STM32」"));
                // Content first: child hint + entry above the
                // one-line permission summary; grant cards collapsed.
                var summary = Named<Button>(view, "PermissionSummaryButton");
                Assert.True(summary.IsEffectivelyVisible);
                Assert.Contains("Codex", directoriesVm.DesktopPermissionSummaryText);
                Assert.False(directoriesVm.IsDesktopPermissionExpanded);
                Assert.False(Named<StackPanel>(view, "PermissionExpanded")
                    .IsEffectivelyVisible);
                double Y(Control c) =>
                    c.TranslatePoint(new Point(0, 0), window)!.Value.Y;
                Assert.True(Y(EntryButton(view, "文档总览")) < Y(summary),
                    "entry must sit above permission summary");
                // Expand permission by real click, then collapse.
                summary.BringIntoView();
                PumpDispatcher(400);
                Click(window, summary);
                PumpUntil(() => directoriesVm.IsDesktopPermissionExpanded,
                    "permission expanded");
                PumpDispatcher(500);
                Assert.True(Named<StackPanel>(view, "PermissionExpanded")
                    .IsEffectivelyVisible);
                Assert.Contains(Texts(window), t => t.Contains("时光AI"));
                summary.BringIntoView();
                PumpDispatcher(400);
                Click(window, summary);
                PumpUntil(() => !directoriesVm.IsDesktopPermissionExpanded,
                    "permission collapsed");
                PumpDispatcher(400);
                Assert.True(editor.IsEffectivelyVisible);
                Assert.Equal(320, entryPane.Bounds.Width, 1);
                Shot(window, "desktop-detail-1280x800.png");

                // --- Real click: entry opens in the right editor ---
                var entryButton = EntryButton(view, "文档总览");
                entryButton.BringIntoView();
                PumpDispatcher(500);
                Click(window, EntryButton(view, "文档总览"));
                PumpUntil(() => shell.CurrentEntryDirectoryText == "文档",
                    "editor directory label");
                PumpDispatcher(500);
                Assert.True(Named<Border>(view, "EditorDirectoryBar")
                    .IsEffectivelyVisible);
                Assert.Equal("文档",
                    Named<TextBlock>(view, "EditorDirectoryText").Text);
                Assert.True(directoriesVm.IsEntriesOpen);

                // Breadcrumb root returns to the directory list.
                CrumbButton(view, "目录").BringIntoView();
                PumpDispatcher(400);
                Click(window, CrumbButton(view, "目录"));
                PumpUntil(() => !directoriesVm.IsEntriesOpen, "back to list");
                PumpDispatcher(400);

                // --- Real click: 生活日记 detail ---
                Click(window, RowButton(view, "生活日记"));
                PumpUntil(() => directoriesVm.IsEntriesOpen
                                && directoriesVm.SelectedIsLifeDiary,
                    "life diary detail");
                PumpDispatcher(600);
                Assert.False(Named<Button>(view, "EditDirectoryButton")
                    .IsEffectivelyVisible);
                texts = Texts(window);
                Assert.Contains(texts, t => t.Contains("今天去江边走了走"));
                Assert.Contains(texts, t => t.Contains("AI 权限"));
                Assert.True(Y(EntryButton(view, "今天去江边走了走"))
                    < Y(Named<Button>(view, "PermissionSummaryButton")),
                    "life diary entry above permission summary");
                var lifeSummary = Named<Button>(view, "PermissionSummaryButton");
                lifeSummary.BringIntoView();
                PumpDispatcher(400);
                Click(window, lifeSummary);
                PumpUntil(() => directoriesVm.IsDesktopPermissionExpanded,
                    "life diary permission expanded");
                PumpDispatcher(500);
                // Opening diary reading asks the second confirmation.
                // (时光AI's segment is disabled while unconfigured, so
                // the click lands on Codex's 只读 segment.)
                var readSeg = view.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Classes.Contains("seg")
                                && b.Content as string == "只读"
                                && b.IsEffectivelyVisible)
                    .OrderBy(b => b.TranslatePoint(new Point(0, 0), window)!.Value.Y)
                    .ElementAt(1);
                readSeg.BringIntoView();
                PumpDispatcher(400);
                Click(window, readSeg);
                PumpUntil(() => directoriesVm.IsConfirmOpen,
                    "life diary second confirmation");
                PumpDispatcher(400);
                Click(window, view.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Content as string == "取消"
                                 && b.IsEffectivelyVisible));
                PumpUntil(() => !directoriesVm.IsConfirmOpen, "confirm cancelled");
                Assert.All(directoriesVm.ClientGrants, g => Assert.True(g.IsOff));
                Shot(window, "desktop-life-diary-1280x800.png");

                // --- Real click: 列表 tab, then flip 只看日记 off ---
                Click(window, tabs[0]);
                PumpUntil(() => shell.IsEntryListMode, "back to list tab");
                PumpDispatcher(400);
                Click(window, diaryOnlySwitch);
                PumpUntil(() => !shell.IsDiaryOnly
                                && shell.DiaryList.Entries.Count == 7,
                    "knowledge mixed in");
                PumpDispatcher(600);
                Assert.Equal(7, shell.EntryGroups.Sum(g => g.Items.Count));
                Assert.Equal(7, shell.Statistics.TotalEntries);
                Assert.Equal(2, shell.Statistics.CurrentStreak);
                Assert.Equal(7, shell.Timeline.Days.Sum(d => d.Entries.Count));
                Assert.Equal(7, shell.Archive.Nodes.Sum(n => n.Count));
                texts = Texts(window);
                Assert.Contains(texts, t => t.Contains("文档总览"));
                Assert.Contains(shell.EntryGroups.SelectMany(g => g.Items),
                    i => i.HasDirectoryBadge && i.DirectoryBadgeText == "文档");
                Assert.Contains(shell.Timeline.Days.SelectMany(d => d.Entries),
                    e => e.HasDirectoryBadge);
                Assert.False(await settings.GetAsync(
                    SettingKeys.DesktopDiaryOnly, true));
                Shot(window, "desktop-mixed-1280x800.png");

                // Flip back on: diary-kind only again, streak intact.
                Click(window, diaryOnlySwitch);
                PumpUntil(() => shell.IsDiaryOnly
                                && shell.DiaryList.Entries.Count == 3,
                    "diary-only again");
                PumpDispatcher(500);
                Assert.Equal(3, shell.Statistics.TotalEntries);
                Assert.Equal(2, shell.Statistics.CurrentStreak);
                Assert.Equal(3, shell.Timeline.Days.Sum(d => d.Entries.Count));
                Assert.Equal(3, shell.Archive.Nodes.Sum(n => n.Count));

                // Search always spans all directories, labelled.
                shell.SearchKeyword = "文档总览";
                await shell.SearchCommand.ExecuteAsync(null);
                PumpDispatcher(400);
                var hit = Assert.Single(shell.SearchResults);
                Assert.Equal("文档", hit.DirectoryName);
                await shell.ClearSearchCommand.ExecuteAsync(null);
                PumpDispatcher(400);

                // --- Real click: 归档 tab keeps the Y/M/D tree ---
                Click(window, view.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Classes.Contains("mode-tab")
                                 && b.Content as string == "归档"));
                PumpUntil(() => shell.IsArchiveMode, "archive tab");
                PumpDispatcher(500);
                var archiveTree = Named<TreeView>(view, "ArchiveTree");
                Assert.True(archiveTree.IsEffectivelyVisible);
                var year = Assert.Single(shell.Archive.Nodes);
                Assert.Equal(DiaryArchiveNodeKind.Year, year.Kind);
                var month = Assert.Single(year.Children);
                Assert.Equal(DiaryArchiveNodeKind.Month, month.Kind);
                Assert.All(month.Children,
                    d => Assert.Equal(DiaryArchiveNodeKind.Day, d.Kind));
                Shot(window, "desktop-archive-1280x800.png");

                // Narrow 860: two columns still fit, editor keeps room.
                window.Width = 860;
                window.Height = 600;
                PumpDispatcher(600);
                Assert.Equal(320, entryPane.Bounds.Width, 1);
                Assert.True(editor.Bounds.Width >= 400,
                    $"editor squeezed: {editor.Bounds.Width}");
                Click(window, Named<Button>(view, "DirectoriesTabButton"));
                PumpUntil(() => shell.IsDirectoriesMode, "directories at 860");
                PumpDispatcher(500);
                Shot(window, "desktop-narrow-860x600.png");

                // Lock: directory data leaves memory; plain load
                // cannot bring it back, unlock reload can.
                session.HasEncryption = true;
                session.IsUnlocked = true;
                session.Lock();
                PumpDispatcher(600);
                Assert.True(directoriesVm.IsClearedForLock);
                Assert.Empty(directoriesVm.Directories);
                Assert.Empty(directoriesVm.DesktopKnowledgeDirectories);
                Assert.Null(directoriesVm.LifeDiaryRow);
                Assert.Empty(directoriesVm.ClientGrants);
                await directoriesVm.LoadAsync();
                Assert.Empty(directoriesVm.Directories);

                var lockedWindow = new Window
                {
                    Width = 860,
                    Height = 600,
                    Content = new ScrollViewer
                    {
                        Content = new DesktopAiSettingsView
                        {
                            DataContext = directoriesVm,
                            Margin = new Thickness(24),
                        },
                    },
                };
                lockedWindow.Show();
                PumpDispatcher(400);
                var lockedTexts = Texts(lockedWindow);
                Assert.Contains(lockedTexts, t => t.Contains("已锁定"));
                Assert.DoesNotContain(lockedTexts, t => t.Contains("文档"));
                Assert.DoesNotContain(lockedTexts, t => t.Contains("Codex"));
                lockedWindow.Close();

                await directoriesVm.UnlockReloadAsync();
                Assert.NotEmpty(directoriesVm.Directories);
                Assert.False(directoriesVm.IsClearedForLock);
                window.Close();
            }
            finally
            {
                try
                {
                    Directory.Delete(dir.FullName, recursive: true);
                }
                catch (Exception)
                {
                    // Temp cleanup best effort.
                }
            }
        }), CancellationToken.None).Unwrap().GetAwaiter().GetResult();
    }

    private static (MainViewModel Shell, StubDiaryEncryptionSession Session) CreateShell(
        StorageOptions options,
        SqliteDiaryRepository entries,
        SqliteDirectoryRepository directories,
        DirectoriesViewModel directoriesVm,
        FakeSettingsService settings)
    {
        var session = new StubDiaryEncryptionSession();
        var lockCoordinator = new DiaryLockCoordinator();
        var categoryRepository = new FakeCategoryRepository();
        var tagRepository = new SqliteDiaryTagRepository(options);
        var themeService = new AppThemeService(settings);
        var diaryList = new DiaryListViewModel(
            entries, encryptionSession: session, directoryRepository: directories);
        var diaryEditor = new DiaryEditorViewModel(
            entries,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            settings,
            categoryRepository,
            localizer: null,
            markdownRenderer: null,
            themeService: themeService,
            attachmentRepository: new FakeAttachmentRepository(),
            encryptionSession: session,
            lockCoordinator: lockCoordinator,
            tagRepository: tagRepository);
        var diaryEncryption = new DiaryEncryptionViewModel(
            session, new StubDiaryEncryptionService(session),
            lockCoordinator: lockCoordinator, repository: entries);
        var clipboard = new RecordingClipboardService();
        var vaultSession = new StubVaultSession();
        var readerRepository = new FakeReaderRepository();
        var readerSession = new ReaderSessionViewModel(
            readerRepository, new FakeReaderLibrary(), settings,
            new FakeBrightnessService(), new FakeKeepScreenOnService(),
            new FakeImmersiveService());
        var shell = new MainViewModel(
            diaryList,
            diaryEditor,
            new CalendarPanelViewModel(new DiaryCalendarService(entries)),
            new TagPanelViewModel(tagRepository),
            new ArchivePanelViewModel(new SqliteDiaryArchiveService(entries)),
            new EditorStatusViewModel(),
            new CategoryPanelViewModel(categoryRepository, entries),
            new TimelinePanelViewModel(new DiaryTimelineService(entries, tagRepository)),
            new StatisticsPanelViewModel(new DiaryStatisticsService(entries)),
            entries,
            new SqliteDiarySearchService(options, session),
            new NavigationService(),
            settings,
            new FakeFilePickerService(),
            new FakeTemplateService(),
            new SshServersViewModel(vaultSession, new StubVaultRepository(), new FakeFilePickerService()),
            new SshTerminalViewModel(new StubSshConnectionService(), vaultSession, new StubSoftKeyboardService()),
            new AboutViewModel(new StubAppVersionService(), new StubExternalLinkService(), clipboard),
            new ReaderShelfViewModel(readerRepository, new FakeReaderLibrary(), new FakeFilePickerService()),
            readerSession,
            LocalizationService.Instance,
            new FakeDocumentService(),
            markdownRenderer: null,
            themeService,
            encryptionSession: session,
            diaryEncryption: diaryEncryption,
            lockCoordinator: lockCoordinator,
            bookLogin: new BookLoginViewModel(session, repository: entries),
            vault: new VaultViewModel(vaultSession, new StubVaultRepository(), clipboard),
            reminders: new ReminderSettingsViewModel(
                settings, new Shiguang.Infrastructure.Platform.NoopNotificationService()),
            directories: directoriesVm);
        return (shell, session);
    }

    private static async Task<AiClientRecord> SeedClient(
        SqliteAiAccessStore aiStore, string name)
    {
        var client = new AiClientRecord
        {
            DisplayName = name,
            TokenHash = AiToken.Hash(AiToken.Mint()),
            TokenPrefix = "sgmcp_desktop…",
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(180),
        };
        await aiStore.SaveClientAsync(client);
        return client;
    }

    private static async Task<DiaryEntry> Seed(
        SqliteDiaryRepository entries, Guid directoryId, string title,
        string content, DateOnly date, string? source = null)
    {
        var entry = new DiaryEntry
        {
            Title = title,
            Content = content,
            EditorMode = EntryEditorMode.Markdown,
            DiaryDate = date,
            DirectoryId = directoryId,
            Source = source ?? EntrySources.User,
            WordCount = content.Length,
        };
        await entries.SaveAsync(entry);
        return entry;
    }

    /// <summary>Real headless mouse click at the control's centre.</summary>
    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2),
            window);
        Assert.NotNull(point);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static Button RowButton(MainView view, string name) => view
        .GetVisualDescendants().OfType<Button>()
        .Single(b => b.Classes.Contains("dir-main")
                     && b.IsEffectivelyVisible
                     && b.GetVisualDescendants().OfType<TextBlock>()
                         .Any(t => t.Text == name));

    private static Button EntryButton(MainView view, string title) => view
        .GetVisualDescendants().OfType<Button>()
        .Single(b => b.Classes.Contains("entry-open")
                     && b.IsEffectivelyVisible
                     && b.GetVisualDescendants().OfType<TextBlock>()
                         .Any(t => t.Text == title));

    private static Button CrumbButton(MainView view, string name) => view
        .GetVisualDescendants().OfType<Button>()
        .Single(b => b.Classes.Contains("dir-crumb")
                     && b.Content as string == name
                     && b.IsEffectivelyVisible);

    private static T Named<T>(Control root, string name) where T : Control => root
        .GetVisualDescendants().OfType<T>()
        .Single(c => c.Name == name);

    private static Border Pane(MainView view, string name) =>
        Named<Border>(view, name);

    private static List<string> Texts(Window window) => window
        .GetVisualDescendants().OfType<TextBlock>()
        .Where(block => block.IsEffectivelyVisible)
        .Select(block => block.Text ?? string.Empty)
        .ToList();

    private static void Shot(Window window, string fileName)
    {
        var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
        if (string.IsNullOrEmpty(shotDir))
        {
            return;
        }

        Directory.CreateDirectory(shotDir);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(shotDir, fileName));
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
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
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
