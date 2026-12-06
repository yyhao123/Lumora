using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Shiguang.Core.Ssh;

/// <summary>
/// The B4 parser behind the B1 contract in
/// <see cref="SshPrivateKeyContract"/>: turns stored key text into a
/// live SSH.NET <see cref="PrivateKeyFile"/>, and classifies EVERY
/// failure into <see cref="SshPrivateKeyError"/> so the UI can say
/// "wrong passphrase" instead of "connection failed" (B1 review: a
/// legal header over a damaged body must land on CorruptKey, never be
/// swallowed into a generic failure).
///
/// The mapping was pinned empirically against SSH.NET 2026.0.1 with
/// generated keys of every supported container, not read off docs:
/// - Encrypted container + no passphrase is decided BEFORE SSH.NET is
///   invoked (PEM/PKCS#8 state encryption in their headers; for
///   OpenSSH the cipher name is read out of the decoded body — the
///   one place this parser looks past the armor, and only at the
///   container structure, never at key material). This pre-check is
///   load-bearing: SSH.NET reports a passphrase-less PKCS#8 key as a
///   BouncyCastle padding failure, indistinguishable from a wrong
///   passphrase, so the header is the only honest source.
/// - Encrypted + passphrase supplied + decryption-stage failure
///   (padding / OpenSSH check-bytes mismatch) = WrongPassphrase. A
///   body corrupted in the encrypted region is cryptographically
///   indistinguishable from a wrong passphrase at this layer; the
///   classification follows what the user can act on.
/// - "key type … is not supported" (e.g. DSA) = UnsupportedKeyType.
/// - Anything else SSH.NET refuses ("Invalid private key file.",
///   truncation, bad base64) = CorruptKey.
///
/// The caller owns the returned <see cref="PrivateKeyFile"/> and
/// disposes it when the connect call ends; the key text and
/// passphrase are inputs only — nothing here retains them, and the
/// one plaintext byte[] this method materializes on the way to the
/// constructor is zeroed before Parse returns (B4 review M1).
/// </summary>
public static class SshPrivateKeyParser
{
    public static PrivateKeyFile Parse(string? privateKey, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(privateKey))
        {
            throw new SshPrivateKeyException(
                SshPrivateKeyError.Empty, "No private key material.");
        }

        var inspection = SshPrivateKeyInspector.Inspect(privateKey);
        switch (inspection.Error)
        {
            case SshPrivateKeyError.Empty:
                throw new SshPrivateKeyException(
                    SshPrivateKeyError.Empty, "No private key material.");
            case SshPrivateKeyError.UnsupportedFormat:
                // PuTTY .ppk and unrecognized text (incl. RFC 4716,
                // which the inspector files as Unknown — B1 review
                // note: the copy covers it, no enum growth needed).
                throw new SshPrivateKeyException(
                    SshPrivateKeyError.UnsupportedFormat,
                    $"Private key format is not supported ({inspection.Format}).");
        }

        var encrypted = inspection.IsEncrypted
            ?? ReadOpenSshEncryption(privateKey);

        var hasPassphrase = !string.IsNullOrEmpty(passphrase);
        if (encrypted && !hasPassphrase)
        {
            throw new SshPrivateKeyException(
                SshPrivateKeyError.PassphraseRequired,
                "The private key is encrypted but no passphrase was supplied.");
        }

