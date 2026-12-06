using System.Security.Cryptography;

namespace Shiguang.Core.Services;

/// <summary>
/// PIN hashing for the mobile app lock. A PIN is never stored in plain text:
/// only a PBKDF2-HMAC-SHA256 derivation with a per-PIN random salt is
/// persisted (through <see cref="ISettingsService"/>), in the self-describing
/// format <c>v1:{iterations}:{saltBase64}:{hashBase64}</c> so the cost
/// factor can be raised later without invalidating existing PINs.
/// </summary>
public static class AppLockPin
{
    public const int MinLength = 4;
    public const int MaxLength = 6;

    private const int SaltSizeBytes = 16;
    private const int HashSizeBytes = 32;
    private const int Iterations = 100_000;
    private const string FormatVersion = "v1";

    /// <summary>True when <paramref name="pin"/> is 4–6 ASCII digits, the only accepted PIN shape.</summary>
    public static bool IsValidFormat(string? pin)
    {
        return pin is { Length: >= MinLength and <= MaxLength } && pin.All(c => c is >= '0' and <= '9');
    }

    /// <summary>Derives a fresh salted hash record for <paramref name="pin"/>.</summary>
    public static string CreateHash(string pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var hash = Derive(pin, salt, Iterations);
        return $"{FormatVersion}:{Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    /// <summary>
    /// Constant-time verification of <paramref name="pin"/> against a record
    /// produced by <see cref="CreateHash"/>. Malformed records simply fail.
    /// </summary>
    public static bool Verify(string? pin, string? storedHash)
    {
        if (pin is null || string.IsNullOrWhiteSpace(storedHash))
        {
            return false;
        }

        var parts = storedHash.Split(':');
        if (parts.Length != 4 || parts[0] != FormatVersion || !int.TryParse(parts[1], out var iterations) || iterations <= 0)
        {
            return false;
        }

        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (expected.Length != HashSizeBytes)
        {
            return false;
        }

        var actual = Derive(pin, salt, iterations);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static byte[] Derive(string pin, byte[] salt, int iterations)
    {
        return Rfc2898DeriveBytes.Pbkdf2(pin, salt, iterations, HashAlgorithmName.SHA256, HashSizeBytes);
    }
}
