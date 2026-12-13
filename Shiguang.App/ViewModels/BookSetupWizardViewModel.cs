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

/// <summary>
/// The first-use book-creation wizard (C1, eDiary-style alignment plan
/// §2.1 entry A): a new user names the diary book and may set its
/// password in the same step — the password is optional, an empty one
/// creates a plaintext book and the password can be added later from
/// diary-book management. One view-model for both shells (mobile
/// full-screen overlay, desktop dialog); the shells only host it and
/// react to <see cref="Completed"/>.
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
    private Guid _bookId;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _bookName = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _passwordConfirm = string.Empty;

    /// <summary>The manual forget = unrecoverable tick; only shown (and required) once a password is typed.</summary>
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

    public BookSetupWizardViewModel(
        IDiaryRepository repository,
        ISettingsService settings,
        IDiaryEncryptionSession session,
        IDiaryEncryptionService service,
        IVaultSession? vaultSession = null,
        IDiaryCategoryRepository? categories = null,
        IDiaryTagRepository? tags = null,
        IReaderRepository? readerBooks = null,
        IFuXLocalizer? localizer = null)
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
        _bookName = Localizer.GetString("Book.Wizard.DefaultName");
    }

    /// <summary>Raised after the book was created (plaintext or encrypted); the shell closes the wizard and refreshes.</summary>
    public event EventHandler? Completed;

    /// <summary>Short-lived confirmations, surfaced by the shell as a toast / status line.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>True once the user typed a password: strength meter, disclosure card and the acknowledgement tick appear; empty keeps them collapsed and the create button directly creates a plaintext book.</summary>
    public bool HasPasswordInput => Password.Length > 0;

    public string StrengthLabel => DiaryPasswordPolicy.EvaluateStrength(Password).Label;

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
    /// Create-button gate: always available for a plaintext book; with a
    /// password typed, the forget acknowledgement must be ticked by hand
    /// first (length / confirmation errors surface on submit, like the
    /// management setup section).
    /// </summary>
    public bool CanCreate => !IsBusy && (!HasPasswordInput || ForgetAcknowledged);

    public bool HasError => ErrorMessage.Length > 0;

    /// <summary>
    /// Checkbox + disclosure visibility: supported platforms only,
    /// and collapsed together with the disclosure area while the
    /// password is empty (a plaintext book has nothing to remember).
    /// </summary>
    public bool ShowRememberUnlockOption =>
        _session.IsRememberedUnlockSupported && HasPasswordInput;

    /// <summary>Enable disclosure beside the checkbox (plan §五.1 frozen copy).</summary>
    public string RememberedDisclosureText => Localizer.GetString(
        UseWindowsDpapiDisclosure
            ? "Book.Remembered.DisclosureDesktop"
            : "Book.Remembered.Disclosure");

    /// <summary>The separate DPAPI weaker-tier sentence (review M8); desktop only.</summary>
    public string RememberedDpapiDisclosureText =>
        Localizer.GetString("Book.Remembered.DpapiDisclosure");

    public bool ShowRememberedDpapiDisclosure => UseWindowsDpapiDisclosure;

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
        IsOpen = true;
        return true;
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
        if (HasPasswordInput)
        {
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

            var encrypted = HasPasswordInput;
            string? rememberedNotice = null;
            if (encrypted)
            {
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
                        .EnableRememberedUnlockAsync(Password)
                        .ConfigureAwait(true);
                    if (enableResult != EnableRememberedUnlockResult.Enabled)
                    {
                        rememberedNotice = Localizer.GetFormatString(
                            "Book.Remembered.SetupFailed",
                            DiaryEncryptionViewModel.RememberedEnableFailureText(
                                Localizer, enableResult));
                    }
                }
            }

            await _settings.SetAsync(SettingKeys.BookSetupWizardCompleted, true).ConfigureAwait(true);
            Password = string.Empty;
            PasswordConfirm = string.Empty;
            ForgetAcknowledged = false;
            RememberUnlock = RememberUnlockDefaults.DefaultCheckedForNewBook;
            ShowPassword = false;
            IsOpen = false;
            var createdToast = Localizer.GetString(
                encrypted ? "Book.Wizard.CreatedEncrypted" : "Book.Wizard.CreatedPlaintext");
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
    /// Dismisses the wizard for this session only (back button / dialog
    /// close): the completion flag stays unset, so a still-unused
    /// install sees the wizard again next launch, while any diary data
    /// created meanwhile retires it through the existing-use check.
    /// </summary>
    [RelayCommand]
    private void Dismiss()
    {
        Password = string.Empty;
        PasswordConfirm = string.Empty;
        ForgetAcknowledged = false;
        RememberUnlock = RememberUnlockDefaults.DefaultCheckedForNewBook;
        ShowPassword = false;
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

    partial void OnBookNameChanged(string value) => OnPropertyChanged(nameof(CoverMark));

    partial void OnPasswordChanged(string value)
    {
        OnPropertyChanged(nameof(HasPasswordInput));
        OnPropertyChanged(nameof(StrengthLabel));
        OnPropertyChanged(nameof(StrengthSegments));
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(ShowRememberUnlockOption));
        if (value.Length == 0)
        {
            // Collapsing the disclosure also drops the tick, so a
            // re-typed password always needs a fresh acknowledgement.
            ForgetAcknowledged = false;
        }
    }

    partial void OnForgetAcknowledgedChanged(bool value) => OnPropertyChanged(nameof(CanCreate));

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanCreate));

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));
}
