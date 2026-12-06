using System.Globalization;
using System.Security.Cryptography;

namespace Shiguang.Core.Vault;

/// <summary>
/// Argon2id parameters for one password vault, stored in plain text next
/// to the vault (KDF parameters are not secret — plan doc §3.3) in the
/// self-describing format
/// <c>argon2id:v1:{memoryKiB}:{iterations}:{parallelism}:{saltBase64}</c>,
/// mirroring the <see cref="Services.AppLockPin"/> record style so the
/// cost factors can be raised later without invalidating existing vaults.
/// The defaults are the plan's calibration starting point (OWASP档位：
/// 64 MiB / 3 iterations / parallelism 4, targeting ~0.5–1 s unlock on
/// the weakest device that opens the vault).
/// </summary>
public sealed record VaultKdfParameters(
    int MemorySizeKiB,
    int Iterations,
    int DegreeOfParallelism,
    byte[] Salt)
{
    /// <summary>Algorithm identifier written into every serialized record.</summary>
    public const string AlgorithmId = "argon2id";

    private const string FormatVersion = "v1";

    /// <summary>Salt length for newly created vaults.</summary>
    public const int SaltSizeBytes = 16;

    /// <summary>Length of the derived key-encryption key (KEK).</summary>
    public const int KeySizeBytes = 32;

    public const int DefaultMemorySizeKiB = 64 * 1024;

    public const int DefaultIterations = 3;

    public const int DefaultDegreeOfParallelism = 4;

    /// <summary>Fresh parameters with a new random salt, at the plan's default cost.</summary>
    public static VaultKdfParameters CreateDefault()
    {
        return new VaultKdfParameters(
            DefaultMemorySizeKiB,
            DefaultIterations,
            DefaultDegreeOfParallelism,
            RandomNumberGenerator.GetBytes(SaltSizeBytes));
    }

    /// <summary>Serializes to the self-describing storage format.</summary>
    public string Serialize()
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{AlgorithmId}:{FormatVersion}:{MemorySizeKiB}:{Iterations}:{DegreeOfParallelism}:{Convert.ToBase64String(Salt)}");
    }

    /// <summary>Parses a record produced by <see cref="Serialize"/>; malformed input simply fails.</summary>
    public static bool TryParse(string? text, out VaultKdfParameters? parameters)
    {
        parameters = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split(':');
        if (parts.Length != 6 || parts[0] != AlgorithmId || parts[1] != FormatVersion)
        {
            return false;
        }

        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var memorySizeKiB) || memorySizeKiB <= 0
            || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) || iterations <= 0
            || !int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var parallelism) || parallelism <= 0)
        {
            return false;
        }

        byte[] salt;
        try
        {
            salt = Convert.FromBase64String(parts[5]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length == 0)
        {
            return false;
        }

        parameters = new VaultKdfParameters(memorySizeKiB, iterations, parallelism, salt);
        return true;
    }
}
