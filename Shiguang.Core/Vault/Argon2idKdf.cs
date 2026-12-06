using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Shiguang.Core.Vault;

/// <summary>
/// Derives the key-encryption key (KEK) from a vault master password with
/// Argon2id. The master password itself never encrypts data — it only
/// derives the KEK that unwraps the random vault key (three-level key
/// hierarchy, plan doc §3.1). .NET BCL ships no Argon2, so this wraps the
/// Konscious managed implementation; it is the vault's only third-party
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
            using var argon2 = new Argon2id(passwordBytes)
            {
                Salt = parameters.Salt,
                MemorySize = parameters.MemorySizeKiB,
                Iterations = parameters.Iterations,
                DegreeOfParallelism = parameters.DegreeOfParallelism,
            };
            return argon2.GetBytes(VaultKdfParameters.KeySizeBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }
}
