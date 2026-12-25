using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Renders the first-run onboarding screens headless at desktop
/// size (1180×760, approved PC mockup
/// shi-guang-pcshou-ci-qi-dong-yin-dao-xiao-guo-tu) so mockup
/// conformance can be eyeballed from actual frames: choice,
/// slim create, join WebDAV step (Jianguoyun guide expanded),
/// password-mismatch error state, and the returning unlock
/// screen. Set SHIGUANG_SCREENSHOT_DIR to save PNGs;
/// SHIGUANG_HOSTED_TESTS=1.
/// </summary>
public sealed class OnboardingRenderTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private sealed class FakeCustody : IWebDavCredentialCustodyService
    {
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default) =>
            Task.FromResult(WebDavCredentialStoreResult.Stored);

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(WebDavCredentialRetrieveResult.Fail(
                WebDavCredentialRetrieveOutcome.NotStored));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    /// <summary>
    /// Desktop hosting contract: the wizard is a whole-window
    /// overlay in MainView (bound to IsBookSetupWizardOpen), not
    /// the old 500×820 dialog; the vault-join pending banner sits
    /// in the shell grid with its click command. (Structure
    /// assert, same style as DesktopTitleBarTests — rendering the
    /// full shell here would drag in the editor WebView.)
    /// </summary>
    [Fact]
    public void DesktopHost_WholeWindowOverlay_NoWizardDialog_BannerWired()
    {
        var axaml = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml");
        Assert.Contains("x:Name=\"BookSetupWizardOverlay\"", axaml);
        Assert.Contains("IsVisible=\"{Binding IsBookSetupWizardOpen}\"", axaml);
        Assert.Contains(
            "<views:BookSetupWizardView DataContext=\"{Binding BookSetupWizard}\" />",
            axaml);
        Assert.Contains("IsVisible=\"{Binding ShowVaultJoinPendingBanner}\"", axaml);
        Assert.Contains("Command=\"{Binding OpenVaultJoinFromBannerCommand}\"", axaml);

        var code = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml.cs");
        Assert.DoesNotContain("OnBookSetupWizardRequested", code);
        Assert.Contains("ApplyNativeSurfaceSuppression", code);
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(
            [directory!.FullName, .. parts]));
    }

    [HostedFact]
    public void Onboarding_RendersDesktopScreens()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new StubDiaryEncryptionSession { RememberedSupported = true };
        var coordinator = new SyncCoordinator(
            new SqliteSyncStore(storage), session, new FakeCustody(),
            new WebDavRequestGate(), Path.Combine(directory, "no-backup"),
            (_, _) => new FakeWebDavServer(),
            new SqliteSyncV4Store(storage));
        var sync = new SyncSettingsViewModel(
            coordinator, session, diary,
            new SqliteDiaryTagRepository(storage),
            new RecordingExportFileService());
        var wizard = new BookSetupWizardViewModel(
            diary, new FakeSettingsService(), session,
            new StubDiaryEncryptionService(session), sync: sync)
        {
            // Render the Windows narrative (DPAPI line) as on the
            // target desktop, whatever OS hosts the test.
            UseWindowsDpapiDisclosure = true,
            IsOpen = true,
        };

        Session.Dispatch(async () =>
        {
            var dir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
            void Shot(Window window, string name)
            {
                var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(400);
                while (DateTime.UtcNow < until)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }

                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(dir, name));
                }
            }

            List<string?> VisibleTexts(Control root) => root
                .GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsEffectivelyVisible)
                .Select(block => block.Text)
                .ToList();

            // SgBackground (dark theme) behind the overlay content,
            // exactly as the whole-window desktop host paints it.
            var window = new Window
            {
                Width = 1180,
                Height = 760,
                Background = new SolidColorBrush(Color.Parse("#242729")),
                Content = new BookSetupWizardView { DataContext = wizard },
            };
            window.Show();

            // 1 · Choice: slogan + two big choices + footer, no back.
            wizard.Step = BookSetupWizardStep.Choose;
            Shot(window, "01-choose.png");
            var chooseTexts = VisibleTexts(window);
            Assert.Contains("你的日子和工具，锁在自己手里。", chooseTexts);
            Assert.Contains("第一次用时光", chooseTexts);
            Assert.Contains("已在手机或其他电脑用过", chooseTexts);
            Assert.Contains(wizard.ChooseFooterText, chooseTexts);
            Assert.DoesNotContain(
                window.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.Command, wizard.WizardBackCommand)
                    && button.IsEffectivelyVisible);

            // 2 · Slim create: password + confirm, forget line,
            // remember-unlock default on with DPAPI disclosure.
            wizard.Step = BookSetupWizardStep.Create;
            Shot(window, "02-create.png");
            var createTexts = VisibleTexts(window);
            Assert.Contains("设一个日记口令", createTexts);
            Assert.True(wizard.RememberUnlock);
            Assert.Contains(wizard.RememberedDpapiDisclosureText, createTexts);

            // 3 · Join, WebDAV step: step line + Jianguoyun guide.
            sync.Page = SyncPage.Configure;
            sync.IsFirstRunJoinHosted = true;
            sync.SelectProviderCommand.Execute("jianguoyun");
            wizard.Step = BookSetupWizardStep.Join;
            Shot(window, "03-join-webdav.png");
            Assert.Contains(wizard.JoinProgressText, VisibleTexts(window));
            sync.ToggleJianguoyunGuideCommand.Execute(null);
            Assert.True(sync.IsJianguoyunGuideExpanded);
            Shot(window, "03b-join-webdav-jianguoyun-guide.png");
            Assert.Contains(
                VisibleTexts(window),
                text => text is not null && text.Contains("第三方应用管理"));

            // 4 · Error state: mismatched confirmation, inline line.
            wizard.Step = BookSetupWizardStep.Create;
            wizard.Password = "correct horse battery";
            wizard.PasswordConfirm = "different password";
            Shot(window, "04-create-mismatch.png");
            Assert.Contains("两次输入的口令不一致。", VisibleTexts(window));
            Assert.Contains(wizard.StrengthLineText, VisibleTexts(window));
            window.Close();

            // 5 · Returning unlock: password form, no recovery entry.
            var loginSession = new StubDiaryEncryptionSession
            {
                HasEncryption = true,
                Password = "correct horse battery",
            };
            var login = new BookLoginViewModel(loginSession) { BookName = "我的日记" };
            await login.BeginRoundAsync();
            var loginWindow = new Window
            {
                Width = 1180,
                Height = 760,
                Background = new SolidColorBrush(Color.Parse("#242729")),
                Content = new BookLoginView { DataContext = login },
            };
            loginWindow.Show();
            Shot(loginWindow, "05-book-login.png");
            var loginTexts = VisibleTexts(loginWindow);
            Assert.Contains("忘记口令？", loginTexts);
            loginWindow.Close();
        }, CancellationToken.None).GetAwaiter().GetResult();

        coordinator.Dispose();
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Temp cleanup best-effort.
        }
    }
}
