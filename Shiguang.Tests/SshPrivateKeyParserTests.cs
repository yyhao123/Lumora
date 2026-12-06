using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Shiguang.Core.Ssh;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B4: the parser behind the B1 private-key contract. Every
/// classification in <see cref="SshPrivateKeyError"/> is pinned with
/// REAL key material (see <see cref="SshKeyFixtures"/>) because the
/// mapping lives or dies on SSH.NET's actual exceptions, which were
/// probed empirically per container format:
/// passphrase-less encrypted PEM/OpenSSH keys raise
/// SshPassPhraseNullOrEmptyException, but a passphrase-less PKCS#8
/// key surfaces as a BouncyCastle padding failure — which is why the
/// parser decides PassphraseRequired from the container BEFORE
/// invoking SSH.NET, and why these tests assert the classification,
/// not the mechanism.
/// </summary>
public sealed class SshPrivateKeyParserTests
{
    private static SshPrivateKeyError ErrorOf(string? key, string? passphrase)
    {
        var ex = Assert.Throws<SshPrivateKeyException>(
            () => SshPrivateKeyParser.Parse(key, passphrase));
        return ex.Error;
    }

    [Fact]
    public void Parse_EmptyMaterial_IsEmpty()
    {
        Assert.Equal(SshPrivateKeyError.Empty, ErrorOf(null, null));
        Assert.Equal(SshPrivateKeyError.Empty, ErrorOf("   \n  ", null));
    }

    [Fact]
    public void Parse_PuTTY_IsUnsupportedFormat_WithExportGuidanceInTheContract()
    {
        const string ppk = """
            PuTTY-User-Key-File-2: ssh-rsa
            Encryption: none
            Comment: rsa-key-20260101
            Public-Lines: 6
            AAAA
            Private-Lines: 14
            AAAA
            Private-MAC: 0000000000000000000000000000000000000000
            """;

        Assert.Equal(SshPrivateKeyError.UnsupportedFormat, ErrorOf(ppk, null));
    }

    [Fact]
    public void Parse_UnrecognizedText_IsUnsupportedFormat()
    {
        Assert.Equal(
            SshPrivateKeyError.UnsupportedFormat,
            ErrorOf("this is not a key at all", null));
    }

    [Fact]
    public void Parse_OpenSshUnencrypted_Succeeds_AndIgnoresAStrayPassphrase()
    {
        // The passphrase field stays fillable for OpenSSH keys (the
        // header cannot prove encryption — B1 review note), so a
        // passphrase supplied for an UNencrypted key must not break
        // the parse.
        using var plain = SshPrivateKeyParser.Parse(SshKeyFixtures.RsaOpenSshPlain, null);
        using var withPass = SshPrivateKeyParser.Parse(
            SshKeyFixtures.RsaOpenSshPlain, SshKeyFixtures.WrongPassphrase);
    }

    [Fact]
    public void Parse_Ed25519Unencrypted_Succeeds()
    {
        using var key = SshPrivateKeyParser.Parse(SshKeyFixtures.Ed25519Plain, null);
    }

    [Fact]
    public void Parse_OpenSshEncrypted_WithoutPassphrase_IsPassphraseRequired()
    {
        Assert.Equal(
            SshPrivateKeyError.PassphraseRequired,
            ErrorOf(SshKeyFixtures.RsaOpenSshEncrypted, null));
        Assert.Equal(
            SshPrivateKeyError.PassphraseRequired,
            ErrorOf(SshKeyFixtures.RsaOpenSshEncrypted, string.Empty));
    }

    [Fact]
    public void Parse_PemEncrypted_WithoutPassphrase_IsPassphraseRequired()
    {
        Assert.Equal(
            SshPrivateKeyError.PassphraseRequired,
            ErrorOf(SshKeyFixtures.RsaPemEncrypted, null));
    }

