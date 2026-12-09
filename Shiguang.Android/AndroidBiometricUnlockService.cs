using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Hardware.Biometrics;
using Android.Hardware.Fingerprints;
using Android.OS;
using Shiguang.App.Localization;
using Shiguang.Core.Platform;
using BiometricPrompt = Android.Hardware.Biometrics.BiometricPrompt;

// Every framework-biometrics touchpoint in this file sits behind an
// explicit OperatingSystem.IsAndroidVersionAtLeast(28/29/30) runtime
// guard (the app lock's policy gate additionally only ever calls in
// after an Available reading, which itself requires API 28+), so the
// platform-compat analyzer's static reachability warnings are false
// positives here — same pattern as AndroidAppVersionService.
#pragma warning disable CA1416

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="IBiometricUnlockService"/> over
/// the FRAMEWORK <see cref="BiometricPrompt"/> (API 28+). Route choice,
/// verified against this codebase before writing a line:
/// <list type="bullet">
/// <item>The AndroidX route is closed here: AndroidX.Biometric's
/// BiometricPrompt only offers constructors taking a FragmentActivity
/// (or a Fragment), and this app's <see cref="MainActivity"/> is an
/// AvaloniaMainActivity — its chain (AvaloniaActivity →
/// AndroidX ComponentActivity) is NOT a FragmentActivity, and no
/// AndroidX.Biometric package is referenced. Taking it would mean a
/// new AndroidX dependency (with its own version-constraint surface
/// next to the existing NU1608 alignment) plus a fragment-host shim,
/// for zero functional gain in a gate-only scenario.</item>
/// <item>The framework prompt needs nothing but an Activity, is part
/// of the platform since API 28, and its binding surface in the
/// shipped Mono.Android (SetTitle/SetSubtitle/SetNegativeButton with
/// string overloads, BiometricManager.CanAuthenticate(int),
/// BiometricCode results) covers everything the abstraction needs.
/// Zero new packages, zero new version constraints.</item>
/// </list>
/// Strength posture (deliberate, and the reason for the authenticator
/// bitmask): the prompt allows BIOMETRIC_STRONG | BIOMETRIC_WEAK —
/// Samsung face unlock is classed WEAK by the system, so STRONG-only
/// would lock face out entirely. Device credential is NOT allowed as
/// an authenticator: the fallback is the app's own PIN, offered
/// through the prompt's negative button ("使用 PIN"). For a pure gate
/// (the app lock encrypts nothing and the PIN remains the root
/// check), admitting WEAK biometrics is an accepted, documented
/// trade-off.
/// </summary>
public sealed class AndroidBiometricUnlockService : IBiometricUnlockService
{
    // BiometricPrompt.ERROR_NEGATIVE_BUTTON (13): the generated
    // BiometricErrorCode enum has no member for it, so compare raw.
    private const int ErrorNegativeButton = 13;

    private int _attemptInFlight;

