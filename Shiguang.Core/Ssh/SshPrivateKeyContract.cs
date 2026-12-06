namespace Shiguang.Core.Ssh;

/// <summary>Container format of private-key material, as far as its header reveals.</summary>
public enum SshPrivateKeyFormat
{
    Unknown = 0,

    /// <summary>"-----BEGIN OPENSSH PRIVATE KEY-----" (OpenSSH's own format, the modern default).</summary>
    OpenSsh,

    /// <summary>PEM PKCS#8: "PRIVATE KEY" or "ENCRYPTED PRIVATE KEY".</summary>
    Pkcs8,

    /// <summary>Traditional PEM (SEC1/OpenSSL): "RSA PRIVATE KEY", "EC PRIVATE KEY", "DSA PRIVATE KEY".</summary>
    PemTraditional,

    /// <summary>PuTTY .ppk ("PuTTY-User-Key-File-2/3"). Not loadable by SSH.NET as-is; kept so the error can say so.</summary>
    PuTTY,
}

/// <summary>
/// Why private-key material cannot be used. This enum is the error
/// CONTRACT between storage (B1) and authentication (B4): B4's parser
/// classifies every failure into one of these values so the UI can give
/// a specific message ("wrong passphrase") instead of a generic
/// "connection failed" — the same discipline the spike's per-attempt
/// diagnostics established for connection errors.
/// </summary>
public enum SshPrivateKeyError
{
    None = 0,

    /// <summary>No key material at all.</summary>
    Empty,

    /// <summary>The container format is not one SSH.NET can load (e.g. PuTTY .ppk, or not a key at all).</summary>
    UnsupportedFormat,

    /// <summary>The key is encrypted but no passphrase was supplied.</summary>
    PassphraseRequired,

    /// <summary>A passphrase was supplied but does not decrypt the key.</summary>
    WrongPassphrase,

    /// <summary>The key algorithm is not supported by the SSH stack.</summary>
    UnsupportedKeyType,

    /// <summary>The key material is truncated or otherwise corrupt.</summary>
    CorruptKey,
}

/// <summary>Failure of private-key parsing, classified per <see cref="SshPrivateKeyError"/>.</summary>
public sealed class SshPrivateKeyException(SshPrivateKeyError error, string message) : Exception(message)
{
    public SshPrivateKeyError Error { get; } = error;
}

/// <summary>
/// What can be known about key material WITHOUT parsing it. Produced by
/// <see cref="SshPrivateKeyInspector"/> at save/validation time (B1/B2);
/// the definitive parse — and with it <see cref="SshPrivateKeyError"/>
/// values like WrongPassphrase — happens in memory at connect time (B4).
/// </summary>
/// <param name="Format">Container format from the header; Unknown when unrecognized.</param>
/// <param name="IsEncrypted">
/// True/false when the header states encryption plainly (PEM headers,
/// PuTTY's Encryption line); null when the header cannot say (OpenSSH
/// format keeps the cipher name inside the binary body).
/// </param>
/// <param name="Error">Empty or UnsupportedFormat when already unusable; None otherwise.</param>
public sealed record SshPrivateKeyInspection(
    SshPrivateKeyFormat Format,
    bool? IsEncrypted,
    SshPrivateKeyError Error);

/// <summary>
/// Header-level inspection of private-key text. Deliberately NOT a
/// parser: it never base64-decodes the key body and never touches the
/// key material beyond its armor lines, so it is safe to run for form
/// validation while the vault entry is being edited.
/// </summary>
public static class SshPrivateKeyInspector
{
    public static SshPrivateKeyInspection Inspect(string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(privateKey))
        {
            return new SshPrivateKeyInspection(SshPrivateKeyFormat.Unknown, null, SshPrivateKeyError.Empty);
        }

        var text = privateKey.Trim();

        if (text.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----", StringComparison.Ordinal))
        {
            // The cipher name sits inside the encoded body; the header
            // alone cannot say whether this key is encrypted.
            return new SshPrivateKeyInspection(SshPrivateKeyFormat.OpenSsh, null, SshPrivateKeyError.None);
        }

        if (text.StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal))
        {
            return new SshPrivateKeyInspection(SshPrivateKeyFormat.Pkcs8, true, SshPrivateKeyError.None);
        }

        if (text.StartsWith("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal))
        {
            return new SshPrivateKeyInspection(SshPrivateKeyFormat.Pkcs8, false, SshPrivateKeyError.None);
        }

        if (text.StartsWith("-----BEGIN RSA PRIVATE KEY-----", StringComparison.Ordinal)
            || text.StartsWith("-----BEGIN EC PRIVATE KEY-----", StringComparison.Ordinal)
            || text.StartsWith("-----BEGIN DSA PRIVATE KEY-----", StringComparison.Ordinal))
        {
            var encrypted = text.Contains("Proc-Type: 4,ENCRYPTED", StringComparison.Ordinal);
            return new SshPrivateKeyInspection(SshPrivateKeyFormat.PemTraditional, encrypted, SshPrivateKeyError.None);
        }

        if (text.StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal))
        {
            bool? encrypted = null;
            if (text.Contains("\nEncryption: none", StringComparison.Ordinal))
            {
                encrypted = false;
            }
            else if (text.Contains("\nEncryption: ", StringComparison.Ordinal))
            {
                encrypted = true;
            }

            // SSH.NET cannot load .ppk files; classify now so B2/B4 can
            // tell the user to export an OpenSSH/PEM key instead.
            return new SshPrivateKeyInspection(SshPrivateKeyFormat.PuTTY, encrypted, SshPrivateKeyError.UnsupportedFormat);
        }

        return new SshPrivateKeyInspection(SshPrivateKeyFormat.Unknown, null, SshPrivateKeyError.UnsupportedFormat);
    }
}
