namespace Shiguang.Core.Vault;

/// <summary>
/// Progressive delay after failed vault unlock attempts (plan doc §3.3):
/// the first three failures are free (honest typos), after that the wait
/// doubles per failure — 2 s, 4 s, 8 s, … — capped at 60 s. The throttle
/// state is deliberately memory-only: it raises the cost of an online
/// guessing session against a stolen unlocked phone, while the offline
/// defense remains the Argon2id cost itself.
/// </summary>
public sealed class UnlockThrottle
{
    /// <summary>Failures tolerated before any delay applies.</summary>
    public const int FreeAttempts = 3;

    /// <summary>Upper bound of a single forced wait.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(60);

    private int _consecutiveFailures;

    public int ConsecutiveFailures => _consecutiveFailures;

    /// <summary>The wait that applies before the next attempt right now.</summary>
    public TimeSpan CurrentDelay => DelayForFailures(_consecutiveFailures);

    public void RecordFailure()
    {
        _consecutiveFailures++;
    }

    public void RecordSuccess()
    {
        _consecutiveFailures = 0;
    }

    /// <summary>Pure delay schedule, exposed for tests and UI countdowns.</summary>
    public static TimeSpan DelayForFailures(int consecutiveFailures)
    {
        if (consecutiveFailures <= FreeAttempts)
        {
            return TimeSpan.Zero;
        }

        var seconds = Math.Pow(2, consecutiveFailures - FreeAttempts);
        return seconds >= MaxDelay.TotalSeconds ? MaxDelay : TimeSpan.FromSeconds(seconds);
    }
}
