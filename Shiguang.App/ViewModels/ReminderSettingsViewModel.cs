using CommunityToolkit.Mvvm.ComponentModel;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The retention reminders' settings (mobile 我的 → 设置 page): the
/// daily writing reminder and the "on this day" morning push, each
/// with its own switch and time, sharing one notification channel.
/// Unlike the editor settings (explicit Save button), every edit here
/// persists immediately and re-arms the platform alarms in the same
/// breath — a reminder the user just switched on must not wait for a
/// Save tap in another part of the page. All scheduling decisions are
/// <see cref="ReminderPolicy"/>'s; this class owns persistence,
/// permission flow and projection onto the platform service.
/// <para>
/// Permission flow: turning a switch ON is the in-context moment to
/// ask for the runtime notification permission (Android 13+). A
/// refusal does not flip the switch back — the setting stays as the
/// user left it, the page shows why nothing will arrive, and the
/// alarms stay armed for the day the permission appears.
/// </para>
/// </summary>
public sealed partial class ReminderSettingsViewModel : LocalizedViewModelBase
{
    private readonly ISettingsService _settingsService;
    private readonly INotificationService _notificationService;
    private bool _isLoaded;
    private NotificationPermissionState _permissionState = NotificationPermissionState.Unsupported;

    [ObservableProperty]
    private bool _writingEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WritingTimeText))]
    private TimeSpan? _writingTime = TimeSpan.FromMinutes(SettingKeys.DefaultWritingReminderTimeMinutes);

    [ObservableProperty]
    private string _writingText = string.Empty;

    [ObservableProperty]
    private bool _onThisDayEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnThisDayTimeText))]
    private TimeSpan? _onThisDayTime = TimeSpan.FromMinutes(SettingKeys.DefaultOnThisDayReminderTimeMinutes);

    public ReminderSettingsViewModel(
        ISettingsService settingsService,
        INotificationService notificationService,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _settingsService = settingsService;
        _notificationService = notificationService;
    }

    /// <summary>Time-capsule label (mockup: 21:00).</summary>
    public string WritingTimeText =>
        (WritingTime ?? TimeSpan.Zero).ToString(@"hh\:mm");

    public string OnThisDayTimeText =>
        (OnThisDayTime ?? TimeSpan.Zero).ToString(@"hh\:mm");

    /// <summary>The whole settings section hides on platforms with no notification channel.</summary>
    public bool IsSupported => _notificationService.Capability == NotificationCapability.Supported;

    /// <summary>Placeholder for the reminder-text box: the copy used while the box stays empty.</summary>
    public string WritingTextPlaceholder => Localizer.GetString("Mobile.Settings.WritingPlaceholder");

    public bool HasPermissionHint => PermissionHint.Length > 0;

    /// <summary>
    /// Why reminders will not arrive despite being switched on — only
    /// the Denied state speaks; NotRequested asks in context instead,
    /// and Granted/Unsupported need no words here.
    /// </summary>
    public string PermissionHint =>
        IsSupported && _permissionState == NotificationPermissionState.Denied && (WritingEnabled || OnThisDayEnabled)
            ? Localizer.GetString("Mobile.Settings.Permission")
            : string.Empty;

    /// <summary>
    /// Loads the persisted switches/times/text, heals the platform
    /// schedule from them (alarms the OS dropped — after a force-stop
    /// or a restore — come back here), and re-reads the permission
    /// state. Called by the mobile shell at startup; the desktop shell
    /// never touches this view-model.
    /// </summary>
    public async Task LoadAsync()
    {
        try
        {
            WritingEnabled = await _settingsService.GetAsync(SettingKeys.ReminderWritingEnabled, SettingKeys.DefaultReminderEnabled);
            var writingMinutes = await _settingsService.GetAsync(
                SettingKeys.ReminderWritingTimeMinutes, SettingKeys.DefaultWritingReminderTimeMinutes);
            WritingTime = ReminderPolicy.TimeOfDayFromMinutes(writingMinutes).ToTimeSpan();
            WritingText = await _settingsService.GetAsync(SettingKeys.ReminderWritingText, string.Empty);
            OnThisDayEnabled = await _settingsService.GetAsync(SettingKeys.ReminderOnThisDayEnabled, SettingKeys.DefaultReminderEnabled);
            var onThisDayMinutes = await _settingsService.GetAsync(
                SettingKeys.ReminderOnThisDayTimeMinutes, SettingKeys.DefaultOnThisDayReminderTimeMinutes);
            OnThisDayTime = ReminderPolicy.TimeOfDayFromMinutes(onThisDayMinutes).ToTimeSpan();
            _isLoaded = true;
            RefreshPermissionState();
            SyncAlarms();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("ReminderSettingsViewModel.LoadAsync", ex);
        }
    }

    /// <summary>Re-reads the live permission state (it can change in the system settings at any time).</summary>
    public void RefreshPermissionState()
    {
        try
        {
            _permissionState = _notificationService.GetPermissionState();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("ReminderSettingsViewModel.RefreshPermissionState", ex);
            _permissionState = NotificationPermissionState.Unsupported;
        }

        OnPropertyChanged(nameof(PermissionHint));
        OnPropertyChanged(nameof(HasPermissionHint));
    }

    partial void OnWritingEnabledChanged(bool value)
    {
        _ = PersistAndSyncAsync(
            () => _settingsService.SetAsync(SettingKeys.ReminderWritingEnabled, value),
            askPermission: value);
    }

    partial void OnOnThisDayEnabledChanged(bool value)
    {
        _ = PersistAndSyncAsync(
            () => _settingsService.SetAsync(SettingKeys.ReminderOnThisDayEnabled, value),
            askPermission: value);
    }

    partial void OnWritingTimeChanged(TimeSpan? value)
    {
        if (value is { } time)
        {
            _ = PersistAndSyncAsync(
                () => _settingsService.SetAsync(SettingKeys.ReminderWritingTimeMinutes, MinutesOf(time)),
                askPermission: false);
        }
    }

    partial void OnOnThisDayTimeChanged(TimeSpan? value)
    {
        if (value is { } time)
        {
            _ = PersistAndSyncAsync(
                () => _settingsService.SetAsync(SettingKeys.ReminderOnThisDayTimeMinutes, MinutesOf(time)),
                askPermission: false);
        }
    }

    partial void OnWritingTextChanged(string value)
    {
        _ = PersistAndSyncAsync(
            () => _settingsService.SetAsync(SettingKeys.ReminderWritingText, value),
            askPermission: false);
    }

    private async Task PersistAndSyncAsync(Func<Task> persist, bool askPermission)
    {
        if (!_isLoaded)
        {
            return;
        }

        try
        {
            await persist();
            if (askPermission && _notificationService.GetPermissionState() == NotificationPermissionState.NotRequested)
            {
                await _notificationService.RequestPermissionAsync();
            }

            RefreshPermissionState();
            SyncAlarms();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("ReminderSettingsViewModel.PersistAndSyncAsync", ex);
        }
    }

    /// <summary>Hands the complete desired alarm set (ReminderPolicy's computation) to the platform.</summary>
    private void SyncAlarms()
    {
        var alarms = ReminderPolicy.DesiredAlarms(
            WritingEnabled,
            WritingTime is { } writing ? MinutesOf(writing) : SettingKeys.DefaultWritingReminderTimeMinutes,
            OnThisDayEnabled,
            OnThisDayTime is { } onThisDay ? MinutesOf(onThisDay) : SettingKeys.DefaultOnThisDayReminderTimeMinutes);
        _notificationService.UpdateReminderAlarms(alarms);
        OnPropertyChanged(nameof(PermissionHint));
        OnPropertyChanged(nameof(HasPermissionHint));
    }

    private static int MinutesOf(TimeSpan time) =>
        (int)Math.Clamp(time.TotalMinutes, 0, 24 * 60 - 1);
}
