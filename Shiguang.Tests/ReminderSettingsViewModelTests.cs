using Shiguang.App.ViewModels;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// The reminder settings view-model against the in-memory fakes:
/// loading projects the persisted switches/times/text and heals the
/// platform schedule from them; every edit persists immediately and
/// re-hands the complete desired-alarm set to the platform; turning a
/// switch on asks for the runtime permission exactly when it has never
/// been asked; a refusal keeps the switch as the user left it and
/// surfaces the hint instead.
/// </summary>
public sealed class ReminderSettingsViewModelTests
{
    [Fact]
    public async Task LoadAsync_ProjectsPersistedSettingsAndHealsTheSchedule()
    {
        var settings = new FakeSettingsService();
        await settings.SetAsync(SettingKeys.ReminderWritingEnabled, true);
        await settings.SetAsync(SettingKeys.ReminderWritingTimeMinutes, 20 * 60 + 30);
        await settings.SetAsync(SettingKeys.ReminderWritingText, "写两句吧");
        await settings.SetAsync(SettingKeys.ReminderOnThisDayEnabled, true);
        await settings.SetAsync(SettingKeys.ReminderOnThisDayTimeMinutes, 7 * 60 + 45);
        var notifications = new FakeNotificationService();
        var viewModel = new ReminderSettingsViewModel(settings, notifications);

        await viewModel.LoadAsync();

        Assert.True(viewModel.WritingEnabled);
        Assert.Equal(new TimeSpan(20, 30, 0), viewModel.WritingTime);
        Assert.Equal("写两句吧", viewModel.WritingText);
        Assert.True(viewModel.OnThisDayEnabled);
        Assert.Equal(new TimeSpan(7, 45, 0), viewModel.OnThisDayTime);
        var alarms = Assert.Single(notifications.AlarmUpdates);
        Assert.Equal(
            [
                new ReminderAlarm(ReminderKind.Writing, new TimeOnly(20, 30)),
                new ReminderAlarm(ReminderKind.OnThisDay, new TimeOnly(7, 45)),
            ],
            alarms);
    }

    [Fact]
    public async Task LoadAsync_NothingPersisted_DefaultsToOffAndArmsNothing()
    {
        var notifications = new FakeNotificationService();
        var viewModel = new ReminderSettingsViewModel(new FakeSettingsService(), notifications);

        await viewModel.LoadAsync();

        Assert.False(viewModel.WritingEnabled);
        Assert.False(viewModel.OnThisDayEnabled);
        Assert.Equal(new TimeSpan(21, 0, 0), viewModel.WritingTime);
        Assert.Equal(new TimeSpan(8, 0, 0), viewModel.OnThisDayTime);
        Assert.Empty(Assert.Single(notifications.AlarmUpdates));
    }

    [Fact]
    public async Task TogglingWritingOn_PersistsAndArmsTheWritingAlarm()
    {
        var settings = new FakeSettingsService();
        var notifications = new FakeNotificationService();
        var viewModel = new ReminderSettingsViewModel(settings, notifications);
        await viewModel.LoadAsync();
        notifications.AlarmUpdates.Clear();

        viewModel.WritingEnabled = true;
        await WaitForAsync(() => notifications.AlarmUpdates.Count > 0);

        Assert.True(await settings.GetAsync(SettingKeys.ReminderWritingEnabled, false));
        var alarms = Assert.Single(notifications.AlarmUpdates);
        Assert.Equal([new ReminderAlarm(ReminderKind.Writing, new TimeOnly(21, 0))], alarms);
    }

    [Fact]
    public async Task TogglingWritingOff_PersistsAndDisarms()
    {
        var settings = new FakeSettingsService();
        await settings.SetAsync(SettingKeys.ReminderWritingEnabled, true);
        var notifications = new FakeNotificationService();
        var viewModel = new ReminderSettingsViewModel(settings, notifications);
        await viewModel.LoadAsync();
        notifications.AlarmUpdates.Clear();

        viewModel.WritingEnabled = false;
        await WaitForAsync(() => notifications.AlarmUpdates.Count > 0);

        Assert.False(await settings.GetAsync(SettingKeys.ReminderWritingEnabled, true));
        Assert.Empty(Assert.Single(notifications.AlarmUpdates));
    }

