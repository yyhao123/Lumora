using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// C3 eDiary-style alignment: visual landing (沈清和's BookLogin /
/// BookCreate mockups) + §五 acceptance evidence that C1/C2 did not
/// already pin. View scenarios are HostedFact on the real views;
/// shell scenarios use the mobile fixture whose topology mirrors
/// production DI; the restart scenarios run on a real SQLite store.
/// </summary>
public sealed class BookVisualC3Tests
{
    private const string BookPassword = "book-password-1";

    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    // ---- Login page visual landing ----------------------------------

    [HostedFact]
    public void BookLoginView_CoverBadgePinForgotFooter_AllLand()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            Password = BookPassword,
        };
        var login = new BookLoginViewModel(session) { BookName = "我的日记" };
        RunSync(() =>
        {
            var view = new BookLoginView { DataContext = login };
            var window = new Window { Content = view, Width = 400, Height = 860 };
            window.Show();
            PumpDispatcher(300);

            var cover = view.GetVisualDescendants().OfType<BookCoverView>().Single();
            Assert.True(cover.ShowLock);
            Assert.Equal("我的日记", cover.BookName);
            Assert.True(cover.IsEffectivelyVisible);

            var texts = VisibleTexts(view);
            Assert.Contains("正在打开《我的日记》", texts);
            Assert.Contains("输入日记口令，解锁本次阅读与写作", texts);
            Assert.Contains("正文已加密 · 本机解锁", texts);
            Assert.Contains(DiaryEncryptionCopy.PinAndDiaryPasswordAreDifferentLocks, texts);
            Assert.Contains("忘记口令？", texts);
            Assert.Contains(DiaryEncryptionCopy.ForgetIsUnrecoverable, texts);
            Assert.Contains("连续输错后将短暂等待再试", texts);
            Assert.Contains("本机验证 · 口令不同步", texts);

            // Eye toggle reveals the password in place.
            var passwordBox = view.GetVisualDescendants().OfType<TextBox>().Single();
            passwordBox.Text = BookPassword;
            Assert.False(passwordBox.RevealPassword);
            var eye = view.GetVisualDescendants().OfType<Button>()
                .First(button => ReferenceEquals(button.Command, login.ToggleShowPasswordCommand));
            eye.Command!.Execute(null);
            PumpDispatcher(100);
            Assert.True(login.ShowPassword);
            Assert.True(passwordBox.RevealPassword);

            var submit = view.GetVisualDescendants().OfType<Button>()
                .First(button => ReferenceEquals(button.Command, login.SubmitCommand));
            Assert.True(submit.IsEnabled);
            window.Close();
        });
    }

    /// <summary>
    /// 2026-12-24 device bug: background auto-lock presented the
    /// login page while backgrounded; on resume the column was
    /// arranged against a stale/collapsed width (badge right,
    /// password box reduced to its eye button, forgot card and
    /// footer scattered) until a tap forced relayout. Sequence:
    /// render hidden at ~zero width, then present at 390 — every
    /// key element must already be centered/in-bounds with a
    /// full-width password box, no tap involved.
    /// </summary>
    [HostedFact]
    public void BookLoginView_PresentedAfterZeroWidth_RelayoutsCentered()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            Password = BookPassword,
        };
        var login = new BookLoginViewModel(session) { BookName = "我的日记" };
        RunSync(() =>
        {
            var view = new BookLoginView { DataContext = login };
            var host = new Grid { IsVisible = false, Children = { view } };
            var window = new Window { Content = host, Width = 2, Height = 844 };
            window.Show();
            PumpDispatcher(300);

            // Resume: real width arrives and the gate presents.
            window.Width = 390;
            host.IsVisible = true;
            PumpDispatcher(400);

            (double X, double Width) Span(Control control)
            {
                var origin = control.TranslatePoint(new Avalonia.Point(0, 0), window);
                Assert.NotNull(origin);
                return (origin!.Value.X, control.Bounds.Width);
            }

            void AssertCentered(Control control, string name)
            {
                var (x, width) = Span(control);
                Assert.True(width > 0, $"{name} collapsed (width {width})");
                Assert.True(x >= -0.5, $"{name} starts off-screen at {x}");
                Assert.True(x + width <= 390.5,
                    $"{name} ends off-screen at {x + width}");
                Assert.True(Math.Abs(x + width / 2 - 195) <= 2,
                    $"{name} center {x + width / 2} != 195");
            }

            var column = view.FindControl<StackPanel>("LoginColumn")!;
            AssertCentered(column, "LoginColumn");
            Assert.True(column.Bounds.Width >= 330,
                $"column width {column.Bounds.Width} < 330 at 390 host");

            AssertCentered(view.FindControl<Border>("EncryptedBadge")!, "badge");

            var passwordBox = view.FindControl<TextBox>("PasswordBox")!;
            AssertCentered(passwordBox, "password box");
            Assert.True(passwordBox.Bounds.Width >= 300,
                $"password box width {passwordBox.Bounds.Width} < 300");

            var unlock = view.FindControl<Button>("UnlockButton")!;
            Assert.True(unlock.IsEffectivelyVisible);
            AssertCentered(unlock, "unlock button");
            Assert.True(unlock.Bounds.Width >= 300,
                $"unlock width {unlock.Bounds.Width} < 300");

            AssertCentered(view.FindControl<Border>("ForgotCard")!, "forgot card");
            AssertCentered(view.FindControl<Grid>("FooterGrid")!, "footer");

            var dir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(dir, "book-login-390.png"));
            }

            window.Close();
        });
    }

    [HostedFact]
    public void BookLoginView_WrongPassword_ErrorStateShows()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            Password = BookPassword,
        };
        var login = new BookLoginViewModel(session) { BookName = "我的日记" };
        RunSync(() =>
        {
            var view = new BookLoginView { DataContext = login };
            var window = new Window { Content = view, Width = 400, Height = 860 };
            window.Show();
            PumpDispatcher(300);

            var passwordBox = view.GetVisualDescendants().OfType<TextBox>().Single();
            passwordBox.Text = "wrong-password";
            var submit = view.GetVisualDescendants().OfType<Button>()
                .First(button => ReferenceEquals(button.Command, login.SubmitCommand));
            submit.Command!.Execute(null);
            PumpUntil(() => login.HasError, "the wrong-password error");

            Assert.Contains("口令错误，请重试。", VisibleTexts(view));
            Assert.False(session.IsUnlocked);
            window.Close();
        });
    }

    [Fact]
    public async Task BookLogin_ThrottleWait_DisablesSubmit_UntilCountdownEnds()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            Password = BookPassword,
        };
        var login = new BookLoginViewModel(session) { Password = "wrong-password" };

        // Three free attempts, the fourth starts the throttle wait.
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(DiaryUnlockResult.WrongPassword, await login.SubmitCoreAsync());
        }

        await WaitUntilAsync(() => login.HasWait, "the throttle countdown to show");
        Assert.False(login.CanSubmit);

        // The 2-second wait expires and the form goes live again.
        await WaitUntilAsync(() => login.CanSubmit, "the throttle wait to expire");
        Assert.False(login.HasWait);
    }

    // ---- Book-creation visual landing -------------------------------

    [HostedFact]
    public void WizardView_SlimCreate_NoNameNoCover_StrengthLineAndGate()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create(firstUseWizardPending: true);
            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 860 };
            window.Show();
            PumpUntil(() => fixture.Shell.IsBookSetupWizardOpen, "the wizard overlay to open");
            var wizard = fixture.Shell.BookSetupWizard!;
            var wizardView = view.GetVisualDescendants().OfType<BookSetupWizardView>().Single();
            // Choice first (approved onboarding mockup): slogan +
            // two big choices, no back button on the first screen.
            Assert.Equal(BookSetupWizardStep.Choose, wizard.Step);
            var chooseTexts = VisibleTexts(wizardView);
            Assert.Contains("你的日子和工具，锁在自己手里。", chooseTexts);
            Assert.Contains("第一次用时光", chooseTexts);
            // The join card shows only when a sync center is wired
            // (production DI always wires one; this bare fixture
            // does not) — its copy is pinned by OnboardingRenderTests.
            Assert.Equal(wizard.ShowJoinOption,
                chooseTexts.Contains("已在手机或其他电脑用过"));
            wizard.ChooseCreateCommand.Execute(null);
            PumpDispatcher(200);

            // Slim create: no book-name input, no cover preview, no
            // strength meter — password + confirm, one-line
            // strength, forget line + scope small print + tick
            // resident, create gated until everything holds. The
            // book keeps the default name.
            Assert.DoesNotContain(
                wizardView.GetVisualDescendants().OfType<BookCoverView>(),
                cover => cover.IsEffectivelyVisible);
            Assert.DoesNotContain(
                wizardView.GetVisualDescendants().OfType<PasswordStrengthMeterView>(),
                meter => meter.IsEffectivelyVisible);
            Assert.Equal("我的日记", wizard.BookName);
            var create = FindButtonByCommand(wizardView, wizard.CreateBookCommand);
            Assert.False(create.IsEnabled);
            var texts = VisibleTexts(wizardView);
            Assert.Contains("设一个日记口令", texts);
            Assert.Contains(DiaryEncryptionCopy.ForgetIsUnrecoverable, texts);
            Assert.Contains(DiaryEncryptionCopy.TitleAndAttachmentNamesNotEncrypted, texts);

            // Typed password: the one-line strength readout shows;
            // a mismatched confirmation shows the inline red line;
            // create still gated on the manual tick.
            wizard.Password = "Abcdefgh12345!";
            wizard.PasswordConfirm = "different password";
            PumpDispatcher(200);
            Assert.Contains(wizard.StrengthLineText, VisibleTexts(wizardView));
            Assert.Contains("两次输入的口令不一致。", VisibleTexts(wizardView));
            Assert.False(create.IsEnabled);

            wizard.PasswordConfirm = "Abcdefgh12345!";
            PumpDispatcher(200);
            Assert.DoesNotContain("两次输入的口令不一致。", VisibleTexts(wizardView));
            Assert.False(create.IsEnabled);

            var checkbox = wizardView.GetVisualDescendants().OfType<CheckBox>()
                .First(c => Equals(c.Content, wizard.ForgetCheckboxCopy));
            checkbox.IsChecked = true;
            PumpDispatcher(200);
            Assert.True(create.IsEnabled);

            // Clearing the password closes the gate again; the
            // forget line and tick stay resident (no plaintext
            // path to fall back to).
            wizard.Password = string.Empty;
            PumpDispatcher(200);
            Assert.True(checkbox.IsEffectivelyVisible);
            Assert.False(create.IsEnabled);
            window.Close();
        });
    }

    [HostedFact]
    public void ManagementSetupView_SharedVisual_DisclosureMeterAckGate()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 860 };
            window.Show();
            PumpDispatcher(300);
            fixture.Shell.SelectedTab = 3;
            PumpDispatcher(200);
            FindButtonByCommand(view, fixture.Shell.Profile.OpenBookCommand)
                .Command!.Execute(null);
            PumpDispatcher(400);

            var management = fixture.Shell.DiaryEncryption!;
            var managementView = view.GetVisualDescendants()
                .OfType<DiaryEncryptionView>().Single();
            Assert.True(managementView.IsEffectivelyVisible);
            Assert.Equal(DiaryEncryptionPage.Setup, management.Page);

            // Same visual as book creation; only the heading and the
            // main-button copy are swapped for the existing book.
            var texts = VisibleTexts(managementView);
            Assert.Contains("为《My Diary》设置口令", texts);
            Assert.Contains("设置口令前请确认", texts);
            Assert.Contains(DiaryEncryptionCopy.ForgetIsUnrecoverable, texts);
            Assert.Contains(DiaryEncryptionCopy.TitleAndAttachmentNamesNotEncrypted, texts);
            var cover = managementView.GetVisualDescendants()
                .OfType<BookCoverView>().Single();
            Assert.False(cover.ShowLock);

            var setup = FindButtonByCommand(managementView, management.SetupCommand);
            Assert.False(setup.IsEnabled);

            management.SetupPassword = "Abcdefgh12345!";
            PumpDispatcher(200);
            var meter = managementView.GetVisualDescendants()
                .OfType<PasswordStrengthMeterView>().Single();
            Assert.Equal(3, meter.Score);
            Assert.False(setup.IsEnabled);

            var checkbox = managementView.GetVisualDescendants().OfType<CheckBox>()
                .First(box => box.Content as string
                    == DiaryEncryptionCopy.ForgetConfirmationCheckbox);
            checkbox.IsChecked = true;
            PumpDispatcher(200);
            Assert.True(management.CanSetup);
            Assert.True(setup.IsEnabled);
            window.Close();
        });
    }

    // ---- §五 acceptance: unlock once, straight through --------------

    [Fact]
    public async Task UnlockOnce_TabCycle_NeverReprompts()
    {
        var fixture = MobileShellFixture.Create(configureSession: session =>
        {
            session.HasEncryption = true;
            session.IsUnlocked = false;
            session.Password = BookPassword;
        });
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Shell.IsBookLoginVisible, "the login page to present");

        var login = fixture.Shell.BookLogin!;
        login.Password = BookPassword;
        Assert.Equal(DiaryUnlockResult.Success, await login.SubmitCoreAsync());
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.IsBookLoginVisible, "the login round to finish");

        // List / favorites / search / profile / back to list: the
        // foreground session never asks again (§五.3).
        foreach (var tab in new[] { 1, 2, 3, 0 })
        {
            fixture.Shell.SelectedTab = tab;
            Assert.False(fixture.Shell.IsBookLoginVisible);
            Assert.Null(fixture.Shell.BookGate.Pending);
        }

        Assert.True(fixture.Shell.ShowDiaryTabContent);
        fixture.Shell.SelectedTab = 1;
        Assert.True(fixture.Shell.ShowFavoritesTabContent);
        fixture.Shell.SelectedTab = 2;
        Assert.True(fixture.Shell.ShowSearchTabContent);
    }

    // ---- §五 acceptance on a real store -----------------------------

    [Fact]
    public async Task WizardCreateEncrypted_Restart_LoginUnlock_Readable()
    {
        var path = NewDatabasePath();
        var (repository, session, service) = RealStore(path);
        var wizard = new BookSetupWizardViewModel(
            repository, new FakeSettingsService(), session, service);

        Assert.True(await wizard.TryOpenAsync());
        wizard.BookName = "我的日记";
        wizard.Password = "correct horse battery";
        wizard.PasswordConfirm = "correct horse battery";
        wizard.ForgetAcknowledged = true;
        await wizard.CreateBookCommand.ExecuteAsync(null);
        Assert.False(wizard.IsOpen);
        Assert.True(session.HasEncryption);
        Assert.True(session.IsUnlocked);

        var book = await repository.GetDefaultBookAsync();
        Assert.Equal("我的日记", book.Name);
        await repository.SaveAsync(new DiaryEntry
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            Title = "第一篇",
            Content = "<p>秘密正文</p>",
            DiaryDate = DateOnly.FromDateTime(DateTime.Today),
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        });

        // Kill and reopen: a fresh session over the same store is
        // locked and must go through the book login page (§五.1).
        var (repository2, session2, _) = RealStore(path);
        await session2.InitializeAsync();
        Assert.True(session2.HasEncryption);
        Assert.False(session2.IsUnlocked);
        var locked = await repository2.ListAsync();
        Assert.DoesNotContain("秘密正文", locked.Single().Content);

        var login = new BookLoginViewModel(session2, repository: repository2);
        await login.BeginRoundAsync();
        Assert.Equal("我的日记", login.BookName);
        Assert.Contains("我的日记", login.TitleText);

        login.Password = "wrong-password";
        Assert.Equal(DiaryUnlockResult.WrongPassword, await login.SubmitCoreAsync());
        Assert.True(login.HasError);

        login.Password = "correct horse battery";
        Assert.Equal(DiaryUnlockResult.Success, await login.SubmitCoreAsync());
        var readable = await repository2.ListAsync();
        Assert.Contains("秘密正文", readable.Single().Content);
    }

    [Fact]
    public async Task ManagementSetup_BulkEncrypts_RestartLocked_UnlockReadable()
    {
        var path = NewDatabasePath();
        var (repository, session, service) = RealStore(path);
        var book = await repository.GetDefaultBookAsync();
        for (var i = 0; i < 3; i++)
        {
            await repository.SaveAsync(new DiaryEntry
            {
                Id = Guid.NewGuid(),
                BookId = book.Id,
                Title = $"旧日记{i}",
                Content = $"<p>明文正文{i}</p>",
                DiaryDate = DateOnly.FromDateTime(DateTime.Today),
                CreatedAt = DateTimeOffset.Now,
                UpdatedAt = DateTimeOffset.Now,
            });
        }

        // Existing user: set the password from diary-book management
        // — the same setup / bulk job as B3 (§五.2).
        var management = new DiaryEncryptionViewModel(
            session, service, repository: repository);
        await management.PrepareAsync();
        Assert.Equal(DiaryEncryptionPage.Setup, management.Page);
        management.SetupPassword = "correct horse battery";
        management.SetupPasswordConfirm = "correct horse battery";
        management.ForgetAcknowledged = true;
        await management.SetupCommand.ExecuteAsync(null);
        Assert.Equal(DiaryEncryptionPage.Status, management.Page);

        await WaitUntilAsync(
            () => service.BulkJob.State == DiaryBulkJobState.Completed,
            "the bulk encryption job to complete");
        var encrypted = await repository.ListAsync();
        Assert.All(encrypted, entry => Assert.True(entry.IsEncrypted));

        var (repository2, session2, _) = RealStore(path);
        await session2.InitializeAsync();
        Assert.True(session2.HasEncryption);
        Assert.False(session2.IsUnlocked);

        var login = new BookLoginViewModel(session2, repository: repository2);
        await login.BeginRoundAsync();
        login.Password = "correct horse battery";
        Assert.Equal(DiaryUnlockResult.Success, await login.SubmitCoreAsync());
        var readable = await repository2.ListAsync();
        Assert.All(readable, entry => Assert.Contains("明文正文", entry.Content));
    }

    // ---- helpers ------------------------------------------------------

    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");

    private static (SqliteDiaryRepository Repository, DiaryEncryptionSession Session,
        DiaryEncryptionService Service) RealStore(string path)
    {
        var repository = new SqliteDiaryRepository(new StorageOptions(path));
        var session = new DiaryEncryptionSession(repository);
        repository.EncryptionSession = session;
        var service = new DiaryEncryptionService(
            session, repository, repository, repository,
            new DiaryBulkEncryptionJob(session, repository),
            new DiarySearchIndexRebuildJob(session, repository));
        return (repository, session, service);
    }

    private static List<string?> VisibleTexts(Control root) =>
        root.GetVisualDescendants().OfType<TextBlock>()
            .Where(block => block.IsEffectivelyVisible)
            .Select(block => block.Text)
            .ToList();

    private static Button FindButtonByCommand(Control root, object command) =>
        root.GetVisualDescendants().OfType<Button>()
            .First(button => ReferenceEquals(button.Command, command));

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            await Task.Delay(50);
        }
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

    private static void PumpUntil(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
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