    public BiometricAvailability GetAvailability()
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                return BiometricAvailability.Unsupported;
            }

            var context = global::Android.App.Application.Context;
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                var manager = context.GetSystemService(Context.BiometricService) as BiometricManager;
                if (manager is null)
                {
                    return BiometricAvailability.Unsupported;
                }

                // The authenticators overload is API 30+; on 29 the
                // no-arg check (the system's default set) is the best
                // available reading.
                var code = OperatingSystem.IsAndroidVersionAtLeast(30)
                    ? manager.CanAuthenticate(
                        (int)(BiometricManagerAuthenticators.BiometricStrong | BiometricManagerAuthenticators.BiometricWeak))
                    : manager.CanAuthenticate();
                return MapStatus(code);
            }

            // API 28 has the prompt but no BiometricManager; the
            // (deprecated) FingerprintManager is the only availability
            // source, and it can only speak for fingerprints.
            var fingerprint = context.GetSystemService(Context.FingerprintService) as FingerprintManager;
            if (fingerprint is null || !fingerprint.IsHardwareDetected)
            {
                return BiometricAvailability.NoHardware;
            }

            return fingerprint.HasEnrolledFingerprints
                ? BiometricAvailability.Available
                : BiometricAvailability.NoneEnrolled;
        }
        catch
        {
            // Availability is a hint for UI and gating, never a reason
            // to crash: any platform surprise reads as "unsupported".
            return BiometricAvailability.Unsupported;
        }
    }

    private static BiometricAvailability MapStatus(BiometricCode code) => code switch
    {
        BiometricCode.Success => BiometricAvailability.Available,
        BiometricCode.ErrorNoHardware => BiometricAvailability.NoHardware,
        BiometricCode.ErrorNoneEnrolled => BiometricAvailability.NoneEnrolled,
        _ => BiometricAvailability.TemporarilyUnavailable,
    };

    public Task<BiometricAuthOutcome> AuthenticateAsync(
        string title,
        string negativeButtonText,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            return Task.FromResult(BiometricAuthOutcome.Failed);
        }

        var activity = AndroidSoftKeyboardService.CurrentActivity;
        if (activity is null)
        {
            return Task.FromResult(BiometricAuthOutcome.Failed);
        }

        if (Interlocked.Exchange(ref _attemptInFlight, 1) == 1)
        {
            // One system prompt at a time; a concurrent request is a
            // programming error upstream, answered honestly as failed
            // rather than stacking a second prompt.
            return Task.FromResult(BiometricAuthOutcome.Failed);
        }

        var completion = new TaskCompletionSource<BiometricAuthOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = new CancellationSignal();
        var registration = cancellationToken.Register(() => cancellation.Cancel());

        void Complete(BiometricAuthOutcome outcome)
        {
            Interlocked.Exchange(ref _attemptInFlight, 0);
            registration.Dispose();
            completion.TrySetResult(outcome);
        }

        activity.RunOnUiThread(() =>
        {
            try
            {
                var executor = activity.MainExecutor
                    ?? throw new InvalidOperationException("No main executor on the current activity.");
                var callback = new PromptCallback(Complete);
                var builder = new BiometricPrompt.Builder(activity)
                    .SetTitle(title)
                    .SetSubtitle(LocalizationBootstrap.Ensure().GetString("Mobile.Lock.BioSubtitle"))
                    .SetNegativeButton(negativeButtonText, executor, new NegativeButtonListener(Complete));
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    builder.SetAllowedAuthenticators(
                        (int)(BiometricManagerAuthenticators.BiometricStrong | BiometricManagerAuthenticators.BiometricWeak));
                }

                builder.Build().Authenticate(cancellation, executor, callback);
            }
            catch (Exception)
            {
                Complete(BiometricAuthOutcome.Failed);
            }
        });

        return completion.Task;
    }

    /// <summary>
    /// Terminal-outcome bridge. OnAuthenticationFailed (a single
    /// mismatch) deliberately does NOT complete: the system prompt
    /// stays open and offers its own retries, ending in success, a
    /// dismissal, or a lockout error — all of which arrive here as
    /// terminal callbacks.
    /// </summary>
    private sealed class PromptCallback(Action<BiometricAuthOutcome> complete)
        : BiometricPrompt.AuthenticationCallback
    {
        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult? result)
        {
            complete(BiometricAuthOutcome.Succeeded);
        }

        public override void OnAuthenticationError(BiometricErrorCode errorCode, Java.Lang.ICharSequence? errString)
        {
            var outcome = errorCode is BiometricErrorCode.UserCanceled or BiometricErrorCode.Canceled
                || (int)errorCode == ErrorNegativeButton
                    ? BiometricAuthOutcome.Cancelled
                    : BiometricAuthOutcome.Failed;
            complete(outcome);
        }
    }

    /// <summary>
    /// The negative button ("使用 PIN") is a dismissal: the framework
    /// also reports it as an authentication error afterwards, and both
    /// paths converge on the same idempotent completion.
    /// </summary>
    private sealed class NegativeButtonListener(Action<BiometricAuthOutcome> complete)
        : Java.Lang.Object, IDialogInterfaceOnClickListener
    {
        public void OnClick(IDialogInterface? dialog, int which)
        {
            complete(BiometricAuthOutcome.Cancelled);
        }
    }
}
