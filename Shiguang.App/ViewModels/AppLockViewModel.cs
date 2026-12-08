using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Mobile app lock (brought forward from Phase 3 as a minimal version): an
/// optional 4–6 digit PIN that gates the single-view shell at startup. Only
/// a salted PBKDF2 record is persisted (see <see cref="AppLockPin"/>); the
/// PIN itself is never stored. One PIN-pad state machine serves both the
/// full-screen unlock prompt and the settings flows in the 我的 tab
/// (set / change / disable, the latter two after verifying the current PIN).
/// Biometric unlock (Android framework BiometricPrompt, STRONG | WEAK so
/// face unlock is admitted) is an opt-in shortcut layered on top of the
/// PIN: it can only be enabled after verifying the PIN, it stores nothing
/// but a bool flag, every non-success falls back to this pad without
/// re-prompting, and removing the PIN retires it. The decision rules live
/// in <see cref="BiometricUnlockPolicy"/>; the PIN logic below is
/// untouched by it.
/// </summary>
public sealed partial class AppLockViewModel : ViewModelBase
{
    private enum PadPurpose
    {
        Unlock,
        SetNew,
        ConfirmNew,
        VerifyForChange,
        VerifyForDisable,
        VerifyForBiometricEnable
    }

    private readonly ISettingsService _settingsService;
    private readonly IBiometricUnlockService _biometricService;
    private BiometricAvailability _biometricAvailability = BiometricAvailability.Unsupported;
    private bool _autoPromptedThisLockEpisode;
    private bool _biometricAttemptInFlight;
    private string _storedHash = string.Empty;
    private string _pendingNewPin = string.Empty;
    private PadPurpose _purpose = PadPurpose.Unlock;
    private string _buffer = string.Empty;

    [ObservableProperty]
    private bool _isLocked;

    [ObservableProperty]
    private bool _hasPin;

    [ObservableProperty]
    private bool _isPinSheetOpen;

    [ObservableProperty]
    private string _padTitle = string.Empty;

    [ObservableProperty]
    private string _padError = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "应用锁未开启";

    [ObservableProperty]
    private bool _isBiometricEnabled;

    public AppLockViewModel(ISettingsService settingsService, IBiometricUnlockService biometricService)
    {
        _settingsService = settingsService;
        _biometricService = biometricService;
    }

    /// <summary>Filled/empty dots reflecting the current pad input (always MaxLength dots).</summary>
    public string PinDots =>
        new string('●', _buffer.Length) + new string('○', AppLockPin.MaxLength - _buffer.Length);

    public bool CanConfirm => _buffer.Length >= AppLockPin.MinLength;

    public bool HasPadError => PadError.Length > 0;

    public bool HasNoPin => !HasPin;

    /// <summary>The unlock prompt has no way out; only the settings sheet can be cancelled.</summary>
    public bool ShowCancel => _purpose != PadPurpose.Unlock;

    /// <summary>Label of the pad's bottom-left key: blank in unlock mode (CancelPad no-ops there).</summary>
    public string CancelLabel => ShowCancel ? "取消" : string.Empty;

    // ---- Biometric presentation state (availability is re-read live on
    // every use; these properties project the latest reading) ----

    private BiometricSettingPresentation BiometricPresentation =>
        BiometricUnlockPolicy.SettingPresentation(_biometricAvailability);

    /// <summary>The settings row exists only with a PIN and a platform that has any biometric story.</summary>
    public bool ShowBiometricSetting => HasPin && BiometricPresentation != BiometricSettingPresentation.Hidden;

    /// <summary>True when the row offers the on/off toggle (biometrics usable right now).</summary>
    public bool CanToggleBiometric => HasPin && BiometricPresentation == BiometricSettingPresentation.Toggle;

    public string BiometricToggleLabel => IsBiometricEnabled ? "关闭生物识别解锁" : "开启生物识别解锁";

