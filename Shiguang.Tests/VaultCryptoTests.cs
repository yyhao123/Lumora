using System.Security.Cryptography;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Stage-1 vault cryptography: Argon2id KDF parameters, the three-level
/// key hierarchy (master password → KEK → wrapped vault key) and the
/// AES-256-GCM entry blobs. Tests run with reduced KDF cost except where
/// the parameter record itself is under test — the production defaults
/// (64 MiB / 3 / 4) are asserted as constants, not paid per test.
/// </summary>
public sealed class VaultCryptoTests
{
    private const string MasterPassword = "correct horse battery staple";

    private static VaultKdfParameters FastParameters()
    {
        return new VaultKdfParameters(
            MemorySizeKiB: 8192,
            Iterations: 1,
            DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]);
    }

    [Fact]
    public void DefaultParameters_MatchThePlanCalibration()
    {
        var parameters = VaultKdfParameters.CreateDefault();

        Assert.Equal(64 * 1024, parameters.MemorySizeKiB);
        Assert.Equal(3, parameters.Iterations);
        Assert.Equal(4, parameters.DegreeOfParallelism);
        Assert.Equal(VaultKdfParameters.SaltSizeBytes, parameters.Salt.Length);

        // Two vaults never share a salt.
        var other = VaultKdfParameters.CreateDefault();
        Assert.NotEqual(parameters.Salt, other.Salt);
    }

    [Fact]
    public void KdfParameters_SerializeParse_RoundTrips()
    {
        var parameters = new VaultKdfParameters(32768, 2, 2, new byte[] { 1, 2, 3, 4 });

        var text = parameters.Serialize();

        Assert.StartsWith("argon2id:v1:32768:2:2:", text);
        Assert.True(VaultKdfParameters.TryParse(text, out var parsed));
        Assert.Equal(32768, parsed!.MemorySizeKiB);
        Assert.Equal(2, parsed.Iterations);
        Assert.Equal(2, parsed.DegreeOfParallelism);
        Assert.Equal(parameters.Salt, parsed.Salt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("argon2id:v1:65536:3:4")] // missing salt segment
    [InlineData("pbkdf2:v1:65536:3:4:AAAA")] // wrong algorithm
    [InlineData("argon2id:v2:65536:3:4:AAAA")] // wrong format version
    [InlineData("argon2id:v1:-1:3:4:AAAA")] // negative cost
    [InlineData("argon2id:v1:65536:3:4:not*base64")] // invalid salt encoding
    public void KdfParameters_TryParse_RejectsMalformedRecords(string? text)
    {
        Assert.False(VaultKdfParameters.TryParse(text, out var parsed));
        Assert.Null(parsed);
    }

    [Fact]
    public void CreateAndUnlock_RoundTripsTheVaultKey()
    {
        var (material, vaultKey) = VaultCrypto.CreateVault(MasterPassword, FastParameters());

        var unlocked = VaultCrypto.Unlock(material, MasterPassword);

        Assert.NotNull(unlocked);
        Assert.Equal(vaultKey, unlocked);
    }

    [Fact]
    public void Unlock_WithWrongPassword_ReturnsNull()
    {
        var (material, _) = VaultCrypto.CreateVault(MasterPassword, FastParameters());

        Assert.Null(VaultCrypto.Unlock(material, "Tr0ub4dor&3"));
        Assert.Null(VaultCrypto.Unlock(material, string.Empty));
    }

    [Fact]
    public void Unlock_WithTamperedWrappedKey_ReturnsNull()
    {
        var (material, _) = VaultCrypto.CreateVault(MasterPassword, FastParameters());
        var tampered = (byte[])material.WrappedVaultKey.Clone();
        tampered[^1] ^= 0xFF;

        Assert.Null(VaultCrypto.Unlock(material with { WrappedVaultKey = tampered }, MasterPassword));
    }

    [Fact]
    public void EntryBlob_RoundTrips_AndNonceIsFreshPerEncryption()
    {
        var (_, vaultKey) = VaultCrypto.CreateVault(MasterPassword, FastParameters());
        var plaintext = "p@ssw0rd payload"u8.ToArray();

        var first = VaultCrypto.Encrypt(vaultKey, plaintext);
        var second = VaultCrypto.Encrypt(vaultKey, plaintext);

        Assert.NotEqual(first, second); // fresh random nonce per blob
        Assert.Equal(plaintext, VaultCrypto.Decrypt(vaultKey, first));
        Assert.Equal(plaintext, VaultCrypto.Decrypt(vaultKey, second));
    }

    [Fact]
    public void EntryBlob_Tampering_AlwaysFailsDecryption()
    {
        var (_, vaultKey) = VaultCrypto.CreateVault(MasterPassword, FastParameters());
        var blob = VaultCrypto.Encrypt(vaultKey, "sensitive"u8.ToArray());

        // Flip one bit in the nonce, in the ciphertext and in the tag:
        // every position is authenticated by GCM.
        foreach (var index in new[] { 0, 14, blob.Length - 1 })
        {
            var tampered = (byte[])blob.Clone();
            tampered[index] ^= 0x01;
            Assert.ThrowsAny<CryptographicException>(() => VaultCrypto.Decrypt(vaultKey, tampered));
        }

        Assert.ThrowsAny<CryptographicException>(() => VaultCrypto.Decrypt(vaultKey, blob[..8]));
    }

    [Fact]
    public void EntryBlob_WrongKey_FailsDecryption()
    {
        var (_, vaultKey) = VaultCrypto.CreateVault(MasterPassword, FastParameters());
        var (_, otherKey) = VaultCrypto.CreateVault(MasterPassword, FastParameters());
        var blob = VaultCrypto.Encrypt(vaultKey, "sensitive"u8.ToArray());

        Assert.ThrowsAny<CryptographicException>(() => VaultCrypto.Decrypt(otherKey, blob));
    }

    [Fact]
    public void ChangeMasterPassword_RewrapsWithoutTouchingEntries()
    {
        var (material, vaultKey) = VaultCrypto.CreateVault(MasterPassword, FastParameters());
        var entryBlob = VaultCrypto.Encrypt(vaultKey, "entry payload"u8.ToArray());

        var reWrapped = VaultCrypto.ChangeMasterPassword("brand new master password", vaultKey);

        // Old password no longer opens the vault, the new one does, and
        // the vault key (hence every entry blob) is unchanged.
        Assert.Null(VaultCrypto.Unlock(material with
        {
            KdfParameters = reWrapped.KdfParameters,
            WrappedVaultKey = reWrapped.WrappedVaultKey,
            VerificationBlob = reWrapped.VerificationBlob,
        }, MasterPassword));
        var unlocked = VaultCrypto.Unlock(reWrapped, "brand new master password");
        Assert.Equal(vaultKey, unlocked);
        Assert.Equal("entry payload", System.Text.Encoding.UTF8.GetString(
            VaultCrypto.Decrypt(unlocked!, entryBlob)));
    }

    [Fact]
    public void Throttle_DelayGrowsExponentiallyAndCaps()
    {
        Assert.Equal(TimeSpan.Zero, UnlockThrottle.DelayForFailures(0));
        Assert.Equal(TimeSpan.Zero, UnlockThrottle.DelayForFailures(UnlockThrottle.FreeAttempts));
        Assert.Equal(TimeSpan.FromSeconds(2), UnlockThrottle.DelayForFailures(4));
        Assert.Equal(TimeSpan.FromSeconds(4), UnlockThrottle.DelayForFailures(5));
        Assert.Equal(TimeSpan.FromSeconds(32), UnlockThrottle.DelayForFailures(8));
        Assert.Equal(UnlockThrottle.MaxDelay, UnlockThrottle.DelayForFailures(30));
    }

    [Fact]
    public void Throttle_SuccessResetsTheFailureCount()
    {
        var throttle = new UnlockThrottle();
        throttle.RecordFailure();
        throttle.RecordFailure();
        throttle.RecordFailure();
        throttle.RecordFailure();
        Assert.Equal(4, throttle.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromSeconds(2), throttle.CurrentDelay);

        throttle.RecordSuccess();
        Assert.Equal(0, throttle.ConsecutiveFailures);
        Assert.Equal(TimeSpan.Zero, throttle.CurrentDelay);
    }
}
