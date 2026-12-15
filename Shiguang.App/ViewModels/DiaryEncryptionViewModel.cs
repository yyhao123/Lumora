using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>Which diary-encryption page the view shows.</summary>
public enum DiaryEncryptionPage
{
    Setup,
    Unlock,
    ChangePassword,
    Status,
}

/// <summary>
/// The diary-book management page and its password flows (Phase 3 B3,
/// plan §四/§五.2/§六.5; C1 eDiary-style alignment §2.2): the sole book's
/// card (name, entry count, encryption state) plus set password for
/// this book / unlock / change password / status / close encryption /
/// plaintext-backup export. This replaces the old standalone
/// diary-encryption settings page — there is one entry, diary-book
/// management, on both shells (desktop settings row, mobile 我 page);
/// the shells only host it.
///
/// The password rules live in <see cref="DiaryPasswordPolicy"/> (≥ 8,
/// strength hint, raw UTF-8, no normalization); the "forget =
/// unrecoverable" copy lives in <see cref="DiaryEncryptionCopy"/> and
/// appears in all three required places (setup page, confirmation
/// checkbox, sync-settings placeholder — the last one via
/// <see cref="SettingsViewModel"/>). The bulk job is started
/// fire-and-forget after setup and watched through its progress events;
/// the auto-lock countdown here drives the idle lock through the
/// coordinator (never by locking the session directly).
/// </summary>
public sealed partial class DiaryEncryptionViewModel : LocalizedViewModelBase
{
    private readonly IDiaryEncryptionSession _session;
    private readonly IDiaryEncryptionService _service;
    private readonly IVaultSession? _vaultSession;
    private readonly IDiaryLockCoordinator? _lockCoordinator;
    private readonly IDiaryRepository? _repository;
    private Guid _bookId;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private CancellationTokenSource? _countdownCts;
    private CancellationTokenSource? _waitCts;

    [ObservableProperty]
    private DiaryEncryptionPage _page;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    // ---- Setup ----

    [ObservableProperty]
    private string _setupPassword = string.Empty;

    [ObservableProperty]
    private string _setupPasswordConfirm = string.Empty;

    [ObservableProperty]
    private bool _showSetupPassword;

    /// <summary>
    /// "使用与保险库相同的主密码" (§四.1): a declaration, not a
    /// credential read — the vault password is never readable, so the
    /// user still types the same string by hand. What changes is the
    /// explanation shown next to it. Only offered when a vault exists.
    /// </summary>
    [ObservableProperty]
    private bool _useSamePasswordAsVault;

    /// <summary>The manual "我已理解，忘记口令 = 已加密内容永久丢失。" tick (§四.3 item 2) — setup cannot proceed without it.</summary>
    [ObservableProperty]
    private bool _forgetAcknowledged;

    // ---- Unlock ----

    [ObservableProperty]
    private string _unlockPassword = string.Empty;

    /// <summary>Eye toggle for the management-page unlock password (default hidden).</summary>
    [ObservableProperty]
    private bool _showUnlockPassword;

    [ObservableProperty]
    private string _unlockWaitText = string.Empty;

    // ---- Change password ----

    [ObservableProperty]
    private string _changeCurrentPassword = string.Empty;

    [ObservableProperty]
    private string _changeNewPassword = string.Empty;

    [ObservableProperty]
    private string _changeNewPasswordConfirm = string.Empty;

    /// <summary>Eye toggle shared by the three change-password fields (default hidden).</summary>
    [ObservableProperty]
    private bool _showChangePassword;

    // ---- Bulk job ----

    [ObservableProperty]
    private DiaryBulkJobState _bulkState = DiaryBulkJobState.NotStarted;

    [ObservableProperty]
    private int _bulkProcessed;

    [ObservableProperty]
    private int _bulkRemaining;

    [ObservableProperty]
    private int _bulkTotal;

    [ObservableProperty]
    private int _bulkFailed;

    // ---- Close encryption ----

    [ObservableProperty]
    private bool _confirmingClose;

    // ---- Book card (C1 diary-book management) ----

    [ObservableProperty]
    private string _bookName = string.Empty;

    [ObservableProperty]
    private int _bookEntryCount;

    // ---- Auto-lock deferral ----

    [ObservableProperty]
    private string _lockDeferredNotice = string.Empty;

    // ---- Remembered unlock (F2 switch + disclosure) ----

    /// <summary>
    /// Last custody snapshot read from the session; the switch and
    /// the status line bind to this, never to an optimistic local
    /// guess. Refreshed on page prepare, after every unlock / setup /
    /// change / close, and after every enable / disable attempt.
    /// </summary>
    private DiaryKeyCustodyState _rememberedState = DiaryKeyCustodyState.Unsupported;

    /// <summary>True while the switch is being synced from custody state (not a user toggle).</summary>
    private bool _syncingRememberedSwitch;

    [ObservableProperty]
    private bool _rememberedUnlockEnabled;

    [ObservableProperty]
    private bool _confirmingRememberedEnable;

    [ObservableProperty]
    private string _rememberedEnablePassword = string.Empty;

    [ObservableProperty]
    private string _rememberedEnableError = string.Empty;

    /// <summary>
    /// Eye toggle for the enable-confirmation password re-entry
    /// (default hidden). The user asked for this explicitly after
    /// the 1.0.26 enable failure read as "my password is wrong"
    /// when the password had in fact verified and the custody
    /// store was what failed.
    /// </summary>
    [ObservableProperty]
    private bool _showRememberedEnablePassword;

    /// <summary>
    /// First-setup checkbox on this management page. This is the
    /// EXISTING-user path (the book already exists, the password is
    /// being added later), so it defaults unchecked per the approved
    /// E1 policy — only the new-book wizard defaults checked. No
    /// silent downgrade for people who set a password expecting a
    /// cold-start prompt.
    /// </summary>
    [ObservableProperty]
    private bool _setupRememberUnlock = RememberUnlockDefaults.DefaultEnabledForExistingUser;

