using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The whole-book login page's view-model (C2, D1; review R3.4):
/// a shell-level presentation wrapping the same diary session,
/// deliberately separate from the diary-book management page
/// (<see cref="DiaryEncryptionViewModel"/>) so the login route can
/// never rewrite the management page's state and unlocking never
/// flashes the management status section. Reset rules: a new login
/// round (<see cref="BeginRoundAsync"/>) and a cancel clear the
/// password / error / throttle wait; repeat unlock requests inside
/// a round touch none of them; a wrong password or a throttle wait
/// keeps them (and the shell's pending intent) exactly as they are.
/// </summary>
public sealed partial class BookLoginViewModel : LocalizedViewModelBase
{
    private readonly IDiaryEncryptionSession _session;
    private readonly IDiaryRepository? _repository;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private CancellationTokenSource? _waitCts;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private string _waitText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _showPassword;

    [ObservableProperty]
    private string _bookName = string.Empty;

    public BookLoginViewModel(
        IDiaryEncryptionSession session,
        IFuXLocalizer? localizer = null,
        IDiaryRepository? repository = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _session = session;
        _repository = repository;
    }

    /// <summary>Login heading naming the book being opened.</summary>
    public string TitleText => BookName.Length > 0
        ? Localizer.GetFormatString("Book.Management.UnlockForBook", BookName)
        : Localizer.GetString("Diary.Encryption.UnlockTitle");

    public bool HasError => ErrorMessage.Length > 0;

    public bool HasWait => WaitText.Length > 0;

    /// <summary>
    /// The password box and unlock button are live only while a
    /// submission can actually run: not while one is in flight and
    /// not during the throttle wait (the wait text sits in the page
    /// footer; design notes C3).
    /// </summary>
    public bool CanSubmit => !IsBusy && !HasWait;

    /// <summary>Two-locks explanation (D3), frozen copy shared with the management page.</summary>
    public string PinLockCopy => DiaryEncryptionCopy.PinAndDiaryPasswordAreDifferentLocks;

    /// <summary>Forget = unrecoverable, frozen copy; there is no recovery entry to offer.</summary>
    public string ForgetCopy => DiaryEncryptionCopy.ForgetIsUnrecoverable;

    /// <summary>
    /// The explicit unlock-success signal (R2.5): raised only when
    /// this login command's own submission returned
    /// <see cref="DiaryUnlockResult.Success"/> — never inferred from
    /// an arbitrary session StateChanged. The shell refreshes the
    /// diary surfaces first, then reveals content and executes the
    /// pending intent.
    /// </summary>
    public event Action? UnlockSucceeded;

    /// <summary>Raised synchronously when a submission starts/ends so the shell can freeze the pending intent (R2.3).</summary>
    public event Action<bool>? SubmissionStateChanged;

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    partial void OnWaitTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasWait));
        OnPropertyChanged(nameof(CanSubmit));
    }

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanSubmit));

    partial void OnBookNameChanged(string value) => OnPropertyChanged(nameof(TitleText));

    /// <summary>
    /// Starts one login round: fresh password/error/wait, session
    /// initialized, book name loaded. The shell calls this once per
    /// round (the gate's PresentationRequested); merged repeat
    /// requests never re-run it.
    /// </summary>
    public async Task BeginRoundAsync()
    {
        _waitCts?.Cancel();
        Password = string.Empty;
        ErrorMessage = string.Empty;
        WaitText = string.Empty;
        ShowPassword = false;
        await _session.InitializeAsync().ConfigureAwait(false);
        if (_repository is not null)
        {
            var book = await _repository.GetDefaultBookAsync().ConfigureAwait(false);
            BookName = book.Name;
        }
    }

    /// <summary>Ends a round without unlocking (back / tab switch / background): no typed password survives.</summary>
    public void CancelRound()
    {
        _waitCts?.Cancel();
        Password = string.Empty;
        ErrorMessage = string.Empty;
        WaitText = string.Empty;
        ShowPassword = false;
    }

    [RelayCommand]
    private void ToggleShowPassword() => ShowPassword = !ShowPassword;

    [RelayCommand]
    private async Task SubmitAsync()
    {
        await SubmitCoreAsync();
    }

    /// <summary>
    /// One submission, single-flight: repeat taps / Enter while busy
    /// are ignored, the busy state is presented before the
    /// synchronous Argon2id derivation runs (R6.3), and the result
    /// is returned explicitly to the caller.
    /// </summary>
    public async Task<DiaryUnlockResult> SubmitCoreAsync()
    {
        if (IsBusy)
        {
            return DiaryUnlockResult.Throttled;
        }

        ErrorMessage = string.Empty;
        WaitText = string.Empty;
        IsBusy = true;
        SubmissionStateChanged?.Invoke(true);
        try
        {
            // Let the busy state render before the synchronous
            // Argon2id derivation blocks the UI thread.
            await Task.Yield();
            var result = await _session.UnlockAsync(Password);
            switch (result)
            {
                case DiaryUnlockResult.Success:
                    Password = string.Empty;
                    ErrorMessage = string.Empty;
                    WaitText = string.Empty;
                    UnlockSucceeded?.Invoke();
                    break;
                case DiaryUnlockResult.WrongPassword:
                    ErrorMessage = Localizer.GetString("Diary.Error.WrongPassword");
                    break;
                case DiaryUnlockResult.Throttled:
                    ErrorMessage = Localizer.GetString("Diary.Error.Throttled");
                    break;
                default:
                    // Key material gone / damaged (R7.4): say so
                    // plainly; the shell keeps the profile-tab escape.
                    ErrorMessage = Localizer.GetString("Diary.Error.NoPassword");
                    break;
            }

            return result;
        }
        finally
        {
            IsBusy = false;
            SubmissionStateChanged?.Invoke(false);
            if (!_session.IsUnlocked && _session.Throttle.CurrentDelay > TimeSpan.Zero)
            {
                _ = RunWaitCountdownAsync();
            }
        }
    }

    private async Task RunWaitCountdownAsync()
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
                    PostToUi(() => WaitText = string.Empty);
                    return;
                }

                PostToUi(() => WaitText = Localizer.GetFormatString(
                    "Diary.Error.Wait", Math.Ceiling(remaining.TotalSeconds).ToString("0")));
                await Task.Delay(500, cts.Token);
            }
        }
        catch (TaskCanceledException)
        {
            // Replaced by a newer countdown or by unlock/cancel.
        }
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
}
