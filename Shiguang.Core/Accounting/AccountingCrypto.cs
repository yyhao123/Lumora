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
/// is simply no key to decrypt with. The AAD authenticates the
/// WHOLE envelope header (id + kind + deleted + versionId +
/// parent + ancestors + logical clock + device), so a server (or
/// a tampered local DB) cannot flip a tombstone back to live,
/// re-parent a version to fake ancestry, or transplant a
/// ciphertext into another record. <c>UpdatedAt</c> is deliberately
/// excluded: seeded rows must produce the same AAD on every device
/// (their wall-clock seed time differs), and wall-clock time never
/// adjudicates anything. NOTE: this AAD change invalidates every
/// ciphertext written by the 1.0.43 acceptance build — that test
/// data is void; clear app data and re-enter (PR #57 review).
/// </summary>
public static class AccountingCrypto
{
    public const string HkdfInfo = "shiguang-accounting-v1";
    public const string FingerprintHkdfInfo = "shiguang-accounting-v1/fingerprint";
    public const int KeySizeBytes = 32;

    public static byte[] DeriveKey(byte[] diaryKey) => Derive(diaryKey, HkdfInfo);

    /// <summary>
    /// Ledger fingerprint for the sync manifest gate: HKDF under a
    /// dedicated sub-domain, hex. Two devices with the same Diary
    /// Key agree; a different book's ledger is hard-rejected before
    /// any merge, so foreign ciphertext can never brick the local
    /// ledger or enter the conflict inbox.
    /// </summary>
    public static string Fingerprint(byte[] diaryKey) =>
        Convert.ToHexString(Derive(diaryKey, FingerprintHkdfInfo)).ToLowerInvariant();

    private static byte[] Derive(byte[] diaryKey, string info)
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
            info: Encoding.UTF8.GetBytes(info));
        return output;
    }

    /// <summary>
    /// Canonical AAD over the envelope header. Every field is
    /// length-prefixed so no field-boundary ambiguity exists.
    /// Callers must construct the full envelope first and only then
    /// fill <see cref="AccountingEnvelopeDto.Cipher"/>.
    /// </summary>
    public static byte[] AdditionalData(AccountingEnvelopeDto envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var builder = new StringBuilder("accounting-envelope-v1");
        void Field(string value) =>
            builder.Append('\n').Append(value.Length).Append(':').Append(value);
        Field(envelope.Id.ToString("D"));
        Field(((int)envelope.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Field(envelope.Deleted ? "1" : "0");
        Field(envelope.VersionId ?? string.Empty);
        Field(envelope.ParentVersionId ?? string.Empty);
        Field(string.Join(",", envelope.Ancestors ?? []));
        Field(envelope.LogicalClock.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Field(envelope.DeviceId ?? string.Empty);
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    public static string Encrypt(
        byte[] diaryKey, AccountingEnvelopeDto envelope, ReadOnlySpan<byte> plaintext)
    {
        var key = DeriveKey(diaryKey);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, AdditionalData(envelope));
            return Convert.ToBase64String(
                DiaryCrypto.EncodeEnvelope(DiaryCrypto.KeyVersion, nonce, ciphertext, tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static byte[] Decrypt(byte[] diaryKey, AccountingEnvelopeDto envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(envelope.Cipher);
        var key = DeriveKey(diaryKey);
        try
        {
            byte[] envelopeBytes;
            try
            {
                envelopeBytes = Convert.FromBase64String(envelope.Cipher);
            }
            catch (FormatException ex)
            {
                throw new CryptographicException("Accounting envelope is not valid base64.", ex);
            }

            var decoded = DiaryCrypto.DecodeEnvelope(envelopeBytes);
            if (decoded.KeyVersion != DiaryCrypto.KeyVersion)
            {
                throw new CryptographicException(
                    $"Unknown accounting key version {decoded.KeyVersion}.");
            }

            var plaintext = new byte[decoded.Ciphertext.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(
                decoded.Nonce, decoded.Ciphertext, decoded.Tag, plaintext,
                AdditionalData(envelope));
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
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

    /// <summary>Hard cap on typed expression length (keypad + parser).</summary>
    public const int MaxExpressionLength = 32;

    /// <summary>999,999,999.99 yuan in minor units — beyond this the expression is rejected, never wrapped.</summary>
    public const long MaxAmountMinor = 99_999_999_999;

    public static string Format(long minor, bool signed = false)
    {
        var sign = minor < 0 ? "-" : signed ? "+" : string.Empty;
        var abs = AbsMinor(minor);
        return $"{sign}{(abs / 100).ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}.{abs % 100:00}";
    }

    // Math.Abs(long.MinValue) overflows; amounts are capped far
    // below that, but formatting must never throw on stored data.
    private static ulong AbsMinor(long minor) =>
        minor >= 0 ? (ulong)minor : (ulong)(-(minor + 1)) + 1;

    /// <summary>Plain invariant decimal for CSV (no grouping): 1234.56 / -12.00.</summary>
    public static string FormatPlain(long minor)
    {
        var sign = minor < 0 ? "-" : string.Empty;
        var abs = AbsMinor(minor);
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

        var text = Normalize(expression);
        if (text.Length == 0 || text.Length > MaxExpressionLength)
        {
            return null;
        }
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

            try
            {
                total = checked(total + sign * value);
            }
            catch (OverflowException)
            {
                return false;
            }
            anyTerm = true;
            current = string.Empty;
            return true;
        }

        foreach (var ch in text)
        {
            if (ch is >= '0' and <= '9' || ch == '.')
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

        decimal minor;
        try
        {
            minor = decimal.Round(
                checked(total * 100m), 0, MidpointRounding.AwayFromZero);
        }
        catch (OverflowException)
        {
            return null;
        }

        return minor is > MaxAmountMinor or < -MaxAmountMinor
            ? null
            : (long)minor;
    }

    /// <summary>
    /// Input tolerance for amounts typed/pasted on a phone IME:
    /// full-width digits/punctuation, the ¥ sign and spaces are
    /// folded to plain ASCII; grouping commas (half- or
    /// full-width) are dropped. Anything else survives and the
    /// parser rejects it, so garbage still returns null.
    /// </summary>
    private static string Normalize(string expression)
    {
        var builder = new System.Text.StringBuilder(expression.Length);
        foreach (var ch in expression)
        {
            switch (ch)
            {
                case >= '０' and <= '９':
                    builder.Append((char)('0' + (ch - '０')));
                    break;
                case '．' or '。':
                    builder.Append('.');
                    break;
                case '＋':
                    builder.Append('+');
                    break;
                case '－' or '−':
                    builder.Append('-');
                    break;
                case ',' or '，' or '¥' or '￥' or ' ' or '\u3000' or '\u00A0' or '\t':
                    break;
                default:
                    builder.Append(ch);
                    break;
            }
        }

        return builder.ToString();
    }
}
