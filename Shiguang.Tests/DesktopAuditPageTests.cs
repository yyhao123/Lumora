using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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
/// Desktop batch 3 audit page: settings AI bottom 查看 entry,
/// summary, filters (client/directory/action/time/keyword/
/// only-denied), day groups, expandable detail, load-more paging,
/// separate empty states, 860 narrow, lock cleanup. Real clicks.
/// </summary>
public sealed class DesktopAuditPageTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void AuditPage_FiltersDetailPagingEmptyStates_RealClicks_Render()
    {
        Session.Dispatch((Func<Task>)(async () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "shiguang-audit-" + Guid.NewGuid().ToString("N")));
            try
            {
                var options = new StorageOptions(Path.Combine(dir.FullName, "shiguang.db"));
                var entries = new SqliteDiaryRepository(options);
                var directories = new SqliteDirectoryRepository(options, entries);
                var aiStore = new SqliteAiAccessStore(options);
                var docs = await directories.CreateAsync("文档", DirectoryKind.Knowledge);
                var client = new AiClientRecord
                {
                    DisplayName = "Codex",
                    TokenHash = AiToken.Hash(AiToken.Mint()),
                    TokenPrefix = "sgmcp_ab",
                };
                await aiStore.SaveClientAsync(client);
                await aiStore.SetMasterEnabledAsync(true);

                var now = DateTimeOffset.Now;
                await aiStore.AppendAuditAsync(new AiAuditRecord
                {
                    ClientId = client.Id, Tool = "read_entry", Action = "read",
                    DirectoryId = docs.Id, Result = "ok", CreatedAt = now,
                    Detail = "{\"title\":\"STM32 方案\",\"chars\":1200,"
                             + "\"dirPath\":\"文档\",\"level\":\"read_write\"}",
                });
                await aiStore.AppendAuditAsync(new AiAuditRecord
                {
                    ClientId = Guid.Empty, Tool = "read_entry", Action = "denied",
                    Result = AiErrorCodes.Unauthorized, CreatedAt = now.AddMinutes(-1),
                    Detail = "{\"reason\":\"unknown_token\"}",
                });
                for (var i = 0; i < 53; i++)
                {
                    await aiStore.AppendAuditAsync(new AiAuditRecord
                    {
                        ClientId = client.Id, Tool = "search_entries",
                        Action = "search", DirectoryId = docs.Id, Result = "ok",
                        CreatedAt = now.AddMinutes(-2 - i),
                        Detail = "{\"query\":\"usb\",\"hits\":2,\"dirPath\":\"文档\"}",
                    });
                }

                var vm = new DirectoriesViewModel(
                    directories, aiStore, dir.FullName, new RecordingClipboardService())
                {
                    ShowPairing = true,
                };
                await vm.LoadAsync();
                Assert.Contains("拒绝 1", vm.AuditSummaryText);

                var settingsView = new DesktopAiSettingsView { DataContext = vm };
                var window = new Window
                {
                    Width = 1280,
                    Height = 1200,
                    Content = new Border
                    {
                        MaxWidth = 740,
                        Margin = new Thickness(24),
                        Child = settingsView,
                    },
                };
                window.Show();
                PumpDispatcher(500);

                // Entry: settings AI bottom 查看.
                Click(window, Named<Button>(window, "OpenAuditButton"));
                PumpUntil(() => vm.IsDesktopAuditOpen && vm.DesktopAuditGroups.Count > 0,
                    "audit page open");
                Assert.True(vm.AuditHasMore);
                Assert.Equal(50, vm.DesktopAuditGroups.Sum(g => g.Rows.Count));

                window.Content = new Border
                {
                    MaxWidth = 740,
                    Margin = new Thickness(24),
                    Child = new DesktopAuditView { DataContext = vm },
                };
                PumpDispatcher(500);
                Assert.Contains("近 30 天", Texts(window).First(t => t.Contains("近 30 天")));
                Shot(window, "desktop-audit-1280.png");

                // Expand the read row: detail carries path/level/chars.
                var readRow = window.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Classes.Contains("audit-row")
                        && b.GetVisualDescendants().OfType<TextBlock>()
                            .Any(t => (t.Text ?? string.Empty).Contains("STM32")));
                Click(window, readRow);
                PumpDispatcher(200);
                Assert.Contains(Texts(window),
                    t => t.Contains("当时权限") && t.Contains("读写") && t.Contains("字数 1200"));
                Assert.Contains(Texts(window), t => t.Contains("三期"));

                // Only-denied: unknown token row, no directory name.
                Click(window, Named<ToggleSwitch>(window, "AuditOnlyDeniedSwitch"));
                PumpUntil(() => vm.AuditOnlyDenied, "only denied on");
                Assert.Equal(1, vm.DesktopAuditGroups.Sum(g => g.Rows.Count));
                Assert.Contains(Texts(window), t => t.Contains("未知令牌"));
                Click(window, Named<ToggleSwitch>(window, "AuditOnlyDeniedSwitch"));
                PumpUntil(() => !vm.AuditOnlyDenied, "only denied off");

                // Keyword filter + no-results empty state (distinct).
                vm.AuditKeyword = "不存在的词xyz";
                PumpDispatcher(200);
                Assert.True(vm.AuditNoResults);
                Assert.False(vm.AuditIsEmpty);
                Assert.Contains(Texts(window), t => t.Contains("没有符合筛选"));
                vm.AuditKeyword = "STM32";
                PumpDispatcher(200);
                Assert.Equal(1, vm.DesktopAuditGroups.Sum(g => g.Rows.Count));
                vm.AuditKeyword = string.Empty;

                // Action filter: denied only via combo index.
                vm.AuditActionFilterIndex = 5;
                PumpDispatcher(200);
                Assert.Equal(1, vm.DesktopAuditGroups.Sum(g => g.Rows.Count));
                vm.AuditActionFilterIndex = 0;

                // Load more paging.
                Click(window, Named<Button>(window, "AuditLoadMoreButton"));
                PumpUntil(() => !vm.AuditHasMore, "load more done");
                Assert.Equal(55, vm.DesktopAuditGroups.Sum(g => g.Rows.Count));

                // 860 narrow render.
                window.Width = 860;
                window.Height = 700;
                PumpDispatcher(300);
                Shot(window, "desktop-audit-860.png");

                // Back + lock cleanup.
                Click(window, Named<Button>(window, "AuditBackButton"));
                Assert.False(vm.IsDesktopAuditOpen);
                vm.ClearForLock();
                Assert.True(vm.AuditIsEmpty);
                Assert.Empty(vm.DesktopAuditGroups);
                Assert.Equal(string.Empty, vm.AuditSummaryText);
            }
            finally
            {
                try { Directory.Delete(dir.FullName, recursive: true); }
                catch (Exception) { }
            }
        }), CancellationToken.None).Unwrap().GetAwaiter().GetResult();
    }

    [HostedFact]
    public void AuditPage_NoRecords_EmptyState()
    {
        Session.Dispatch((Func<Task>)(async () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "shiguang-audit-empty-" + Guid.NewGuid().ToString("N")));
            try
            {
                var options = new StorageOptions(Path.Combine(dir.FullName, "shiguang.db"));
                var entries = new SqliteDiaryRepository(options);
                var directories = new SqliteDirectoryRepository(options, entries);
                var aiStore = new SqliteAiAccessStore(options);
                var vm = new DirectoriesViewModel(
                    directories, aiStore, dir.FullName, new RecordingClipboardService())
                {
                    ShowPairing = true,
                };
                await vm.LoadAsync();
                await vm.OpenDesktopAuditCommand.ExecuteAsync(null);
                Assert.True(vm.AuditIsEmpty);
                Assert.False(vm.AuditNoResults);

                var window = new Window
                {
                    Width = 900,
                    Height = 800,
                    Content = new DesktopAuditView { DataContext = vm },
                };
                window.Show();
                PumpDispatcher(400);
                Assert.Contains(Texts(window), t => t.Contains("还没有 AI 操作记录"));
            }
            finally
            {
                try { Directory.Delete(dir.FullName, recursive: true); }
                catch (Exception) { }
            }
        }), CancellationToken.None).Unwrap().GetAwaiter().GetResult();
    }

    private static T Named<T>(Control root, string name) where T : Control => root
        .GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static List<string> Texts(Window window) => window
        .GetVisualDescendants().OfType<TextBlock>()
        .Where(b => b.IsEffectivelyVisible)
        .Select(b => b.Text ?? string.Empty).ToList();

    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Shot(Window window, string fileName)
    {
        var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
        if (string.IsNullOrEmpty(shotDir)) return;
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
                throw new TimeoutException($"Timed out waiting for {description}.");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
