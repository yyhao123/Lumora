using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Directories + AI access actual-render checks (mockup
/// shi-guang-mu-lu-yu-aiquan-xian-xiao-guo-tu): mobile 目录 surface
/// lists 我的目录 with counts and AI badges (life diary off, granted
/// knowledge directories named with their level); the desktop pairing
/// surface shows the master switch, client, four-level grants and
/// disclosure. Screenshots land in SHIGUANG_SCREENSHOT_DIR when set.
/// Headless limits: no keyboard, no WebView body — this surface has
/// neither, so the render is the real layout.
/// </summary>
public sealed class DirectoryRenderTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void MobileDirectories_AndDesktopPairing_RenderWithBadges()
    {
        Session.Dispatch((Func<Task>)(async () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "shiguang-dir-render-" + Guid.NewGuid().ToString("N")));
            try
            {
                var options = new StorageOptions(Path.Combine(dir.FullName, "shiguang.db"));
                var entries = new SqliteDiaryRepository(options);
                var directories = new SqliteDirectoryRepository(options, entries);
                var aiStore = new SqliteAiAccessStore(options);

                var tech = await directories.CreateAsync(
                    "技术方案", DirectoryKind.Knowledge, "和 Codex 讨论方案，结论存这里",
                    "code", "teal");
                Assert.Equal("code", (await directories.GetAsync(tech.Id))!.Icon);
                Assert.Equal("teal", (await directories.GetAsync(tech.Id))!.Color);
                var work = await directories.CreateAsync("工作笔记", DirectoryKind.Knowledge);
                var reading = await directories.CreateAsync("读书摘录", DirectoryKind.Knowledge);
                var client = new AiClientRecord
                {
                    DisplayName = "Codex",
                    ProviderName = "OpenAI",
                    TokenHash = AiToken.Hash(AiToken.Mint()),
                    TokenPrefix = "sgmcp_render…",
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(180),
                };
                await aiStore.SaveClientAsync(client);
                await SeedEntry(entries, DirectoryDefaults.LifeDiaryId, "今天去江边走了走");
                await SeedEntry(entries, tech.Id, "STM32 USB Bulk 通信方案与性能优化",
                    source: EntrySources.ForAiClient(client.Id),
                    content: "USB Bulk 传输的吞吐、延迟与稳定性优化记录。",
                    date: new DateOnly(2026, 12, 25));
                await SeedEntry(entries, work.Id, "周会记录");
                await SeedEntry(entries, reading.Id, "《置身事内》摘录");
                await aiStore.SetMasterEnabledAsync(true);
                await aiStore.SetPermissionAsync(tech.Id, client.Id, AiPermissionLevel.ReadWrite);
                await aiStore.SetPermissionAsync(work.Id, client.Id, AiPermissionLevel.Read);
                await aiStore.SetPermissionAsync(reading.Id, client.Id, AiPermissionLevel.WriteOnly);

                // Mobile 目录 surface.
                var mobileVm = new DirectoriesViewModel(directories, aiStore, dir.FullName);
                await mobileVm.LoadAsync();
                Assert.Equal(4, mobileVm.Directories.Count);
                Assert.Contains(mobileVm.Directories,
                    row => row.Name == "生活日记" && row.BadgeText.Contains("关"));
                Assert.Contains(mobileVm.Directories,
                    row => row.Name == "技术方案" && row.BadgeText.Contains("Codex")
                        && row.BadgeText.Contains("读写"));
                // Semantic badge kinds (mockup screen 1).
                Assert.Equal(DirectoryBadgeKind.Off,
                    mobileVm.Directories.Single(r => r.Name == "生活日记").BadgeKind);
                Assert.Equal(DirectoryBadgeKind.ReadWrite,
                    mobileVm.Directories.Single(r => r.Name == "技术方案").BadgeKind);
                Assert.Equal(DirectoryBadgeKind.Read,
                    mobileVm.Directories.Single(r => r.Name == "工作笔记").BadgeKind);
                Assert.Equal(DirectoryBadgeKind.WriteOnly,
                    mobileVm.Directories.Single(r => r.Name == "读书摘录").BadgeKind);

                var mobileWindow = new Window
                {
                    Width = 390,
                    Height = 844,
                    Content = new ScrollViewer
                    {
                        Content = new DirectoriesView
                        {
                            DataContext = mobileVm,
                            Margin = new Avalonia.Thickness(12, 10, 12, 24),
                        },
                    },
                };
                mobileWindow.Show();
                PumpDispatcher(500);
                var mobileTexts = Texts(mobileWindow);
                Assert.Contains(mobileTexts, text => text.Contains("我的目录"));
                Assert.Contains(mobileTexts, text => text.Contains("技术方案"));
                Shot(mobileWindow, "mobile-directories-390x844.png");

                // Entries page header carries 编辑 / AI权限 entries.
                await mobileVm.SelectDirectoryAsync(tech.Id);
                var longTitleRow = mobileVm.Entries.Single(
                    row => row.Title.Contains("STM32"));
                Assert.Equal("Codex 写入", longTitleRow.SourceBadge);
                // Summary hydrates per-row after the metadata list lands.
                for (var i = 0; i < 60 && longTitleRow.Summary.Length == 0; i++)
                {
                    PumpDispatcher(50);
                }

                Assert.Contains("USB Bulk", longTitleRow.Summary);
                Assert.True(mobileVm.ShowFewEntriesHint);
                PumpDispatcher(400);
                var badgeBlock = mobileWindow.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .First(block => block.Text == "Codex 写入");
                var titleBlock = mobileWindow.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .First(block => (block.Text ?? string.Empty).Contains("STM32"));
                var moveButton = mobileWindow.GetVisualDescendants()
                    .OfType<Button>()
                    .First(button => (button.Content as string) == "移动到…");
                var badgeRect = RectOf(badgeBlock, mobileWindow);
                var titleRect = RectOf(titleBlock, mobileWindow);
                var moveRect = RectOf(moveButton, mobileWindow);
                // Badge sits on its own row above the title, fully inside
                // the window, and never overlaps the move capsule.
                Assert.True(badgeRect.Right <= 390, $"badge clipped: {badgeRect}");
                Assert.True(badgeRect.Bottom <= titleRect.Top + 1,
                    $"badge not on own row: badge={badgeRect} title={titleRect}");
                Assert.False(badgeRect.Intersects(moveRect),
                    $"badge overlaps move: badge={badgeRect} move={moveRect}");
                // Back button: 44x44 hit zone (drawn chevron, not text).
                var entriesBack = mobileWindow.GetVisualDescendants()
                    .OfType<Button>().Single(b => b.Name == "EntriesBackButton");
                var entriesBackRect = RectOf(entriesBack, mobileWindow);
                Assert.True(entriesBackRect.Width >= 44 && entriesBackRect.Height >= 44,
                    $"entries back hit zone too small: {entriesBackRect}");
                Shot(mobileWindow, "mobile-entries-390x844.png");

                // Editor page (mockup screen 2): icon/colour pickers.
                mobileVm.EditSelectedDirectoryCommand.Execute(null);
                Assert.True(mobileVm.IsEditorPage);
                Assert.Equal("code", mobileVm.EditorIcon);
                Assert.Equal("teal", mobileVm.EditorColor);
                Assert.Equal(6, mobileVm.EditorIconOptions.Count);
                Assert.Equal(6, mobileVm.EditorColorOptions.Count);
                PumpDispatcher(400);
                var editorBack = mobileWindow.GetVisualDescendants()
                    .OfType<Button>().Single(b => b.Name == "EditorBackButton");
                var editorBackRect = RectOf(editorBack, mobileWindow);
                Assert.True(editorBackRect.Width >= 44 && editorBackRect.Height >= 44,
                    $"editor back hit zone too small: {editorBackRect}");
                Shot(mobileWindow, "mobile-editor-390x844.png");

                // Directory-centred AI permission page (screen 3).
                await mobileVm.OpenEditorAiPermissionCommand.ExecuteAsync(null);
                Assert.True(mobileVm.IsAiPermissionOpen);
                Assert.Equal(2, mobileVm.ClientGrants.Count);
                Assert.True(mobileVm.ClientGrants[0].IsBuiltin);
                Assert.True(mobileVm.ClientGrants
                    .Single(g => !g.IsBuiltin).IsReadWrite);
                PumpDispatcher(400);
                var aiTexts = Texts(mobileWindow);
                Assert.Contains(aiTexts, text => text.Contains("时光AI"));
                Assert.Contains(aiTexts, text => text.Contains("模型服务商"));
                var aiBack = mobileWindow.GetVisualDescendants()
                    .OfType<Button>().Single(b => b.Name == "AiPermissionBackButton");
                var aiBackRect = RectOf(aiBack, mobileWindow);
                Assert.True(aiBackRect.Width >= 44 && aiBackRect.Height >= 44,
                    $"ai permission back hit zone too small: {aiBackRect}");
                // Title stays centred in the window (44,*,44 header).
                var aiTitle = mobileWindow.GetVisualDescendants()
                    .OfType<TextBlock>().Single(b => b.Name == "AiPermissionTitle");
                var aiTitleRect = RectOf(aiTitle, mobileWindow);
                Assert.True(Math.Abs(aiTitleRect.Center.X - 195) <= 2,
                    $"ai permission title off-centre: {aiTitleRect}");
                Shot(mobileWindow, "mobile-ai-permission-390x844.png");
                mobileVm.BackFromAiPermissionCommand.Execute(null);
                mobileVm.CloseEditorCommand.Execute(null);

                // Life-diary second confirmation is a centred dialog.
                var life = mobileVm.Directories.Single(r => r.Name == "生活日记");
                await mobileVm.SelectDirectoryAsync(life.Id);
                await mobileVm.OpenSelectedAiPermissionCommand.ExecuteAsync(null);
                mobileVm.ClientGrants[0].SetReadCommand.Execute(null);
                Assert.True(mobileVm.IsConfirmOpen);
                PumpDispatcher(400);
                Shot(mobileWindow, "mobile-life-confirm-390x844.png");
                mobileVm.ConfirmNoCommand.Execute(null);
                Assert.False(mobileVm.IsConfirmOpen);
                // Refused grant stays off.
                Assert.True(mobileVm.ClientGrants[0].IsOff);
                mobileWindow.Close();

                // Empty state: only the life diary, no paired client.
                var emptyDir = Directory.CreateDirectory(Path.Combine(
                    Path.GetTempPath(), "shiguang-dir-empty-" + Guid.NewGuid().ToString("N")));
                try
                {
                    var emptyOptions = new StorageOptions(
                        Path.Combine(emptyDir.FullName, "shiguang.db"));
                    var emptyEntries = new SqliteDiaryRepository(emptyOptions);
                    var emptyVm = new DirectoriesViewModel(
                        new SqliteDirectoryRepository(emptyOptions, emptyEntries),
                        new SqliteAiAccessStore(emptyOptions),
                        emptyDir.FullName);
                    await emptyVm.LoadAsync();
                    Assert.True(emptyVm.HasOnlyLifeDiary);
                    Assert.True(emptyVm.HasNoClients);
                    var emptyWindow = new Window
                    {
                        Width = 390,
                        Height = 844,
                        Content = new ScrollViewer
                        {
                            Content = new DirectoriesView
                            {
                                DataContext = emptyVm,
                                Margin = new Avalonia.Thickness(12, 10, 12, 24),
                            },
                        },
                    };
                    emptyWindow.Show();
                    PumpDispatcher(400);
                    Shot(emptyWindow, "mobile-empty-390x844.png");
                    var emptyLife = emptyVm.Directories.Single();
                    await emptyVm.SelectDirectoryAsync(emptyLife.Id);
                    await emptyVm.OpenSelectedAiPermissionCommand.ExecuteAsync(null);
                    Assert.Single(emptyVm.ClientGrants);
                    Assert.True(emptyVm.ClientGrants[0].IsBuiltin);
                    PumpDispatcher(400);
                    Shot(emptyWindow, "mobile-ai-noclient-390x844.png");
                    emptyWindow.Close();
                }
                finally
                {
                    try
                    {
                        Directory.Delete(emptyDir.FullName, recursive: true);
                    }
                    catch (Exception)
                    {
                        // Temp cleanup best effort.
                    }
                }

                // Desktop settings AI surface, slimmed (batch 1):
                // master switch + guidance + pairing/token + audit.
                // No directory tree, no per-directory grant form —
                // grants live in the diary workspace inspector.
                var desktopVm = new DirectoriesViewModel(directories, aiStore, dir.FullName)
                {
                    ShowPairing = true,
                };
                await desktopVm.LoadAsync();
                Assert.True(desktopVm.MasterEnabled);
                Assert.Equal(2, desktopVm.Clients.Count);

                var desktopWindow = new Window
                {
                    Width = 980,
                    Height = 900,
                    Content = new ScrollViewer
                    {
                        Content = new DesktopAiSettingsView
                        {
                            DataContext = desktopVm,
                            Margin = new Avalonia.Thickness(24),
                        },
                    },
                };
                desktopWindow.Show();
                PumpDispatcher(500);
                var desktopTexts = Texts(desktopWindow);
                Assert.Contains(desktopTexts, text => text.Contains("允许外部 AI 接入"));
                Assert.Contains(desktopTexts, text => text.Contains("右侧 AI 权限栏"));
                Assert.Contains(desktopTexts, text => text.Contains("Codex"));
                // Grant form is gone: no directory names, no levels.
                Assert.DoesNotContain(desktopTexts, text => text.Contains("技术方案"));
                Assert.DoesNotContain(desktopTexts, text => text == "只写");
                Shot(desktopWindow, "desktop-ai-access-980x900.png");
                desktopWindow.Close();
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

    private static async Task SeedEntry(
        SqliteDiaryRepository entries, Guid directoryId, string title,
        string? source = null, string? content = null, DateOnly? date = null)
    {
        await entries.SaveAsync(new DiaryEntry
        {
            Title = title,
            Content = content ?? title + "的正文。",
            EditorMode = EntryEditorMode.Markdown,
            DiaryDate = date ?? DateOnly.FromDateTime(DateTime.Now),
            DirectoryId = directoryId,
            Source = source ?? EntrySources.User,
        });
    }

    private static Avalonia.Rect RectOf(Control control, Window window)
    {
        var origin = control.TranslatePoint(new Avalonia.Point(0, 0), window)
            ?? new Avalonia.Point(0, 0);
        return new Avalonia.Rect(origin, control.Bounds.Size);
    }

    [HostedFact]
    public void NestedDirectories_MobileTreeBreadcrumbAndMovePicker_Render()
    {
        Session.Dispatch((Func<Task>)(async () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "shiguang-dir-nested-" + Guid.NewGuid().ToString("N")));
            try
            {
                var options = new StorageOptions(Path.Combine(dir.FullName, "shiguang.db"));
                var entries = new SqliteDiaryRepository(options);
                var directories = new SqliteDirectoryRepository(options, entries);
                var aiStore = new SqliteAiAccessStore(options);

                var docs = await directories.CreateAsync(
                    "文档", DirectoryKind.Knowledge, null, "folder", "blue");
                var stm = await directories.CreateAsync(
                    "STM32", DirectoryKind.Knowledge, null, "folder", "blue", docs.Id);
                var usb = await directories.CreateAsync(
                    "USB", DirectoryKind.Knowledge, null, "folder", "blue", stm.Id);
                var comm = await directories.CreateAsync(
                    "通信协议", DirectoryKind.Knowledge, null, "folder", "blue", docs.Id);
                var tech = await directories.CreateAsync(
                    "技术方案", DirectoryKind.Knowledge, null, "code", "teal");
                var client = new AiClientRecord
                {
                    DisplayName = "Codex",
                    ProviderName = "OpenAI",
                    TokenHash = AiToken.Hash(AiToken.Mint()),
                    TokenPrefix = "sgmcp_nested…",
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(180),
                };
                await aiStore.SaveClientAsync(client);
                await aiStore.SetMasterEnabledAsync(true);
                await aiStore.SetPermissionAsync(docs.Id, client.Id, AiPermissionLevel.ReadWrite);
                await SeedEntry(entries, docs.Id, "文档总览");
                await SeedEntry(entries, stm.Id, "STM32 USB Bulk 通信方案与性能优化",
                    source: EntrySources.ForAiClient(client.Id),
                    content: "USB Bulk 传输的吞吐、延迟与稳定性优化记录。",
                    date: new DateOnly(2026, 12, 25));
                await SeedEntry(entries, stm.Id, "USB 描述符与枚举流程笔记",
                    content: "设备描述符、配置描述符与主机枚举时序整理。",
                    date: new DateOnly(2026, 12, 20));
                await SeedEntry(entries, usb.Id, "端点配置一");
                await SeedEntry(entries, usb.Id, "端点配置二");
                await SeedEntry(entries, comm.Id, "I2C 时序");

                var vm = new DirectoriesViewModel(directories, aiStore, dir.FullName);
                await vm.LoadAsync();

                // Tree: level 2 visible by default, level 3 folded.
                Assert.Equal(6, vm.Directories.Count);
                Assert.Equal(
                    ["生活日记", "文档", "STM32", "通信协议", "技术方案"],
                    vm.VisibleDirectories.Select(r => r.Name).ToArray());
                // Badges only on the top level; counts include children.
                var docsRow = vm.Directories.Single(r => r.Name == "文档");
                Assert.True(docsRow.ShowBadge);
                Assert.Contains("Codex", docsRow.BadgeText);
                Assert.Equal("共 6 篇", docsRow.CountText);
                var stmRow = vm.Directories.Single(r => r.Name == "STM32");
                Assert.False(stmRow.ShowBadge);
                Assert.Equal(DirectoryBadgeKind.None, stmRow.BadgeKind);
                Assert.Equal(2, stmRow.Depth);
                Assert.Equal("4 篇", stmRow.CountText);
                Assert.False(vm.Directories.Single(r => r.Name == "生活日记")
                    .ShowExpandArrow);
                // Desktop grant rows list top-level directories only.
                Assert.Equal(3, vm.Permissions.Count);

                var window = new Window
                {
                    Width = 390,
                    Height = 844,
                    Content = new DirectoriesView
                    {
                        DataContext = vm,
                        Margin = new Avalonia.Thickness(12, 10, 12, 24),
                    },
                };
                window.Show();
                PumpDispatcher(500);
                Shot(window, "actual-mobile-tree.png");

                // Chevron fix A: every visible expand arrow is an
                // independent >=44x44 hit zone that does not overlap
                // the row (enter-directory) button, and tiles align
                // whether or not the row has children.
                var arrowButtons = window.GetVisualDescendants()
                    .OfType<Button>()
                    .Where(b => b.Classes.Contains("tree-arrow") && b.IsVisible)
                    .ToList();
                Assert.Equal(2, arrowButtons.Count); // 文档 + STM32
                foreach (var arrow in arrowButtons)
                {
                    Assert.True(arrow.Bounds.Width >= 44,
                        $"arrow width {arrow.Bounds.Width}");
                    Assert.True(arrow.Bounds.Height >= 44,
                        $"arrow height {arrow.Bounds.Height}");
                    var rowButton = window.GetVisualDescendants()
                        .OfType<Button>()
                        .Single(b => b.Classes.Contains("dir-row")
                            && ReferenceEquals(b.DataContext, arrow.DataContext));
                    var arrowRight = arrow.TranslatePoint(
                        new Point(arrow.Bounds.Width, 0), window)!.Value.X;
                    var rowLeft = rowButton.TranslatePoint(
                        new Point(0, 0), window)!.Value.X;
                    Assert.True(arrowRight <= rowLeft + 0.5,
                        $"arrow right {arrowRight} overlaps row left {rowLeft}");
                }
                double TileLeft(string name) => window.GetVisualDescendants()
                    .OfType<Button>()
                    .Where(b => b.Classes.Contains("dir-row")
                        && b.DataContext is DirectoryRowViewModel row
                        && row.Name == name)
                    .SelectMany(b => b.GetVisualDescendants().OfType<Border>())
                    .Where(border => border.Bounds.Width == 42)
                    .Select(border => border.TranslatePoint(
                        new Point(0, 0), window)!.Value.X)
                    .Single();
                Assert.Equal(TileLeft("生活日记"), TileLeft("文档"), 0.5);

                // Tapping the chevron only folds/unfolds, never enters
                // the directory; tapping the row enters it.
                docsRow.ToggleCommand.Execute(null);
                Assert.False(vm.IsEntriesPage);
                Assert.DoesNotContain(vm.VisibleDirectories,
                    r => r.Name == "STM32");
                docsRow.ToggleCommand.Execute(null);
                Assert.False(vm.IsEntriesPage);
                Assert.Contains(vm.VisibleDirectories, r => r.Name == "STM32");
                PumpDispatcher(300);

                // Expanding STM32 reveals USB (level 3).
                stmRow.ToggleCommand.Execute(null);
                Assert.Contains(vm.VisibleDirectories, r => r.Name == "USB");
                PumpDispatcher(300);

                // Entries page of a child: breadcrumb, inheritance bar,
                // direct entries only, child hint at the bottom.
                await vm.SelectDirectoryAsync(stm.Id);
                Assert.True(vm.ShowBreadcrumb);
                Assert.Equal(
                    ["目录", "文档", "STM32"],
                    vm.BreadcrumbItems.Select(b => b.Name).ToArray());
                Assert.True(vm.ShowInheritBar);
                Assert.True(vm.InheritBarHasGrant);
                Assert.Contains("继承自「文档」", vm.InheritBarText);
                Assert.Contains("Codex", vm.InheritBarText);
                Assert.Equal(2, vm.Entries.Count);
                var hint = Assert.Single(vm.ChildHints);
                Assert.Contains("USB", hint.HintText);
                Assert.Contains("2 篇", hint.HintText);
                PumpDispatcher(500);
                var entryTexts = Texts(window);
                Assert.Contains(entryTexts, t => t.Contains("AI 权限继承自"));
                Assert.Contains(entryTexts, t => t.Contains("子目录「USB」里还有 2 篇"));
                Shot(window, "actual-mobile-entries.png");

                // Entry move picker: current greyed, level 3 and life
                // diary selectable, selection drives the confirm label.
                vm.Entries[0].MoveCommand.Execute(null);
                Assert.True(vm.IsMoveOpen);
                var current = vm.MoveTargets.Single(t => t.Name == "STM32");
                Assert.True(current.IsCurrent);
                Assert.True(current.IsDisabled);
                Assert.False(vm.MoveTargets.Single(t => t.Name == "USB").IsDisabled);
                Assert.False(vm.MoveTargets.Single(t => t.Name == "生活日记").IsDisabled);
                Assert.False(vm.CanConfirmMove);
                vm.MoveTargets.Single(t => t.Name == "通信协议")
                    .SelectCommand.Execute(null);
                Assert.True(vm.CanConfirmMove);
                Assert.Contains("通信协议", vm.MoveConfirmText);
                PumpDispatcher(400);
                Shot(window, "actual-mobile-move-picker.png");

                // Moving the entry into the life diary warns first.
                vm.MoveTargets.Single(t => t.Name == "生活日记")
                    .SelectCommand.Execute(null);
                await vm.ConfirmMoveCommand.ExecuteAsync(null);
                Assert.True(vm.IsConfirmOpen);
                Assert.Contains("会计入日记统计", vm.ConfirmText);
                vm.ConfirmNoCommand.Execute(null);
                vm.CancelMoveCommand.Execute(null);
                Assert.False(vm.IsMoveOpen);

                // Editor of a child: parent row, locked kind, inherited AI.
                vm.EditSelectedDirectoryCommand.Execute(null);
                Assert.True(vm.IsEditorPage);
                Assert.True(vm.EditorIsChild);
                Assert.True(vm.EditorKindLocked);
                Assert.Equal("文档", vm.EditorParentName);
                Assert.Contains("继承", vm.EditorAiStatusText);
                Assert.Contains("Codex", vm.EditorAiStatusText);
                Assert.Contains("上移到「文档」", vm.EditorDeleteNoteText);
                PumpDispatcher(400);
                Shot(window, "actual-mobile-edit-directory.png");
                vm.CloseEditorCommand.Execute(null);

                // AI page from a child lands on the root with a note.
                await vm.OpenSelectedAiPermissionCommand.ExecuteAsync(null);
                Assert.True(vm.IsAiPermissionOpen);
                Assert.Equal("文档", vm.AiDirectoryName);
                Assert.True(vm.ShowAiInheritedNote);
                Assert.Contains("STM32", vm.AiInheritedNoteText);
                vm.BackFromAiPermissionCommand.Execute(null);
                vm.BackToDirectoriesCommand.Execute(null);

                // Directory move picker grey-outs: self/subtree, life
                // diary as parent, current parent, depth overflow
                // (STM32 subtree is 2 high; 通信协议 is level 2).
                vm.Directories.Single(r => r.Name == "STM32")
                    .MenuCommand.Execute(null);
                Assert.True(vm.IsMenuOpen);
                Assert.True(vm.MenuCanNewChild);
                vm.MenuMoveCommand.Execute(null);
                Assert.True(vm.IsMoveOpen);
                Assert.True(vm.MoveTargets.Single(t => t.Name == "STM32").IsDisabled);
                Assert.True(vm.MoveTargets.Single(t => t.Name == "USB").IsDisabled);
                var lifeTarget = vm.MoveTargets.Single(t => t.Name == "生活日记");
                Assert.True(lifeTarget.IsDisabled);
                Assert.Contains("不能有子目录", lifeTarget.DisabledReason);
                Assert.True(vm.MoveTargets.Single(t => t.Name == "文档").IsCurrent);
                var commTarget = vm.MoveTargets.Single(t => t.Name == "通信协议");
                Assert.True(commTarget.IsDisabled);
                Assert.Contains("3 层", commTarget.DisabledReason);
                Assert.False(vm.MoveTargets.Single(t => t.Name == "技术方案").IsDisabled);
                vm.CancelMoveCommand.Execute(null);

                // Cross-root directory move warns about the grant root;
                // same-root move (通信协议 under STM32 is depth-blocked,
                // so use USB under 通信协议) does not.
                vm.Directories.Single(r => r.Name == "通信协议")
                    .MenuCommand.Execute(null);
                vm.MenuMoveCommand.Execute(null);
                vm.MoveTargets.Single(t => t.Name == "技术方案")
                    .SelectCommand.Execute(null);
                await vm.ConfirmMoveCommand.ExecuteAsync(null);
                Assert.True(vm.IsConfirmOpen);
                Assert.Contains("按「技术方案」算", vm.ConfirmText);
                vm.ConfirmNoCommand.Execute(null);
                vm.CancelMoveCommand.Execute(null);

                vm.Directories.Single(r => r.Name == "USB")
                    .MenuCommand.Execute(null);
                Assert.False(vm.MenuCanNewChild);
                Assert.True(vm.MenuShowMaxDepthNote);
                vm.MenuMoveCommand.Execute(null);
                vm.MoveTargets.Single(t => t.Name == "通信协议")
                    .SelectCommand.Execute(null);
                await vm.ConfirmMoveCommand.ExecuteAsync(null);
                Assert.False(vm.IsConfirmOpen);
                Assert.False(vm.IsMoveOpen);
                var movedUsb = (await directories.GetAsync(usb.Id))!;
                Assert.Equal(comm.Id, movedUsb.ParentId);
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

    [Fact]
    public void ArchiveYear_SingleMonthCapsule_AndGridCells()
    {
        var single = new MobileArchiveYearViewModel(2026,
            [new MobileArchiveMonthViewModel(2026, 12, 1)]);
        Assert.True(single.IsSingleMonth);
        Assert.False(single.ShowGrid);
        Assert.Equal(1, single.TotalCount);
        Assert.Equal("12月 · 1篇", single.SingleMonth!.CapsuleText);

        var grid = new MobileArchiveYearViewModel(2025,
        [
            new MobileArchiveMonthViewModel(2025, 4, 2),
            new MobileArchiveMonthViewModel(2025, 5, 9),
            new MobileArchiveMonthViewModel(2025, 6, 9),
            new MobileArchiveMonthViewModel(2025, 7, 10),
            new MobileArchiveMonthViewModel(2025, 8, 5),
            new MobileArchiveMonthViewModel(2025, 9, 12),
            new MobileArchiveMonthViewModel(2025, 10, 6),
            new MobileArchiveMonthViewModel(2025, 11, 11),
            new MobileArchiveMonthViewModel(2025, 12, 11),
        ]);
        Assert.False(grid.IsSingleMonth);
        Assert.True(grid.ShowGrid);
        Assert.Equal(75, grid.TotalCount);
        Assert.Equal(12, grid.Cells.Count);
        Assert.Equal(Enumerable.Range(1, 12), grid.Cells.Select(c => c.Month));
        Assert.True(grid.Cells[0].IsEmpty);
        Assert.Equal("—", grid.Cells[0].CellCountText);
        Assert.Equal("12篇", grid.Cells[8].CellCountText);
    }

    private static List<string> Texts(Window window) => window
        .GetVisualDescendants().OfType<TextBlock>()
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
}
