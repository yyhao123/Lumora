using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Mobile app lock (brought forward from Phase 3 as a minimal version): an
/// optional 4–6 digit PIN that gates the single-view shell at startup. Only
/// a salted PBKDF2 record is persisted (see <see cref="AppLockPin"/>); the
/// PIN itself is never stored. One PIN-pad state machine serves both the
/// full-screen unlock prompt and the settings flows in the 我的 tab
/// (set / change / disable, the latter two after verifying the current PIN).
/// Biometric unlock is deliberately not part of this batch: the Android head
/// has no biometric channel today (MainActivity is an AvaloniaMainActivity,
/// not a FragmentActivity, and no AndroidX.Biometric dependency exists), so
/// it needs its own platform plumbing later.
/// </summary>
public sealed partial class AppLockViewModel : ViewModelBase
{
    private enum PadPurpose
    {
        Unlock,
        SetNew,
        ConfirmNew,
        VerifyForChange,
        VerifyForDisable
    }

    private readonly ISettingsService _settingsService;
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

    public AppLockViewModel(ISettingsService settingsService)
    {
        _settingsService = settingsService;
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

    partial void OnHasPinChanged(bool value)
    {
        OnPropertyChanged(nameof(HasNoPin));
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
            StatusMessage = HasPin ? "应用锁已开启" : "应用锁未开启";
            if (HasPin)
            {
                BeginPad(PadPurpose.Unlock, "输入 PIN 解锁");
                IsLocked = true;
            }

            CrashLog.Step($"AppLock initialized (hasPin={HasPin})");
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
                    SetBuffer(string.Empty);
                    PadError = string.Empty;
                    IsLocked = false;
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
            await _settingsService.SetAsync(SettingKeys.AppLockPinHash, hashRecord);
            _storedHash = hashRecord;
            HasPin = hashRecord.Length > 0;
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

    private void BeginPad(PadPurpose purpose, string title)
    {
        _purpose = purpose;
        PadTitle = title;
        PadError = string.Empty;
        SetBuffer(string.Empty);
        OnPropertyChanged(nameof(ShowCancel));
        OnPropertyChanged(nameof(CancelLabel));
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
