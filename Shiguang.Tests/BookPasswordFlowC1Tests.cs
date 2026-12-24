using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuX.Core.Aot.Localization;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// C1 eDiary-style alignment: the first-use book-creation wizard
/// (fail-safe detection, optional password, acknowledgement gating),
/// diary-book management replacing the diary-encryption entry on both
/// shells, and the bookId threading placeholder. View-level scenarios
/// run the real <see cref="MobileMainView"/> on the shell fixture,
/// whose topology now mirrors production DI for the wizard and the
/// management view-model (single shared instances behind the shell).
/// </summary>
public sealed class BookPasswordFlowC1Tests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    // ---- First-use detection: fail-safe signal matrix ----------------

    [Fact]
    public async Task Wizard_FreshInstall_Opens()
    {
        var fixture = WizardFixture.Create();

        Assert.True(await fixture.Wizard.TryOpenAsync());
        Assert.True(fixture.Wizard.IsOpen);
        // Not completed yet: the flag must stay unset until creation.
        Assert.False(await fixture.Settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false));
    }

    [Fact]
    public async Task Wizard_CompletedFlag_NeverOpens()
    {
        var fixture = WizardFixture.Create();
        await fixture.Settings.SetAsync(SettingKeys.BookSetupWizardCompleted, true);

        Assert.False(await fixture.Wizard.TryOpenAsync());
        Assert.False(fixture.Wizard.IsOpen);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("deletedEntries")]
    [InlineData("encryption")]
    [InlineData("vault")]
    [InlineData("pin")]
    [InlineData("renamedBook")]
    [InlineData("category")]
    [InlineData("tag")]
    [InlineData("readerBook")]
    [InlineData("nickname")]
    [InlineData("theme")]
    public async Task Wizard_ExistingUseSignal_NeverOpens_AndRetiresWizard(string signal)
    {
        var fixture = WizardFixture.Create();
        switch (signal)
        {
            case "entries":
                fixture.Repository.Entries.Add(new DiaryEntry { BookId = fixture.Repository.Book.Id });
                break;
            case "deletedEntries":
                fixture.Repository.Entries.Add(new DiaryEntry
                {
                    BookId = fixture.Repository.Book.Id,
                    DeletedAt = DateTimeOffset.UtcNow,
                });
                break;
            case "encryption":
                fixture.Session.HasEncryption = true;
                break;
            case "vault":
                fixture.Vault.HasVault = true;
                break;
            case "pin":
                await fixture.Settings.SetAsync(SettingKeys.AppLockPinHash, "record");
                break;
            case "renamedBook":
                fixture.Repository.Book.Name = "工作日记";
                break;
            case "category":
                fixture.Categories.Items.Add(new DiaryCategory { Name = "生活" });
                break;
            case "tag":
                fixture.Tags.Tags.Add(new DiaryTag { Name = "旅行" });
                break;
            case "readerBook":
                var bookId = Guid.NewGuid();
                fixture.Reader.Books[bookId] = new ReaderBookRecord { Id = bookId, Title = "小说" };
                break;
            case "nickname":
                await fixture.Settings.SetAsync(SettingKeys.ProfileNickname, "小明");
                break;
            case "theme":
                await fixture.Settings.SetAsync(SettingKeys.AppTheme, "Light");
                break;
        }

        Assert.False(await fixture.Wizard.TryOpenAsync());
        Assert.False(fixture.Wizard.IsOpen);
        // Retired permanently: even if the signal later disappears
        // (entries deleted, PIN removed), the wizard stays away.
        Assert.True(await fixture.Settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false));
    }

    [Fact]
    public async Task Wizard_CheckFailure_SuppressesWithoutRetiring()
    {
        var fixture = WizardFixture.Create();
        fixture.Repository.ThrowOnList = true;

        Assert.False(await fixture.Wizard.TryOpenAsync());
        Assert.False(fixture.Wizard.IsOpen);
        // A transient failure must not retire the wizard for a genuine
        // new user — but it also must not intercept this launch.
        Assert.False(await fixture.Settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false));
    }

    // ---- Wizard creation flows ----------------------------------------

    [Fact]
    public async Task Wizard_EmptyPassword_CannotCreate()
    {
        var fixture = WizardFixture.Create();
        Assert.True(await fixture.Wizard.TryOpenAsync());
        fixture.Wizard.BookName = "  我的旅行日记  ";

        // Mandatory password (2026-12-13 ruling): no password, no
        // creation — there is no plaintext-book path.
        Assert.False(fixture.Wizard.HasPasswordInput);
        Assert.False(fixture.Wizard.CanCreate);

        await fixture.Wizard.CreateBookCommand.ExecuteAsync(null);

        Assert.True(fixture.Wizard.IsOpen);
        Assert.Equal("My Diary", fixture.Repository.Book.Name);
        Assert.False(await fixture.Settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false));
        Assert.Empty(fixture.Service.SetupCalls);
    }

    [Fact]
    public async Task Wizard_CreateWithPassword_RequiresAcknowledgement_ThenSetsUpForBook()
    {
        var fixture = WizardFixture.Create();
        Assert.True(await fixture.Wizard.TryOpenAsync());
        fixture.Wizard.BookName = "秘密日记";
        fixture.Wizard.Password = "correct horse battery";
        fixture.Wizard.PasswordConfirm = "correct horse battery";

        // Password typed: extras appear and the tick gates creation.
        Assert.True(fixture.Wizard.HasPasswordInput);
        Assert.False(fixture.Wizard.CanCreate);
        await fixture.Wizard.CreateBookCommand.ExecuteAsync(null);
        Assert.True(fixture.Wizard.IsOpen);
        Assert.Empty(fixture.Service.SetupCalls);

        fixture.Wizard.ForgetAcknowledged = true;
        Assert.True(fixture.Wizard.CanCreate);
        await fixture.Wizard.CreateBookCommand.ExecuteAsync(null);

        Assert.False(fixture.Wizard.IsOpen);
        var call = Assert.Single(fixture.Service.SetupCalls);
        Assert.Equal(fixture.Repository.Book.Id, call.BookId);
        Assert.True(call.Acknowledged);
        Assert.Equal(1, fixture.Service.BulkStartCount);
        Assert.Equal("秘密日记", fixture.Repository.Book.Name);
        Assert.True(await fixture.Settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false));
        Assert.Equal(string.Empty, fixture.Wizard.Password);
    }

    [Fact]
    public async Task Wizard_ShortOrMismatchedPassword_CannotCreate_WithoutSideEffects()
    {
        var fixture = WizardFixture.Create();
        Assert.True(await fixture.Wizard.TryOpenAsync());
        fixture.Wizard.BookName = "新本子";
        fixture.Wizard.Password = "short";
        fixture.Wizard.PasswordConfirm = "short";
        fixture.Wizard.ForgetAcknowledged = true;

        // Too short: the create gate itself stays closed.
        Assert.False(fixture.Wizard.CanCreate);
        await fixture.Wizard.CreateBookCommand.ExecuteAsync(null);

        Assert.True(fixture.Wizard.IsOpen);
        // No rename, no setup, no completion: the wizard stays usable
        // and the first-use check still sees an untouched book.
        Assert.Equal("My Diary", fixture.Repository.Book.Name);
        Assert.Empty(fixture.Service.SetupCalls);
        Assert.False(await fixture.Settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false));

        fixture.Wizard.Password = "long enough password";
        fixture.Wizard.PasswordConfirm = "different password";
        Assert.False(fixture.Wizard.CanCreate);
        await fixture.Wizard.CreateBookCommand.ExecuteAsync(null);
        Assert.True(fixture.Wizard.IsOpen);
        Assert.Empty(fixture.Service.SetupCalls);

        // Matching confirmation opens the gate.
        fixture.Wizard.PasswordConfirm = "long enough password";
        Assert.True(fixture.Wizard.CanCreate);
    }

    [Fact]
    public async Task Wizard_ClearingPassword_BlocksCreateAgain()
    {
        var fixture = WizardFixture.Create();
        Assert.True(await fixture.Wizard.TryOpenAsync());
        fixture.Wizard.Password = "correct horse battery";
        fixture.Wizard.PasswordConfirm = "correct horse battery";
        fixture.Wizard.ForgetAcknowledged = true;
        Assert.True(fixture.Wizard.CanCreate);

        fixture.Wizard.Password = string.Empty;

        Assert.False(fixture.Wizard.HasPasswordInput);
        Assert.False(fixture.Wizard.CanCreate);
    }

    [Fact]
    public async Task Wizard_ChooseStep_BackKeepsWizardOpen_NoSkip()
    {
        // Approved onboarding mockup: no skip, no guest mode. The
        // choice step has no back/dismiss path — WizardBack there
        // is a no-op and the wizard stays open on Choose.
        var fixture = WizardFixture.Create();
        Assert.True(await fixture.Wizard.TryOpenAsync());
        Assert.Equal(BookSetupWizardStep.Choose, fixture.Wizard.Step);
        Assert.False(fixture.Wizard.ShowBackButton);

        fixture.Wizard.WizardBackCommand.Execute(null);

        Assert.True(fixture.Wizard.IsOpen);
        Assert.Equal(BookSetupWizardStep.Choose, fixture.Wizard.Step);
        Assert.False(await fixture.Settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false));

        // Dismiss survives only as an internal reset (no UI path):
        // it keeps the flag unset, so a still-fresh install is
        // offered the wizard again next launch.
        fixture.Wizard.DismissCommand.Execute(null);
        Assert.False(fixture.Wizard.IsOpen);
        Assert.False(await fixture.Settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false));
        Assert.True(await fixture.Wizard.TryOpenAsync());
    }

    [Fact]
    public async Task Wizard_PasswordMismatch_ShowsInlineLine()
    {
        var fixture = WizardFixture.Create();
        Assert.True(await fixture.Wizard.TryOpenAsync());
        fixture.Wizard.ChooseCreateCommand.Execute(null);
        Assert.True(fixture.Wizard.ShowBackButton);

        fixture.Wizard.Password = "correct horse battery";
        Assert.False(fixture.Wizard.ShowPasswordMismatch);

        fixture.Wizard.PasswordConfirm = "different password";
        Assert.True(fixture.Wizard.ShowPasswordMismatch);
        Assert.False(fixture.Wizard.CanCreate);

        fixture.Wizard.PasswordConfirm = "correct horse battery";
        Assert.False(fixture.Wizard.ShowPasswordMismatch);
    }

    // ---- Diary-book management view-model -----------------------------

    [Fact]
    public async Task Management_Prepare_LoadsBookCard_AndSetupNamesTheBook()
    {
        var fixture = WizardFixture.Create();
        fixture.Repository.Book.Name = "我的日记";
        fixture.Repository.Entries.Add(new DiaryEntry { BookId = fixture.Repository.Book.Id });
        fixture.Repository.Entries.Add(new DiaryEntry { BookId = fixture.Repository.Book.Id });
        var management = new DiaryEncryptionViewModel(
            fixture.Session, fixture.Service, repository: fixture.Repository);

        await management.PrepareAsync();

        Assert.Equal(DiaryEncryptionPage.Setup, management.Page);
        Assert.Equal("我的日记", management.BookName);
        Assert.Equal(2, management.BookEntryCount);
        Assert.Contains("我的日记", management.SetupTitleText);
        Assert.Contains("设置口令", management.SetupTitleText);
        Assert.Equal(DiaryEncryptionCopy.PinAndDiaryPasswordAreDifferentLocks, management.PinLockCopy);
        Assert.Contains("附件文件本身", management.ScopeDisclosureCopy);
    }

    [Fact]
    public async Task Management_Setup_PassesBookId_AndStartsBulkJob()
    {
        var fixture = WizardFixture.Create();
        var management = new DiaryEncryptionViewModel(
            fixture.Session, fixture.Service, repository: fixture.Repository);
        await management.PrepareAsync();
        management.SetupPassword = "correct horse battery";
        management.SetupPasswordConfirm = "correct horse battery";
        management.ForgetAcknowledged = true;

        await management.SetupCommand.ExecuteAsync(null);

        var call = Assert.Single(fixture.Service.SetupCalls);
        Assert.Equal(fixture.Repository.Book.Id, call.BookId);
        Assert.Equal(DiaryEncryptionPage.Status, management.Page);
        Assert.Equal(1, fixture.Service.BulkStartCount);
    }

    [Fact]
    public async Task Management_ChangePassword_PassesBookId()
    {
        var fixture = WizardFixture.Create();
        fixture.Session.HasEncryption = true;
        fixture.Session.IsUnlocked = true;
        var management = new DiaryEncryptionViewModel(
            fixture.Session, fixture.Service, repository: fixture.Repository);
        await management.PrepareAsync();
        Assert.Equal(DiaryEncryptionPage.Status, management.Page);

        management.OpenChangePasswordCommand.Execute(null);
        Assert.Equal(DiaryEncryptionPage.ChangePassword, management.Page);
        management.ChangeCurrentPassword = "old password";
        management.ChangeNewPassword = "new password here";
        management.ChangeNewPasswordConfirm = "new password here";
        await management.ChangePasswordCommand.ExecuteAsync(null);

        var call = Assert.Single(fixture.Service.ChangeCalls);
        Assert.Equal(fixture.Repository.Book.Id, call.BookId);
        Assert.Equal(DiaryEncryptionPage.Status, management.Page);
    }

    [Fact]
    public void Copy_PinLine_AndScopeDisclosure_ArePresent()
    {
        Assert.Contains("两把不同的锁", DiaryEncryptionCopy.PinAndDiaryPasswordAreDifferentLocks);
        Assert.Contains("附件文件本身", DiaryEncryptionCopy.TitleAndAttachmentNamesNotEncrypted);
        Assert.Contains("附件文件名也加密", DiaryEncryptionCopy.TitleAndAttachmentNamesNotEncrypted);
    }

    // ---- Real store: rename + bookId guard ---------------------------

    [Fact]
    public async Task Repository_RenameBook_PersistsName()
    {
        var path = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
        var repository = new SqliteDiaryRepository(new StorageOptions(path));
        var book = await repository.GetDefaultBookAsync();
        Assert.Equal("My Diary", book.Name);

        await repository.RenameBookAsync(book.Id, "我的日记");

        var renamed = await repository.GetDefaultBookAsync();
        Assert.Equal(book.Id, renamed.Id);
        Assert.Equal("我的日记", renamed.Name);
    }

    [Fact]
    public async Task Service_WrongBookId_ThrowsInsteadOfEncryptingWrongBook()
    {
        var path = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
        var repository = new SqliteDiaryRepository(new StorageOptions(path));
        var session = new DiaryEncryptionSession(repository);
        repository.EncryptionSession = session;
        var service = new DiaryEncryptionService(
            session, repository, repository, repository,
            new DiaryBulkEncryptionJob(session, repository),
            new DiarySearchIndexRebuildJob(session, repository));

        await Assert.ThrowsAsync<ArgumentException>(() => service.SetupAsync(
            "correct horse battery", "correct horse battery",
            forgetAcknowledged: true, bookId: Guid.NewGuid()));
        Assert.False(session.HasEncryption);
    }

    // ---- View level: real mobile shell --------------------------------

    [HostedFact]
    public void Shell_FirstUse_WizardOverlayShows_EmptyPasswordCannotCreate()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create(firstUseWizardPending: true);
            var (view, window) = ShowShell(fixture);
            PumpUntil(() => fixture.Shell.IsBookSetupWizardOpen, "the wizard overlay to open");

            var wizard = fixture.Shell.BookSetupWizard!;
            var wizardView = view.GetVisualDescendants().OfType<BookSetupWizardView>().Single();
            Assert.True(wizardView.IsEffectivelyVisible);
            // First screen (approved onboarding mockup): slogan +
            // two big choices + no-account footer, no back button.
            Assert.Equal(BookSetupWizardStep.Choose, wizard.Step);
            var chooseTexts = wizardView.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsEffectivelyVisible)
                .Select(block => block.Text)
                .ToList();
            Assert.Contains("你的日子和工具，锁在自己手里。", chooseTexts);
            Assert.Contains("第一次用时光", chooseTexts);
            // The join card shows only when a sync center is wired
            // (production DI always wires one; this bare fixture
            // does not) — its copy is pinned by OnboardingRenderTests.
            Assert.Equal(wizard.ShowJoinOption,
                chooseTexts.Contains("已在手机或其他电脑用过"));
            Assert.Contains(wizard.ChooseFooterText, chooseTexts);
            Assert.DoesNotContain(
                wizardView.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.Command, wizard.WizardBackCommand)
                    && button.IsEffectivelyVisible);
            wizard.ChooseCreateCommand.Execute(null);
            PumpDispatcher(200);
            Assert.Equal(BookSetupWizardStep.Create, wizard.Step);
            // Mandatory password: disclosure / tick resident from the
            // start, create disabled until password + confirmation +
            // tick all hold.
            var create = FindButtonByCommand(wizardView, wizard.CreateBookCommand);
            Assert.False(create.IsEnabled);
            var checkbox = wizardView.GetVisualDescendants().OfType<CheckBox>()
                .First(c => Equals(c.Content, wizard.ForgetCheckboxCopy));
            Assert.True(checkbox.IsEffectivelyVisible);

            wizard.Password = "correct horse battery";
            wizard.PasswordConfirm = "correct horse battery";
            PumpDispatcher(200);
            Assert.False(create.IsEnabled);
            checkbox.IsChecked = true;
            PumpDispatcher(200);
            Assert.True(create.IsEnabled);

            create.Command!.Execute(null);
            PumpUntil(() => !fixture.Shell.IsBookSetupWizardOpen, "the wizard to close");
            Assert.True(fixture.SettingsService
                .GetAsync(SettingKeys.BookSetupWizardCompleted, false).GetAwaiter().GetResult());
            window.Close();
        });
    }

    [HostedFact]
    public void Shell_ExistingUser_WizardNeverShows()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture);
            PumpDispatcher(400);

            Assert.False(fixture.Shell.IsBookSetupWizardOpen);
            var wizardView = view.GetVisualDescendants().OfType<BookSetupWizardView>().Single();
            Assert.False(wizardView.IsEffectivelyVisible);
            window.Close();
        });
    }

    [HostedFact]
    public void Shell_ProfileHome_OneBookManagementEntry_NoDiaryEncryptionRow()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture);
            fixture.Shell.SelectedTab = 3;
            PumpDispatcher(300);

            var texts = view.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsEffectivelyVisible)
                .Select(block => block.Text)
                .ToList();
            Assert.Contains("日记本管理", texts);
            Assert.DoesNotContain("日记加密", texts);

            // The management row opens the book page with the shared
            // management view (book card + password sections).
            var row = FindButtonByCommand(view, fixture.Shell.Profile.OpenBookCommand);
            row.Command!.Execute(null);
            PumpDispatcher(400);
            Assert.True(fixture.Shell.Profile.IsBookPage);
            var managementView = view.GetVisualDescendants().OfType<DiaryEncryptionView>().Single();
            Assert.True(managementView.IsEffectivelyVisible);
            var managementTexts = managementView.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsEffectivelyVisible)
                .Select(block => block.Text)
                .ToList();
            Assert.Contains(managementTexts, text => text is not null && text.Contains("多本日记将在后续版本"));
            window.Close();
        });
    }

    [HostedFact]
    public void WizardView_PasswordTyped_DisclosureAndTickAppear_CreateGated()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create(firstUseWizardPending: true);
            var (view, window) = ShowShell(fixture);
            PumpUntil(() => fixture.Shell.IsBookSetupWizardOpen, "the wizard overlay to open");
            var wizard = fixture.Shell.BookSetupWizard!;
            var wizardView = view.GetVisualDescendants().OfType<BookSetupWizardView>().Single();
            wizard.ChooseCreateCommand.Execute(null);
            PumpDispatcher(200);

            wizard.Password = "correct horse battery";
            wizard.PasswordConfirm = "correct horse battery";
            PumpDispatcher(200);

            var checkbox = wizardView.GetVisualDescendants().OfType<CheckBox>()
                .First(c => Equals(c.Content, wizard.ForgetCheckboxCopy));
            Assert.True(checkbox.IsEffectivelyVisible);
            var texts = wizardView.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsEffectivelyVisible)
                .Select(block => block.Text)
                .ToList();
            Assert.Contains(DiaryEncryptionCopy.ForgetIsUnrecoverable, texts);
            Assert.Contains(DiaryEncryptionCopy.TitleAndAttachmentNamesNotEncrypted, texts);
            var create = FindButtonByCommand(wizardView, wizard.CreateBookCommand);
            Assert.False(create.IsEnabled);

            checkbox.IsChecked = true;
            PumpDispatcher(200);
            Assert.True(wizard.ForgetAcknowledged);
            Assert.True(create.IsEnabled);
            window.Close();
        });
    }

    [HostedFact]
    public void DesktopSettingsView_BookManagementRow_NoDiaryEncryptionRow()
    {
        RunSync(() =>
        {
            var settings = new SettingsViewModel(
                new FakeSettingsService(), LocalizationService.Instance);
            var view = new SettingsView { DataContext = settings };
            var window = new Window { Content = view, Width = 420, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            var texts = view.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsEffectivelyVisible)
                .Select(block => block.Text)
                .ToList();
            Assert.Contains("日记本管理", texts);
            Assert.DoesNotContain("日记加密", texts);
            var row = FindButtonByCommand(view, settings.OpenBookManagementCommand);
            var requested = false;
            settings.BookManagementRequested += (_, _) => requested = true;
            row.Command!.Execute(null);
            Assert.True(requested);
            window.Close();
        });
    }

    // ---- helpers --------------------------------------------------------

    private static Button FindButtonByCommand(Avalonia.Visual root, System.Windows.Input.ICommand command)
    {
        var button = root.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(candidate => ReferenceEquals(candidate.Command, command));
        Assert.NotNull(button);
        return button;
    }

    private static (MobileMainView View, Window Window) ShowShell(MobileShellFixture fixture)
    {
        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        PumpDispatcher(200);
        return (view, window);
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

    private sealed record WizardFixture(
        ThrowingFakeDiaryRepository Repository,
        FakeSettingsService Settings,
        StubDiaryEncryptionSession Session,
        StubDiaryEncryptionService Service,
        StubVaultSessionForWizard Vault,
        MutableFakeCategoryRepository Categories,
        FakeTagRepository Tags,
        FakeReaderRepository Reader,
        BookSetupWizardViewModel Wizard)
    {
        public static WizardFixture Create()
        {
            var repository = new ThrowingFakeDiaryRepository();
            var settings = new FakeSettingsService();
            var session = new StubDiaryEncryptionSession();
            var service = new StubDiaryEncryptionService(session);
            var vault = new StubVaultSessionForWizard();
            var categories = new MutableFakeCategoryRepository();
            var tags = new FakeTagRepository();
            var reader = new FakeReaderRepository();
            var wizard = new BookSetupWizardViewModel(
                repository, settings, session, service, vault, categories, tags, reader);
            return new WizardFixture(repository, settings, session, service, vault, categories, tags, reader, wizard);
        }
    }
}