    /// <summary>
    /// Which disclosure narrative to show: Windows DPAPI gets its own
    /// wording plus the separate weaker-tier sentence (review M8 —
    /// the Android lock-screen narrative must not cover the
    /// desktop). Defaults from the OS; settable for tests.
    /// </summary>
    public bool UseWindowsDpapiDisclosure { get; set; } = OperatingSystem.IsWindows();

    public DiaryEncryptionViewModel(
        IDiaryEncryptionSession session,
        IDiaryEncryptionService service,
        IVaultSession? vaultSession = null,
        IDiaryLockCoordinator? lockCoordinator = null,
        IFuXLocalizer? localizer = null,
        IDiaryRepository? repository = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _session = session;
        _service = service;
        _vaultSession = vaultSession;
        _lockCoordinator = lockCoordinator;
        _repository = repository;
        Page = session.HasEncryption ? DiaryEncryptionPage.Unlock : DiaryEncryptionPage.Setup;
        _service.BulkJob.ProgressChanged += OnBulkProgressChanged;
        _session.StateChanged += OnSessionStateChanged;
    }

    /// <summary>True once a diary password has been set (independent of lock state).</summary>
    public bool HasEncryption => _session.HasEncryption;

    public bool IsUnlocked => _session.IsUnlocked;

    /// <summary>Book entry count is diary metadata: hidden while locked (C2 R5.3, D1).</summary>
    public bool ShowBookEntryCount => !DiaryEntryLockGate.IsBookLocked(_session);

    /// <summary>The reuse option is only offered when a vault exists to reuse from.</summary>
    public bool CanReuseVaultPassword => _vaultSession?.HasVault == true;

    /// <summary>Strength hint for the setup password (§四.4).</summary>
    public string SetupStrengthLabel => DiaryPasswordPolicy.EvaluateStrength(SetupPassword).Label;

    /// <summary>Filled strength-meter segments (0–4); any typed password lights at least one (C3 shared visual).</summary>
    public int SetupStrengthSegments => SetupPassword.Length > 0
        ? Math.Clamp(DiaryPasswordPolicy.EvaluateStrength(SetupPassword).Score, 1, 4)
        : 0;

    /// <summary>Cover-preview mark on the book card: the book name's first character.</summary>
    public string CoverMark => BookName.Trim() is { Length: > 0 } name ? name[..1] : string.Empty;

    /// <summary>
    /// Set-password button gate (C3, same visual rule as the wizard):
    /// the forget acknowledgement must be ticked by hand first. The
    /// service still validates independently.
    /// </summary>
    public bool CanSetup => !IsBusy && ForgetAcknowledged;

    /// <summary>
    /// The status page's state line (Phase 3 B4): locked vs unlocked
    /// while encryption is on.
    /// </summary>
    public string StatusText => IsUnlocked
        ? Localizer.GetString("Diary.Encryption.StatusUnlocked")
        : Localizer.GetString("Diary.Encryption.StatusLocked");

    /// <summary>The book card's entry-count line.</summary>
    public string BookEntryCountText =>
        Localizer.GetFormatString("Mobile.Profile.BookEntries", BookEntryCount);

    /// <summary>The book card's encryption-state line: plaintext book, or encrypted (locked / unlocked detail stays in the status section).</summary>
    public string BookEncryptionStateText => HasEncryption
        ? Localizer.GetString("Book.Management.EncryptionOn")
        : Localizer.GetString("Book.Management.EncryptionOff");

    /// <summary>
    /// Setup section heading (C1 §2.1/§2.2): setting the password is
    /// this book's creation moment, so the heading names the book
    /// instead of reading as a generic encryption setting.
    /// </summary>
    public string SetupTitleText => BookName.Length > 0
        ? Localizer.GetFormatString("Book.Management.SetupForBook", BookName)
        : Localizer.GetString("Diary.Encryption.SetupTitle");

    /// <summary>Change-password section heading, naming the book the same way.</summary>
    public string ChangeTitleText => BookName.Length > 0
        ? Localizer.GetFormatString("Book.Management.ChangeForBook", BookName)
        : Localizer.GetString("Diary.Encryption.ChangeTitle");

    /// <summary>Unlock section heading, naming the book being opened.</summary>
    public string UnlockTitleText => BookName.Length > 0
        ? Localizer.GetFormatString("Book.Management.UnlockForBook", BookName)
        : Localizer.GetString("Diary.Encryption.UnlockTitle");

    // ---- Remembered unlock presentation (F2) ----

    /// <summary>
    /// The switch row exists only where custody is supported AND the
    /// session is unlocked (review M8: disabling — and the whole
    /// management section — is reachable only from the unlocked
    /// book; unsupported platforms hide the row entirely, plan §2.4).
    /// </summary>
    public bool ShowRememberedUnlockSection =>
        _session.IsRememberedUnlockSupported && HasEncryption && IsUnlocked;

    /// <summary>
    /// Setup-form checkbox + disclosure: supported platforms only,
    /// and collapsed while no password is typed, together with the
    /// disclosure area it belongs to.
    /// </summary>
    public bool ShowSetupRememberUnlock =>
        _session.IsRememberedUnlockSupported && SetupPassword.Length > 0;

    public bool RememberedUnlockSuspended => _rememberedState.IsSuspended;

