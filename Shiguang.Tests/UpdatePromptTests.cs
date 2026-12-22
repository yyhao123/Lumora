using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Updates;

namespace Shiguang.Tests;

/// <summary>
/// New-version prompt (approved mockup 2026-12-21): version pair,
/// backend notes only when supplied, 去官网下载 / 稍后 actions, and
/// the simplified About hint with no counting explanation.
/// </summary>
public sealed class UpdatePromptTests
{
    [Fact]
    public async Task Download_ClosesAndOpensOfficialPage_LaterJustCloses()
    {
        var opened = 0;
        var closed = 0;
        var viewModel = new UpdatePromptViewModel(
            new UpdateInfo("1.1.0", "https://example.invalid/x", "- 修复同步\n• 新增弹窗"),
            "1.0.89",
            () =>
            {
                opened++;
                return Task.CompletedTask;
            },
            () => closed++);

        Assert.Equal("v1.1.0", viewModel.VersionText);
        Assert.Equal("当前版本 v1.0.89", viewModel.CurrentVersionText);
        Assert.Equal(["修复同步", "新增弹窗"], viewModel.NoteLines);
        Assert.True(viewModel.HasNotes);
        Assert.Equal(
            "https://shiguang.20250128.top/download",
            UpdatePromptViewModel.OfficialDownloadUrl);

        await viewModel.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(1, opened);
        Assert.Equal(1, closed);

        viewModel.LaterCommand.Execute(null);
        Assert.Equal(2, closed);
    }

    [Fact]
    public void NoBackendNotes_NoNotesSection()
    {
        var viewModel = new UpdatePromptViewModel(
            new UpdateInfo("1.1.0", "https://example.invalid/x"),
            "1.0.89",
            () => Task.CompletedTask,
            () => { });

        Assert.False(viewModel.HasNotes);
        Assert.Empty(viewModel.NoteLines);
    }

    [HostedFact]
    public void Prompt_RendersApprovedLayout_AndHintHasNoCountingCopy()
    {
        var session = HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));
        session.Dispatch(() =>
        {
            var viewModel = new UpdatePromptViewModel(
                new UpdateInfo(
                    "1.1.0",
                    "https://shiguang.20250128.top/download",
                    "修复同步状态显示\n新增新版本弹窗\n编辑体验优化\n其他问题修复"),
                "1.0.89",
                () => Task.CompletedTask,
                () => { });
            var view = new UpdatePromptView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 390, Height = 844 };
            window.Show();
            Pump(300);

            var texts = view.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsVisible)
                .Select(block => block.Text)
                .ToList();
            Assert.Contains("发现新版本", texts);
            Assert.Contains("v1.1.0", texts);
            Assert.Contains("当前版本 v1.0.89", texts);
            Assert.Contains("更新说明", texts);
            Assert.Contains("修复同步状态显示", texts);

            var buttons = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsVisible)
                .Select(button => button.Content?.ToString())
                .ToList();
            Assert.Contains("稍后", buttons);
            Assert.Contains("去官网下载", buttons);
            Assert.All(
                view.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.IsVisible),
                button => Assert.True(button.Bounds.Height >= 40));

            var hint = FuX.Core.Aot.Localization.LocalizationService.Instance
                .GetString("About.UpdateCheck.Hint");
            Assert.DoesNotContain("统计", hint);
            Assert.DoesNotContain("多少台设备", hint);
            Assert.Contains("弹窗提醒", hint);

            var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
            if (!string.IsNullOrEmpty(shotDir))
            {
                Directory.CreateDirectory(shotDir);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(shotDir, "mobile-update-prompt-390.png"));
            }

            window.Close();
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void Pump(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
