using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.AiAccess;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Desktop batch 2 pairing page (settings AI, below the guide
/// card): status line states, token rows, add Codex/custom only
/// (no Claude preset by user ruling), three steps, persistent
/// snippet for the selected existing client, success banner,
/// revoke/regenerate confirmations. Real headless mouse clicks.
/// </summary>
public sealed class DesktopPairingPageTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void PairingPage_States_AddCopyConfirm_RealClicks_Render()
    {
        Session.Dispatch((Func<Task>)(async () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(), "shiguang-pairing-" + Guid.NewGuid().ToString("N")));
            try
            {
                var options = new StorageOptions(Path.Combine(dir.FullName, "shiguang.db"));
                var entries = new SqliteDiaryRepository(options);
                var directories = new SqliteDirectoryRepository(options, entries);
                var aiStore = new SqliteAiAccessStore(options);
                var clipboard = new RecordingClipboardService();
                var bridge = Path.Combine(dir.FullName, "shiguang-mcp");
                await File.WriteAllTextAsync(bridge, "fake bridge");

                var vm = new DirectoriesViewModel(
                    directories, aiStore, dir.FullName, clipboard)
                {
                    ShowPairing = true,
                    BridgePathOverride = bridge,
                };
                await aiStore.SetMasterEnabledAsync(true);
                await vm.LoadAsync();

                var view = new DesktopAiSettingsView { DataContext = vm };
                var window = new Window
                {
                    Width = 1280,
                    Height = 1600,
                    Content = new Border
                    {
                        MaxWidth = 740,
                        Margin = new Thickness(24),
                        Child = view,
                    },
                };
                window.Show();
                PumpDispatcher(500);

                // Unpaired state; no Claude preset anywhere.
                Assert.Contains("还没有配对", vm.PairingStatusText);
                Assert.DoesNotContain(Texts(window),
                    t => t.Contains("Claude Code") && t.Contains("配对"));
                Assert.False(vm.HasConfigSnippet);

                // Pair Codex by real click: banner + persistent snippet.
                Click(window, Named<Button>(window, "PairCodexButton"));
                PumpUntil(() => vm.HasPairingBanner, "pairing banner");
                Assert.Contains("Codex", vm.PairingBannerText);
                Assert.True(vm.HasConfigSnippet);
                Assert.Contains("[mcp_servers.shiguang]", vm.ConfigSnippet);
                Assert.DoesNotContain("sgmcp_", vm.ConfigSnippet);
                Assert.Contains("已配对 1 个", vm.PairingStatusText);
                Shot(window, "desktop-pairing-1280x900.png");

                // Copy snippet by real click.
                Click(window, Named<Button>(window, "CopySnippetButton"));
                PumpUntil(() => clipboard.PlainCopies.Count == 1, "copy snippet");
                Assert.Equal(vm.ConfigSnippet, clipboard.PlainCopies[0]);

                // Snippet persists across a reload with the existing
                // client selected (no reset needed to see it again).
                vm.DismissPairingBannerCommand.Execute(null);
                await vm.LoadAsync();
                Assert.True(vm.HasConfigSnippet);
                Assert.Contains("Codex", vm.SnippetTitleText);

                // Add custom client; selecting Codex row restores its snippet.
                vm.CustomClientName = "我的脚本";
                Click(window, Named<Button>(window, "PairCustomButton"));
                PumpUntil(() => vm.Clients.Count(c => !c.IsBuiltin) == 2,
                    "custom client paired");
                Assert.Contains("我的脚本", vm.SnippetTitleText);
                var codexRow = window.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Classes.Contains("ai-row")
                        && b.GetVisualDescendants().OfType<TextBlock>()
                            .Any(t => t.Text == "Codex"));
                Click(window, codexRow);
                PumpUntil(() => vm.SnippetTitleText.Contains("Codex"),
                    "codex snippet reselected");

                // Master off state.
                vm.ToggleMasterCommand.Execute(null);
                PumpUntil(() => !vm.MasterEnabled, "master off");
                Assert.Contains("总开关已关", vm.PairingStatusText);
                vm.ToggleMasterCommand.Execute(null);
                PumpUntil(() => vm.MasterEnabled, "master on");

                // Expiring-soon state.
                var clients = await aiStore.ListClientsAsync();
                var codex = clients.First(c => c.DisplayName == "Codex");
                codex.ExpiresAt = DateTimeOffset.UtcNow.AddDays(3);
                await aiStore.SaveClientAsync(codex);
                await vm.LoadAsync();
                Assert.Contains("到期", vm.PairingStatusText);
                Assert.Contains(vm.Clients, c => c.IsExpiringSoon);

                // Regenerate asks first; cancel keeps the token.
                var prefixBefore = vm.Clients.First(c => c.Name == "Codex").DetailText;
                Click(window, RowAction(window, "Codex", "换新令牌"));
                PumpUntil(() => vm.IsConfirmOpen, "regenerate confirm");
                Click(window, ConfirmButton(window, "取消"));
                PumpUntil(() => !vm.IsConfirmOpen, "regenerate cancelled");
                Assert.Equal(prefixBefore,
                    vm.Clients.First(c => c.Name == "Codex").DetailText);

                // Revoke asks first; confirm revokes.
                Click(window, RowAction(window, "我的脚本", "撤销令牌"));
                PumpUntil(() => vm.IsConfirmOpen, "revoke confirm");
                Click(window, ConfirmButton(window, "确定"));
                PumpUntil(() => vm.Clients.First(c => c.Name == "我的脚本").IsRevoked,
                    "custom revoked");

                // Bridge missing state dominates.
                vm.BridgePathOverride = Path.Combine(dir.FullName, "no-bridge");
                await vm.LoadAsync();
                Assert.True(vm.IsBridgeMissing);
                Assert.Contains("桥程序缺失", vm.PairingStatusText);

                // 860 narrow render.
                vm.BridgePathOverride = bridge;
                await vm.LoadAsync();
                window.Width = 860;
                window.Height = 700;
                PumpDispatcher(500);
                Shot(window, "desktop-pairing-860x700.png");
                window.Close();
            }
            finally
            {
                try { Directory.Delete(dir.FullName, recursive: true); }
                catch (Exception) { }
            }
        }), CancellationToken.None).Unwrap().GetAwaiter().GetResult();
    }

    [HostedFact]
    public void PairingLogic_States_AddCopyConfirm()
    {
        Session.Dispatch((Func<Task>)(async () =>
        {
        var dir = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(), "shiguang-pairing-vm-" + Guid.NewGuid().ToString("N")));
        try
        {
            var options = new StorageOptions(Path.Combine(dir.FullName, "shiguang.db"));
            var entries = new SqliteDiaryRepository(options);
            var directories = new SqliteDirectoryRepository(options, entries);
            var aiStore = new SqliteAiAccessStore(options);
            var clipboard = new RecordingClipboardService();
            var bridge = Path.Combine(dir.FullName, "shiguang-mcp");
            await File.WriteAllTextAsync(bridge, "fake bridge");
            var vm = new DirectoriesViewModel(directories, aiStore, dir.FullName, clipboard)
            {
                ShowPairing = true,
                BridgePathOverride = bridge,
            };
            await aiStore.SetMasterEnabledAsync(true);
            await vm.LoadAsync();
            Assert.Contains("还没有配对", vm.PairingStatusText);
            Assert.False(vm.HasConfigSnippet);

            await vm.PairCodexCommand.ExecuteAsync(null);
            Assert.True(vm.HasPairingBanner);
            Assert.True(vm.HasConfigSnippet);
            Assert.DoesNotContain("sgmcp_", vm.ConfigSnippet);
            Assert.Contains("已配对 1 个", vm.PairingStatusText);
            await vm.CopySnippetCommand.ExecuteAsync(null);
            Assert.Equal([vm.ConfigSnippet], clipboard.PlainCopies);

            vm.DismissPairingBannerCommand.Execute(null);
            await vm.LoadAsync();
            Assert.True(vm.HasConfigSnippet);
            Assert.Contains("Codex", vm.SnippetTitleText);

            vm.CustomClientName = "我的脚本";
            await vm.PairCustomCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.Clients.Count(c => !c.IsBuiltin));
            vm.Clients.First(c => c.Name == "Codex").SelectCommand.Execute(null);
            Assert.Contains("Codex", vm.SnippetTitleText);

            await vm.ToggleMasterCommand.ExecuteAsync(null);
            Assert.Contains("总开关已关", vm.PairingStatusText);
            await vm.ToggleMasterCommand.ExecuteAsync(null);

            var codex = (await aiStore.ListClientsAsync())
                .First(c => c.DisplayName == "Codex");
            codex.ExpiresAt = DateTimeOffset.UtcNow.AddDays(3);
            await aiStore.SaveClientAsync(codex);
            await vm.LoadAsync();
            Assert.Contains("到期", vm.PairingStatusText);
            Assert.Contains(vm.Clients, c => c.IsExpiringSoon);

            var prefix = vm.Clients.First(c => c.Name == "Codex").DetailText;
            vm.Clients.First(c => c.Name == "Codex").RegenerateCommand.Execute(null);
            Assert.True(vm.IsConfirmOpen);
            vm.ConfirmNoCommand.Execute(null);
            Assert.Equal(prefix, vm.Clients.First(c => c.Name == "Codex").DetailText);

            vm.Clients.First(c => c.Name == "我的脚本").RevokeCommand.Execute(null);
            Assert.True(vm.IsConfirmOpen);
            await vm.ConfirmYesCommand.ExecuteAsync(null);
            Assert.True(vm.Clients.First(c => c.Name == "我的脚本").IsRevoked);

            vm.BridgePathOverride = Path.Combine(dir.FullName, "no-bridge");
            await vm.LoadAsync();
            Assert.True(vm.IsBridgeMissing);
            Assert.Contains("桥程序缺失", vm.PairingStatusText);
        }
        finally
        {
            try { Directory.Delete(dir.FullName, recursive: true); }
            catch (Exception) { }
        }
        }), CancellationToken.None).Unwrap().GetAwaiter().GetResult();
    }

    private static Button RowAction(Window window, string clientName, string action) =>
        window.GetVisualDescendants().OfType<Button>()
            .First(b => b.Content as string == action
                && b.IsEffectivelyVisible
                && b.GetVisualAncestors().OfType<Border>().Any(border =>
                    border.GetVisualDescendants().OfType<TextBlock>()
                        .Any(t => t.Text == clientName)));

    private static Button ConfirmButton(Window window, string text) =>
        window.GetVisualDescendants().OfType<Button>()
            .Last(b => b.Content as string == text && b.IsEffectivelyVisible);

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