    [Fact]
    public void Parse_Pkcs8Encrypted_WithoutPassphrase_IsPassphraseRequired_NotWrongPassphrase()
    {
        // The load-bearing case for the header pre-check: SSH.NET
        // itself reports this as a padding failure (BouncyCastle),
        // which the naive mapping would call WrongPassphrase. The
        // header says ENCRYPTED, no passphrase was supplied — the
        // honest answer is PassphraseRequired.
        Assert.Equal(
            SshPrivateKeyError.PassphraseRequired,
            ErrorOf(SshKeyFixtures.RsaPkcs8Encrypted, null));
    }

    [Fact]
    public void Parse_EncryptedKeys_WithTheRightPassphrase_Succeed()
    {
        using var openssh = SshPrivateKeyParser.Parse(
            SshKeyFixtures.RsaOpenSshEncrypted, SshKeyFixtures.RightPassphrase);
        using var pem = SshPrivateKeyParser.Parse(
            SshKeyFixtures.RsaPemEncrypted, SshKeyFixtures.RightPassphrase);
        using var pkcs8 = SshPrivateKeyParser.Parse(
            SshKeyFixtures.RsaPkcs8Encrypted, SshKeyFixtures.RightPassphrase);
    }

    [Fact]
    public void Parse_EncryptedKeys_WithTheWrongPassphrase_IsWrongPassphrase()
    {
        Assert.Equal(
            SshPrivateKeyError.WrongPassphrase,
            ErrorOf(SshKeyFixtures.RsaOpenSshEncrypted, SshKeyFixtures.WrongPassphrase));
        Assert.Equal(
            SshPrivateKeyError.WrongPassphrase,
            ErrorOf(SshKeyFixtures.RsaPemEncrypted, SshKeyFixtures.WrongPassphrase));
        Assert.Equal(
            SshPrivateKeyError.WrongPassphrase,
            ErrorOf(SshKeyFixtures.RsaPkcs8Encrypted, SshKeyFixtures.WrongPassphrase));
    }

    [Fact]
    public void Parse_DsaKey_IsUnsupportedKeyType()
    {
        Assert.Equal(
            SshPrivateKeyError.UnsupportedKeyType,
            ErrorOf(SshKeyFixtures.DsaOpenSshPlain, null));
    }

    [Fact]
    public void Parse_TruncatedKey_IsCorruptKey()
    {
        var truncated = SshKeyFixtures.RsaOpenSshPlain[..(SshKeyFixtures.RsaOpenSshPlain.Length / 2)];

        Assert.Equal(SshPrivateKeyError.CorruptKey, ErrorOf(truncated, null));
    }

    [Fact]
    public void Parse_GarbageBodyUnderAValidHeader_IsCorruptKey()
    {
        // B1 review note 1, pinned: a legal header over a damaged
        // body passes the inspector with Error=None — the parser
        // must still land on CorruptKey, not on a generic failure
        // (and not, for the OpenSSH container, on a guessed
        // encryption state).
        const string garbage = """
            -----BEGIN OPENSSH PRIVATE KEY-----
            !!!!not-base64!!!!
            -----END OPENSSH PRIVATE KEY-----
            """;

        Assert.Equal(SshPrivateKeyError.CorruptKey, ErrorOf(garbage, null));
    }

    // ---- B4 review M1: the parser's internal plaintext copy ----

    private static string PublicKeyFingerprint(PrivateKeyFile key)
    {
        // The OpenSSH-style fingerprint: SHA256 over the public key
        // blob, formatted exactly as the connector presents host keys.
        var blob = key.HostKeyAlgorithms.First().Data;
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
    }