    /// <summary>
    /// Status line under the switch (plan §五.2 frozen on-state
    /// copy; review H2 adds the temporarily-unavailable state —
    /// enabled but the last automatic unlock failed, a password
    /// entry self-heals it; never the normal on copy, never a
    /// zombie On).
    /// </summary>
    public string RememberedUnlockStatusText =>
        !_rememberedState.IsEnabled
            ? Localizer.GetString("Book.Remembered.StatusOff")
            : _rememberedState.IsSuspended
                ? Localizer.GetString("Book.Remembered.StatusSuspended")
                : _session.RememberedUnlockTemporarilyUnavailable
                    ? Localizer.GetString("Book.Remembered.StatusTemporarilyUnavailable")
                    : Localizer.GetString("Book.Remembered.StatusOn");

    /// <summary>
    /// Enable-confirmation main disclosure (plan §五.1 frozen copy,
    /// including the forget-password and keep-the-lock-screen
    /// sentences); the desktop variant replaces the phone narrative.
    /// </summary>
    public string RememberedDisclosureText => Localizer.GetString(
        UseWindowsDpapiDisclosure
            ? "Book.Remembered.DisclosureDesktop"
            : "Book.Remembered.Disclosure");

    /// <summary>The separate DPAPI weaker-tier sentence (review M8); desktop only.</summary>
    public string RememberedDpapiDisclosureText =>
        Localizer.GetString("Book.Remembered.DpapiDisclosure");

    public bool ShowRememberedDpapiDisclosure => UseWindowsDpapiDisclosure;

    /// <summary>
    /// The DPAPI sentence under the status line; hidden while the
    /// enable dialog (which carries the same sentence) is open, so
    /// it never shows twice on one screen.
    /// </summary>
    public bool ShowRememberedDpapiStatusDisclosure =>
        UseWindowsDpapiDisclosure && !ConfirmingRememberedEnable;

    /// <summary>"Changing the password does not revoke remembered devices" (review M8).</summary>
    public string RememberedChangePasswordNoteText =>
        Localizer.GetString("Book.Remembered.ChangePasswordNote");

    /// <summary>
    /// Freeze 3 明示 (sync page carries the same line): changing
    /// the password re-wraps the same Diary Key and does not
    /// revoke already-joined devices.
    /// </summary>
    public string SyncNoRevokeNoteText => Localizer.GetString("Sync.NoRevoke.Note");

    public bool HasRememberedEnableError => RememberedEnableError.Length > 0;

    /// <summary>Page-visibility helpers for the view (one page at a time).</summary>
    public bool IsSetupPage => Page == DiaryEncryptionPage.Setup;
    public bool IsUnlockPage => Page == DiaryEncryptionPage.Unlock;
    public bool IsChangePasswordPage => Page == DiaryEncryptionPage.ChangePassword;
    public bool IsStatusPage => Page == DiaryEncryptionPage.Status;

    /// <summary>Non-empty guards so the view can hide empty notice lines.</summary>
    public bool HasError => ErrorMessage.Length > 0;
    public bool HasUnlockWait => UnlockWaitText.Length > 0;
    public bool HasLockDeferredNotice => LockDeferredNotice.Length > 0;
    public bool HasBulkProgress => BulkProgressText.Length > 0;

    public double BulkFractionDone => BulkTotal <= 0 ? 0 : (double)BulkProcessed / BulkTotal;

    /// <summary>Localized "encrypting {processed}/{total}" line for the status page (B4).</summary>
    public string BulkProgressText => BulkTotal <= 0
        ? string.Empty
        : Localizer.GetFormatString("Diary.Encryption.BulkProgress", BulkProcessed, BulkTotal);

    // Frozen copy (§四.1/§四.3/§六.4) — the views bind these, so the
    // three forget-wordings can never drift apart.
    public string ForgetMainCopy => DiaryEncryptionCopy.ForgetIsUnrecoverable;
    public string ForgetCheckboxCopy => DiaryEncryptionCopy.ForgetConfirmationCheckbox;
    public string ReuseExplanationCopy => DiaryEncryptionCopy.ReuseIsNotSameKey;
    public string ScopeDisclosureCopy => DiaryEncryptionCopy.TitleAndAttachmentNamesNotEncrypted;
    public string PlaintextExportWarningCopy => DiaryEncryptionCopy.PlaintextExportWarning;
    public string SyncPlaceholderCopy => DiaryEncryptionCopy.SyncSettingsPlaceholder;
    public string PinLockCopy => DiaryEncryptionCopy.PinAndDiaryPasswordAreDifferentLocks;

    /// <summary>Raised when a plaintext backup is ready for the shell to save (filename, content).</summary>
    public event Action<string, string>? PlaintextBackupReady;

    /// <summary>Short-lived confirmations, surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>
    /// Raised when THIS page's own unlock / setup / close-encryption
    /// command made the book readable (C2 R2.5): the shell refreshes
    /// the diary surfaces from the explicit result instead of
    /// inferring success from an arbitrary session StateChanged.
    /// The whole-book login page has its own signal
    /// (<see cref="BookLoginViewModel.UnlockSucceeded"/>); the two
    /// presentations never share page state (R3.4).
    /// </summary>
    public event Action? BookBecameReadable;

    public async Task PrepareAsync()
    {
        await _session.InitializeAsync().ConfigureAwait(false);
        await RefreshBookAsync().ConfigureAwait(false);
        await RefreshRememberedUnlockStateAsync().ConfigureAwait(false);
        RefreshState();
        Page = _session.HasEncryption
            ? _session.IsUnlocked ? DiaryEncryptionPage.Status : DiaryEncryptionPage.Unlock
            : DiaryEncryptionPage.Setup;
        if (_session.IsUnlocked)
        {
            // Phase 3 B4 (§五.3): opening the page is the resume
            // trigger after a restart — a bulk run that was killed
            // mid-way (or never started past setup) continues from the
            // Encryption column, and the FTS rebuild (re)starts so
            // unlocked search covers the encrypted rows.
            ResumeBackgroundJobs();
        }
    }