/// <summary>Fake diary repository that can fail reads, for the wizard's fail-safe check.</summary>
internal sealed class ThrowingFakeDiaryRepository : IDiaryRepository
{
    private readonly FakeDiaryRepository _inner = new();

    public bool ThrowOnList { get; set; }

    public List<DiaryEntry> Entries => _inner.Entries;

    public DiaryBook Book => _inner.Book;

    public Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default) =>
        ThrowOnList
            ? throw new InvalidOperationException("store unavailable")
            : _inner.ListAsync(cancellationToken);

    public Task<DiaryBook> GetDefaultBookAsync(CancellationToken cancellationToken = default) =>
        _inner.GetDefaultBookAsync(cancellationToken);

    public Task RenameBookAsync(Guid bookId, string name, CancellationToken cancellationToken = default) =>
        _inner.RenameBookAsync(bookId, name, cancellationToken);

    public Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default) =>
        _inner.ListByDateAsync(date, cancellationToken);

    public Task<IReadOnlyList<DiaryEntry>> ListFilteredAsync(
        Shiguang.Core.Entries.DiaryListFilter filter, CancellationToken cancellationToken = default) =>
        _inner.ListFilteredAsync(filter, cancellationToken);

    public Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        _inner.GetByIdAsync(id, cancellationToken);

    public Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default) =>
        _inner.SaveAsync(entry, cancellationToken);

    public Task UpdateMetadataAsync(DiaryEntry entry, CancellationToken cancellationToken = default) =>
        _inner.UpdateMetadataAsync(entry, cancellationToken);

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        _inner.DeleteAsync(id, cancellationToken);

    public Task<IReadOnlyList<DiaryEntry>> ListDeletedAsync(CancellationToken cancellationToken = default) =>
        _inner.ListDeletedAsync(cancellationToken);

    public Task RestoreAsync(Guid id, CancellationToken cancellationToken = default) =>
        _inner.RestoreAsync(id, cancellationToken);

    public Task DeletePermanentlyAsync(Guid id, CancellationToken cancellationToken = default) =>
        _inner.DeletePermanentlyAsync(id, cancellationToken);
}

