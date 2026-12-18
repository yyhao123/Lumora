using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Core.Accounting;

/// <summary>
/// Accounting payload encryption: AES-256-GCM under a key derived
/// from the Diary Key with HKDF-SHA-256, info =
/// <c>shiguang-accounting-v1</c> (frozen by the立项方案). No
/// separate accounting password — unlocking the diary unlocks the
/// ledger, and the locked state shows zero amounts because there
/// is simply no key to decrypt with. The envelope byte layout is
/// the diary envelope's; the AAD binds the record id under an
/// accounting prefix so a ciphertext cannot be transplanted into
/// another record (or into a diary entry).
/// </summary>
public static class AccountingCrypto
{
    public const string HkdfInfo = "shiguang-accounting-v1";
    public const int KeySizeBytes = 32;

    public static byte[] DeriveKey(byte[] diaryKey)
    {
        ArgumentNullException.ThrowIfNull(diaryKey);
        if (diaryKey.Length != KeySizeBytes)
        {
            throw new ArgumentException(
                $"Diary key must be {KeySizeBytes} bytes.", nameof(diaryKey));
        }

        var output = new byte[KeySizeBytes];
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            diaryKey,
            output,
            salt: ReadOnlySpan<byte>.Empty,
            info: Encoding.UTF8.GetBytes(HkdfInfo));
        return output;
    }

    public static string Encrypt(byte[] diaryKey, Guid recordId, ReadOnlySpan<byte> plaintext)
    {
        var key = DeriveKey(diaryKey);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, AdditionalData(recordId));
            return Convert.ToBase64String(
                DiaryCrypto.EncodeEnvelope(DiaryCrypto.KeyVersion, nonce, ciphertext, tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static byte[] Decrypt(byte[] diaryKey, Guid recordId, string envelopeBase64)
    {
        ArgumentNullException.ThrowIfNull(envelopeBase64);
        var key = DeriveKey(diaryKey);
        try
        {
            byte[] envelopeBytes;
            try
            {
                envelopeBytes = Convert.FromBase64String(envelopeBase64);
            }
            catch (FormatException ex)
            {
                throw new CryptographicException("Accounting envelope is not valid base64.", ex);
            }

            var envelope = DiaryCrypto.DecodeEnvelope(envelopeBytes);
            if (envelope.KeyVersion != DiaryCrypto.KeyVersion)
            {
                throw new CryptographicException(
                    $"Unknown accounting key version {envelope.KeyVersion}.");
            }

            var plaintext = new byte[envelope.Ciphertext.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(
                envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext,
                AdditionalData(recordId));
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] AdditionalData(Guid recordId) =>
        Encoding.UTF8.GetBytes("accounting:" + recordId.ToString());
}

/// <summary>
/// Deterministic UUIDv5 (RFC 4122 §4.3, SHA-1) for seeded rows
/// and conflict copies: two devices seeding the same category —
/// or detecting the same conflict — mint the same id, so sync
/// converges instead of duplicating.
/// </summary>
public static class AccountingDeterministicId
{
    // Fixed namespace for every Shiguang accounting deterministic id.
    private static readonly Guid Namespace =
        Guid.Parse("6f3d2c1a-8b4e-5a7d-9c0f-1e2a3b4c5d6e");

    public static Guid For(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var namespaceBytes = Namespace.ToByteArray();
        // Guid byte order is little-endian in the first three
        // fields; UUIDv5 hashes the network-order form.
        SwapEndian(namespaceBytes);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var input = new byte[namespaceBytes.Length + nameBytes.Length];
        namespaceBytes.CopyTo(input, 0);
        nameBytes.CopyTo(input, namespaceBytes.Length);
        var hash = SHA1.HashData(input);

        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        SwapEndian(bytes);
        return new Guid(bytes);
    }

    private static void SwapEndian(byte[] bytes)
    {
        (bytes[0], bytes[3]) = (bytes[3], bytes[0]);
        (bytes[1], bytes[2]) = (bytes[2], bytes[1]);
        (bytes[4], bytes[5]) = (bytes[5], bytes[4]);
        (bytes[6], bytes[7]) = (bytes[7], bytes[6]);
    }
}

/// <summary>
/// Amount text ↔ integer minor units, plus the quick-entry
/// keyboard's +/- expression evaluation. Parsing is exact decimal
/// arithmetic on the typed digits — never binary floating point.
/// </summary>
public static class AccountingAmount
{
    /// <summary>10000.00 yuan — at/above this the quick sheet asks a soft confirm （防多打零）.</summary>
    public const long LargeAmountMinor = 1_000_000;

    public static string Format(long minor, bool signed = false)
    {
        var sign = minor < 0 ? "-" : signed ? "+" : string.Empty;
        var abs = Math.Abs(minor);
        return $"{sign}{abs / 100:N0}.{abs % 100:00}";
    }

    /// <summary>Plain invariant decimal for CSV (no grouping): 1234.56 / -12.00.</summary>
    public static string FormatPlain(long minor)
    {
        var sign = minor < 0 ? "-" : string.Empty;
        var abs = Math.Abs(minor);
        return $"{sign}{abs / 100}.{abs % 100:00}";
    }

    /// <summary>
    /// Evaluates a keyboard expression like <c>12.5+3-0.5</c> to
    /// minor units. Returns null for empty/invalid input; a
    /// trailing operator is ignored (the user is mid-typing).
    /// </summary>
    public static long? EvaluateExpression(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return null;
        }

        var text = expression.Trim().Replace(",", string.Empty);
        decimal total = 0;
        var sign = 1m;
        var current = string.Empty;
        var anyTerm = false;

        bool Flush()
        {
            if (current.Length == 0 || current == ".")
            {
                current = string.Empty;
                return true;
            }

            if (!decimal.TryParse(
                    current,
                    System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var value))
            {
                return false;
            }

            total += sign * value;
            anyTerm = true;
            current = string.Empty;
            return true;
        }

        foreach (var ch in text)
        {
            if (char.IsDigit(ch) || ch == '.')
            {
                if (ch == '.' && current.Contains('.'))
                {
                    return null;
                }

                current += ch;
            }
            else if (ch is '+' or '-')
            {
                if (!Flush())
                {
                    return null;
                }

                sign = ch == '+' ? 1m : -1m;
            }
            else
            {
                return null;
            }
        }

        if (!Flush() || !anyTerm)
        {
            return null;
        }

        return (long)decimal.Round(total * 100m, 0, MidpointRounding.AwayFromZero);
    }
}