    public string BiometricSettingHint => _biometricAvailability switch
    {
        BiometricAvailability.Available => IsBiometricEnabled
            ? "已开启：锁定时可用指纹或面容解锁，失败时仍使用 PIN。"
            : "开启后，锁定时可用指纹或面容快速解锁。",
        BiometricAvailability.NoneEnrolled => "尚未录入指纹或面容：请先在系统设置中录入，再开启生物识别解锁。",
        BiometricAvailability.NoHardware => "此设备不支持生物识别，无法开启。",
        BiometricAvailability.TemporarilyUnavailable => "生物识别暂时不可用，暂时无法开启。",
        _ => string.Empty,
    };

    /// <summary>The pad's manual biometric button: unlock purpose only, opted in and available right now.</summary>
    public bool ShowBiometricUnlock =>
        _purpose == PadPurpose.Unlock
        && BiometricUnlockPolicy.CanManualPrompt(HasPin, IsBiometricEnabled, _biometricAvailability);

    partial void OnHasPinChanged(bool value)
    {
        OnPropertyChanged(nameof(HasNoPin));
        OnPropertyChanged(nameof(ShowBiometricSetting));
        OnPropertyChanged(nameof(CanToggleBiometric));
        OnPropertyChanged(nameof(ShowBiometricUnlock));
    }

