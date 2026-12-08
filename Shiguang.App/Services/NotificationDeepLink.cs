namespace Shiguang.App.Services;

/// <summary>
/// The one bridge between a tapped system notification and the mobile
/// shell, mirroring <see cref="ShellBackNavigation"/>'s registration
/// pattern: the Android head's MainActivity forwards the notification
/// intent's target (cold start via OnCreate, warm start via
/// OnNewIntent), and the shell registers its navigation while it is
/// alive.
/// <para>
/// Timing: a cold-start tap runs MainActivity.OnCreate BEFORE the
/// shell view exists, so a request that arrives with no handler
/// registered is kept as a pending flag and drained by the first
/// registration — the tap is never lost just because the process was
/// started for it.
/// </para>
/// </summary>
public static class NotificationDeepLink
{
    private static Action? _onThisDayHandler;
    private static bool _onThisDayPending;

    /// <summary>
    /// Installs the shell's "open the 回顾 segment" navigation
    /// (replaces any previous one) and immediately drains a pending
    /// request, if a notification tap arrived before the shell did.
    /// </summary>
    public static void RegisterOnThisDay(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _onThisDayHandler = handler;
        if (_onThisDayPending)
        {
            _onThisDayPending = false;
            handler();
        }
    }

    /// <summary>Removes a previously registered navigation (identity-matched).</summary>
    public static void UnregisterOnThisDay(Action handler)
    {
        if (ReferenceEquals(_onThisDayHandler, handler))
        {
            _onThisDayHandler = null;
        }
    }

    /// <summary>
    /// A tap on the "on this day" notification: navigates now when the
    /// shell is alive, otherwise arms the pending flag for its
    /// registration.
    /// </summary>
    public static void RequestOpenOnThisDay()
    {
        if (_onThisDayHandler is { } handler)
        {
            handler();
        }
        else
        {
            _onThisDayPending = true;
        }
    }
}
