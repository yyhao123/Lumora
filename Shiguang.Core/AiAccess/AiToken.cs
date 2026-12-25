using System.Security.Cryptography;
using System.Text;

namespace Shiguang.Core.AiAccess;

/// <summary>
/// Pairing-token minting and hashing. Tokens are 32 CSPRNG bytes,
/// Base64url, prefixed <c>sgmcp_</c> so leaked copies are scannable.
/// Only the SHA-256 hash is stored (the token itself is high-entropy,
/// so a fast hash is sufficient and verification stays cheap).
/// </summary>
public static class AiToken
{
    public const string Prefix = "sgmcp_";

    public static string Mint()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Prefix + Base64Url(bytes);
    }

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static string DisplayPrefix(string token) =>
        token.Length <= 14 ? token : token[..14] + "…";

    /// <summary>Constant-time hash comparison.</summary>
    public static bool Matches(string presentedToken, string storedHash)
    {
        if (string.IsNullOrEmpty(presentedToken) || string.IsNullOrEmpty(storedHash))
        {
            return false;
        }

        var presented = Encoding.ASCII.GetBytes(Hash(presentedToken));
        var stored = Encoding.ASCII.GetBytes(storedHash);
        return presented.Length == stored.Length
               && CryptographicOperations.FixedTimeEquals(presented, stored);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