    partial void OnIsBiometricEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(BiometricToggleLabel));
        OnPropertyChanged(nameof(BiometricSettingHint));
        OnPropertyChanged(nameof(ShowBiometricUnlock));
    }

    /// <summary>
    /// Re-reads live biometric availability (enrollment may have changed
    /// in the system settings since the last read) and republishes the
    /// projected presentation properties.
    /// </summary>
    public void RefreshBiometricAvailability()
    {
        try
        {
            _biometricAvailability = _biometricService.GetAvailability();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("AppLockViewModel.RefreshBiometricAvailability", ex);
            _biometricAvailability = BiometricAvailability.Unsupported;
        }

        OnPropertyChanged(nameof(ShowBiometricSetting));
        OnPropertyChanged(nameof(CanToggleBiometric));
        OnPropertyChanged(nameof(BiometricSettingHint));
        OnPropertyChanged(nameof(ShowBiometricUnlock));
    }

    partial void OnPadErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasPadError));
    }

    /// <summary>
    /// Loads the persisted PIN record and locks the shell when one exists.
    /// Called once by the mobile shell during startup; the desktop shell
    /// never touches this view-model.
    /// </summary>
    public async Task InitializeAsync()
    {
        try
        {
            _storedHash = await _settingsService.GetAsync(SettingKeys.AppLockPinHash, string.Empty);
            HasPin = _storedHash.Length > 0;
            // The biometric flag alone is not enough: it only takes
            // effect while a PIN exists (BiometricUnlockPolicy.IsEffective).
            var biometricFlag = await _settingsService.GetAsync(SettingKeys.AppLockBiometricEnabled, false);
            IsBiometricEnabled = BiometricUnlockPolicy.IsEffective(HasPin, biometricFlag);
            RefreshBiometricAvailability();
            StatusMessage = HasPin ? "应用锁已开启" : "应用锁未开启";
            if (HasPin)
            {
                _autoPromptedThisLockEpisode = false;
                BeginPad(PadPurpose.Unlock, "输入 PIN 解锁");
                IsLocked = true;
            }

            CrashLog.Step($"AppLock initialized (hasPin={HasPin}, biometric={IsBiometricEnabled}, availability={_biometricAvailability})");
        }
        catch (Exception ex)
        {
            // A settings-store failure must not brick the app behind a lock
            // screen that can never be satisfied: fail open, but log it.
            CrashLog.WriteCrash("AppLockViewModel.InitializeAsync", ex);
            HasPin = false;
            IsLocked = false;
        }
    }

    // ---- Settings entry points (我的 tab) ----

    [RelayCommand]
    private void BeginSetPin()
    {
        if (HasPin)
        {
            return;
        }

        BeginPad(PadPurpose.SetNew, "设置 PIN（4–6 位数字）");
        IsPinSheetOpen = true;
    }

    [RelayCommand]
    private void BeginChangePin()
    {
        if (!HasPin)
        {
            return;
        }

        BeginPad(PadPurpose.VerifyForChange, "输入当前 PIN");
        IsPinSheetOpen = true;
    }

    [RelayCommand]
    private void BeginDisablePin()
    {
        if (!HasPin)
        {
            return;
        }

        BeginPad(PadPurpose.VerifyForDisable, "输入当前 PIN 以关闭应用锁");
        IsPinSheetOpen = true;
    }

    /// <summary>
    /// The biometric settings toggle. Turning it OFF is immediate;
    /// turning it ON first routes through the PIN pad — the flag may
    /// only be set by someone who knows the PIN (verified in
    /// ConfirmAsync under <see cref="PadPurpose.VerifyForBiometricEnable"/>).
    /// </summary>
    [RelayCommand]
    private async Task ToggleBiometricAsync()
    {
        RefreshBiometricAvailability();
        if (!CanToggleBiometric)
        {
            return;
        }

        if (IsBiometricEnabled)
        {
            await PersistBiometricEnabledAsync(false, closeSheet: false);
            return;
        }

        BeginPad(PadPurpose.VerifyForBiometricEnable, "输入 PIN 以开启生物识别解锁");
        IsPinSheetOpen = true;
    }

    private async Task PersistBiometricEnabledAsync(bool enabled, bool closeSheet)
    {
        try
        {
            await _settingsService.SetAsync(SettingKeys.AppLockBiometricEnabled, enabled);
            IsBiometricEnabled = enabled;
            SetBuffer(string.Empty);
            PadError = string.Empty;
            if (closeSheet)
            {
                IsPinSheetOpen = false;
            }

            StatusMessage = enabled ? "生物识别解锁已开启" : "生物识别解锁已关闭";
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("AppLockViewModel.PersistBiometricEnabledAsync", ex);
            FailAttempt("保存失败，请重试");
        }
    }

    // ---- PIN pad ----

    [RelayCommand]
    private void PressDigit(string? digit)
    {
        if (digit is not { Length: 1 } || digit[0] is < '0' or > '9' || _buffer.Length >= AppLockPin.MaxLength)
        {
            return;
        }

        PadError = string.Empty;
        SetBuffer(_buffer + digit);
    }

    [RelayCommand]
    private void PressBackspace()
    {
        if (_buffer.Length > 0)
        {
            PadError = string.Empty;
            SetBuffer(_buffer[..^1]);
        }
    }

    [RelayCommand]
    private void CancelPad()
    {
        if (_purpose == PadPurpose.Unlock)
        {
            return;
        }

        _pendingNewPin = string.Empty;
        SetBuffer(string.Empty);
        PadError = string.Empty;
        IsPinSheetOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (!CanConfirm)
        {
            return;
        }

        switch (_purpose)
        {
            case PadPurpose.Unlock:
                if (AppLockPin.Verify(_buffer, _storedHash))
                {
                    CompleteUnlock();
                }
                else
                {
                    FailAttempt("PIN 不正确，请重试");
                }

                break;

            case PadPurpose.VerifyForBiometricEnable:
                if (AppLockPin.Verify(_buffer, _storedHash))
                {
                    await PersistBiometricEnabledAsync(true, closeSheet: true);
                }
                else
                {
                    FailAttempt("PIN 不正确，请重试");
                }

                break;

            case PadPurpose.SetNew:
                _pendingNewPin = _buffer;
                BeginPad(PadPurpose.ConfirmNew, "再次输入以确认");
                break;

            case PadPurpose.ConfirmNew:
                if (_buffer == _pendingNewPin)
                {
                    await PersistPinAsync(AppLockPin.CreateHash(_buffer), "应用锁已开启");
                }
                else
                {
                    _pendingNewPin = string.Empty;
                    BeginPad(PadPurpose.SetNew, "设置 PIN（4–6 位数字）");
                    PadError = "两次输入不一致，请重新设置";
                }

                break;

            case PadPurpose.VerifyForChange:
                if (AppLockPin.Verify(_buffer, _storedHash))
                {
                    BeginPad(PadPurpose.SetNew, "输入新 PIN（4–6 位数字）");
                }
                else
                {
                    FailAttempt("PIN 不正确，请重试");
                }

                break;

            case PadPurpose.VerifyForDisable:
                if (AppLockPin.Verify(_buffer, _storedHash))
                {
                    await PersistPinAsync(string.Empty, "应用锁已关闭");
                }
                else
                {
                    FailAttempt("PIN 不正确，请重试");
                }

                break;
        }
    }

    private async Task PersistPinAsync(string hashRecord, string successMessage)
    {
        try
        {
            var hadPin = _storedHash.Length > 0;
            await _settingsService.SetAsync(SettingKeys.AppLockPinHash, hashRecord);
            _storedHash = hashRecord;
            HasPin = hashRecord.Length > 0;
            if (!HasPin || !hadPin)
            {
                // Removing the PIN retires biometric unlock with it; a
                // freshly set PIN likewise starts with it off — enabling
                // always goes through the explicit verified toggle.
                if (IsBiometricEnabled)
                {
                    await _settingsService.SetAsync(SettingKeys.AppLockBiometricEnabled, false);
                }

                IsBiometricEnabled = false;
            }
            _pendingNewPin = string.Empty;
            SetBuffer(string.Empty);
            PadError = string.Empty;
            IsPinSheetOpen = false;
            StatusMessage = successMessage;
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("AppLockViewModel.PersistPinAsync", ex);
            FailAttempt("保存失败，请重试");
        }
    }

    // ---- Lock-screen biometric flow ----

    /// <summary>
    /// Called by the shell view when the lock overlay is (or becomes)
    /// visible. Spends the episode's single automatic prompt when the
    /// policy allows it; any non-success simply leaves the PIN pad in
    /// place — no error text, no second automatic attempt.
    /// </summary>
    public async Task OnLockScreenShownAsync()
    {
        if (!IsLocked)
        {
            return;
        }

        RefreshBiometricAvailability();
        if (!BiometricUnlockPolicy.ShouldAutoPrompt(
                HasPin, IsBiometricEnabled, _biometricAvailability, _autoPromptedThisLockEpisode))
        {
            return;
        }

        _autoPromptedThisLockEpisode = true;
        await AttemptBiometricUnlockAsync();
    }

    /// <summary>The pad's manual "use fingerprint / face" button: no episode budget, same fallback.</summary>
    [RelayCommand]
    private async Task PromptBiometricAsync()
    {
        RefreshBiometricAvailability();
        if (!BiometricUnlockPolicy.CanManualPrompt(HasPin, IsBiometricEnabled, _biometricAvailability))
        {
            return;
        }

        await AttemptBiometricUnlockAsync();
    }

    private async Task AttemptBiometricUnlockAsync()
    {
        if (_biometricAttemptInFlight || !IsLocked)
        {
            return;
        }

        _biometricAttemptInFlight = true;
        try
        {
            var outcome = await _biometricService.AuthenticateAsync("解锁时光", "使用 PIN");
            CrashLog.Step($"AppLock biometric attempt finished (outcome={outcome})");
            if (BiometricUnlockPolicy.UnlocksApp(outcome) && IsLocked)
            {
                CompleteUnlock();
            }
        }
        catch (Exception ex)
        {
            // A biometric channel failure must never wedge the lock
            // screen: the PIN pad underneath stays fully usable.
            CrashLog.WriteCrash("AppLockViewModel.AttemptBiometricUnlockAsync", ex);
        }
        finally
        {
            _biometricAttemptInFlight = false;
        }
    }

    private void CompleteUnlock()
    {
        SetBuffer(string.Empty);
        PadError = string.Empty;
        IsLocked = false;
    }

    private void BeginPad(PadPurpose purpose, string title)
    {
        _purpose = purpose;
        PadTitle = title;
        PadError = string.Empty;
        SetBuffer(string.Empty);
        OnPropertyChanged(nameof(ShowCancel));
        OnPropertyChanged(nameof(CancelLabel));
        OnPropertyChanged(nameof(ShowBiometricUnlock));
    }

    private void FailAttempt(string message)
    {
        SetBuffer(string.Empty);
        PadError = message;
    }

    private void SetBuffer(string value)
    {
        _buffer = value;
        OnPropertyChanged(nameof(PinDots));
        OnPropertyChanged(nameof(CanConfirm));
    }
}
