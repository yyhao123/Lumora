namespace Shiguang.App.Services;

/// <summary>
/// The one bridge between the platform's system-back entry points
/// and the mobile shell's back dispatch
/// (MobileMainViewModel.HandleBackRequested).
///
/// Why this exists (B2 fix round 2, defect 1): the first fix round
/// subscribed the shell to Avalonia's TopLevel.BackRequested. The
/// decompiled Avalonia 12.2.1 chain behind that event is intact —
/// AvaloniaActivity.BackRequested → AndroidSystemNavigationManagerImpl
/// → ISystemNavigationManagerImpl → TopLevel's constructor
/// subscription → routed RaiseEvent — but on device (S23 Ultra,
/// gesture navigation, targetSdk 36) the event never reached the
/// shell: not even the platform default fired, the gesture was
/// swallowed somewhere in the four-handoff chain below the activity.
/// The entry point therefore moved to the activity itself: the
/// Android head's MainActivity forwards OnBackPressed (pre-API 33)
/// and its own AndroidX OnBackPressedCallback (API 33+, the same
/// dispatcher Avalonia's internal BackPressedCallback uses, one hop
/// instead of four) into <see cref="TryHandle"/>. The shell
/// registers its dispatch while it is alive; the desktop shell never
/// registers (it has Esc instead), so TryHandle simply declines
/// there and everywhere before registration.
/// </summary>
public static class ShellBackNavigation
{
    private static Func<bool>? _handler;

    /// <summary>Installs the shell's dispatch (replaces any previous one).</summary>
    public static void Register(Func<bool> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
    }

    /// <summary>Removes a previously registered dispatch (identity-matched).</summary>
    public static void Unregister(Func<bool> handler)
    {
        if (ReferenceEquals(_handler, handler))
        {
            _handler = null;
        }
    }

    /// <summary>
    /// Offers a system-back press to the shell. Returns true when the
    /// shell consumed it (an overlay closed); false leaves the
    /// platform default (leaving the app) untouched.
    /// </summary>
    public static bool TryHandle() => _handler?.Invoke() ?? false;
}
