using System.Security.Cryptography;
using Shiguang.Core.Vault;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// Outcome of evaluating one measured unlock duration against the
/// calibration rule (plan §三.1 / M16).
/// </summary>
public enum DiaryKdfCalibrationDecision
{
    /// <summary>Median unlock is within the threshold; keep the tier.</summary>
    KeepCurrent,

    /// <summary>
    /// Median unlock exceeds the threshold at the default tier; propose
    /// the intermediate tier (64 MiB / 3 / 2) for a re-measurement.
    /// Applying it still needs architecture review approval.
    /// </summary>
    ProposeIntermediate,

    /// <summary>
    /// Median unlock exceeds the threshold at the intermediate tier;
    /// propose the floor tier (32 MiB / 3 / 1). Applying it still needs
    /// architecture review approval.
    /// </summary>
    ProposeFloor,

    /// <summary>
    /// No further step-down is available without architecture review:
    /// either the floor tier is still too slow, or the current
    /// parameters are not an approved tier at all. Never downgrade
    /// past this point on your own.
    /// </summary>
    NeedsArchitectureReview,
}

/// <summary>
/// KDF calibration for the diary KEK (Phase 3 B1, plan §三.1 / M16,
/// M16下限裁决).
///
/// Starting tier: 64 MiB / 3 iterations / parallelism 4 (shared with
/// the vault). Verdict input: the median cold-start unlock duration on
/// the S23 Ultra, n ≥ 5; threshold: median ≤ 2 s keeps the tier.
/// Step-down ladder: default → intermediate (64 MiB / 3 / 2, measure
/// first) → floor (32 MiB / 3 / 1). The floor is a whole triple, never
/// three independent lower bounds: a combination such as
/// 32 MiB / 2 / 1 is not an approved tier and needs architecture
/// review, exactly like going below the floor. Every step-down needs
/// architecture review approval before it is applied.
///
/// VM-side timings are not calibration evidence (the managed Argon2id
/// cost on this VM says nothing about the phone); the verdict waits
/// for S23 Ultra measurements on the B5 acceptance package.
/// </summary>
public static class DiaryKdfCalibration
{
    public const int DefaultMemorySizeKiB = 64 * 1024;
    public const int DefaultIterations = 3;
    public const int DefaultDegreeOfParallelism = 4;

    public const int IntermediateMemorySizeKiB = 64 * 1024;
    public const int IntermediateIterations = 3;
    public const int IntermediateDegreeOfParallelism = 2;

    public const int FloorMemorySizeKiB = 32 * 1024;
    public const int FloorIterations = 3;
    public const int FloorDegreeOfParallelism = 1;

    /// <summary>Median unlock at or below this keeps the current tier.</summary>
    public static readonly TimeSpan UnlockThreshold = TimeSpan.FromSeconds(2);

    /// <summary>Minimum sample count for a median verdict.</summary>
    public const int MinimumSamples = 5;

    /// <summary>Fresh parameters at the starting tier (new random salt).</summary>
    public static VaultKdfParameters CreateDefaultParameters()
    {
        return new VaultKdfParameters(
            DefaultMemorySizeKiB,
            DefaultIterations,
            DefaultDegreeOfParallelism,
            RandomNumberGenerator.GetBytes(VaultKdfParameters.SaltSizeBytes));
    }

    /// <summary>Parameters at the intermediate tier for the given salt.</summary>
    public static VaultKdfParameters CreateIntermediateParameters(byte[] salt)
    {
        ArgumentNullException.ThrowIfNull(salt);
        return new VaultKdfParameters(
            IntermediateMemorySizeKiB,
            IntermediateIterations,
            IntermediateDegreeOfParallelism,
            salt);
    }

    /// <summary>Parameters at the floor tier for the given salt.</summary>
    public static VaultKdfParameters CreateFloorParameters(byte[] salt)
    {
        ArgumentNullException.ThrowIfNull(salt);
        return new VaultKdfParameters(
            FloorMemorySizeKiB,
            FloorIterations,
            FloorDegreeOfParallelism,
            salt);
    }

