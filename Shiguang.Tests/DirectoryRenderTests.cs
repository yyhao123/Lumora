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
        Session.Dispatch(async () =>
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
                    "技术方案", DirectoryKind.Knowledge, "和 Codex 讨论方案，结论存这里");
                var work = await directories.CreateAsync("工作笔记", DirectoryKind.Knowledge);
                var reading = await directories.CreateAsync("读书摘录", DirectoryKind.Knowledge);
                await SeedEntry(entries, DirectoryDefaults.LifeDiaryId, "今天去江边走了走");
                await SeedEntry(entries, tech.Id, "同步分片方案结论");
                await SeedEntry(entries, tech.Id, "MCP 桥设计");
                await SeedEntry(entries, work.Id, "周会记录");
                await SeedEntry(entries, reading.Id, "《置身事内》摘录");

                var client = new AiClientRecord
                {
                    DisplayName = "Codex",
                    ProviderName = "OpenAI",
                    TokenHash = AiToken.Hash(AiToken.Mint()),
                    TokenPrefix = "sgmcp_render…",
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(180),
                };
                await aiStore.SaveClientAsync(client);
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
                mobileWindow.Close();

                // Desktop pairing surface (settings AI page content).
                var desktopVm = new DirectoriesViewModel(directories, aiStore, dir.FullName)
                {
                    ShowPairing = true,
                    IsAiSectionOpen = true,
                };
                await desktopVm.LoadAsync();
                Assert.True(desktopVm.MasterEnabled);
                Assert.Single(desktopVm.Clients);
                Assert.Equal(4, desktopVm.Permissions.Count);

                var desktopWindow = new Window
                {
                    Width = 980,
                    Height = 900,
                    Content = new ScrollViewer
                    {
                        Content = new DirectoriesView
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
                Assert.Contains(desktopTexts, text => text.Contains("只写投递"));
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
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static async Task SeedEntry(
        SqliteDiaryRepository entries, Guid directoryId, string title)
    {
        await entries.SaveAsync(new DiaryEntry
        {
            Title = title,
            Content = title + "的正文。",
            EditorMode = EntryEditorMode.Markdown,
            DiaryDate = DateOnly.FromDateTime(DateTime.Now),
            DirectoryId = directoryId,
        });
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