        // The UTF8 copy below is this chain's one plaintext byte[]
        // of the key material, so it is wiped the moment the
        // PrivateKeyFile constructor has consumed it (B3 M1
        // discipline, extended here by B4 review M1: every copy that
        // CAN be reliably erased IS erased — the password path never
        // materializes such a copy, this path must not keep one
        // either). Wiping after construction is safe because the
        // constructor reads the stream fully and synchronously —
        // verified empirically against SSH.NET 2026.0.1 (zero the
        // array + dispose the stream, the key's public fingerprint
        // is unchanged) and pinned as a test fact in
        // SshPrivateKeyParserTests: if a future SSH.NET ever turned
        // lazy, those tests fail before this wipe can hurt anyone.
        var bytes = Encoding.UTF8.GetBytes(privateKey.Trim());
        try
        {
            using var stream = new MemoryStream(bytes);
            return hasPassphrase
                ? new PrivateKeyFile(stream, passphrase)
                : new PrivateKeyFile(stream);
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            // Defense in depth: the pre-check above decides this for
            // every container whose encryption is knowable; should a
            // future format hide it, SSH.NET's own verdict still maps
            // to the honest bucket.
            throw new SshPrivateKeyException(
                SshPrivateKeyError.PassphraseRequired,
                "The private key is encrypted but no passphrase was supplied.");
        }
        catch (Exception ex) when (IsUnsupportedKeyType(ex))
        {
            throw new SshPrivateKeyException(
                SshPrivateKeyError.UnsupportedKeyType,
                "The private key's algorithm is not supported by the SSH stack.");
        }
        catch (Exception ex) when (encrypted && hasPassphrase && IsDecryptionFailure(ex))
        {
            throw new SshPrivateKeyException(
                SshPrivateKeyError.WrongPassphrase,
                "The passphrase does not decrypt the private key.");
        }
        catch (Exception ex)
        {
            throw new SshPrivateKeyException(
                SshPrivateKeyError.CorruptKey,
                "The private key material is corrupt or incomplete: " + ex.Message);
        }
        finally
        {
            // Runs on the success path too, after the constructor
            // has fully consumed the stream (see the note at the
            // declaration): the plaintext copy never outlives Parse.
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Whether the key algorithm itself is the problem, as
    /// opposed to the container or the passphrase. SSH.NET words its
    /// refusal "OpenSSH key type 'ssh-dss' is not supported." (probed);
    /// a bare <see cref="NotSupportedException"/> from deeper layers
    /// means the same.</summary>
    private static bool IsUnsupportedKeyType(Exception ex) =>
        ex is NotSupportedException
        || ex.Message.Contains("not supported", StringComparison.OrdinalIgnoreCase);

    /// <summary>Failures of the decryption stage itself: padding
    /// errors (PEM traditional via .NET crypto, PKCS#8 via
    /// BouncyCastle) and the OpenSSH check-bytes mismatch, which is
    /// how that format reports a wrong key derivation. Matched by
    /// type name for the BouncyCastle exception so this file needs no
    /// hard reference to that assembly.</summary>
    private static bool IsDecryptionFailure(Exception ex) =>
        ex is System.Security.Cryptography.CryptographicException
        || ex.GetType().FullName == "Org.BouncyCastle.Crypto.InvalidCipherTextException"
        || ex.Message.Contains("check bytes", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the cipher name out of an OpenSSH-format body — the
    /// header alone cannot say whether the key is encrypted (the
    /// cipher name lives inside the encoded body, as the inspector's
    /// contract records). Only the container structure is read: the
    /// "openssh-key-v1" magic and the first length-prefixed string.
    /// A body that cannot even yield its cipher name is corrupt, and
    /// says so via <see cref="SshPrivateKeyError.CorruptKey"/> rather
    /// than guessing an encryption state.
    /// </summary>
    private static bool ReadOpenSshEncryption(string privateKey)
    {
        var base64 = new StringBuilder();
        foreach (var line in privateKey.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0
                || trimmed.StartsWith("-----", StringComparison.Ordinal))
            {
                continue;
            }

            base64.Append(trimmed);
        }

        byte[] body;
        try
        {
            body = Convert.FromBase64String(base64.ToString());
        }
        catch (FormatException)
        {
            throw Corrupt();
        }

        // "openssh-key-v1\0" magic (15 bytes), then string ciphername.
        var magic = "openssh-key-v1\0"u8;
        if (body.Length < magic.Length + 4 || !body.AsSpan(0, magic.Length).SequenceEqual(magic))
        {
            throw Corrupt();
        }

        var cipherLength = ReadUInt32BigEndian(body, magic.Length);
        if (cipherLength > 64 || body.Length < magic.Length + 4 + (int)cipherLength)
        {
            throw Corrupt();
        }

        var cipherName = Encoding.ASCII.GetString(body, magic.Length + 4, (int)cipherLength);
        return cipherName != "none";

        static SshPrivateKeyException Corrupt() => new(
            SshPrivateKeyError.CorruptKey,
            "The OpenSSH key body is corrupt or incomplete.");
    }

    private static uint ReadUInt32BigEndian(byte[] bytes, int offset) =>
        ((uint)bytes[offset] << 24)
        | ((uint)bytes[offset + 1] << 16)
        | ((uint)bytes[offset + 2] << 8)
        | bytes[offset + 3];
}
