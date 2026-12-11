using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Phase 3 B1 (plan §八 B1): DiaryCrypto envelope + AAD, DiaryKeyMaterial
/// create / unwrap / re-wrap / verification, KDF parameter upgrade,
/// KDF calibration (median, tiers, floor triple), and the frozen
/// DiaryEncryptionMeta definition. Pure logic + unit tests only: no UI,
/// no repository, no migration runs here.
///
/// Most tests use reduced KDF cost (8 MiB / 1 / 1) so the suite stays
/// fast; the production tiers are asserted as constants and exercised
/// only through the byte-pinned fork vectors in
/// <see cref="Argon2idForkCompatibilityTests"/>.
/// </summary>
public sealed class DiaryEncryptionTests
{
    private const string DiaryPassword = "correct horse battery staple";

    private static readonly Guid EntryId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherEntryId = Guid.Parse("66666666-7777-8888-9999-AAAAAAAAAAAA");

    private static VaultKdfParameters FastParameters()
    {
        return new VaultKdfParameters(
            MemorySizeKiB: 8192,
            Iterations: 1,
            DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]);
    }

    private static string TamperEnvelope(string envelopeBase64, int byteIndex)
    {
        var bytes = Convert.FromBase64String(envelopeBase64);
        bytes[byteIndex] ^= 0x01;
        return Convert.ToBase64String(bytes);
    }

    // --- DiaryCrypto: envelope + round-trip ---------------------------

    [Fact]
    public void EncryptDecrypt_RoundTrips_PlaintextAndEmpty()
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var plaintext = Encoding.UTF8.GetBytes("# 今天\n中文日记 with *markdown* and emoji 📝");

        var envelope = DiaryCrypto.Encrypt(diaryKey, EntryId, plaintext);
        var emptyEnvelope = DiaryCrypto.Encrypt(diaryKey, EntryId, ReadOnlySpan<byte>.Empty);

        Assert.Equal(plaintext, DiaryCrypto.Decrypt(diaryKey, EntryId, envelope));
        Assert.Empty(DiaryCrypto.Decrypt(diaryKey, EntryId, emptyEnvelope));
    }

    [Fact]
    public void Envelope_LayoutMatchesFrozenFormat()
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var plaintext = "hello"u8.ToArray();

        var envelope = DiaryCrypto.Encrypt(diaryKey, EntryId, plaintext);
        var bytes = Convert.FromBase64String(envelope);
        var decoded = DiaryCrypto.DecodeEnvelope(bytes);

        Assert.Equal(0x01, bytes[0]); // version byte
        Assert.Equal(DiaryCrypto.KeyVersion, decoded.KeyVersion);
        Assert.Equal(12, decoded.Nonce.Length);
        Assert.Equal(16, decoded.Tag.Length);
        Assert.Equal(plaintext.Length, decoded.Ciphertext.Length);
        Assert.NotEqual(plaintext, decoded.Ciphertext); // ciphertext is not plaintext
        Assert.Equal(plaintext, DiaryCrypto.Decrypt(diaryKey, EntryId, envelope));
        Assert.Equal(1 + 4 + 12 + plaintext.Length + 16, bytes.Length);
        // Key version is uint32 little-endian at bytes 1..4.
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00 }, bytes.AsSpan(1, 4).ToArray());
    }

    [Fact]
    public void Encrypt_UsesFreshNoncePerEncryption()
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var plaintext = "same text"u8.ToArray();

        var first = DiaryCrypto.Encrypt(diaryKey, EntryId, plaintext);
        var second = DiaryCrypto.Encrypt(diaryKey, EntryId, plaintext);

        Assert.NotEqual(first, second);
        Assert.Equal(plaintext, DiaryCrypto.Decrypt(diaryKey, EntryId, first));
        Assert.Equal(plaintext, DiaryCrypto.Decrypt(diaryKey, EntryId, second));
    }

    [Theory]
    [InlineData(0)]  // version byte
    [InlineData(1)]  // key-version bytes
    [InlineData(5)]  // nonce
    [InlineData(17)] // ciphertext (plaintext "hello" starts at offset 17)
    [InlineData(22)] // tag (last byte of a 5-byte-plaintext envelope)
    public void Decrypt_TamperedEnvelope_Throws(int byteIndex)
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var envelope = DiaryCrypto.Encrypt(diaryKey, EntryId, "hello"u8.ToArray());

        Assert.ThrowsAny<CryptographicException>(
            () => DiaryCrypto.Decrypt(diaryKey, EntryId, TamperEnvelope(envelope, byteIndex)));
    }

    [Fact]
    public void Decrypt_TruncatedOrInvalidEnvelope_Throws()
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var envelope = DiaryCrypto.Encrypt(diaryKey, EntryId, "hello"u8.ToArray());

        Assert.ThrowsAny<CryptographicException>(
            () => DiaryCrypto.Decrypt(diaryKey, EntryId, envelope[..12]));
        Assert.ThrowsAny<CryptographicException>(
            () => DiaryCrypto.Decrypt(diaryKey, EntryId, "not-base64!"));
        Assert.ThrowsAny<CryptographicException>(
            () => DiaryCrypto.Decrypt(diaryKey, EntryId, Convert.ToBase64String(new byte[10])));
    }

    [Fact]
    public void Decrypt_UnknownKeyVersion_Throws()
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var plaintext = "hello"u8.ToArray();
        var envelopeBytes = Convert.FromBase64String(DiaryCrypto.Encrypt(diaryKey, EntryId, plaintext));
        // Re-encode the same ciphertext under key version 2.
        var decoded = DiaryCrypto.DecodeEnvelope(envelopeBytes);
        var rekeyed = Convert.ToBase64String(DiaryCrypto.EncodeEnvelope(
            keyVersion: 2, decoded.Nonce, decoded.Ciphertext, decoded.Tag));

        Assert.ThrowsAny<CryptographicException>(
            () => DiaryCrypto.Decrypt(diaryKey, EntryId, rekeyed));
    }

    [Fact]
    public void Decrypt_WrongEntryId_AadMismatch_Throws()
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var envelope = DiaryCrypto.Encrypt(diaryKey, EntryId, "secret"u8.ToArray());

        // The ciphertext moved to another entry must not read out.
        Assert.ThrowsAny<CryptographicException>(
            () => DiaryCrypto.Decrypt(diaryKey, OtherEntryId, envelope));
    }

    [Fact]
    public void Decrypt_WrongDiaryKey_Throws()
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var (_, otherKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var envelope = DiaryCrypto.Encrypt(diaryKey, EntryId, "secret"u8.ToArray());

        Assert.ThrowsAny<CryptographicException>(
            () => DiaryCrypto.Decrypt(otherKey, EntryId, envelope));
    }

    [Fact]
    public void AdditionalData_IsGuidStandardStringUtf8()
    {
        Assert.Equal(
            Encoding.UTF8.GetBytes("11111111-2222-3333-4444-555555555555"),
            DiaryCrypto.AdditionalDataForEntry(EntryId));
    }

    [Fact]
    public void DeriveContentKey_IsDeterministic32Bytes_AndDomainSeparated()
    {
        var (_, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var (_, otherKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());

        var first = DiaryCrypto.DeriveContentKey(diaryKey);
        var second = DiaryCrypto.DeriveContentKey(diaryKey);

        Assert.Equal(32, first.Length);
        Assert.Equal(first, second);
        Assert.NotEqual(diaryKey, first);
        Assert.NotEqual(first, DiaryCrypto.DeriveContentKey(otherKey));
        Assert.Equal("shiguang/diary-entry/v1", DiaryCrypto.ContentKeyDomain);
        // The sync namespace is reserved only: it exists as a name and
        // differs from the entry domain, and nothing in this batch
        // derives from it.
        Assert.Equal("shiguang/diary-sync/v1", DiaryCrypto.ReservedSyncDomain);
        Assert.NotEqual(DiaryCrypto.ContentKeyDomain, DiaryCrypto.ReservedSyncDomain);
    }

    [Fact]
    public void Encrypt_RejectsNon32ByteDiaryKey()
    {
        Assert.Throws<ArgumentException>(
            () => DiaryCrypto.Encrypt(new byte[16], EntryId, "x"u8.ToArray()));
        Assert.Throws<ArgumentException>(() => DiaryCrypto.DeriveContentKey(new byte[16]));
    }

    // --- DiaryKeyMaterial: create / unwrap / re-wrap / verify --------

    [Fact]
    public void CreateAndUnlock_RoundTripsTheDiaryKey()
    {
        var (material, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());

        var unlocked = DiaryKeyMaterial.Unlock(material, DiaryPassword);

        Assert.NotNull(unlocked);
        Assert.Equal(diaryKey, unlocked);
    }

    [Fact]
    public void Unlock_WithWrongOrEmptyPassword_ReturnsNull()
    {
        var (material, _) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());

        Assert.Null(DiaryKeyMaterial.Unlock(material, "Tr0ub4dor&3"));
        Assert.Null(DiaryKeyMaterial.Unlock(material, string.Empty));
    }

    [Fact]
    public void Unlock_WithTamperedMaterial_ReturnsNull()
    {
        var (material, _) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var tamperedWrapped = (byte[])material.WrappedDiaryKey.Clone();
        tamperedWrapped[^1] ^= 0xFF;
        var tamperedVerification = (byte[])material.VerificationBlob.Clone();
        tamperedVerification[^1] ^= 0xFF;

        Assert.Null(DiaryKeyMaterial.Unlock(
            material with { WrappedDiaryKey = tamperedWrapped }, DiaryPassword));
        Assert.Null(DiaryKeyMaterial.Unlock(
            material with { VerificationBlob = tamperedVerification }, DiaryPassword));
    }

    [Fact]
    public void VerificationPlaintext_DiffersFromVault()
    {
        // Plan §三.3 / M5: the diary verification plaintext must not
        // reuse the vault's.
        Assert.Equal("Shiguang diary verification v1", Encoding.UTF8.GetString(
            DiaryKeyMaterial.VerificationPlaintext));
        Assert.NotEqual(
            Encoding.UTF8.GetBytes("Shiguang vault verification v1"),
            DiaryKeyMaterial.VerificationPlaintext);
    }

    [Fact]
    public void VerifyVerificationBlob_AcceptsOnlyMatchingKeyAndBlob()
    {
        var (material, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var (_, otherKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());

        Assert.True(DiaryKeyMaterial.VerifyVerificationBlob(diaryKey, material.VerificationBlob));
        Assert.False(DiaryKeyMaterial.VerifyVerificationBlob(otherKey, material.VerificationBlob));
        var tampered = (byte[])material.VerificationBlob.Clone();
        tampered[0] ^= 0x01;
        Assert.False(DiaryKeyMaterial.VerifyVerificationBlob(diaryKey, tampered));
    }

    [Fact]
    public void ChangePassword_RewrapsWithoutTouchingEntries_AndKeyVersionStaysOne()
    {
        var (material, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var envelope = DiaryCrypto.Encrypt(diaryKey, EntryId, "entry payload"u8.ToArray());
        var meta = DiaryEncryptionMetaRecord.FromMaterial(material, DateTimeOffset.UtcNow);

        var reWrapped = DiaryKeyMaterial.ChangePassword("brand new diary password", diaryKey);
        var newMeta = meta.WithRewrappedMaterial(reWrapped, DateTimeOffset.UtcNow.AddSeconds(1));

        // Old password no longer opens it, the new one does, and the
        // Diary Key (hence every entry envelope) is unchanged.
        Assert.Null(DiaryKeyMaterial.Unlock(reWrapped, DiaryPassword));
        var unlocked = DiaryKeyMaterial.Unlock(reWrapped, "brand new diary password");
        Assert.Equal(diaryKey, unlocked);
        Assert.Equal("entry payload", Encoding.UTF8.GetString(
            DiaryCrypto.Decrypt(unlocked!, EntryId, envelope)));

        // KeyVersion is the Diary Key generation: re-wrapping the same
        // key never moves it (plan §七 / M6).
        Assert.Equal(1, meta.KeyVersion);
        Assert.Equal(1, newMeta.KeyVersion);
        Assert.Equal(DiaryEncryptionMetaRecord.CurrentKeyVersion, newMeta.KeyVersion);
        // The KDF parameters do move (fresh salt for the new KEK).
        Assert.NotEqual(meta.KdfParameters, newMeta.KdfParameters);
        Assert.True(newMeta.UpdatedAt > meta.UpdatedAt);
    }

    [Fact]
    public void Unlock_TimingSink_ReceivesExactlyOneElapsedPerUnlock()
    {
        var (material, _) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var samples = new List<TimeSpan>();

        DiaryKeyMaterial.Unlock(material, DiaryPassword, samples.Add);
        DiaryKeyMaterial.Unlock(material, "wrong password", samples.Add);

        // The sink fires even for a wrong password: the derivation ran.
        Assert.Equal(2, samples.Count);
        Assert.All(samples, sample => Assert.True(sample >= TimeSpan.Zero));
    }

    // --- KDF parameter upgrade ----------------------------------------

    [Fact]
    public void KdfParameters_Upgrade_RewrapsUnderNewParameters_OldMaterialStillReads()
    {
        var salt = new byte[VaultKdfParameters.SaltSizeBytes];
        var oldParameters = new VaultKdfParameters(32768, 3, 1, salt);
        var (oldMaterial, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, oldParameters);
        var envelope = DiaryCrypto.Encrypt(diaryKey, EntryId, "entry payload"u8.ToArray());

        var newParameters = new VaultKdfParameters(65536, 3, 4, salt);
        var upgraded = DiaryKeyMaterial.ChangePassword(DiaryPassword, newParameters, diaryKey);

        // The upgraded material opens with the same password under the
        // new parameters; the old material still opens too (old
        // ciphertext stays readable until it is replaced).
        Assert.Equal(diaryKey, DiaryKeyMaterial.Unlock(upgraded, DiaryPassword));
        Assert.Equal(diaryKey, DiaryKeyMaterial.Unlock(oldMaterial, DiaryPassword));
        Assert.StartsWith("argon2id:v1:65536:3:4:", upgraded.KdfParameters.Serialize());
        Assert.StartsWith("argon2id:v1:32768:3:1:", oldMaterial.KdfParameters.Serialize());
        Assert.Equal("entry payload", Encoding.UTF8.GetString(
            DiaryCrypto.Decrypt(diaryKey, EntryId, envelope)));
    }

    // --- DiaryEncryptionMetaRecord ------------------------------------

    [Fact]
    public void MetaRecord_FromMaterial_RoundTrips_AndRejectsMalformedKdf()
    {
        var (material, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        var now = DateTimeOffset.UtcNow;
        var meta = DiaryEncryptionMetaRecord.FromMaterial(material, now);

        Assert.Equal(DiaryEncryptionMetaRecord.CurrentFormatVersion, meta.FormatVersion);
        Assert.Equal(1, meta.KeyVersion);
        Assert.Equal(now, meta.CreatedAt);
        Assert.Equal(now, meta.UpdatedAt);

        var restored = meta.ToMaterial();
        Assert.NotNull(restored);
        Assert.Equal(diaryKey, DiaryKeyMaterial.Unlock(restored!, DiaryPassword));

        Assert.Null((meta with { KdfParameters = "argon2id:v1:broken" }).ToMaterial());
    }

    [Fact]
    public void MetaRecord_CreateTableSql_MatchesFrozenDefinition()
    {
        var sql = DiaryEncryptionMetaRecord.CreateTableSql;

        Assert.Contains("CREATE TABLE IF NOT EXISTS DiaryEncryptionMeta", sql);
        Assert.Contains("Id INTEGER PRIMARY KEY CHECK(Id=1)", sql);
        Assert.Contains("FormatVersion INTEGER NOT NULL DEFAULT 1", sql);
        Assert.Contains("KeyVersion INTEGER NOT NULL DEFAULT 1", sql);
        Assert.Contains("KdfParameters TEXT NOT NULL", sql);
        Assert.Contains("WrappedDiaryKey BLOB NOT NULL", sql);
        Assert.Contains("VerificationBlob BLOB NOT NULL", sql);
        Assert.Contains("CreatedAt TEXT NOT NULL", sql);
        Assert.Contains("UpdatedAt TEXT NOT NULL", sql);
    }

    // --- KDF calibration ----------------------------------------------

    [Fact]
    public void Calibration_Median_OddAndEven()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(150), DiaryKdfCalibration.Median(
            new[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(200) }));
        Assert.Equal(TimeSpan.FromMilliseconds(150), DiaryKdfCalibration.Median(
            new[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200) }));
        Assert.Throws<ArgumentException>(() => DiaryKdfCalibration.Median(Array.Empty<TimeSpan>()));
    }

    [Theory]
    [InlineData(1500, 65536, 3, 4, DiaryKdfCalibrationDecision.KeepCurrent)]
    [InlineData(2000, 65536, 3, 4, DiaryKdfCalibrationDecision.KeepCurrent)]
    [InlineData(2001, 65536, 3, 4, DiaryKdfCalibrationDecision.ProposeIntermediate)]
    [InlineData(2500, 65536, 3, 2, DiaryKdfCalibrationDecision.ProposeFloor)]
    [InlineData(2500, 32768, 3, 1, DiaryKdfCalibrationDecision.NeedsArchitectureReview)]
    [InlineData(2500, 65536, 3, 3, DiaryKdfCalibrationDecision.NeedsArchitectureReview)]
    public void Calibration_Evaluate_FollowsStepDownLadder(
        int medianMs, int memoryKiB, int iterations, int parallelism,
        DiaryKdfCalibrationDecision expected)
    {
        var current = new VaultKdfParameters(
            memoryKiB, iterations, parallelism, new byte[VaultKdfParameters.SaltSizeBytes]);

        var decision = DiaryKdfCalibration.Evaluate(TimeSpan.FromMilliseconds(medianMs), current);

        Assert.Equal(expected, decision);
        Assert.Equal(
            expected != DiaryKdfCalibrationDecision.KeepCurrent,
            DiaryKdfCalibration.RequiresArchitectureApproval(decision));
    }

    [Fact]
    public void Calibration_ApprovedTiers_RejectSplitFloorCombinations()
    {
        var salt = new byte[VaultKdfParameters.SaltSizeBytes];
        Assert.True(DiaryKdfCalibration.IsApprovedTier(new VaultKdfParameters(65536, 3, 4, salt)));
        Assert.True(DiaryKdfCalibration.IsApprovedTier(new VaultKdfParameters(65536, 3, 2, salt)));
        Assert.True(DiaryKdfCalibration.IsApprovedTier(new VaultKdfParameters(32768, 3, 1, salt)));

        // The floor is a whole triple: splitting it (lower iterations,
        // lower memory, or mixing in an intermediate parallelism) is
        // not an approved tier (M16 下限裁决).
        Assert.False(DiaryKdfCalibration.IsApprovedTier(new VaultKdfParameters(32768, 2, 1, salt)));
        Assert.False(DiaryKdfCalibration.IsApprovedTier(new VaultKdfParameters(16384, 3, 1, salt)));
        Assert.False(DiaryKdfCalibration.IsApprovedTier(new VaultKdfParameters(32768, 3, 2, salt)));
        Assert.False(DiaryKdfCalibration.IsApprovedTier(new VaultKdfParameters(65536, 3, 3, salt)));
    }

    [Fact]
    public void Calibration_IsBelowFloor_CatchesAnyDimensionBelowFloor()
    {
        var salt = new byte[VaultKdfParameters.SaltSizeBytes];
        Assert.True(DiaryKdfCalibration.IsBelowFloor(new VaultKdfParameters(16384, 3, 1, salt)));
        Assert.True(DiaryKdfCalibration.IsBelowFloor(new VaultKdfParameters(32768, 2, 1, salt)));
        Assert.False(DiaryKdfCalibration.IsBelowFloor(new VaultKdfParameters(32768, 3, 1, salt)));
        Assert.False(DiaryKdfCalibration.IsBelowFloor(new VaultKdfParameters(65536, 3, 4, salt)));
    }

    [Fact]
    public void UnlockDurationStatistics_MedianNeedsFiveSamples()
    {
        var statistics = new UnlockDurationStatistics();

        Assert.False(statistics.IsReady);
        Assert.Null(statistics.Median);
        for (var i = 0; i < 4; i++)
        {
            statistics.AddSample(TimeSpan.FromMilliseconds(100 + i * 10));
        }

        Assert.Equal(4, statistics.SampleCount);
        Assert.False(statistics.IsReady);
        Assert.Null(statistics.Median);

        statistics.AddSample(TimeSpan.FromMilliseconds(140));

        Assert.True(statistics.IsReady);
        Assert.Equal(TimeSpan.FromMilliseconds(120), statistics.Median);
    }
}
