using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Ssh;

namespace Shiguang.Tests;

/// <summary>
/// Desktop password-manager entry: the vault surface was extracted
/// from the mobile overlay into a shared VaultView (both shells host
/// it, the SshServersView/ReaderShelfView pattern) and the desktop
/// Tools menu opens it in a dialog window (Ctrl+Shift+P). These
/// probes pin the menu/window structure, the dual-host reference,
/// the three mobile wiring points that must survive the extraction
/// (back key, toast, ssh-host edit jump — the latter two also on
/// desktop), and the new localization keys in all three resx files.
/// </summary>
public sealed class DesktopVaultTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [Fact]
    public void ToolsMenu_HasVaultBetweenSettingsAndServers_WithGesture()
    {
        var axaml = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml");

        var settings = axaml.IndexOf("Desktop.Menu.Settings", StringComparison.Ordinal);
        var vault = axaml.IndexOf("Desktop.Menu.Vault", StringComparison.Ordinal);
        var servers = axaml.IndexOf("Desktop.Menu.Servers", StringComparison.Ordinal);
        var reader = axaml.IndexOf("Desktop.Menu.Reader", StringComparison.Ordinal);
        Assert.True(settings >= 0 && settings < vault && vault < servers && servers < reader,
            "Tools menu order must be Settings / Vault / Servers / Reader.");
        Assert.Contains("Command=\"{Binding OpenVaultCommand}\"", axaml);
        Assert.Contains("InputGesture=\"Ctrl+Shift+P\"", axaml);
        Assert.Contains(
            "<KeyBinding Gesture=\"Ctrl+Shift+P\" Command=\"{Binding OpenVaultCommand}\" />",
            axaml);
    }

    [Fact]
    public void VaultView_IsSharedByBothShells_AndMobileOverlayIsOnlyAHost()
    {
        var mobile = ReadRepoFile("Shiguang.App", "Views", "MobileMainView.axaml");
        Assert.Contains("<views:VaultView DataContext=\"{Binding Vault}\"", mobile);
        Assert.Contains("CloseRequested=\"OnVaultCloseRequested\"", mobile);
        Assert.Contains("IsVisible=\"{Binding IsVaultOpen}\"", mobile);
        // The five pages no longer live inline in the mobile shell.
        Assert.DoesNotContain("Vault.IsCreatePage", mobile);
        Assert.DoesNotContain("Vault.IsListPage", mobile);

        var vaultView = ReadRepoFile("Shiguang.App", "Views", "VaultView.axaml");
        foreach (var page in new[]
                 {
                     "IsCreatePage", "IsUnlockPage", "IsListPage", "IsDetailPage",
                     "IsEditPage", "IsGeneratorPage", "IsChangePasswordPage"
                 })
        {
            Assert.Contains($"{{Binding {page}}}", vaultView);
        }

        // No binding still routes through the mobile shell view-model.
        Assert.DoesNotContain("MobileMainViewModel)DataContext).Vault", vaultView);
        Assert.DoesNotContain("{Binding Vault.", vaultView);
        Assert.DoesNotContain("{Binding !Vault.", vaultView);
    }

    [Fact]
    public void MobileWiring_BackKeyToastAndSshEditJump_SurviveExtraction()
    {
        var mobileVm = ReadRepoFile("Shiguang.App", "ViewModels", "MobileMainViewModel.cs");
        Assert.Contains("Vault.ToastRequested +=", mobileVm);
        Assert.Contains("Vault.SshHostEditRequested += OnVaultSshHostEditRequested", mobileVm);
        Assert.Contains("if (IsVaultOpen)", mobileVm);

        var mobileCode = ReadRepoFile("Shiguang.App", "Views", "MobileMainView.axaml.cs");
        Assert.Contains("OnVaultCloseRequested", mobileCode);
        Assert.Contains("CloseVaultCommand.Execute(null)", mobileCode);
    }

    [Fact]
    public void DesktopVault_IsMainWindowPage_NotDialog_AndClipboardIsRegistered()
    {
        var code = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml.cs");
        // PC 五模块入主窗： no vault dialog window any more.
        Assert.DoesNotContain("OnVaultRequested", code);
        Assert.DoesNotContain("_vaultWindow", code);
        var axaml = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml");
        Assert.Contains("IsVisible=\"{Binding IsVaultModule}\"", axaml);
        Assert.Contains("IsEmbeddedInDesktopShell=\"True\"", axaml);
        // Copy + 30s compare-and-clear needs the desktop TopLevel.
        Assert.Contains("TopLevelSecureClipboardService.TopLevel = TopLevel.GetTopLevel(this);", code);
        // The ssh-host edit jump switches pages carrying the unlock.
        var shell = ReadRepoFile("Shiguang.App", "ViewModels", "MainViewModel.DesktopShell.cs");
        Assert.Contains("EditSshHostFromVaultAsync", shell);
    }

    [Fact]
    public void NewKeys_ExistInAllThreeResx_WithAlignedKeySets()
    {
        var directory = Path.Combine(
            FindRepoRoot(), "Shiguang.App", "Localization", "Resources");
        var neutral = ReadResx(Path.Combine(directory, "AppTranslations.resx"));
        var zh = ReadResx(Path.Combine(directory, "AppTranslations.zh-CN.resx"));
        var en = ReadResx(Path.Combine(directory, "AppTranslations.en-US.resx"));

        Assert.Equal(
            neutral.Keys.OrderBy(key => key, StringComparer.Ordinal),
            zh.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Equal(
            neutral.Keys.OrderBy(key => key, StringComparer.Ordinal),
            en.Keys.OrderBy(key => key, StringComparer.Ordinal));

        Assert.Equal("密码管理器(_P)…", zh["Desktop.Menu.Vault"]);
        Assert.Equal("密码管理器", zh["Window.Vault"]);
        Assert.Equal("_Password manager…", en["Desktop.Menu.Vault"]);
        Assert.Equal("Password manager", en["Window.Vault"]);
    }

    [Fact]
    public async Task OpenVaultCommand_SwitchesToVaultModulePage()
    {
        var fixture = DesktopShellFixture.Create();

        await fixture.Shell.OpenVaultCommand.ExecuteAsync(null);

        Assert.Equal(DesktopModule.Vault, fixture.Shell.CurrentModule);
        Assert.True(fixture.Shell.IsVaultModule);
        Assert.Same(fixture.Vault, fixture.Shell.Vault);
    }

    [Fact]
    public async Task VaultSshHostEdit_SwitchesToSshPageCarryingUnlock()
    {
        var fixture = DesktopShellFixture.Create();
        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Vault);
        Assert.True(fixture.VaultSession.IsUnlocked);

        var hostId = Guid.NewGuid();
        var item = new SshHostItemViewModel(
            hostId,
            new SshHostEntryPayload { Name = "家里", Host = "10.0.0.29", Username = "leon" },
            DateTimeOffset.Now);
        fixture.Vault.OpenSshHostCommand.Execute(item);
        // The jump is async; wait for the page switch to land.
        for (var i = 0; i < 100 && fixture.Shell.CurrentModule != DesktopModule.Ssh; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(DesktopModule.Ssh, fixture.Shell.CurrentModule);
        // Carried unlock: editing the host needs the session, so the
        // vault does not lock for this one jump.
        Assert.True(fixture.VaultSession.IsUnlocked);
        // Leaving SSH for anywhere but the vault locks again.
        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Diary);
        Assert.False(fixture.VaultSession.IsUnlocked);
    }

    [HostedFact]
    public void ToolsMenu_VaultItemSwitchesToVaultPage_NoDialogWindow()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1400, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            var menu = view.GetVisualDescendants().OfType<Menu>()
                .Single(m => m.Name == "TitleMenu");
            var tools = menu.Items.OfType<MenuItem>()
                .Single(item => item.Items.OfType<MenuItem>()
                    .Any(child => ReferenceEquals(child.Command, fixture.Shell.OpenVaultCommand)));
            var children = tools.Items.OfType<MenuItem>().ToList();
            Assert.Equal(7, children.Count);
            Assert.Same(fixture.Shell.OpenSettingsCommand, children[0].Command);
            Assert.Same(fixture.Shell.OpenVaultCommand, children[1].Command);
            Assert.Same(fixture.Shell.OpenServersCommand, children[5].Command);
            Assert.Same(fixture.Shell.OpenReaderCommand, children[6].Command);
            Assert.Equal(KeyGesture.Parse("Ctrl+Shift+P"), children[1].InputGesture);

            fixture.Shell.OpenVaultCommand.Execute(null);
            PumpDispatcher(300);
            // Whole-page switch in the main window: no owned dialog,
            // the shared VaultView is resident and visible, and its
            // header back button is gone in embedded hosting.
            Assert.Empty(window.OwnedWindows);
            Assert.True(fixture.Shell.IsVaultModule);
            var vaultView = view.GetVisualDescendants().OfType<VaultView>().Single();
            Assert.Same(fixture.Vault, vaultView.DataContext);
            Assert.True(vaultView.IsEffectivelyVisible);
            var back = vaultView.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "BackButton");
            Assert.False(back.IsVisible);

            window.Close();
        });
    }

    [HostedFact]
    public void VaultView_RendersListPage_WhenSessionUnlocked()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            fixture.Vault.PrepareAsync().GetAwaiter().GetResult();

            var view = new VaultView { DataContext = fixture.Vault };
            var window = new Window { Content = view, Width = 560, Height = 680 };
            window.Show();
            PumpDispatcher(300);

            // StubVaultSession reports an existing, unlocked vault, so
            // the list page is the visible one of the five.
            Assert.True(fixture.Vault.IsListPage);
            Assert.Contains(
                view.GetVisualDescendants().OfType<ScrollViewer>(),
                scroller => scroller.IsEffectivelyVisible);

            window.Close();
        });
    }

    private static Window? WaitForOwnedWindow(Window owner)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            if (owner.OwnedWindows.Count > 0)
            {
                return owner.OwnedWindows[0];
            }

            Thread.Sleep(10);
        }

        return null;
    }

    private static Dictionary<string, string> ReadResx(string path) =>
        XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(
                element => element.Attribute("name")!.Value,
                element => element.Element("value")?.Value ?? string.Empty);

    private static string ReadRepoFile(params string[] parts) =>
        File.ReadAllText(Path.Combine([FindRepoRoot(), .. parts]));

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
    }

    private static void RunSync(Action scenario)
    {
        Session.Dispatch(() =>
        {
            scenario();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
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
