using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Argon2id fork swap verification (Phase 3 B1, plan §三.1 / M16,
/// 复审「换 fork 核查」): Konscious 1.3.1 → TopSecret 2.2.0.
///
/// (i) Byte compatibility: the vectors below were produced by the OLD
/// Konscious package before the swap (probe program, password
/// "correct horse battery staple", salt 00..0F) and are pinned here.
/// The new package must derive byte-identical output for the same
/// password / salt / parameters, at the default tier and at the floor
/// tier (32 MiB / 3 / 1).
///
/// (ii) Vault regression: the material below is a real vault created by
/// the OLD package (same password/salt/parameters as the default
/// vector). Unlocking it with the NEW package must return the same
/// vault key and pass verification — both the wrapped-key path and
/// the verification-blob path go through the same KEK.
///
/// (iii) Android trimmed-Release on-device verification is a B5 item,
/// not covered here.
/// </summary>
public sealed class Argon2idForkCompatibilityTests
{
    private const string Password = "correct horse battery staple";

    private static readonly byte[] Salt =
    {
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
        0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F,
    };

    // Old-package (Konscious 1.3.1) outputs, captured 2026-12-10.
    private const string DefaultTierDerivedHex =
        "853B272A44DB1421C02962669A55EB0994F3CAB385ED1C4C79253EEE19BAB49E";
    private const string FloorTierDerivedHex =
        "BBE4CE725D8B1AE6F8C3F70B21DAC67681BF71B53FFC4B805C35E6FAA4477EAB";

    // Old-package vault material (KDF string + blobs), same password/salt.
    private const string VaultKdfParametersText =
        "argon2id:v1:65536:3:4:AAECAwQFBgcICQoLDA0ODw==";
    private const string VaultKeyHex =
        "E4926470592CCB6509136DA5ED96D527CB68DE83EA0F8325061023B5B07AFE45";
    private const string WrappedVaultKeyBase64 =
        "G4lampdOwpBKYyA9pWVEvttb99xjgaW3Qk3w9lHrwA9U54od9J+y1gvfpGnXY1PfU3/faZD95MWRaj/z";
    private const string VerificationBlobBase64 =
        "SgOEpxOslR0pC86YiaNvAvTDg9UYv+5vE9Aa4Il8Zwh1eK5/5sjw+bakohz7ANaKRGhCkwr5OBfRQA==";

    [Fact]
    public void DeriveKey_DefaultTier_MatchesOldPackageBytes()
    {
        var parameters = new VaultKdfParameters(65536, 3, 4, Salt);

        var derived = Argon2idKdf.DeriveKey(Password, parameters);

        Assert.Equal(Convert.FromHexString(DefaultTierDerivedHex), derived);
    }

    [Fact]
    public void DeriveKey_FloorTier_MatchesOldPackageBytes()
    {
        var parameters = new VaultKdfParameters(32768, 3, 1, Salt);

        var derived = Argon2idKdf.DeriveKey(Password, parameters);

        Assert.Equal(Convert.FromHexString(FloorTierDerivedHex), derived);
    }

    [Fact]
    public void DeriveKeyTimed_ReturnsSameKeyAsDeriveKey_WithNonNegativeElapsed()
    {
        var parameters = new VaultKdfParameters(8192, 1, 1, Salt);

        var (key, elapsed) = Argon2idKdf.DeriveKeyTimed(Password, parameters);

        Assert.Equal(Argon2idKdf.DeriveKey(Password, parameters), key);
        Assert.True(elapsed >= TimeSpan.Zero);
    }

    [Fact]
    public void VaultUnlock_OldPackageMaterial_UnlocksWithNewPackage()
    {
        Assert.True(VaultKdfParameters.TryParse(VaultKdfParametersText, out var parameters));
        var material = new VaultKeyMaterial(
            parameters!,
            Convert.FromBase64String(WrappedVaultKeyBase64),
            Convert.FromBase64String(VerificationBlobBase64));

        // Both regression paths: unwrapping the vault key AND the
        // verification blob go through the KEK derived by the new
        // package. Unlock returns non-null only if both pass.
        var unlocked = VaultCrypto.Unlock(material, Password);

        Assert.NotNull(unlocked);
        Assert.Equal(Convert.FromHexString(VaultKeyHex), unlocked);
    }

    [Fact]
    public void VaultUnlock_OldPackageMaterial_WrongPasswordStillFails()
    {
        Assert.True(VaultKdfParameters.TryParse(VaultKdfParametersText, out var parameters));
        var material = new VaultKeyMaterial(
            parameters!,
            Convert.FromBase64String(WrappedVaultKeyBase64),
            Convert.FromBase64String(VerificationBlobBase64));

        Assert.Null(VaultCrypto.Unlock(material, "Tr0ub4dor&3"));
    }
}