    private static PrivateKeyFile ConstructDirectly(string keyText, string? passphrase)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(keyText.Trim()));
        return passphrase is null
            ? new PrivateKeyFile(stream)
            : new PrivateKeyFile(stream, passphrase);
    }

    [Fact]
    public void Parse_PlainKey_AfterTheInternalWipe_StillYieldsTheSameKey()
    {
        // Parse converts the key text into its own UTF8 byte[] and
        // zeroes that copy once PrivateKeyFile's constructor has
        // consumed it (B4 review M1 — the B3 M1 discipline extended
        // to this chain's last erasable copy). The wipe is only safe
        // if the constructor read the stream fully and synchronously
        // rather than lazily; that premise is pinned HERE as a test
        // fact instead of resting as an assumption: the parsed key's
        // public fingerprint equals an independently constructed
        // reference key's, and a second parse of the same material
        // lands on the same fingerprint (no state left behind).
        using var reference = ConstructDirectly(SshKeyFixtures.RsaOpenSshPlain, null);
        using var first = SshPrivateKeyParser.Parse(SshKeyFixtures.RsaOpenSshPlain, null);
        using var second = SshPrivateKeyParser.Parse(SshKeyFixtures.RsaOpenSshPlain, null);

        Assert.Equal(PublicKeyFingerprint(reference), PublicKeyFingerprint(first));
        Assert.Equal(PublicKeyFingerprint(first), PublicKeyFingerprint(second));
    }

    [Fact]
    public void Parse_EncryptedKey_AfterTheInternalWipe_StillYieldsTheSameKey()
    {
        // Same M1 pin for the passphrase constructor: decryption
        // happens inside the constructor, so by the time Parse wipes
        // its copy the key must already be whole — proven by the
        // fingerprint matching a directly constructed reference.
        using var reference = ConstructDirectly(
            SshKeyFixtures.RsaOpenSshEncrypted, SshKeyFixtures.RightPassphrase);
        using var parsed = SshPrivateKeyParser.Parse(
            SshKeyFixtures.RsaOpenSshEncrypted, SshKeyFixtures.RightPassphrase);

        Assert.Equal(PublicKeyFingerprint(reference), PublicKeyFingerprint(parsed));
    }

    // ---- B4 review fixture follow-up: ECDSA / DSA encrypted ----
    // The reviewer probed these two shapes live against the real
    // parser and got exactly the classifications below; they are
    // kept as fixtures so a future SSH.NET upgrade cannot silently
    // drift the classification map for these algorithms.

    [Fact]
    public void Parse_EcdsaEncrypted_WithoutPassphrase_IsPassphraseRequired()
    {
        Assert.Equal(
            SshPrivateKeyError.PassphraseRequired,
            ErrorOf(SshKeyFixtures.EcdsaOpenSshEncrypted, null));
    }

    [Fact]
    public void Parse_EcdsaEncrypted_WithTheRightPassphrase_Succeeds()
    {
        using var key = SshPrivateKeyParser.Parse(
            SshKeyFixtures.EcdsaOpenSshEncrypted, SshKeyFixtures.RightPassphrase);
    }

    [Fact]
    public void Parse_EcdsaEncrypted_WithTheWrongPassphrase_IsWrongPassphrase()
    {
        Assert.Equal(
            SshPrivateKeyError.WrongPassphrase,
            ErrorOf(SshKeyFixtures.EcdsaOpenSshEncrypted, SshKeyFixtures.WrongPassphrase));
    }

    [Fact]
    public void Parse_DsaEncrypted_WithTheWrongPassphrase_IsWrongPassphrase_NotUnsupportedKeyType()
    {
        // Decryption fails before the algorithm is ever judged: a
        // wrong passphrase on an encrypted DSA key is a passphrase
        // problem, not an algorithm problem — the "NotSupported
        // first" ordering in the parser must not flip this.
        Assert.Equal(
            SshPrivateKeyError.WrongPassphrase,
            ErrorOf(SshKeyFixtures.DsaOpenSshEncrypted, SshKeyFixtures.WrongPassphrase));
    }

    [Fact]
    public void Parse_DsaEncrypted_WithTheRightPassphrase_IsUnsupportedKeyType()
    {
        // Only once decryption succeeds does the algorithm refusal
        // surface.
        Assert.Equal(
            SshPrivateKeyError.UnsupportedKeyType,
            ErrorOf(SshKeyFixtures.DsaOpenSshEncrypted, SshKeyFixtures.RightPassphrase));
    }
}
