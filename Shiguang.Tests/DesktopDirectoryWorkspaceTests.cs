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
/// Desktop directory workspace (batch 1, mockup
/// shi-guang-zhuo-mian-mu-lu-yu-aiquan-xian-xiao-guo-tu): 228 tree /
/// ~320 entries / 308 inspector, browse vs edit states, narrow
/// drawer, directory search incl. subdirectories, lock cleanup and
/// the slimmed settings AI surface. Screenshots land in
/// SHIGUANG_SCREENSHOT_DIR when set. Headless limits: no real
/// window chrome hit-testing and no WebView2 body — layout and VM
/// state are the real thing, the editor paper body is not.
/// </summary>
public sealed class DesktopDirectoryWorkspaceTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void Workspace_BrowseEditNarrowSearchAndLock_Render()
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

                var docs = await directories.CreateAsync(
                    "文档", DirectoryKind.Knowledge, null, "folder", "blue");
                var stm = await directories.CreateAsync(
                    "STM32", DirectoryKind.Knowledge, null, "folder", "blue", docs.Id);
                var usb = await directories.CreateAsync(
                    "USB", DirectoryKind.Knowledge, null, "folder", "blue", stm.Id);
                var client = new AiClientRecord
                {
                    DisplayName = "Codex",
                    ProviderName = "OpenAI",
                    TokenHash = AiToken.Hash(AiToken.Mint()),
                    TokenPrefix = "sgmcp_desktop…",
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(180),
                };
                await aiStore.SaveClientAsync(client);
                await aiStore.SetMasterEnabledAsync(true);
                await aiStore.SetPermissionAsync(
                    docs.Id, client.Id, AiPermissionLevel.ReadWrite);

                var overview = await Seed(entries, docs.Id, "文档总览",
                    "技术文档都放这里，子目录按主题分。");
                var bulk = await Seed(entries, stm.Id,
                    "STM32 USB Bulk 通信方案与性能优化",
                    "USB Bulk 传输的吞吐、延迟与稳定性优化记录。",
                    EntrySources.ForAiClient(client.Id));
                await Seed(entries, stm.Id, "USB 描述符与枚举流程笔记",
                    "设备描述符、配置描述符与主机枚举时序整理。");
                await Seed(entries, usb.Id, "端点配置一", "端点配置正文。");
                await Seed(entries, DirectoryDefaults.LifeDiaryId,
                    "今天去江边走了走", "江边散步。");

                var directoriesVm = new DirectoriesViewModel(
                    directories, aiStore, dir.FullName);
                await directoriesVm.LoadAsync();

                var fixture = DesktopShellFixture.Create(
                    directories: directoriesVm);
                // Mirror the STM32 entry into the shell's fake store
                // (production shares one database) so entry-open
                // resolves through DiaryList.
                fixture.DiaryRepository.Entries.Add(new DiaryEntry
                {
                    Id = bulk.Id,
                    Title = bulk.Title,
                    Content = bulk.Content,
                    EditorMode = EntryEditorMode.Markdown,
                    DiaryDate = bulk.DiaryDate,
                    DirectoryId = stm.Id,
                    Source = bulk.Source,
                });
                var shell = fixture.Shell;

                var view = new MainView { DataContext = shell };
                var window = new Window
                {
                    Content = view,
                    Width = 1280,
                    Height = 800,
                };
                window.Show();
                PumpDispatcher(600);

                // Non-directory mode: tree + original list + editor.
                var treePane = Pane(view, "DirectoryTreePane");
                var entryPane = Pane(view, "EntryListPane");
                var editor = view.GetVisualDescendants()
                    .OfType<DiaryEditorView>().Single();
                Assert.True(treePane.IsEffectivelyVisible);
                Assert.Equal(228, treePane.Bounds.Width, 1);
                Assert.Equal(320, entryPane.Bounds.Width, 1);
                Assert.True(editor.IsEffectivelyVisible);
                Assert.False(shell.IsDirectoryWorkspace);
                var texts = Texts(window);
                Assert.Contains(texts, t => t.Contains("我的目录"));
                Assert.Contains(texts, t => t == "全部");
                Assert.Contains(texts, t => t.Contains("归档"));

                // Browse: select 文档 — three columns, editor hidden
                // (same instance, not unloaded), inspector as column.
                var docsRow = directoriesVm.VisibleDirectories
                    .Single(r => r.Name == "文档");
                await shell.SelectDirectoryWorkspaceCommand
                    .ExecuteAsync(docsRow);
                PumpDispatcher(600);
                Assert.True(shell.IsDirectoryBrowseState);
                Assert.True(directoriesVm.VisibleDirectories.Single(r => r.Name == "文档").IsSelected);
                Assert.False(editor.IsEffectivelyVisible);
                Assert.Same(editor, view.GetVisualDescendants()
                    .OfType<DiaryEditorView>().Single());
                var inspector = Pane(view, "InspectorPane");
                Assert.True(inspector.IsEffectivelyVisible);
                Assert.Equal(308, inspector.Bounds.Width, 1);
                Assert.True(entryPane.Bounds.Width >= 320);
                texts = Texts(window);
                Assert.Contains(texts, t => t.Contains("文档总览"));
                Assert.Contains(texts, t => t.Contains("在此目录新建"));
                Assert.Contains(texts, t => t.Contains("时光AI"));
                Assert.Contains(texts, t => t.Contains("未配置"));
                Assert.Contains(texts, t => t.Contains("Codex"));
                Assert.Contains(texts, t => t.Contains("AI 操作记录"));
                Assert.Equal(2, directoriesVm.ClientGrants.Count);
                Assert.True(directoriesVm.ClientGrants
                    .Single(g => g.Name == "Codex").IsReadWrite);
                Assert.True(directoriesVm.ClientGrants
                    .Single(g => g.IsBuiltin).IsBuiltinNotConfigured);
                Shot(window, "desktop-browse-1280x800.png");

                // Child directory: breadcrumb, direct entries only,
                // child hint, inheritance card in the inspector.
                var stmRow = directoriesVm.VisibleDirectories
                    .Single(r => r.Name == "STM32");
                await shell.SelectDirectoryWorkspaceCommand
                    .ExecuteAsync(stmRow);
                PumpDispatcher(800);
                Assert.Equal(
                    ["目录", "文档", "STM32"],
                    directoriesVm.BreadcrumbItems.Select(b => b.Name).ToArray());
                Assert.Equal(2, directoriesVm.Entries.Count);
                Assert.Contains(directoriesVm.ChildHints,
                    h => h.HintText.Contains("USB"));
                texts = Texts(window);
                Assert.Contains(texts, t => t.Contains("继承自「文档」"));
                Assert.Contains(texts, t => t.Contains("去顶层修改"));
                Assert.Contains(texts, t => t.Contains("Codex 写入"));

                // Directory search incl. subdirectories: title match
                // in USB from STM32, then clear restores direct list.
                directoriesVm.DirectorySearchKeyword = "端点配置";
                PumpUntil(() => directoriesVm.Entries.Count == 1,
                    "subdirectory title search");
                Assert.Equal("USB", directoriesVm.Entries[0].DirectoryName);
                await directoriesVm.ClearDirectorySearchCommand
                    .ExecuteAsync(null);
                PumpDispatcher(400);
                Assert.Equal(2, directoriesVm.Entries.Count);

                // Summary match (already-hydrated summary, no full
                // body decryption): 枚举时序 is only in the summary.
                PumpUntil(
                    () => directoriesVm.Entries.All(e => e.Summary.Length > 0),
                    "summary hydration");
                directoriesVm.DirectorySearchKeyword = "枚举时序";
                PumpUntil(() => directoriesVm.Entries.Count == 1,
                    "summary search");
                Assert.Contains("描述符", directoriesVm.Entries[0].Title);
                await directoriesVm.ClearDirectorySearchCommand
                    .ExecuteAsync(null);
                PumpDispatcher(400);
                Assert.Equal(2, directoriesVm.Entries.Count);

                // Edit state: click the Codex entry — editor back,
                // inspector closes, reopenable as its own column.
                var bulkRow = directoriesVm.Entries
                    .Single(e => e.EntryId == bulk.Id);
                bulkRow.OpenCommand.Execute(null);
                PumpUntil(() => shell.IsDirectoryEditing,
                    "entry open enters editing");
                PumpDispatcher(600);
                Assert.True(editor.IsEffectivelyVisible);
                Assert.False(shell.IsInspectorOpen);
                Assert.False(Pane(view, "InspectorPane").IsEffectivelyVisible);
                Assert.Equal(320, entryPane.Bounds.Width, 1);
                Shot(window, "desktop-edit-1280x800.png");

                shell.ToggleInspectorCommand.Execute(null);
                PumpDispatcher(400);
                Assert.True(shell.ShowInspectorColumn);
                Assert.True(Pane(view, "InspectorPane").IsEffectivelyVisible);
                Assert.True(editor.Bounds.Width >= 300,
                    $"editor squeezed: {editor.Bounds.Width}");

                // Narrow 860: inspector becomes a drawer over the
                // right edge; middle column keeps its floor.
                window.Width = 860;
                window.Height = 600;
                PumpDispatcher(600);
                Assert.True(shell.ShowInspectorDrawer);
                Assert.False(shell.ShowInspectorColumn);
                var drawer = Pane(view, "InspectorDrawer");
                Assert.True(drawer.IsEffectivelyVisible);
                Assert.Equal(308, drawer.Bounds.Width, 1);
                Assert.True(entryPane.Bounds.Width >= 320);
                Shot(window, "desktop-narrow-860x600.png");
                shell.CloseInspectorCommand.Execute(null);
                PumpDispatcher(300);
                Assert.False(drawer.IsEffectivelyVisible);

                // Archive entry exits to the existing archive mode.
                shell.OpenArchiveFromTreeCommand.Execute(null);
                PumpDispatcher(300);
                Assert.False(shell.IsDirectoryWorkspace);
                Assert.True(shell.IsArchiveMode);
                Assert.DoesNotContain(directoriesVm.VisibleDirectories,
                    r => r.IsSelected);

                // Lock: everything directory-shaped leaves memory;
                // plain LoadAsync cannot bring it back, unlock can.
                await shell.SelectDirectoryWorkspaceCommand
                    .ExecuteAsync(directoriesVm.VisibleDirectories
                        .Single(r => r.Name == "文档"));
                directoriesVm.EditorName = "草稿目录名";
                fixture.EncryptionSession.HasEncryption = true;
                fixture.EncryptionSession.IsUnlocked = true;
                fixture.EncryptionSession.Lock();
                PumpDispatcher(600);
                Assert.True(directoriesVm.IsClearedForLock);
                Assert.Empty(directoriesVm.Directories);
                Assert.Empty(directoriesVm.VisibleDirectories);
                Assert.Empty(directoriesVm.Entries);
                Assert.Empty(directoriesVm.Audit);
                Assert.Empty(directoriesVm.ClientGrants);
                Assert.Equal(string.Empty, directoriesVm.EditorName);
                Assert.Equal(string.Empty, directoriesVm.SelectedDirectoryName);
                Assert.Equal(string.Empty, directoriesVm.DirectorySearchKeyword);
                Assert.False(shell.IsDirectoryWorkspace);
                await directoriesVm.LoadAsync();
                Assert.Empty(directoriesVm.Directories);

                // Locked settings AI surface: note only, no names.
                var lockedWindow = new Window
                {
                    Width = 860,
                    Height = 600,
                    Content = new ScrollViewer
                    {
                        Content = new DesktopAiSettingsView
                        {
                            DataContext = directoriesVm,
                            Margin = new Avalonia.Thickness(24),
                        },
                    },
                };
                lockedWindow.Show();
                PumpDispatcher(400);
                var lockedTexts = Texts(lockedWindow);
                Assert.Contains(lockedTexts, t => t.Contains("已锁定"));
                Assert.DoesNotContain(lockedTexts, t => t.Contains("文档"));
                Assert.DoesNotContain(lockedTexts, t => t.Contains("Codex"));
                Shot(lockedWindow, "desktop-locked-settings-860x600.png");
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

    private static async Task<DiaryEntry> Seed(
        SqliteDiaryRepository entries, Guid directoryId, string title,
        string content, string? source = null)
    {
        var entry = new DiaryEntry
        {
            Title = title,
            Content = content,
            EditorMode = EntryEditorMode.Markdown,
            DiaryDate = new DateOnly(2026, 12, 25),
            DirectoryId = directoryId,
            Source = source ?? EntrySources.User,
        };
        await entries.SaveAsync(entry);
        return entry;
    }

    private static Border Pane(MainView view, string name) => view
        .GetVisualDescendants().OfType<Border>()
        .Single(pane => pane.Name == name);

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
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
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