    /// <summary>
    /// (Re)starts the background jobs that only run while unlocked:
    /// the bulk-encryption job when it never started or paused, and
    /// the FTS index rebuild when it never started or paused. Both
    /// are idempotent — starting an already-running job is a no-op —
    /// so calling this after every unlock and every page open is
    /// safe. A bulk job that already completed is not restarted here;
    /// its completion chains the rebuild inside the service.
    /// </summary>
    private void ResumeBackgroundJobs()
    {
        if (!_session.IsUnlocked)
        {
            return;
        }

        if (_service.BulkJob.State is DiaryBulkJobState.NotStarted or DiaryBulkJobState.Paused)
        {
            StartBulkJobFireAndForget();
        }

        if (_service.RebuildJob.State is DiaryBulkJobState.NotStarted or DiaryBulkJobState.Paused)
        {
            _ = _service.RebuildJob.RunAsync();
        }
    }

    private void StartBulkJobFireAndForget()
    {
        _ = _service.StartBulkEncryptionAsync().ContinueWith(
            task =>
            {
                // "Already running" is not an error — a concurrent
                // start (setup's chain, another page open) won the
                // single-instance lock; only a real fault surfaces.
                if (task.IsFaulted
                    && task.Exception?.InnerException is not InvalidOperationException)
                {
                    PostToUi(() => SetError(Localizer.GetString("Diary.Error.JobStartFailed")));
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    /// <summary>
    /// The whole-book login page unlocked the session (C2): arm the
    /// idle countdown and resume the unlocked-only background jobs
    /// exactly as this page's own unlock does, WITHOUT touching
    /// <see cref="Page"/> — login presentation must never rewrite
    /// the management page (R3.4), and no status section flashes.
    /// </summary>
    public void NotifyUnlockedFromBookLogin()
    {
        _ = RefreshRememberedUnlockStateAsync();
        RefreshState();
        if (_session.IsUnlocked)
        {
            StartCountdown();
            ResumeBackgroundJobs();
        }
    }

    private void RefreshState()
    {
        OnPropertyChanged(nameof(HasEncryption));
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(CanReuseVaultPassword));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(BookEncryptionStateText));
        OnPropertyChanged(nameof(ShowBookEntryCount));
        OnPropertyChanged(nameof(ShowRememberedUnlockSection));
        OnPropertyChanged(nameof(ShowSetupRememberUnlock));
    }

    /// <summary>
    /// Reloads the book card (name, live entry count, and the book id
    /// threaded into the password flows). Best-effort: without a
    /// repository (hand-built graphs) the card stays empty and the
    /// flows pass <see cref="Guid.Empty"/> for the sole book.
    /// </summary>
    public async Task RefreshBookAsync()
    {
        if (_repository is null)
        {
            return;
        }

        var book = await _repository.GetDefaultBookAsync().ConfigureAwait(false);
        _bookId = book.Id;
        BookName = book.Name;
        var entries = await _repository.ListAsync().ConfigureAwait(false);
        BookEntryCount = entries.Count(entry => entry.BookId == book.Id);
    }

    partial void OnPageChanged(DiaryEncryptionPage value)
    {
        OnPropertyChanged(nameof(IsSetupPage));
        OnPropertyChanged(nameof(IsUnlockPage));
        OnPropertyChanged(nameof(IsChangePasswordPage));
        OnPropertyChanged(nameof(IsStatusPage));
    }

    partial void OnSetupPasswordChanged(string value)
    {
        OnPropertyChanged(nameof(SetupStrengthLabel));
        OnPropertyChanged(nameof(SetupStrengthSegments));
        OnPropertyChanged(nameof(ShowSetupRememberUnlock));
    }

    partial void OnForgetAcknowledgedChanged(bool value) => OnPropertyChanged(nameof(CanSetup));

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanSetup));

    [RelayCommand]
    private void ToggleShowSetupPassword() => ShowSetupPassword = !ShowSetupPassword;

    [RelayCommand]
    private void ToggleShowUnlockPassword() => ShowUnlockPassword = !ShowUnlockPassword;

    [RelayCommand]
    private void ToggleShowChangePassword() => ShowChangePassword = !ShowChangePassword;

    [RelayCommand]
    private void ToggleShowRememberedEnablePassword() =>
        ShowRememberedEnablePassword = !ShowRememberedEnablePassword;

    partial void OnBookNameChanged(string value)
    {
        OnPropertyChanged(nameof(CoverMark));
        OnPropertyChanged(nameof(SetupTitleText));
        OnPropertyChanged(nameof(ChangeTitleText));
        OnPropertyChanged(nameof(UnlockTitleText));
    }

    partial void OnBookEntryCountChanged(int value) =>
        OnPropertyChanged(nameof(BookEntryCountText));

    private void OnBulkProgressChanged(object? sender, DiaryBulkJobProgress progress)
    {
        PostToUi(() =>
        {
            BulkState = progress.State;
            BulkProcessed = progress.Processed;
            BulkRemaining = progress.Remaining;
            BulkTotal = progress.Total;
            BulkFailed = progress.Failed;
            OnPropertyChanged(nameof(BulkFractionDone));
            OnPropertyChanged(nameof(BulkProgressText));
            OnPropertyChanged(nameof(HasBulkProgress));
        });
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        PostToUi(() =>
        {
            RefreshState();
            if (!_session.IsUnlocked)
            {
                StopCountdown();
                SetupPassword = string.Empty;
                SetupPasswordConfirm = string.Empty;
                ShowSetupPassword = false;
                ShowUnlockPassword = false;
                ShowChangePassword = false;
                ShowRememberedEnablePassword = false;
                UnlockPassword = string.Empty;
                ChangeCurrentPassword = string.Empty;
                ChangeNewPassword = string.Empty;
                ChangeNewPasswordConfirm = string.Empty;
                ConfirmingRememberedEnable = false;
                RememberedEnablePassword = string.Empty;
                RememberedEnableError = string.Empty;
                _ = RefreshRememberedUnlockStateAsync();
                if (_session.HasEncryption)
                {
                    Page = DiaryEncryptionPage.Unlock;
                }
            }
        });
    }

