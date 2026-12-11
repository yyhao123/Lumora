using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using TopSecret.Cryptography;

namespace Shiguang.Core.Vault;

/// <summary>
/// Derives the key-encryption key (KEK) from a vault master password with
/// Argon2id. The master password itself never encrypts data — it only
/// derives the KEK that unwraps the random vault key (three-level key
/// hierarchy, plan doc §3.1). .NET BCL ships no Argon2, so this wraps the
/// TopSecret managed implementation (the maintained fork of Konscious;
/// Phase 3 B1 swapped the package with byte-identical output — see
/// Argon2idForkCompatibilityTests). It is the vault's only third-party
/// cryptography dependency.
/// </summary>
public static class Argon2idKdf
{
    /// <summary>
    /// Derives a <see cref="VaultKdfParameters.KeySizeBytes"/>-byte KEK.
    /// One derivation at the default parameters costs roughly a second —
    /// that cost is the brute-force defense, and it is paid once per
    /// unlock, never per entry.
    /// </summary>
    public static byte[] DeriveKey(string masterPassword, VaultKdfParameters parameters)
    {
        return DeriveKeyTimed(masterPassword, parameters).Key;
    }

    /// <summary>
    /// Same derivation as <see cref="DeriveKey"/>, additionally reporting
    /// how long the Argon2id derivation itself took. The elapsed time is
    /// the KDF calibration signal (Phase 3 plan §三.1 / M16): the diary
    /// unlock path feeds it to <see cref="DiaryEncryption.UnlockDurationStatistics"/>
    /// for the median-of-n≥5 verdict. VM-side timings are not calibration
    /// evidence — the verdict waits for S23 Ultra measurements in B5.
    /// </summary>
    public static (byte[] Key, TimeSpan Elapsed) DeriveKeyTimed(
        string masterPassword, VaultKdfParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(masterPassword);
        ArgumentNullException.ThrowIfNull(parameters);
        if (masterPassword.Length == 0)
        {
            // The underlying Argon2 implementation rejects an empty
            // password outright; surface that as an argument error here
            // (callers that treat a wrong password as data, like Unlock,
            // check for empty input before deriving).
            throw new ArgumentException("Master password must not be empty.", nameof(masterPassword));
        }

        var passwordBytes = Encoding.UTF8.GetBytes(masterPassword);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            using var argon2 = new Argon2id(passwordBytes)
            {
                Salt = parameters.Salt,
                MemorySize = parameters.MemorySizeKiB,
                Iterations = parameters.Iterations,
                DegreeOfParallelism = parameters.DegreeOfParallelism,
            };
            var key = argon2.GetBytes(VaultKdfParameters.KeySizeBytes);
            stopwatch.Stop();
            return (key, stopwatch.Elapsed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }
}
