using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>First-run wizard steps: choose first, then create or join.</summary>
public enum BookSetupWizardStep
{
    /// <summary>「新建日记本」/「加入已有同步库」二选一 (the first screen).</summary>
    Choose,

    /// <summary>Name + mandatory password, the original C1 form.</summary>
    Create,

    /// <summary>WebDAV configure → disclosure → diary-password join (hosted sync center).</summary>
    Join,
}

/// <summary>
/// The first-use wizard (C1, eDiary-style alignment plan
/// §2.1 entry A): step one is a plain choice — create a new
/// diary book here, or join the sync library another device
/// already created (user ruling 2026-12-19: a new phone must
/// not be forced to set a fresh password before it may sync).
/// The create arm names the book and sets its password in the
/// same step — the password is mandatory (user ruling
/// 2026-12-13: no plaintext book, so synced data is always
/// ciphertext); creation requires a long-enough password, a matching
/// confirmation and the forget acknowledgement. The join arm
/// hosts the shared sync-center view-model, so configure /
/// disclosure / join assessment stay single-sourced: an
/// existing server library routes straight to entering that
/// library's diary password (no local book first), accounting
/// follows the single master switch automatically, and the
/// vault still joins only via master-password verification in
/// the vault panel. One view-model for both shells (mobile
/// full-screen overlay, desktop whole-window overlay); the shells
/// only host it and react to <see cref="Completed"/>. There is no
/// skip and no guest mode (approved PC onboarding mockup
/// 2026-12-24): the choice step has no back/dismiss path — on
/// desktop closing the window quits, on mobile the system back
/// leaves the app with the wizard still open.
///
/// First-use detection is fail-safe by construction: the wizard opens
/// only when EVERY existing-use signal is absent — no completion flag,
/// no diary encryption, no vault, no live or deleted entries, the book
/// still carries the migrator's untouched default name, no categories /
/// tags / reader books, and no user-written string settings (PIN hash,
/// nickname, theme, …). Any signal present means an existing user: the
/// wizard never opens and the completion flag is persisted so it can
/// never intercept them later (e.g. after they delete every entry).
/// Any error while checking also suppresses the wizard for that launch
/// (without persisting the flag, so a transient failure retries next
/// launch) — missing the wizard once is recoverable through book
/// management, intercepting an existing user is not.
/// </summary>
public sealed partial class BookSetupWizardViewModel : LocalizedViewModelBase
{
    /// <summary>The name the v2 migrator gives the implicitly created sole book; any other name means somebody already named it.</summary>
    private const string UntouchedBookName = "My Diary";

    /// <summary>Sentinel for "this string setting was never written" (settings writes are all user actions).</summary>
    private const string UnsetSetting = "\0unset";

    private static readonly string[] UserWrittenStringSettings =
    [
        SettingKeys.ProfileNickname,
        SettingKeys.AppLockPinHash,
        SettingKeys.AppTheme,
        SettingKeys.EditorFontFamily,
        SettingKeys.ReminderWritingText,
        SettingKeys.NewEntryEditorMode,
    ];

    private readonly IDiaryRepository _repository;
    private readonly ISettingsService _settings;
    private readonly IDiaryEncryptionSession _session;
    private readonly IDiaryEncryptionService _service;
    private readonly IVaultSession? _vaultSession;
    private readonly IDiaryCategoryRepository? _categories;
    private readonly IDiaryTagRepository? _tags;
    private readonly IReaderRepository? _readerBooks;
    private readonly SyncSettingsViewModel? _sync;
    private Guid _bookId;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private BookSetupWizardStep _step = BookSetupWizardStep.Choose;

    [ObservableProperty]
    private string _bookName = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _passwordConfirm = string.Empty;