    private void PostToUi(Action action)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => action(), null);
            return;
        }

        action();
    }

    private void SetError(string message)
    {
        ErrorMessage = message;
        OnPropertyChanged(nameof(HasError));
    }

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    partial void OnUnlockWaitTextChanged(string value) => OnPropertyChanged(nameof(HasUnlockWait));

    partial void OnLockDeferredNoticeChanged(string value) => OnPropertyChanged(nameof(HasLockDeferredNotice));

    [RelayCommand]
    private async Task SetupAsync()
    {
        SetError(string.Empty);
        IsBusy = true;
        try
        {
            var setupPassword = SetupPassword;
            var setupRemember = SetupRememberUnlock;
            var result = await _service.SetupAsync(SetupPassword, SetupPasswordConfirm, ForgetAcknowledged, bookId: _bookId);
            switch (result)
            {
                case DiaryPasswordSetupResult.Success:
                    // F2: the checkbox was ticked in the same form as
                    // the disclosure; generate the wrapped key now
                    // that the meta row has landed and the session is
                    // unlocked. Failure degrades to not-remembered
                    // with an explicit notice, never a rollback.
                    var rememberedNotice = await TryEnableRememberedAfterSetupAsync(
                        setupPassword, setupRemember);
                    SetupPassword = string.Empty;
                    SetupPasswordConfirm = string.Empty;
                    ShowSetupPassword = false;
                    ForgetAcknowledged = false;
                    UseSamePasswordAsVault = false;
                    SetupRememberUnlock = RememberUnlockDefaults.DefaultEnabledForExistingUser;
                    RefreshState();
                    Page = DiaryEncryptionPage.Status;
                    if (rememberedNotice is not null)
                    {
                        SetError(rememberedNotice);
                    }
                    StartCountdown();
                    // The plan's trigger: setting the password starts
                    // one background batch job. Fire-and-forget — the
                    // progress properties above track it. The FTS
                    // rebuild chains off the bulk run's completion
                    // inside the service (Phase 3 B4, plan §六.3).
                    StartBulkJobFireAndForget();
                    BookBecameReadable?.Invoke();
                    ToastRequested?.Invoke(Localizer.GetString("Diary.Setup.Done"));
                    break;
                case DiaryPasswordSetupResult.TooShort:
                    SetError(Localizer.GetFormatString("Diary.Error.TooShort", DiaryPasswordPolicy.MinLength));
                    break;
                case DiaryPasswordSetupResult.PasswordMismatch:
                    SetError(Localizer.GetString("Diary.Error.Mismatch"));
                    break;
                case DiaryPasswordSetupResult.NotAcknowledged:
                    SetError(Localizer.GetString("Diary.Error.NotAcknowledged"));
                    break;
                case DiaryPasswordSetupResult.AlreadySetup:
                    SetError(Localizer.GetString("Diary.Error.AlreadySetup"));
                    break;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnlockAsync()
    {
        SetError(string.Empty);
        UnlockWaitText = string.Empty;
        IsBusy = true;
        try
        {
            var result = await _session.UnlockAsync(UnlockPassword);
            switch (result)
            {
                case DiaryUnlockResult.Success:
                    UnlockPassword = string.Empty;
                    await RefreshRememberedUnlockStateAsync();
                    RefreshState();
                    Page = DiaryEncryptionPage.Status;
                    StartCountdown();
                    // Phase 3 B4 (§五.3/§六.3): a fresh unlock resumes
                    // the bulk job when it paused on a lock and starts
                    // the FTS rebuild, so the encrypted rows become
                    // searchable again without blocking the unlock.
                    ResumeBackgroundJobs();
                    BookBecameReadable?.Invoke();
                    break;
                case DiaryUnlockResult.WrongPassword:
                    SetError(Localizer.GetString("Diary.Error.WrongPassword"));
                    break;
                case DiaryUnlockResult.Throttled:
                    SetError(Localizer.GetString("Diary.Error.Throttled"));
                    break;
                default:
                    SetError(Localizer.GetString("Diary.Error.NoPassword"));
                    break;
            }
        }
        finally
        {
            IsBusy = false;
        }

        if (!_session.IsUnlocked && _session.Throttle.CurrentDelay > TimeSpan.Zero)
        {
            _ = RunUnlockWaitCountdownAsync();
        }
    }

    private async Task RunUnlockWaitCountdownAsync()
    {
        _waitCts?.Cancel();
        var cts = new CancellationTokenSource();
        _waitCts = cts;
        try
        {
            while (!cts.IsCancellationRequested && !_session.IsUnlocked)
            {
                var remaining = _session.UnlockWaitRemaining(DateTimeOffset.UtcNow);
                if (remaining <= TimeSpan.Zero)
                {
                    PostToUi(() => UnlockWaitText = string.Empty);
                    return;
                }

                PostToUi(() => UnlockWaitText = Localizer.GetFormatString("Diary.Error.Wait", Math.Ceiling(remaining.TotalSeconds).ToString("0")));
                await Task.Delay(500, cts.Token);
            }
        }
        catch (TaskCanceledException)
        {
            // Replaced by a newer countdown or by unlock.
        }
    }

    [RelayCommand]
    private void OpenChangePassword()
    {
        SetError(string.Empty);
        ChangeCurrentPassword = string.Empty;
        ChangeNewPassword = string.Empty;
        ChangeNewPasswordConfirm = string.Empty;
        ShowChangePassword = false;
        Page = DiaryEncryptionPage.ChangePassword;
    }

    /// <summary>Back from the change-password section to the management status section.</summary>
    [RelayCommand]
    private void OpenStatus()
    {
        SetError(string.Empty);
        ChangeCurrentPassword = string.Empty;
        ChangeNewPassword = string.Empty;
        ChangeNewPasswordConfirm = string.Empty;
        Page = DiaryEncryptionPage.Status;
    }

    [RelayCommand]
    private async Task ChangePasswordAsync()
    {
        SetError(string.Empty);
        IsBusy = true;
        try
        {
            var result = await _service.ChangePasswordAsync(ChangeCurrentPassword, ChangeNewPassword, ChangeNewPasswordConfirm, bookId: _bookId);
            switch (result)
            {
                case DiaryPasswordChangeResult.Success:
                    // The Diary Key is unchanged, so remembered
                    // unlock stays valid across the change (the
                    // disclosure note says changing the password
                    // does not revoke remembered devices, M8).
                    await RefreshRememberedUnlockStateAsync();
                    ChangeCurrentPassword = string.Empty;
                    ChangeNewPassword = string.Empty;
                    ChangeNewPasswordConfirm = string.Empty;
                    Page = DiaryEncryptionPage.Status;
                    ToastRequested?.Invoke(Localizer.GetString("Diary.PasswordChanged"));
                    break;
                case DiaryPasswordChangeResult.TooShort:
                    SetError(Localizer.GetFormatString("Diary.Error.NewShort", DiaryPasswordPolicy.MinLength));
                    break;
                case DiaryPasswordChangeResult.PasswordMismatch:
                    SetError(Localizer.GetString("Diary.Error.NewMismatch"));
                    break;
                case DiaryPasswordChangeResult.WrongCurrentPassword:
                    SetError(Localizer.GetString("Diary.Error.CurrentWrong"));
                    break;
                case DiaryPasswordChangeResult.NotUnlocked:
                    SetError(Localizer.GetString("Diary.Error.NotUnlocked"));
                    break;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- Remembered unlock switch flows (F2, plan §四/§五) ----

    /// <summary>
    /// Re-reads the custody snapshot and syncs the switch + status
    /// line to it. The switch never shows an optimistic state: it
    /// shows what custody actually holds.
    /// </summary>
    public async Task RefreshRememberedUnlockStateAsync()
    {
        _rememberedState = await _session.GetRememberedUnlockStateAsync().ConfigureAwait(false);
        PostToUi(() =>
        {
            _syncingRememberedSwitch = true;
            try
            {
                RememberedUnlockEnabled = _rememberedState.IsEnabled;
            }
            finally
            {
                _syncingRememberedSwitch = false;
            }

            OnPropertyChanged(nameof(ShowRememberedUnlockSection));
            OnPropertyChanged(nameof(ShowSetupRememberUnlock));
            OnPropertyChanged(nameof(RememberedUnlockSuspended));
            OnPropertyChanged(nameof(RememberedUnlockStatusText));
        });
    }

    partial void OnRememberedUnlockEnabledChanged(bool value)
    {
        if (_syncingRememberedSwitch)
        {
            return;
        }

        if (value && !_rememberedState.IsEnabled)
        {
            // Turning ON is a protection downgrade: the switch snaps
            // back off and the confirmation dialog (disclosure +
            // password re-entry, one dialog) decides. Only a
            // verified password generates the wrapped key.
            _syncingRememberedSwitch = true;
            try
            {
                RememberedUnlockEnabled = false;
            }
            finally
            {
                _syncingRememberedSwitch = false;
            }

            OpenRememberedEnableConfirm();
            ResyncRememberedSwitchDeferred();
        }
        else if (!value && _rememberedState.IsEnabled)
        {
            // Turning OFF raises the protection level: no password
            // is asked (plan §四), but it is reachable only from the
            // unlocked session (review M8) — the core re-checks.
            _ = DisableRememberedUnlockCoreAsync();
        }
    }

    /// <summary>
    /// Re-raises the switch property after the current binding
    /// update completes. The snap-back above sets the VM value
    /// inside the ToggleSwitch's own TwoWay binding update, and
    /// Avalonia's binding reentrancy guard can swallow the echo
    /// back to the control — the device screenshot (1.0.26)
    /// showed the switch On while the status line said disabled.
    /// Posting a bare PropertyChanged re-reads the VM value into
    /// the control once the guard is released. Also called on
    /// cancel and after a failed confirmation so the switch can
    /// never display a state custody does not hold.
    /// </summary>
    private void ResyncRememberedSwitchDeferred()
    {
        // Dispatcher.UIThread.Post, not the captured context: the
        // whole point is the control re-reading the value after
        // the binding guard releases, and the captured context is
        // only the UI context when the VM happened to be
        // constructed on the UI thread. Without an Avalonia app
        // (plain unit tests) the bare raise is harmless inline.
        if (Application.Current is not null)
        {
            Dispatcher.UIThread.Post(ForceRememberedSwitchValue);
            return;
        }

        ForceRememberedSwitchValue();

        void ForceRememberedSwitchValue()
        {
            // A bare PropertyChanged raise is not enough: the
            // binding already recorded the snap-back value while
            // swallowing its echo, so it sees nothing to push.
            // Two real value changes under the syncing guard force
            // the control to the custody truth.
            _syncingRememberedSwitch = true;
            try
            {
                RememberedUnlockEnabled = !_rememberedState.IsEnabled;
                RememberedUnlockEnabled = _rememberedState.IsEnabled;
            }
            finally
            {
                _syncingRememberedSwitch = false;
            }
        }
    }

    partial void OnRememberedEnableErrorChanged(string value) =>
        OnPropertyChanged(nameof(HasRememberedEnableError));

    partial void OnConfirmingRememberedEnableChanged(bool value) =>
        OnPropertyChanged(nameof(ShowRememberedDpapiStatusDisclosure));

    private void OpenRememberedEnableConfirm()
    {
        if (!_session.IsRememberedUnlockSupported || !IsUnlocked || _rememberedState.IsEnabled)
        {
            return;
        }

        RememberedEnablePassword = string.Empty;
        RememberedEnableError = string.Empty;
        ShowRememberedEnablePassword = false;
        ConfirmingRememberedEnable = true;
    }

    [RelayCommand]
    private void CancelRememberedEnable()
    {
        ConfirmingRememberedEnable = false;
        RememberedEnablePassword = string.Empty;
        RememberedEnableError = string.Empty;
        ShowRememberedEnablePassword = false;
        ResyncRememberedSwitchDeferred();
    }

    [RelayCommand]
    private async Task ConfirmRememberedEnableAsync() =>
        await ConfirmEnableRememberedUnlockCoreAsync();

    /// <summary>
    /// The enable confirmation: disclosure was shown in the same
    /// dialog, the diary password is re-verified inside the session
    /// (<see cref="IDiaryEncryptionSession.VerifyPassword"/> via
    /// <see cref="IDiaryEncryptionSession.EnableRememberedUnlockAsync"/>,
    /// never <c>UnlockAsync</c> — review M7), and only then is the
    /// wrapped key generated. A wrong password generates nothing and
    /// counts toward the throttle; no-secure-lock-screen (M2) and
    /// software-key refusal (M5) surface as explicit dialog errors,
    /// never a silent failure.
    /// </summary>
    public async Task<EnableRememberedUnlockResult> ConfirmEnableRememberedUnlockCoreAsync()
    {
        if (!IsUnlocked)
        {
            RememberedEnableError = Localizer.GetString("Diary.Error.NotUnlocked");
            return EnableRememberedUnlockResult.NotUnlocked;
        }

        IsBusy = true;
        try
        {
            var result = await _session.EnableRememberedUnlockAsync(RememberedEnablePassword);
            if (result == EnableRememberedUnlockResult.Enabled)
            {
                ConfirmingRememberedEnable = false;
                RememberedEnablePassword = string.Empty;
                RememberedEnableError = string.Empty;
                ShowRememberedEnablePassword = false;
                ToastRequested?.Invoke(Localizer.GetString("Book.Remembered.EnabledToast"));
            }
            else
            {
                // The dialog stays open with the reason; the switch
                // stays off because custody holds nothing.
                RememberedEnableError = RememberedEnableFailureText(Localizer, result);
                if (result == EnableRememberedUnlockResult.WrongPassword)
                {
                    RememberedEnablePassword = string.Empty;
                }
            }

            await RefreshRememberedUnlockStateAsync();
            ResyncRememberedSwitchDeferred();
            return result;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Disabling: deletes the wrapped key, the platform key and the
    /// suspension flag, with no password asked (plan §四) — but only
    /// from the unlocked session (review M8). A locked caller gets a
    /// no-op and the switch re-syncs to the real state.
    /// </summary>
    public async Task DisableRememberedUnlockCoreAsync()
    {
        if (!IsUnlocked)
        {
            await RefreshRememberedUnlockStateAsync();
            return;
        }

        var wasEnabled = _rememberedState.IsEnabled;
        IsBusy = true;
        try
        {
            await _session.DisableRememberedUnlockAsync();
            ConfirmingRememberedEnable = false;
            RememberedEnablePassword = string.Empty;
            await RefreshRememberedUnlockStateAsync();
            if (wasEnabled && !_rememberedState.IsEnabled)
            {
                ToastRequested?.Invoke(Localizer.GetString("Book.Remembered.DisabledToast"));
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Explicit, localized reason for every enable refusal — shared
    /// by the management dialog and the first-setup degradation
    /// notice so the two surfaces can never word M2/M5 differently.
    /// </summary>
    internal static string RememberedEnableFailureText(
        IFuXLocalizer localizer,
        EnableRememberedUnlockResult result) => result switch
    {
        EnableRememberedUnlockResult.WrongPassword =>
            localizer.GetString("Diary.Error.WrongPassword"),
        EnableRememberedUnlockResult.NoSecureLockScreen =>
            localizer.GetString("Book.Remembered.ErrorNoSecureLockScreen"),
        EnableRememberedUnlockResult.SoftwareKeyRefused =>
            localizer.GetString("Book.Remembered.ErrorSoftwareKey"),
        EnableRememberedUnlockResult.NotUnlocked =>
            localizer.GetString("Diary.Error.NotUnlocked"),
        // The password verified; the custody store is what failed.
        // The copy must say so — the old shared "enabling failed"
        // line made the user retype a correct password four times
        // on device (1.0.26) believing it was wrong.
        EnableRememberedUnlockResult.TransientFailure =>
            localizer.GetString("Book.Remembered.ErrorStoreFailed"),
        EnableRememberedUnlockResult.Unsupported =>
            localizer.GetString("Book.Remembered.ErrorUnsupported"),
        _ => localizer.GetString("Book.Remembered.ErrorFailed"),
    };

    /// <summary>
    /// First-setup remembered-unlock attempt (management form and,
    /// via the same session call, the wizard): the password was just
    /// set and the session is unlocked, so enabling re-verifies it
    /// through the session exactly like the switch flow. Failure
    /// degrades to "not remembered" with an explicit notice — the
    /// password setup itself is never rolled back (plan §三).
    /// Returns the notice to show, or null on success / not asked.
    /// </summary>
    internal async Task<string?> TryEnableRememberedAfterSetupAsync(
        string password,
        bool requested)
    {
        if (!requested || !_session.IsRememberedUnlockSupported)
        {
            return null;
        }

        var result = await _session.EnableRememberedUnlockAsync(password);
        await RefreshRememberedUnlockStateAsync();
        return result == EnableRememberedUnlockResult.Enabled
            ? null
            : Localizer.GetFormatString(
                "Book.Remembered.SetupFailed",
                RememberedEnableFailureText(Localizer, result));
    }

    /// <summary>
    /// Manual lock (Phase 3 B4, plan §六.5/R9): the lock goes through
    /// the save ↔ lock coordinator — the same procedure as auto-lock —
    /// instead of locking the session directly. A lock that lands
    /// while a save is in flight waits for it (bounded), and a dirty
    /// editor defers it with the notice instead of discarding the
    /// edit. (B3's direct <c>_session.Lock()</c> here bypassed both,
    /// and a save racing the lock could re-add a plaintext FTS row
    /// after the lock-time index clearing.)
    /// </summary>
    [RelayCommand]
    private async Task LockAsync()
    {
        if (_lockCoordinator is null)
        {
            // Manual lock without the coordinator still suspends
            // remembered unlock first (review M3), degrading to a
            // custody clear when the suspension cannot persist.
            if (!await _session.SuspendRememberedUnlockAsync())
            {
                await _session.ClearRememberedUnlockAsync(
                    reason: Shiguang.Core.Platform.DiaryKeyCustodyClearReason
                        .SuspensionPersistFailureDegrade);
            }

            _session.Lock(); // StateChanged handler resets pages and data.
            return;
        }

        var outcome = await _lockCoordinator.RequestLockAsync(_session, DiaryLockReason.Manual);
        LockDeferredNotice = outcome == DiaryLockOutcome.DeferredForUnsavedContent
            ? DiaryEncryptionCopy.LockDeferredForUnsavedContent
            : string.Empty;
    }

    [RelayCommand]
    private async Task CloseEncryptionAsync()
    {
        // Review M8: closing encryption (which also deletes the
        // remembered-unlock wrapped key) is reachable only from the
        // unlocked session. The status page already implies it;
        // this guard makes the command itself refuse while locked.
        if (!IsUnlocked)
        {
            ConfirmingClose = false;
            SetError(Localizer.GetString("Diary.Error.NotUnlocked"));
            return;
        }

        if (!ConfirmingClose)
        {
            ConfirmingClose = true;
            SetError(Localizer.GetString("Diary.Error.CloseConfirm"));
            return;
        }

        ConfirmingClose = false;
        SetError(string.Empty);
        IsBusy = true;
        try
        {
            var result = await _service.CloseEncryptionAsync(bookId: _bookId);
            if (result.Success)
            {
                // Meta deletion cleared custody in the session (M8
                // orphan cleanup); re-read so no stale switch state
                // survives into the setup page.
                await RefreshRememberedUnlockStateAsync();
                RefreshState();
                Page = DiaryEncryptionPage.Setup;
                BookBecameReadable?.Invoke();
                ToastRequested?.Invoke(Localizer.GetString("Diary.Close.Done"));
            }
            else
            {
                SetError(result.FailureReason ?? Localizer.GetString("Diary.Error.CloseFailed"));
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportPlaintextBackupAsync()
    {
        SetError(string.Empty);
        IsBusy = true;
        try
        {
            var backup = await _service.BuildPlaintextBackupAsync(bookId: _bookId);
            var fileName = $"Shiguang-Diary-Plaintext-Backup-{DateTime.Now:yyyyMMdd-HHmmss}.md";
            PlaintextBackupReady?.Invoke(fileName, backup.Text);
            if (backup.SkippedEntryIds.Count > 0)
            {
                SetError(Localizer.GetFormatString("Diary.Error.ExportSkipped", backup.SkippedEntryIds.Count));
            }
        }
        catch (DiaryEncryptionLockedException)
        {
            SetError(Localizer.GetString("Diary.Error.ExportLocked"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- Auto-lock countdown (idle lock through the coordinator) ----

    private void StartCountdown()
    {
        StopCountdown();
        var cts = new CancellationTokenSource();
        _countdownCts = cts;
        _ = RunCountdownAsync(cts.Token);
    }

    private void StopCountdown()
    {
        _countdownCts?.Cancel();
        _countdownCts = null;
        LockDeferredNotice = string.Empty;
    }

    private async Task RunCountdownAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && _session.IsUnlocked)
            {
                var now = DateTimeOffset.UtcNow;
                if (_session.IsAutoLockDue(now))
                {
                    if (_lockCoordinator is not null)
                    {
                        var outcome = await _lockCoordinator.RequestLockAsync(_session, DiaryLockReason.Auto, cancellationToken)
                            .ConfigureAwait(false);
                        if (outcome == DiaryLockOutcome.DeferredForUnsavedContent)
                        {
                            // R6.2: no polling — the shell gate's
                            // PendingLockRetryRequested subscription
                            // retries the lock the moment the save
                            // lands or the editor closes.
                            PostToUi(() => LockDeferredNotice = DiaryEncryptionCopy.LockDeferredForUnsavedContent);
                            return;
                        }

                        PostToUi(() => LockDeferredNotice = string.Empty);
                    }
                    else if (_session.CheckAutoLock(now))
                    {
                        return;
                    }
                    else
                    {
                        await Task.Delay(1000, cancellationToken);
                        continue;
                    }

                    return; // Locked (or timed-out-locked): StateChanged resets the page.
                }

                await Task.Delay(1000, cancellationToken);
            }
        }
        catch (TaskCanceledException)
        {
            // Countdown replaced or the diary locked.
        }
        catch (OperationCanceledException)
        {
            // Lock request cancelled with the countdown.
        }
    }
}
