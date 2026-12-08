using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="INotificationService"/> over
/// the framework notification + alarm facilities, reached through the
/// AndroidX.Core compat helpers that are already in the dependency
/// graph (zero new packages): NotificationCompat for posting,
/// ContextCompat/ActivityCompat for the Android 13+ runtime
/// permission. Channels and the two daily alarms live in
/// <see cref="ReminderNotifier"/> / <see cref="ReminderAlarmScheduler"/>;
/// this class owns the permission state machine and the immediate post.
/// <para>
/// Permission states: below API 33 there is no runtime permission, so
/// the state is permanently Granted. On 33+ the state is Granted when
/// the system says so; otherwise a SharedPreferences "asked" flag
/// separates NotRequested (never asked — the settings page asks in
/// context when a switch turns on) from Denied (asked and refused, or
/// revoked — the page then points at the system settings instead of
/// asking again into the void).
/// </para>
/// </summary>
public sealed class AndroidNotificationService : INotificationService
{
    private const int PermissionRequestCode = 7911;
    private const string PreferencesName = "shiguang.notifications";
    private const string PermissionAskedKey = "postNotificationsAsked";
    private const string PostNotificationsPermission = "android.permission.POST_NOTIFICATIONS";

    private static readonly object RequestGate = new();
    private static TaskCompletionSource<NotificationPermissionState>? _pendingRequest;

    private readonly Context _context;

    public AndroidNotificationService(Context context)
    {
        _context = context;
        ReminderNotifier.EnsureChannels(context);
    }

    public NotificationCapability Capability => NotificationCapability.Supported;

    public Task ShowAsync(string title, string message, CancellationToken cancellationToken = default)
    {
        ReminderNotifier.Post(
            _context, ReminderNotifier.WritingChannelId, ReminderNotifier.WritingNotificationId, title, message, target: null);
        return Task.CompletedTask;
    }

    public NotificationPermissionState GetPermissionState()
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                return NotificationPermissionState.Granted;
            }

            var granted = ContextCompat.CheckSelfPermission(_context, PostNotificationsPermission)
                == Permission.Granted;
            if (granted)
            {
                return NotificationPermissionState.Granted;
            }

            var prefs = _context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
            return prefs?.GetBoolean(PermissionAskedKey, false) == true
                ? NotificationPermissionState.Denied
                : NotificationPermissionState.NotRequested;
        }
        catch
        {
            // A permission reading is a hint for the settings page,
            // never a reason to crash it.
            return NotificationPermissionState.Denied;
        }
    }

    public Task<NotificationPermissionState> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            return Task.FromResult(NotificationPermissionState.Granted);
        }

        var current = GetPermissionState();
        if (current != NotificationPermissionState.NotRequested)
        {
            return Task.FromResult(current);
        }

        var activity = AndroidSoftKeyboardService.CurrentActivity;
        if (activity is null)
        {
            return Task.FromResult(current);
        }

        lock (RequestGate)
        {
            if (_pendingRequest is not null)
            {
                return _pendingRequest.Task;
            }

            _pendingRequest = new TaskCompletionSource<NotificationPermissionState>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            var prefs = _context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
            prefs?.Edit()?.PutBoolean(PermissionAskedKey, true)?.Apply();
            ActivityCompat.RequestPermissions(activity, [PostNotificationsPermission], PermissionRequestCode);
        }
        catch
        {
            CompletePendingRequest(GetPermissionState());
        }

        return _pendingRequest.Task;
    }

    /// <summary>
    /// The MainActivity permission-result forward: completes the one
    /// in-flight request, if the result is ours at all.
    /// </summary>
    public static void OnRequestPermissionsResult(int requestCode, Permission[] grantResults)
    {
        if (requestCode != PermissionRequestCode)
        {
            return;
        }

        var granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
        CompletePendingRequest(granted
            ? NotificationPermissionState.Granted
            : NotificationPermissionState.Denied);
    }

    private static void CompletePendingRequest(NotificationPermissionState state)
    {
        TaskCompletionSource<NotificationPermissionState>? pending;
        lock (RequestGate)
        {
            pending = _pendingRequest;
            _pendingRequest = null;
        }

        pending?.TrySetResult(state);
    }

    public void UpdateReminderAlarms(IReadOnlyList<ReminderAlarm> alarms)
    {
        ReminderAlarmScheduler.Apply(_context, alarms);
    }
}
