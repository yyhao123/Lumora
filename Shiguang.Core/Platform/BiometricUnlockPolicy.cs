namespace Shiguang.Core.Platform;

/// <summary>How the app-lock settings page presents the biometric row.</summary>
public enum BiometricSettingPresentation
{
    /// <summary>No row at all (the platform has no biometric channel).</summary>
    Hidden,

    /// <summary>An actionable on/off toggle.</summary>
    Toggle,

    /// <summary>The row shows why biometrics cannot be enabled right now.</summary>
    UnavailableHint
}

/// <summary>
/// Pure decision rules for biometric app-lock unlock, kept free of UI
/// and platform state so the whole matrix is unit-testable:
/// <list type="bullet">
/// <item>The persisted opt-in flag only means anything while a PIN
/// exists — removing the PIN retires biometric unlock with it.</item>
/// <item>The lock screen auto-prompts at most once per lock episode;
/// any non-success (cancel, failure, lockout) falls back to the PIN
/// pad and never auto-prompts again within the episode. The user can
/// still re-invoke the prompt manually from the pad.</item>
/// <item>Biometric and PIN failure handling are independent: a
/// biometric failure never touches PIN state, and vice versa.</item>
/// </list>
/// </summary>
public static class BiometricUnlockPolicy
{
    /// <summary>True when the stored opt-in flag is live (a PIN must exist).</summary>
    public static bool IsEffective(bool hasPin, bool storedEnabled) => hasPin && storedEnabled;

    /// <summary>Settings-row presentation for a live availability reading.</summary>
    public static BiometricSettingPresentation SettingPresentation(BiometricAvailability availability) =>
        availability switch
        {
            BiometricAvailability.Available => BiometricSettingPresentation.Toggle,
            BiometricAvailability.Unsupported => BiometricSettingPresentation.Hidden,
            _ => BiometricSettingPresentation.UnavailableHint,
        };

    /// <summary>
    /// True exactly once per lock episode: opted in, PIN set, biometrics
    /// available right now, and the episode has not spent its one
    /// automatic prompt yet.
    /// </summary>
    public static bool ShouldAutoPrompt(
        bool hasPin,
        bool storedEnabled,
        BiometricAvailability availability,
        bool alreadyPromptedThisLockEpisode) =>
        IsEffective(hasPin, storedEnabled)
        && availability == BiometricAvailability.Available
        && !alreadyPromptedThisLockEpisode;

    /// <summary>
    /// Manual re-invocation from the PIN pad has no episode budget: it
    /// is allowed whenever biometric unlock is effective and available.
    /// </summary>
    public static bool CanManualPrompt(bool hasPin, bool storedEnabled, BiometricAvailability availability) =>
        IsEffective(hasPin, storedEnabled)
        && availability == BiometricAvailability.Available;

    /// <summary>Only a system-confirmed success opens the gate.</summary>
    public static bool UnlocksApp(BiometricAuthOutcome outcome) =>
        outcome == BiometricAuthOutcome.Succeeded;
}
