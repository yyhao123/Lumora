using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Default <see cref="IBiometricUnlockService"/> for platforms with no
/// biometric channel (desktop, and any head that does not register an
/// override): availability is permanently
/// <see cref="BiometricAvailability.Unsupported"/>, so the app-lock
/// settings row stays hidden and the lock flow never prompts. The
/// authenticate path is unreachable through
/// <see cref="BiometricUnlockPolicy"/> in this state; if it is called
/// anyway it honestly reports failure instead of pretending success.
/// </summary>
public sealed class UnsupportedBiometricUnlockService : IBiometricUnlockService
{
    public BiometricAvailability GetAvailability() => BiometricAvailability.Unsupported;

    public Task<BiometricAuthOutcome> AuthenticateAsync(
        string title,
        string negativeButtonText,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(BiometricAuthOutcome.Failed);
}