    /// <summary>
    /// True only when the parameter triple is exactly one of the three
    /// approved tiers (default / intermediate / floor). Salt is ignored.
    /// Any other combination — including a "split" of the floor triple
    /// such as 32 MiB / 2 iterations / parallelism 1 — is not approved.
    /// </summary>
    public static bool IsApprovedTier(VaultKdfParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return IsTier(parameters, DefaultMemorySizeKiB, DefaultIterations, DefaultDegreeOfParallelism)
            || IsTier(parameters, IntermediateMemorySizeKiB, IntermediateIterations, IntermediateDegreeOfParallelism)
            || IsTier(parameters, FloorMemorySizeKiB, FloorIterations, FloorDegreeOfParallelism);
    }

    /// <summary>
    /// True when any dimension of the triple is below the floor triple
    /// (memory &lt; 32 MiB, iterations &lt; 3, or parallelism &lt; 1).
    /// Such parameters must never be applied without architecture review.
    /// </summary>
    public static bool IsBelowFloor(VaultKdfParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.MemorySizeKiB < FloorMemorySizeKiB
            || parameters.Iterations < FloorIterations
            || parameters.DegreeOfParallelism < FloorDegreeOfParallelism;
    }

    /// <summary>
    /// Median of the samples (middle value, or the mean of the two
    /// middle values for an even count). Requires at least one sample.
    /// </summary>
    public static TimeSpan Median(IReadOnlyList<TimeSpan> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
        {
            throw new ArgumentException("At least one sample is required.", nameof(samples));
        }

        var sorted = samples.OrderBy(sample => sample).ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    /// <summary>
    /// Applies the calibration rule to one median unlock duration at
    /// the given current tier. Every step-down decision requires
    /// architecture review approval before it is applied; see
    /// <see cref="RequiresArchitectureApproval"/>.
    /// </summary>
    public static DiaryKdfCalibrationDecision Evaluate(
        TimeSpan medianUnlock, VaultKdfParameters current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (medianUnlock <= UnlockThreshold)
        {
            return DiaryKdfCalibrationDecision.KeepCurrent;
        }

        if (IsTier(current, DefaultMemorySizeKiB, DefaultIterations, DefaultDegreeOfParallelism))
        {
            return DiaryKdfCalibrationDecision.ProposeIntermediate;
        }

        if (IsTier(current, IntermediateMemorySizeKiB, IntermediateIterations, IntermediateDegreeOfParallelism))
        {
            return DiaryKdfCalibrationDecision.ProposeFloor;
        }

        return DiaryKdfCalibrationDecision.NeedsArchitectureReview;
    }

    /// <summary>Any step-down (anything but keeping the tier) needs architecture review approval.</summary>
    public static bool RequiresArchitectureApproval(DiaryKdfCalibrationDecision decision)
    {
        return decision != DiaryKdfCalibrationDecision.KeepCurrent;
    }

    private static bool IsTier(VaultKdfParameters parameters, int memoryKiB, int iterations, int parallelism)
    {
        return parameters.MemorySizeKiB == memoryKiB
            && parameters.Iterations == iterations
            && parameters.DegreeOfParallelism == parallelism;
    }
}

/// <summary>
/// Collects Argon2id derivation times from diary unlocks and reports
/// the median once enough samples exist (plan §三.1 / M16: median,
/// n ≥ 5). Feed it from <see cref="DiaryKeyMaterial.Unlock"/> via the
/// <c>timingSink</c> argument (<c>statistics.AddSample</c> as a method
/// group). Thread-safe. This only records timings; it never decides a
/// tier — that is <see cref="DiaryKdfCalibration.Evaluate"/>.
/// </summary>
public sealed class UnlockDurationStatistics
{
    private readonly List<TimeSpan> _samples = new();
    private readonly object _gate = new();

    /// <summary>Samples recorded so far.</summary>
    public int SampleCount
    {
        get { lock (_gate) { return _samples.Count; } }
    }

    /// <summary>True once the minimum sample count for a verdict is reached.</summary>
    public bool IsReady => SampleCount >= DiaryKdfCalibration.MinimumSamples;

    /// <summary>Records one unlock's Argon2id derivation time.</summary>
    public void AddSample(TimeSpan elapsed)
    {
        lock (_gate)
        {
            _samples.Add(elapsed);
        }
    }

    /// <summary>
    /// Median of the samples, or null before <see cref="IsReady"/>.
    /// A median from fewer than n=5 samples is not a verdict.
    /// </summary>
    public TimeSpan? Median
    {
        get
        {
            lock (_gate)
            {
                return _samples.Count >= DiaryKdfCalibration.MinimumSamples
                    ? DiaryKdfCalibration.Median(_samples)
                    : null;
            }
        }
    }
}
