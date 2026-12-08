namespace Shiguang.Core.Platform;

/// <summary>
/// Biometric availability as the app lock needs it — deliberately finer
/// than a bool, because the settings row must tell "no hardware" apart
/// from "hardware present but nothing enrolled" and from a transient
/// system refusal, and the lock flow must only prompt when an attempt
/// can actually succeed. Queried live on every use: enrollment can
/// change in the system settings at any time, so nothing here is ever
/// cached by the app.
/// </summary>
public enum BiometricAvailability
{
    /// <summary>Hardware present, at least one biometric enrolled, system ready.</summary>
    Available,

    /// <summary>The device has no biometric hardware.</summary>
    NoHardware,

    /// <summary>Hardware exists but the user has enrolled no fingerprint / face.</summary>
    NoneEnrolled,

    /// <summary>Hardware exists but the system currently refuses (busy, security update pending, unknown).</summary>
    TemporarilyUnavailable,

    /// <summary>This platform / OS level has no biometric channel at all.</summary>
    Unsupported
}

/// <summary>Terminal outcome of one biometric prompt.</summary>
public enum BiometricAuthOutcome
{
    /// <summary>The user authenticated successfully.</summary>
    Succeeded,

    /// <summary>The user dismissed the prompt (cancel, negative button, back).</summary>
    Cancelled,

    /// <summary>
    /// The prompt ended without success for a system reason (lockout,
    /// hardware error, no activity to host it, …). The app lock treats
    /// every non-success identically — fall back to the PIN pad — so the
    /// distinction from <see cref="Cancelled"/> is diagnostic only.
    /// </summary>
    Failed
}

/// <summary>
/// Biometric unlock for the app lock (a pure gate — the PIN stays the
/// fallback and the only persisted secret; this service stores nothing
/// and only ever learns "the system says this user authenticated").
/// Android implements it over the framework BiometricPrompt
/// (STRONG | WEAK authenticators, so Samsung face unlock — classed
/// WEAK by the system — is admitted alongside the fingerprint sensor);
/// every other platform gets
/// <c>UnsupportedBiometricUnlockService</c>, whose availability is
/// permanently <see cref="BiometricAvailability.Unsupported"/>.
/// </summary>
public interface IBiometricUnlockService
{
    /// <summary>Live availability check; cheap and safe to call on every lock episode.</summary>
    BiometricAvailability GetAvailability();

    /// <summary>
    /// Shows the system biometric prompt once and completes with its
    /// terminal outcome. Never throws: platform failures surface as
    /// <see cref="BiometricAuthOutcome.Failed"/>. A single failed
    /// attempt (wrong finger) does NOT complete the task — the system
    /// prompt itself offers retries and ends in success, dismissal or
    /// a lockout error.
    /// </summary>
    Task<BiometricAuthOutcome> AuthenticateAsync(
        string title,
        string negativeButtonText,
        CancellationToken cancellationToken = default);
}