    [Fact]
    public async Task ChangingTheTime_PersistsMinutesAndRearmsAtTheNewTime()
    {
        var settings = new FakeSettingsService();
        await settings.SetAsync(SettingKeys.ReminderWritingEnabled, true);
        var notifications = new FakeNotificationService();
        var viewModel = new ReminderSettingsViewModel(settings, notifications);
        await viewModel.LoadAsync();
        notifications.AlarmUpdates.Clear();

        viewModel.WritingTime = new TimeSpan(22, 15, 0);
        await WaitForAsync(() => notifications.AlarmUpdates.Count > 0);

        Assert.Equal(22 * 60 + 15, await settings.GetAsync(SettingKeys.ReminderWritingTimeMinutes, 0));
        var alarms = Assert.Single(notifications.AlarmUpdates);
        Assert.Equal([new ReminderAlarm(ReminderKind.Writing, new TimeOnly(22, 15))], alarms);
    }

    [Fact]
    public async Task ChangingTheText_PersistsIt()
    {
        var settings = new FakeSettingsService();
        var notifications = new FakeNotificationService();
        var viewModel = new ReminderSettingsViewModel(settings, notifications);
        await viewModel.LoadAsync();

        viewModel.WritingText = "今晚写日记";
        await WaitForAsync(() => notifications.AlarmUpdates.Count > 1);

        Assert.Equal("今晚写日记", await settings.GetAsync(SettingKeys.ReminderWritingText, string.Empty));
    }

    [Fact]
    public async Task EnablingWithUnaskedPermission_AsksOnceInContext()
    {
        var notifications = new FakeNotificationService
        {
            PermissionState = NotificationPermissionState.NotRequested,
            RequestResult = NotificationPermissionState.Granted,
        };
        var viewModel = new ReminderSettingsViewModel(new FakeSettingsService(), notifications);
        await viewModel.LoadAsync();

        viewModel.WritingEnabled = true;
        await WaitForAsync(() => notifications.AlarmUpdates.Count > 1);

        Assert.Equal(1, notifications.RequestPermissionCallCount);
        Assert.False(viewModel.HasPermissionHint);
    }

    [Fact]
    public async Task EnablingWithGrantedPermission_NeverAsks()
    {
        var notifications = new FakeNotificationService
        {
            PermissionState = NotificationPermissionState.Granted,
        };
        var viewModel = new ReminderSettingsViewModel(new FakeSettingsService(), notifications);
        await viewModel.LoadAsync();

        viewModel.OnThisDayEnabled = true;
        await WaitForAsync(() => notifications.AlarmUpdates.Count > 1);

        Assert.Equal(0, notifications.RequestPermissionCallCount);
    }

    [Fact]
    public async Task RefusedPermission_KeepsTheSwitchAndShowsTheHint()
    {
        var notifications = new FakeNotificationService
        {
            PermissionState = NotificationPermissionState.NotRequested,
            RequestResult = NotificationPermissionState.Denied,
        };
        var viewModel = new ReminderSettingsViewModel(new FakeSettingsService(), notifications);
        await viewModel.LoadAsync();

        viewModel.WritingEnabled = true;
        await WaitForAsync(() => notifications.AlarmUpdates.Count > 1);

        Assert.True(viewModel.WritingEnabled);
        Assert.True(viewModel.HasPermissionHint);
        Assert.Contains("系统设置", viewModel.PermissionHint);
        // The alarm is still armed: if the permission appears later,
        // the schedule the user asked for is already in place.
        var alarms = notifications.AlarmUpdates[^1];
        Assert.Equal([new ReminderAlarm(ReminderKind.Writing, new TimeOnly(21, 0))], alarms);
    }

    [Fact]
    public async Task DeniedWithEverythingOff_ShowsNoHint()
    {
        var notifications = new FakeNotificationService
        {
            PermissionState = NotificationPermissionState.Denied,
        };
        var viewModel = new ReminderSettingsViewModel(new FakeSettingsService(), notifications);

        await viewModel.LoadAsync();

        Assert.False(viewModel.HasPermissionHint);
    }

    [Fact]
    public void UnsupportedPlatform_HidesTheSection()
    {
        var notifications = new FakeNotificationService
        {
            CapabilityValue = NotificationCapability.Unsupported,
            PermissionState = NotificationPermissionState.Unsupported,
        };
        var viewModel = new ReminderSettingsViewModel(new FakeSettingsService(), notifications);

        Assert.False(viewModel.IsSupported);
    }

    /// <summary>
    /// The view-model persists fire-and-forget (the settings page has
    /// no Save button for these rows), so assertions wait for the
    /// effect instead of racing it.
    /// </summary>
    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "The expected view-model effect did not arrive.");
    }
}
