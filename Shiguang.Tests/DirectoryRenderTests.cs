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
                Shot(mobileWindow, "mobile-entries-390x844.png");

                // Editor page (mockup screen 2): icon/colour pickers.
                mobileVm.EditSelectedDirectoryCommand.Execute(null);
                Assert.True(mobileVm.IsEditorPage);
                Assert.Equal("code", mobileVm.EditorIcon);
                Assert.Equal("teal", mobileVm.EditorColor);
                Assert.Equal(6, mobileVm.EditorIconOptions.Count);
                Assert.Equal(6, mobileVm.EditorColorOptions.Count);
                PumpDispatcher(400);
                Shot(mobileWindow, "mobile-editor-390x844.png");

                // Directory-centred AI permission page (screen 3).
                mobileVm.OpenEditorAiPermissionCommand.Execute(null);
                Assert.True(mobileVm.IsAiPermissionOpen);
                Assert.Single(mobileVm.ClientGrants);
                Assert.True(mobileVm.ClientGrants[0].IsReadWrite);
                PumpDispatcher(400);
                var aiTexts = Texts(mobileWindow);
                Assert.Contains(aiTexts, text => text.Contains("时光 AI"));
                Assert.Contains(aiTexts, text => text.Contains("模型服务商"));
                Shot(mobileWindow, "mobile-ai-permission-390x844.png");
                mobileVm.BackFromAiPermissionCommand.Execute(null);
                mobileVm.CloseEditorCommand.Execute(null);

                // Life-diary second confirmation is a centred dialog.
                var life = mobileVm.Directories.Single(r => r.Name == "生活日记");
                await mobileVm.SelectDirectoryAsync(life.Id);
                mobileVm.OpenSelectedAiPermissionCommand.Execute(null);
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
                    emptyVm.OpenSelectedAiPermissionCommand.Execute(null);
                    Assert.Empty(emptyVm.ClientGrants);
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
                Assert.Contains(desktopTexts, text => text.Contains("只写"));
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