internal sealed class MutableFakeCategoryRepository : IDiaryCategoryRepository
{
    public List<DiaryCategory> Items { get; } = [];

    public Task<IReadOnlyList<DiaryCategory>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DiaryCategory>>(Items);

    public Task<DiaryCategory> CreateAsync(string name, CancellationToken cancellationToken = default)
    {
        var category = new DiaryCategory { Name = name };
        Items.Add(category);
        return Task.FromResult(category);
    }

    public Task RenameAsync(Guid id, string name, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

internal sealed class StubDiaryEncryptionSession : IDiaryEncryptionSession
{
    public bool HasEncryption { get; set; }

    public bool IsUnlocked { get; set; }

    /// <summary>When set, only this password unlocks (C2 gate tests); null accepts any (C1 tests).</summary>
    public string? Password { get; set; }

    public int TouchCount { get; private set; }

    public int InitializeCount { get; private set; }

    /// <summary>When set, InitializeAsync waits for it (fail-closed init tests).</summary>
    public TaskCompletionSource? InitializeGate { get; set; }

    public UnlockThrottle Throttle { get; } = new();

    public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

    public DateTimeOffset? LastActivityAt => null;

    public Action<TimeSpan>? UnlockTimingSink { get; set; }

    public event EventHandler? StateChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        InitializeCount++;
        if (InitializeGate is not null)
        {
            await InitializeGate.Task;
        }
    }

    public Task<DiaryUnlockResult> UnlockAsync(string password, CancellationToken cancellationToken = default)
    {
        if (!HasEncryption)
        {
            return Task.FromResult(DiaryUnlockResult.NoEncryption);
        }

        if (UnlockWaitRemaining(DateTimeOffset.UtcNow) > TimeSpan.Zero)
        {
            return Task.FromResult(DiaryUnlockResult.Throttled);
        }

        if (Password is not null && password != Password)
        {
            Throttle.RecordFailure();
            _lastFailureAt = DateTimeOffset.UtcNow;
            return Task.FromResult(DiaryUnlockResult.WrongPassword);
        }

        Throttle.RecordSuccess();
        IsUnlocked = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(DiaryUnlockResult.Success);
    }

    private DateTimeOffset? _lastFailureAt;

    public Task SetupAsync(
        string password,
        VaultKdfParameters? parameters = null,
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        HasEncryption = true;
        IsUnlocked = true;
        Password = password;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task<bool> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        VaultKdfParameters? parameters = null,
        CancellationToken cancellationToken = default,
        Guid bookId = default) => Task.FromResult(true);

    public Task ReloadMetaAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public bool IsAutoLockDue(DateTimeOffset now) => false;

    public TimeSpan UnlockWaitRemaining(DateTimeOffset now)
    {
        if (_lastFailureAt is not { } failedAt)
        {
            return TimeSpan.Zero;
        }

        var remaining = failedAt + Throttle.CurrentDelay - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public void Lock()
    {
        IsUnlocked = false;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Touch(DateTimeOffset? now = null)
    {
        if (IsUnlocked)
        {
            TouchCount++;
        }
    }

    public bool CheckAutoLock(DateTimeOffset now) => false;

    public void NotifyBackgrounded(DateTimeOffset now)
    {
    }

    public bool CheckForegrounded(DateTimeOffset now) => false;

    public string EncryptContent(Guid entryId, string plaintext) => plaintext;

    public string DecryptContent(Guid entryId, string envelopeBase64) => envelopeBase64;

    public string EncryptAccounting(
        Shiguang.Core.Accounting.AccountingEnvelopeDto envelope, string plaintext) => plaintext;

    public string DecryptAccounting(
        Shiguang.Core.Accounting.AccountingEnvelopeDto envelope) => envelope.Cipher;

    public string AccountingFingerprint() => "stub-fingerprint";

    public string ComputeSyncSemanticHash(string label, ReadOnlySpan<byte> canonicalPayload) =>
        throw new NotSupportedException("Sync is not exercised by the stub session.");

    public string ComputeSyncManifestHmac(ReadOnlySpan<byte> canonicalManifestBytes) =>
        throw new NotSupportedException("Sync is not exercised by the stub session.");

    public string SyncKeyFingerprint =>
        throw new NotSupportedException("Sync is not exercised by the stub session.");

    public Task<DiaryKeyAdoptionResult> AdoptRemoteKeyMaterialAsync(
        DiaryEncryptionMetaRecord record, string password,
        string expectedKeyFingerprint, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Sync is not exercised by the stub session.");

    public Task<DiaryKeyAdoptionResult> AlignKeyMaterialAsync(
        DiaryEncryptionMetaRecord record, string password,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Sync is not exercised by the stub session.");

    // ---- Remembered unlock stub surface (F1) ----

    public bool RememberedSupported { get; set; }

    public DiaryKeyCustodyState RememberedState { get; set; } = DiaryKeyCustodyState.Disabled;

    public DiaryRememberedUnlockResult RememberedUnlockResult { get; set; } =
        DiaryRememberedUnlockResult.NotEnabled;

    public int RememberedUnlockAttempts { get; private set; }

    public int ColdStartRememberedAttempts { get; private set; }

    public int SuspendRememberedCount { get; private set; }

    public int ClearRememberedCount { get; private set; }

    public bool IsRememberedUnlockSupported => RememberedSupported;

    public bool RememberedUnlockInvalidatedNoticePending { get; set; }

    public void ConsumeRememberedUnlockInvalidatedNotice() =>
        RememberedUnlockInvalidatedNoticePending = false;

    public bool RememberedUnlockTemporarilyUnavailable { get; set; }

    public Action<string>? RememberedDiagnosticSink { get; set; }

    public Task<DiaryKeyCustodyState> GetRememberedUnlockStateAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(RememberedSupported ? RememberedState : DiaryKeyCustodyState.Unsupported);

    public Task<DiaryRememberedUnlockResult> UnlockRememberedAsync(
        CancellationToken cancellationToken = default)
    {
        RememberedUnlockAttempts++;
        if (!RememberedSupported)
        {
            return Task.FromResult(DiaryRememberedUnlockResult.Unsupported);
        }

        if (RememberedUnlockResult == DiaryRememberedUnlockResult.Success)
        {
            IsUnlocked = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        if (RememberedUnlockResult == DiaryRememberedUnlockResult.PermanentlyInvalidated)
        {
            RememberedUnlockInvalidatedNoticePending = true;
            RememberedState = DiaryKeyCustodyState.Disabled;
        }

        return Task.FromResult(RememberedUnlockResult);
    }

    public Task<DiaryRememberedUnlockResult> TryColdStartRememberedUnlockAsync(
        CancellationToken cancellationToken = default)
    {
        ColdStartRememberedAttempts++;
        return UnlockRememberedAsync(cancellationToken);
    }

    public bool VerifyPassword(string password) =>
        IsUnlocked && (Password is null || password == Password);

    public Task<EnableRememberedUnlockResult> EnableRememberedUnlockAsync(
        CancellationToken cancellationToken = default)
    {
        if (!RememberedSupported)
        {
            return Task.FromResult(EnableRememberedUnlockResult.Unsupported);
        }

        if (!IsUnlocked)
        {
            return Task.FromResult(EnableRememberedUnlockResult.NotUnlocked);
        }

        RememberedState = new DiaryKeyCustodyState(
            true, true, false, DiaryKeyCustodySecurityLevel.TrustedEnvironment, false);
        return Task.FromResult(EnableRememberedUnlockResult.Enabled);
    }

    public Task DisableRememberedUnlockAsync(CancellationToken cancellationToken = default)
    {
        RememberedState = DiaryKeyCustodyState.Disabled;
        return Task.CompletedTask;
    }

    public Task<bool> SuspendRememberedUnlockAsync(CancellationToken cancellationToken = default)
    {
        SuspendRememberedCount++;
        if (RememberedState.IsEnabled)
        {
            RememberedState = RememberedState with { IsSuspended = true };
        }

        return Task.FromResult(true);
    }

    public Task ClearRememberedUnlockAsync(
        CancellationToken cancellationToken = default,
        DiaryKeyCustodyClearReason reason = DiaryKeyCustodyClearReason.CloseEncryption)
    {
        ClearRememberedCount++;
        RememberedState = DiaryKeyCustodyState.Disabled;
        return Task.CompletedTask;
    }
}

internal sealed class StubDiaryEncryptionService : IDiaryEncryptionService
{
    private readonly StubDiaryEncryptionSession _session;

    public StubDiaryEncryptionService(StubDiaryEncryptionSession session)
    {
        _session = session;
        BulkJob = new DiaryBulkEncryptionJob(session, new StubBulkStore());
        RebuildJob = new DiarySearchIndexRebuildJob(session, new StubSearchIndexStore());
    }

    public DiaryBulkEncryptionJob BulkJob { get; }

    public DiarySearchIndexRebuildJob RebuildJob { get; }

    public List<(string Password, bool Acknowledged, Guid BookId)> SetupCalls { get; } = [];

    public List<(string Current, string New, Guid BookId)> ChangeCalls { get; } = [];

    public int BulkStartCount { get; private set; }

    public async Task<DiaryPasswordSetupResult> SetupAsync(
        string password,
        string confirmation,
        bool forgetAcknowledged,
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        SetupCalls.Add((password, forgetAcknowledged, bookId));
        await _session.SetupAsync(password, cancellationToken: cancellationToken, bookId: bookId);
        return DiaryPasswordSetupResult.Success;
    }

    public Task<DiaryPasswordChangeResult> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        string confirmation,
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        ChangeCalls.Add((currentPassword, newPassword, bookId));
        return Task.FromResult(DiaryPasswordChangeResult.Success);
    }

    public Task<DiaryBulkJobResult> StartBulkEncryptionAsync(CancellationToken cancellationToken = default)
    {
        BulkStartCount++;
        return Task.FromResult(new DiaryBulkJobResult(
            DiaryBulkJobDirection.Encrypt, DiaryBulkJobState.Completed, 0, 0, 0, 0));
    }

    public Task<DiaryPlaintextBackup> BuildPlaintextBackupAsync(
        CancellationToken cancellationToken = default,
        Guid bookId = default) =>
        Task.FromResult(new DiaryPlaintextBackup(string.Empty, []));

    private sealed class StubBulkStore : IDiaryBulkEncryptionStore
    {
        public Task<IReadOnlyList<DiaryBulkRow>> ListPlaintextRowsAsync(int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiaryBulkRow>>([]);

        public Task<IReadOnlyList<DiaryBulkRow>> ListEncryptedRowsAsync(int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiaryBulkRow>>([]);

        public Task<bool> TryEncryptRowAsync(Guid id, string envelopeBase64, string rawUpdatedAt, string originalPlaintext, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> TryDecryptRowAsync(Guid id, string plaintext, string rawUpdatedAt, string originalEnvelope, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<int> CountPlaintextRowsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> CountEncryptedRowsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task VacuumAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubSearchIndexStore : IDiarySearchIndexStore
    {
        public Task<IReadOnlyList<DiarySearchIndexRow>> ListUnindexedEncryptedRowsAsync(int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiarySearchIndexRow>>([]);

        public Task<int> CountUnindexedEncryptedRowsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> CountLiveEncryptedRowsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task UpsertIndexRowAsync(Guid entryId, string plaintextContent, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<int> ClearEncryptedIndexRowsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task VacuumAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

internal sealed class StubVaultSessionForWizard : IVaultSession
{
    public bool HasVault { get; set; }

    public bool IsUnlocked => false;

    public UnlockThrottle Throttle { get; } = new();

    public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

    public DateTimeOffset? LastActivityAt => null;

    public event EventHandler? StateChanged
    {
        add { }
        remove { }
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<VaultUnlockResult> UnlockAsync(string masterPassword, CancellationToken cancellationToken = default) =>
        Task.FromResult(VaultUnlockResult.Success);

    public TimeSpan UnlockWaitRemaining(DateTimeOffset now) => TimeSpan.Zero;

    public Task<bool> ChangeMasterPasswordAsync(
        string currentMasterPassword, string newMasterPassword, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public void Lock()
    {
    }

    public void Touch(DateTimeOffset? now = null)
    {
    }

    public bool CheckAutoLock(DateTimeOffset now) => false;

    public void NotifyBackgrounded(DateTimeOffset now)
    {
    }

    public bool CheckForegrounded(DateTimeOffset now) => false;

    public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext) => throw new NotSupportedException();

    public byte[] DecryptPayload(ReadOnlySpan<byte> blob) => throw new NotSupportedException();
}