    /// <summary>The manual forget = unrecoverable tick; always shown and required before creation.</summary>
    [ObservableProperty]
    private bool _forgetAcknowledged;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _showPassword;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    /// <summary>
    /// "记住解锁，冷启动自动进入" checkbox (F2). The wizard is the
    /// NEW-book path, so it defaults checked per the approved E1
    /// policy, with the downgrade disclosure resident beside it;
    /// unticking creates the book without remembered unlock. The
    /// management page's existing-user setup form defaults
    /// unchecked instead.
    /// </summary>
    [ObservableProperty]
    private bool _rememberUnlock = RememberUnlockDefaults.DefaultCheckedForNewBook;

    /// <summary>
    /// Which disclosure narrative to show beside the checkbox:
    /// Windows DPAPI gets its own wording plus the separate
    /// weaker-tier sentence (review M8). Defaults from the OS;
    /// settable for tests.
    /// </summary>
    public bool UseWindowsDpapiDisclosure { get; set; } = OperatingSystem.IsWindows();

    /// <summary>macOS Keychain gets the desktop narrative plus its own weaker-tier sentence.</summary>
    public bool UseMacKeychainDisclosure { get; set; } = OperatingSystem.IsMacOS();

    public BookSetupWizardViewModel(
        IDiaryRepository repository,
        ISettingsService settings,
        IDiaryEncryptionSession session,
        IDiaryEncryptionService service,
        IVaultSession? vaultSession = null,
        IDiaryCategoryRepository? categories = null,
        IDiaryTagRepository? tags = null,
        IReaderRepository? readerBooks = null,
        IFuXLocalizer? localizer = null,
        SyncSettingsViewModel? sync = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _repository = repository;
        _settings = settings;
        _session = session;
        _service = service;
        _vaultSession = vaultSession;
        _categories = categories;
        _tags = tags;
        _readerBooks = readerBooks;
        _sync = sync;
        if (_sync is not null)
        {
            _sync.JoinCompleted += OnSyncJoinCompleted;
            // The join progress line follows the hosted sync
            // center's page (configure → disclosure → diary
            // password → vault), so the wizard header always says
            // which of the four join screens is showing.
            _sync.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(SyncSettingsViewModel.Page) or "" or null)
                {
                    OnPropertyChanged(nameof(JoinProgressText));
                }
            };
        }

        _bookName = Localizer.GetString("Book.Wizard.DefaultName");
    }

    /// <summary>The hosted sync center for the join arm (null only in bare unit fixtures).</summary>
    public SyncSettingsViewModel? Sync => _sync;

    public bool ShowJoinOption => _sync is not null;

    public bool IsChooseStep => Step == BookSetupWizardStep.Choose;
    public bool IsCreateStep => Step == BookSetupWizardStep.Create;
    public bool IsJoinStep => Step == BookSetupWizardStep.Join;

    /// <summary>
    /// Header back arrow: only inside the create/join arms. The
    /// choice step is the first screen — no back, no skip.
    /// </summary>
    public bool ShowBackButton => Step != BookSetupWizardStep.Choose;

    /// <summary>
    /// Choice-step footer (mockup: 「没有账号，不用注册，口令只在
    /// 这台电脑上验证」): the device word follows the shell —
    /// phone wording on Android/iOS, computer wording elsewhere
    /// (Windows/macOS/Linux desktop).
    /// </summary>
    public string ChooseFooterText => Localizer.GetString(
        OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()
            ? "Book.Wizard.ChooseFooterMobile"
            : "Book.Wizard.ChooseFooterDesktop");

    /// <summary>
    /// Join-arm progress line: which of the four join screens the
    /// hosted sync center is on (WebDAV info → disclosure → diary
    /// password → vault, skippable), or done on the status page.
    /// </summary>
    public string JoinProgressText => Localizer.GetString(_sync?.Page switch
    {
        SyncPage.Configure => "Book.Wizard.JoinStep1",
        SyncPage.Disclosure => "Book.Wizard.JoinStep2",
        SyncPage.JoinVault => "Book.Wizard.JoinStep4",
        SyncPage.Status => "Book.Wizard.JoinStepDone",
        _ => "Book.Wizard.JoinStep3",
    });

    /// <summary>Raised after the book was created or the sync library joined; the shell closes the wizard and refreshes.</summary>
    public event EventHandler? Completed;

    /// <summary>Short-lived confirmations, surfaced by the shell as a toast / status line.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>True once the user typed a password (strength-meter input; the extras are always visible now that the password is mandatory).</summary>
    public bool HasPasswordInput => Password.Length > 0;

    public string StrengthLabel => DiaryPasswordPolicy.EvaluateStrength(Password).Label;

    /// <summary>One-line strength readout under the password box (mockup: no meter segments on the slim create screen).</summary>
    public string StrengthLineText => Localizer.GetFormatString(
        "Book.Wizard.StrengthLine", StrengthLabel);

    /// <summary>
    /// Inline mismatch line under the confirmation box: shown as
    /// soon as a non-matching confirmation is typed, instead of
    /// only silently keeping the create button disabled.
    /// </summary>
    public bool ShowPasswordMismatch => PasswordConfirm.Length > 0
        && !string.Equals(Password, PasswordConfirm, StringComparison.Ordinal);

    /// <summary>Filled strength-meter segments (0–4); any typed password lights at least one.</summary>
    public int StrengthSegments => HasPasswordInput
        ? Math.Clamp(DiaryPasswordPolicy.EvaluateStrength(Password).Score, 1, 4)
        : 0;

    /// <summary>Cover-preview mark: the book name's first character, following the name as typed.</summary>
    public string CoverMark
    {
        get
        {
            var name = BookName.Trim();
            if (name.Length == 0)
            {
                name = Localizer.GetString("Book.Wizard.DefaultName");
            }

            return name[..1];
        }
    }

    /// <summary>
    /// Create-button gate (mandatory password): a long-enough password,
    /// a matching confirmation and the hand-ticked forget
    /// acknowledgement must all hold before creation is available.
    /// </summary>
    public bool CanCreate => !IsBusy
        && DiaryPasswordPolicy.IsLongEnough(Password)
        && string.Equals(Password, PasswordConfirm, StringComparison.Ordinal)
        && ForgetAcknowledged;

    public bool HasError => ErrorMessage.Length > 0;

    /// <summary>Checkbox + disclosure visibility: supported platforms only (the password is mandatory, so there is always something to remember).</summary>
    public bool ShowRememberUnlockOption => _session.IsRememberedUnlockSupported;

    /// <summary>Enable disclosure beside the checkbox (plan §五.1 frozen copy).</summary>
    public string RememberedDisclosureText => Localizer.GetString(
        UseWindowsDpapiDisclosure || UseMacKeychainDisclosure
            ? "Book.Remembered.DisclosureDesktop"
            : "Book.Remembered.Disclosure");

    /// <summary>The separate DPAPI weaker-tier sentence (review M8); desktop only.</summary>
    public string RememberedDpapiDisclosureText => Localizer.GetString(
        UseMacKeychainDisclosure
            ? "Book.Remembered.KeychainDisclosure"
            : "Book.Remembered.DpapiDisclosure");

    public bool ShowRememberedDpapiDisclosure =>
        UseWindowsDpapiDisclosure || UseMacKeychainDisclosure;

    // Frozen copy (DiaryEncryptionCopy) — the same three forget wordings
    // and scope disclosure the management setup section shows.
    public string ForgetMainCopy => DiaryEncryptionCopy.ForgetIsUnrecoverable;
    public string ForgetCheckboxCopy => DiaryEncryptionCopy.ForgetConfirmationCheckbox;
    public string ScopeDisclosureCopy => DiaryEncryptionCopy.TitleAndAttachmentNamesNotEncrypted;
    public string PinLockCopy => DiaryEncryptionCopy.PinAndDiaryPasswordAreDifferentLocks;

    /// <summary>
    /// Runs the fail-safe first-use check and opens the wizard when this
    /// is genuinely a new user. Returns whether the wizard opened.
    /// </summary>
    public async Task<bool> TryOpenAsync(CancellationToken cancellationToken = default)
    {
        if (IsOpen)
        {
            return true;
        }

        if (!await ShouldShowWizardAsync(cancellationToken).ConfigureAwait(true))
        {
            return false;
        }

        var book = await _repository.GetDefaultBookAsync(cancellationToken).ConfigureAwait(true);
        _bookId = book.Id;
        BookName = Localizer.GetString("Book.Wizard.DefaultName");
        Password = string.Empty;
        PasswordConfirm = string.Empty;
        ForgetAcknowledged = false;
        RememberUnlock = RememberUnlockDefaults.DefaultCheckedForNewBook;
        ShowPassword = false;
        SetError(string.Empty);
        Step = BookSetupWizardStep.Choose;
        IsOpen = true;
        return true;
    }

    /// <summary>「新建日记本」: the original name + password form.</summary>
    [RelayCommand]
    private void ChooseCreate()
    {
        SetError(string.Empty);
        Step = BookSetupWizardStep.Create;
    }

    /// <summary>
    /// 「加入已有同步库」: hand over to the sync center, which
    /// lands on WebDAV configure (or resumes an interrupted
    /// join) and routes by server assessment. Failure paths
    /// (empty server, wrong diary password) stay inside that
    /// flow with their own copy; the wizard's back button
    /// returns to the choice without creating anything.
    /// </summary>
    [RelayCommand]
    private async Task ChooseJoinAsync()
    {
        if (_sync is null || IsBusy)
        {
            return;
        }

        SetError(string.Empty);
        Step = BookSetupWizardStep.Join;
        IsBusy = true;
        try
        {
            await _sync.PrepareFirstRunJoinAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("BookSetupWizardViewModel.ChooseJoinAsync", ex);
            SetError(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Back to the two-way choice; nothing is created or discarded.</summary>
    [RelayCommand]
    private void BackToChoice()
    {
        Password = string.Empty;
        PasswordConfirm = string.Empty;
        ForgetAcknowledged = false;
        ShowPassword = false;
        SetError(string.Empty);
        Step = BookSetupWizardStep.Choose;
    }

    /// <summary>
    /// Header back: step back inside the wizard. On the choice
    /// step this is a no-op — first-run setup cannot be skipped
    /// into a guest main UI (desktop: close the window to quit;
    /// mobile: system back exits the app, wizard stays open).
    /// </summary>
    [RelayCommand]
    private void WizardBack()
    {
        if (Step != BookSetupWizardStep.Choose)
        {
            BackToChoice();
        }
    }

    private void OnSyncJoinCompleted(object? sender, EventArgs e)
    {
        // The sync center is a singleton also used from
        // settings: only a join finished inside this wizard
        // (open, on the join step) completes first-run setup.
        if (!IsOpen || Step != BookSetupWizardStep.Join)
        {
            return;
        }

        _ = CompleteJoinAsync();
    }

    private async Task CompleteJoinAsync()
    {
        try
        {
            await _settings.SetAsync(SettingKeys.BookSetupWizardCompleted, true)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // HasEncryption suppresses the wizard on the next
            // launch anyway; never strand a joined user here.
            CrashLog.WriteCrash("BookSetupWizardViewModel.CompleteJoinAsync", ex);
        }

        Password = string.Empty;
        PasswordConfirm = string.Empty;
        ForgetAcknowledged = false;
        ShowPassword = false;
        Step = BookSetupWizardStep.Choose;
        IsOpen = false;
        ToastRequested?.Invoke(Localizer.GetString("Book.Wizard.Joined"));
        Completed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The first-use verdict (see the class summary for the signal list).
    /// Existing users get the completion flag persisted; check failures
    /// suppress the wizard without persisting anything.
    /// </summary>
    public async Task<bool> ShouldShowWizardAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (await _settings.GetAsync(SettingKeys.BookSetupWizardCompleted, false, cancellationToken)
                    .ConfigureAwait(false))
            {
                return false;
            }

            if (await HasExistingUseAsync(cancellationToken).ConfigureAwait(false))
            {
                // Existing user: never intercept, now or later.
                try
                {
                    await _settings.SetAsync(SettingKeys.BookSetupWizardCompleted, true, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    CrashLog.WriteCrash("BookSetupWizardViewModel.MarkCompleted", ex);
                }

                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            // Fail-safe: an unreadable store must not turn into a wizard
            // in front of an existing user's diary.
            CrashLog.WriteCrash("BookSetupWizardViewModel.ShouldShowWizardAsync", ex);
            return false;
        }
    }

    private async Task<bool> HasExistingUseAsync(CancellationToken cancellationToken)
    {
        await _session.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (_session.HasEncryption)
        {
            return true;
        }

        if (_vaultSession is not null)
        {
            await _vaultSession.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_vaultSession.HasVault)
            {
                return true;
            }
        }

        if ((await _repository.ListAsync(cancellationToken).ConfigureAwait(false)).Count > 0
            || (await _repository.ListDeletedAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return true;
        }

        var book = await _repository.GetDefaultBookAsync(cancellationToken).ConfigureAwait(false);
        if (!string.Equals(book.Name, UntouchedBookName, StringComparison.Ordinal))
        {
            return true;
        }

        if (_categories is not null
            && (await _categories.ListAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return true;
        }

        if (_tags is not null
            && (await _tags.ListAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return true;
        }

        if (_readerBooks is not null
            && (await _readerBooks.ListBooksAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return true;
        }

        foreach (var key in UserWrittenStringSettings)
        {
            var value = await _settings.GetAsync(key, UnsetSetting, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(value, UnsetSetting, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    [RelayCommand]
    private async Task CreateBookAsync()
    {
        if (!CanCreate)
        {
            return;
        }

        SetError(string.Empty);

        // Validate before any side effect: a rejected password must not
        // rename the book (a renamed book reads as "existing user" to
        // the first-use check, which would retire the wizard early).
        if (!DiaryPasswordPolicy.IsLongEnough(Password))
        {
            SetError(Localizer.GetFormatString("Diary.Error.TooShort", DiaryPasswordPolicy.MinLength));
            return;
        }

        if (!string.Equals(Password, PasswordConfirm, StringComparison.Ordinal))
        {
            SetError(Localizer.GetString("Diary.Error.Mismatch"));
            return;
        }

        IsBusy = true;
        OnPropertyChanged(nameof(CanCreate));
        try
        {
            var name = BookName.Trim();
            if (name.Length == 0)
            {
                name = Localizer.GetString("Book.Wizard.DefaultName");
            }

            if (_bookId == Guid.Empty)
            {
                _bookId = (await _repository.GetDefaultBookAsync().ConfigureAwait(true)).Id;
            }

            await _repository.RenameBookAsync(_bookId, name).ConfigureAwait(true);

            string? rememberedNotice = null;
            var result = await _service
                .SetupAsync(Password, PasswordConfirm, ForgetAcknowledged, bookId: _bookId)
                .ConfigureAwait(true);
            if (result != DiaryPasswordSetupResult.Success)
            {
                // AlreadySetup can only mean the book gained a
                // password between the check and here; the name is
                // kept and book management owns the password from
                // there. The flag stays unset — HasEncryption
                // suppresses the wizard on the next launch anyway.
                SetError(Localizer.GetString("Diary.Error.AlreadySetup"));
                return;
            }

            // Same trigger as the management setup section: setting
            // the password starts one background bulk job.
            StartBulkJobFireAndForget();

            // F2: generate the wrapped key in the same step the
            // disclosure was shown, now that the meta row has
            // landed and the session is unlocked. Failure
            // degrades to not-remembered with an explicit
            // notice; the book creation is never rolled back.
            if (RememberUnlock && _session.IsRememberedUnlockSupported)
            {
                var enableResult = await _session
                    .EnableRememberedUnlockAsync()
                    .ConfigureAwait(true);
                if (enableResult != EnableRememberedUnlockResult.Enabled)
                {
                    rememberedNotice = Localizer.GetFormatString(
                        "Book.Remembered.SetupFailed",
                        DiaryEncryptionViewModel.RememberedEnableFailureText(
                            Localizer, enableResult));
                }
            }

            await _settings.SetAsync(SettingKeys.BookSetupWizardCompleted, true).ConfigureAwait(true);
            Password = string.Empty;
            PasswordConfirm = string.Empty;
            ForgetAcknowledged = false;
            RememberUnlock = RememberUnlockDefaults.DefaultCheckedForNewBook;
            ShowPassword = false;
            Step = BookSetupWizardStep.Choose;
            IsOpen = false;
            var createdToast = Localizer.GetString("Book.Wizard.CreatedEncrypted");
            ToastRequested?.Invoke(
                rememberedNotice is null ? createdToast : createdToast + " " + rememberedNotice);
            Completed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("BookSetupWizardViewModel.CreateBookAsync", ex);
            SetError(ex.Message);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanCreate));
        }
    }

    /// <summary>
    /// Internal-only reset (no UI path reaches it since the
    /// no-skip onboarding ruling): clears the form and closes for
    /// this session, completion flag unset, so a still-unused
    /// install sees the wizard again next launch while any diary
    /// data created meanwhile retires it through the
    /// existing-use check.
    /// </summary>
    [RelayCommand]
    private void Dismiss()
    {
        Password = string.Empty;
        PasswordConfirm = string.Empty;
        ForgetAcknowledged = false;
        RememberUnlock = RememberUnlockDefaults.DefaultCheckedForNewBook;
        ShowPassword = false;
        Step = BookSetupWizardStep.Choose;
        IsOpen = false;
    }

    private void StartBulkJobFireAndForget()
    {
        _ = _service.StartBulkEncryptionAsync().ContinueWith(
            task =>
            {
                if (task.IsFaulted
                    && task.Exception?.InnerException is not InvalidOperationException)
                {
                    CrashLog.WriteCrash(
                        "BookSetupWizardViewModel.StartBulkEncryptionAsync",
                        task.Exception?.InnerException ?? task.Exception!);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    private void SetError(string message)
    {
        ErrorMessage = message;
        OnPropertyChanged(nameof(HasError));
    }

    [RelayCommand]
    private void ToggleShowPassword() => ShowPassword = !ShowPassword;

    partial void OnStepChanged(BookSetupWizardStep value)
    {
        OnPropertyChanged(nameof(IsChooseStep));
        OnPropertyChanged(nameof(IsCreateStep));
        OnPropertyChanged(nameof(IsJoinStep));
        OnPropertyChanged(nameof(ShowBackButton));
        OnPropertyChanged(nameof(JoinProgressText));
    }

    partial void OnBookNameChanged(string value) => OnPropertyChanged(nameof(CoverMark));

    partial void OnPasswordChanged(string value)
    {
        OnPropertyChanged(nameof(HasPasswordInput));
        OnPropertyChanged(nameof(StrengthLabel));
        OnPropertyChanged(nameof(StrengthLineText));
        OnPropertyChanged(nameof(StrengthSegments));
        OnPropertyChanged(nameof(ShowPasswordMismatch));
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(ShowRememberUnlockOption));
    }

    partial void OnPasswordConfirmChanged(string value)
    {
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(ShowPasswordMismatch));
    }

    partial void OnForgetAcknowledgedChanged(bool value) => OnPropertyChanged(nameof(CanCreate));

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanCreate));

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));
}
