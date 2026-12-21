using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Remembered-unlock self-clear fix (plan §十二, reviews H1–H7):
/// the 1.0.25 device bug shape — custody enabled successfully,
/// then a platform unwrap failure at cold start was classified
/// permanent and custody self-cleared. H1: platform failures never
/// clear. H2: password entry self-heals. H3/H4: enable-time
/// round-trip self-test with StrongBox→TEE downgrade retry.
/// H5/H6: diagnostic log lines with a hard content red line.
/// The fake subclasses the production base, so classification,
/// self-test orchestration, state file and logging under test are
/// the shipped code.
/// </summary>
public sealed class RememberedUnlockHardeningTests
{
    private const string DiaryPassword = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class HardeningCustody : DiaryKeyCustodyServiceBase
    {
        private byte[] _wrapKey = RandomNumberGenerator.GetBytes(32);

        public HardeningCustody(string stateFilePath) : base(stateFilePath)
        {
        }

        /// <summary>Level the next wrap reports (StrongBox unless downgraded).</summary>
        public DiaryKeyCustodySecurityLevel WrapLevel { get; set; } =
            DiaryKeyCustodySecurityLevel.TrustedEnvironment;

        /// <summary>Unwrap fails while the current key is StrongBox (eSE tag-failure shape).</summary>
        public bool StrongBoxUnwrapBroken { get; set; }

        /// <summary>Unwrap always fails with this exception type name.</summary>
        public string? ForcedUnwrapExceptionTypeName { get; set; }

        /// <summary>Wrap reports transient failure (self-heal failure shape).</summary>
        public bool FailWrap { get; set; }

        /// <summary>Next N unwraps fail transiently, then unwrap normally.</summary>
        public int FailUnwrapTimes { get; set; }

        /// <summary>Next N state-file reads throw IOException, then read normally.</summary>
        public int FailStateReadTimes { get; set; }

        protected override Task<byte[]> ReadStateFileBytesAsync(
            CancellationToken cancellationToken)
        {
            if (FailStateReadTimes > 0)
            {
                FailStateReadTimes--;
                throw new IOException("fake transient state-read failure");
            }

            return base.ReadStateFileBytesAsync(cancellationToken);
        }

        public int WrapCount { get; private set; }

        public int DeleteKeyCount { get; private set; }

        private DiaryKeyCustodySecurityLevel _currentLevel =
            DiaryKeyCustodySecurityLevel.Unknown;

        public override bool IsSupported => true;

        protected override bool HasSecureLockScreen() => true;

        protected override Task<(DiaryKeyWrapOutcome, byte[]?, DiaryKeyCustodySecurityLevel, string?)>
            WrapKeyAsync(
                Guid bookId, int keyVersion, ReadOnlyMemory<byte> diaryKey,
                bool allowStrongBox, CancellationToken cancellationToken)
        {
            WrapCount++;
            if (FailWrap)
            {
                return Task.FromResult((
                    DiaryKeyWrapOutcome.TransientFailure,
                    (byte[]?)null,
                    DiaryKeyCustodySecurityLevel.Unknown,
                    (string?)"FakeWrapFailure"));
            }

            // Fresh platform key per wrap, like the real hooks.
            _wrapKey = RandomNumberGenerator.GetBytes(32);
            _currentLevel = allowStrongBox
                ? WrapLevel
                : DiaryKeyCustodySecurityLevel.TrustedEnvironment;
            var iv = RandomNumberGenerator.GetBytes(RememberedDiaryKeyFormat.IvSizeBytes);
            var ciphertext = new byte[diaryKey.Length];
            var tag = new byte[RememberedDiaryKeyFormat.TagSizeBytes];
            using var aes = new AesGcm(_wrapKey, RememberedDiaryKeyFormat.TagSizeBytes);
            aes.Encrypt(
                iv, diaryKey.Span, ciphertext, tag,
                RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion));
            var wrapped = new byte[RememberedDiaryKeyFormat.WrappedSizeBytes];
            wrapped[0] = RememberedDiaryKeyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertext.CopyTo(wrapped, 1 + iv.Length);
            tag.CopyTo(wrapped, 1 + iv.Length + ciphertext.Length);
            return Task.FromResult((DiaryKeyWrapOutcome.Wrapped, (byte[]?)wrapped, _currentLevel, (string?)null));
        }

        protected override Task<(DiaryKeyUnwrapOutcome, byte[]?, string?)> UnwrapKeyAsync(
            Guid bookId, int keyVersion, ReadOnlyMemory<byte> wrapped,
            CancellationToken cancellationToken)
        {
            if (FailUnwrapTimes > 0)
            {
                FailUnwrapTimes--;
                return Task.FromResult((
                    DiaryKeyUnwrapOutcome.PlatformFailure,
                    (byte[]?)null,
                    (string?)"FakeTransientUnwrap"));
            }

            if (ForcedUnwrapExceptionTypeName is { } forced)
            {
                return Task.FromResult((
                    DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null, (string?)forced));
            }

            if (StrongBoxUnwrapBroken
                && _currentLevel == DiaryKeyCustodySecurityLevel.StrongBox)
            {
                return Task.FromResult((
                    DiaryKeyUnwrapOutcome.PlatformFailure,
                    (byte[]?)null,
                    (string?)"Javax.Crypto.AEADBadTagException"));
            }

            var iv = wrapped.Slice(1, RememberedDiaryKeyFormat.IvSizeBytes);
            var ciphertext = wrapped.Slice(
                1 + RememberedDiaryKeyFormat.IvSizeBytes,
                RememberedDiaryKeyFormat.DiaryKeySizeBytes);
            var tag = wrapped.Slice(1 + RememberedDiaryKeyFormat.IvSizeBytes
                + RememberedDiaryKeyFormat.DiaryKeySizeBytes);
            var plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(_wrapKey, RememberedDiaryKeyFormat.TagSizeBytes);
                aes.Decrypt(
                    iv.Span, ciphertext.Span, tag.Span, plaintext,
                    RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion));
                return Task.FromResult((DiaryKeyUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return Task.FromResult((
                    DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null, (string?)ex.GetType().FullName));
            }
        }

        protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken)
        {
            DeleteKeyCount++;
            return Task.CompletedTask;
        }
    }

    private sealed record Fixture(
        string StateFilePath,
        SqliteDiaryRepository Repository,
        HardeningCustody Custody,
        DiaryEncryptionSession Session,
        Guid BookId,
        List<string> Log);

    private static async Task<Fixture> CreateFixtureAsync(bool setupAndEnable = true)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var repository = new SqliteDiaryRepository(
            new StorageOptions(Path.Combine(directory, "diary.db")));
        var stateFile = Path.Combine(directory, "custody.bin");
        var custody = new HardeningCustody(stateFile);
        var log = new List<string>();
        custody.DiagnosticSink = log.Add;
        var session = new DiaryEncryptionSession(
            repository,
            custody,
            async cancellationToken =>
                (await repository.GetDefaultBookAsync(cancellationToken)).Id)
        {
            RememberedDiagnosticSink = log.Add,
        };
        repository.EncryptionSession = session;
        await session.InitializeAsync();
        var book = await repository.GetDefaultBookAsync();
        var fixture = new Fixture(stateFile, repository, custody, session, book.Id, log);
        if (setupAndEnable)
        {
            await session.SetupAsync(DiaryPassword, FastParameters());
            Assert.Equal(
                EnableRememberedUnlockResult.Enabled,
                await session.EnableRememberedUnlockAsync(DiaryPassword));
        }

        return fixture;
    }

    private static DiaryEncryptionSession FreshSession(Fixture fixture)
    {
        var session = new DiaryEncryptionSession(
            fixture.Repository,
            fixture.Custody,
            async cancellationToken =>
                (await fixture.Repository.GetDefaultBookAsync(cancellationToken)).Id)
        {
            RememberedDiagnosticSink = fixture.Log.Add,
        };
        return session;
    }

    // ---- H1: the three hardened classes retain custody -----------

    [Theory]
    [InlineData("Android.Security.Keystore.KeyPermanentlyInvalidatedException")]
    [InlineData("Javax.Crypto.AEADBadTagException")]
    [InlineData("KeyAliasMissing")]
    public async Task PlatformFailure_RetainsCustodyAndSwitch_NoExpiryNotice(
        string exceptionTypeName)
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.ForcedUnwrapExceptionTypeName = exceptionTypeName;
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        fixture.Log.Clear(); // setup-phase orphan clears are not this attempt's

        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.False(fresh.IsUnlocked);
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.True((await fresh.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.False(fresh.RememberedUnlockInvalidatedNoticePending);
        Assert.True(fresh.RememberedUnlockTemporarilyUnavailable);
        Assert.Contains(
            fixture.Log,
            line => line.Contains("retrieve result=TransientFailure")
                && line.Contains(exceptionTypeName));
        Assert.DoesNotContain(fixture.Log, line => line.Contains("clear reason="));
    }

    [Fact]
    public async Task SelfHeal_PasswordUnlockRebuilds_NextColdStartEnters()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.ForcedUnwrapExceptionTypeName =
            "Android.Security.Keystore.KeyPermanentlyInvalidatedException";
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.TryColdStartRememberedUnlockAsync());

        fixture.Custody.ForcedUnwrapExceptionTypeName = null;
        var wraps = fixture.Custody.WrapCount;
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.True(fixture.Custody.WrapCount > wraps);
        Assert.False(fresh.RememberedUnlockTemporarilyUnavailable);
        Assert.Contains(fixture.Log, line => line.Contains("self-heal triggered"));
        Assert.Contains(fixture.Log, line => line.Contains("self-heal result=Stored"));

        var next = FreshSession(fixture);
        await next.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await next.TryColdStartRememberedUnlockAsync());
        Assert.True(next.IsUnlocked);
    }

    [Fact]
    public async Task SelfHealFailure_SwitchHonestlyOff()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.ForcedUnwrapExceptionTypeName = "KeyAliasMissing";
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.TryColdStartRememberedUnlockAsync());

        fixture.Custody.ForcedUnwrapExceptionTypeName = null;
        fixture.Custody.FailWrap = true;
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.False((await fresh.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.Contains(
            fixture.Log, line => line.Contains("clear reason=SelfHealRebuild"));
    }

    [Fact]
    public async Task ManualSuspension_PasswordUnlockDoesNotSelfHeal()
    {
        var fixture = await CreateFixtureAsync();
        Assert.True(await fixture.Session.SuspendRememberedUnlockAsync());
        fixture.Session.Lock();

        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Suspended,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.False(fresh.RememberedUnlockTemporarilyUnavailable);

        var wraps = fixture.Custody.WrapCount;
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.Equal(wraps, fixture.Custody.WrapCount); // no rebuild behind the manual lock
        Assert.DoesNotContain(fixture.Log, line => line.Contains("self-heal triggered"));
    }

    // ---- Transient retry: occasional cold-start failure classes ----
    // Windows report 2026-12-20: remembered unlock occasionally
    // bounced to the password page ("记住解锁暂时不可用") despite
    // a healthy wrapped key. The classes that could do that
    // without touching custody — book-id resolution reading a
    // momentarily locked database, state-file IO, platform
    // unwrap/key-file IO — now retry briefly before giving up,
    // and a final failure always leaves a log line plus a
    // self-heal mark instead of a silent branch.

    private static DiaryEncryptionSession SessionWithBookIdProvider(
        Fixture fixture,
        Func<CancellationToken, Task<Guid>> provider) =>
        new(fixture.Repository, fixture.Custody, provider)
        {
            RememberedDiagnosticSink = fixture.Log.Add,
        };

    [Fact]
    public async Task BookIdResolve_TransientFailures_Retried_ColdStartEnters()
    {
        var fixture = await CreateFixtureAsync();
        var calls = 0;
        var fresh = SessionWithBookIdProvider(fixture, cancellationToken =>
        {
            calls++;
            return calls < 3
                ? Task.FromException<Guid>(new IOException("database busy"))
                : Task.FromResult(fixture.BookId);
        });
        await fresh.InitializeAsync();
        fixture.Log.Clear();

        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.True(fresh.IsUnlocked);
        Assert.Equal(3, calls);
        Assert.Contains(
            fixture.Log,
            line => line.Contains("book-id resolve attempt=1")
                && line.Contains("System.IO.IOException"));
        Assert.Contains(
            fixture.Log, line => line.Contains("book-id resolve attempt=2"));
    }

    [Fact]
    public async Task BookIdResolve_KeepsFailing_TransientLogged_SelfHealOnPasswordEntry()
    {
        var fixture = await CreateFixtureAsync();
        var failing = true;
        var fresh = SessionWithBookIdProvider(fixture, cancellationToken =>
            failing
                ? Task.FromException<Guid>(new IOException("database busy"))
                : Task.FromResult(fixture.BookId));
        await fresh.InitializeAsync();
        fixture.Log.Clear();

        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.False(fresh.IsUnlocked);
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.True(fresh.RememberedUnlockTemporarilyUnavailable);
        Assert.Contains(
            fixture.Log,
            line => line.Contains("retrieve result=TransientFailure")
                && line.Contains("BookIdUnavailable"));
        Assert.DoesNotContain(fixture.Log, line => line.Contains("clear reason="));

        // The database frees up; the password entry self-heals
        // custody instead of leaving the next cold start to hit
        // the same branch.
        failing = false;
        var wraps = fixture.Custody.WrapCount;
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.True(fixture.Custody.WrapCount > wraps);
        Assert.Contains(fixture.Log, line => line.Contains("self-heal result=Stored"));
    }

    [Fact]
    public async Task StateFileIo_TransientFailures_Retried_ColdStartEnters()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.FailStateReadTimes = 2;
        var fresh = FreshSession(fixture);
        fixture.Log.Clear();

        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.True(fresh.IsUnlocked);
        Assert.Contains(
            fixture.Log,
            line => line.Contains("state-read kind=IoFailure attempt=1"));
        Assert.Contains(
            fixture.Log,
            line => line.Contains("state-read kind=IoFailure attempt=2"));
    }

    [Fact]
    public async Task StateFileIo_KeepsFailing_TransientRetained_SelfHealOnPasswordEntry()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.FailStateReadTimes = int.MaxValue;
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        fixture.Log.Clear();

        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.True(fresh.RememberedUnlockTemporarilyUnavailable);
        Assert.DoesNotContain(fixture.Log, line => line.Contains("clear reason="));

        fixture.Custody.FailStateReadTimes = 0;
        var wraps = fixture.Custody.WrapCount;
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.True(fixture.Custody.WrapCount > wraps);
        Assert.Contains(fixture.Log, line => line.Contains("self-heal result=Stored"));
    }

    [Fact]
    public async Task Unwrap_TransientFailures_Retried_ColdStartEnters()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.FailUnwrapTimes = 2;
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        fixture.Log.Clear();

        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.True(fresh.IsUnlocked);
        Assert.Contains(
            fixture.Log, line => line.Contains("retrieve retry attempt=1"));
        Assert.Contains(
            fixture.Log, line => line.Contains("retrieve retry attempt=2"));
        Assert.Contains(
            fixture.Log, line => line.Contains("retrieve result=Retrieved"));
    }

    // ---- H1: locally provable evidence still clears ----------------

    [Fact]
    public async Task CorruptStateFile_StillClears_WithReasonLogged()
    {
        var fixture = await CreateFixtureAsync();
        await File.WriteAllBytesAsync(fixture.StateFilePath, [9, 9, 9]);
        var result = await fixture.Custody.TryRetrieveAsync(fixture.BookId, keyVersion: 1);
        Assert.Equal(
            DiaryKeyCustodyRetrieveOutcome.PermanentlyInvalidated, result.Outcome);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.Contains(
            fixture.Log, line => line.Contains("clear reason=CorruptState"));
    }

    // ---- H3/H4: round-trip self-test + StrongBox downgrade ---------

    [Fact]
    public async Task Enable_StrongBoxSelfTestFails_DowngradesToTee_StoredWithHonestLevel()
    {
        var fixture = await CreateFixtureAsync(setupAndEnable: false);
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        fixture.Custody.WrapLevel = DiaryKeyCustodySecurityLevel.StrongBox;
        fixture.Custody.StrongBoxUnwrapBroken = true;

        Assert.Equal(
            EnableRememberedUnlockResult.Enabled,
            await fixture.Session.EnableRememberedUnlockAsync(DiaryPassword));
        var state = await fixture.Session.GetRememberedUnlockStateAsync();
        Assert.True(state.IsEnabled);
        Assert.Equal(DiaryKeyCustodySecurityLevel.TrustedEnvironment, state.SecurityLevel);
        Assert.Contains(
            fixture.Log,
            line => line.Contains("store result=Stored")
                && line.Contains("level=TrustedEnvironment"));

        fixture.Session.Lock();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fixture.Session.UnlockRememberedAsync());
    }

    [Fact]
    public async Task Enable_SelfTestFailsAtBothLevels_SwitchStaysOff()
    {
        var fixture = await CreateFixtureAsync(setupAndEnable: false);
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        fixture.Custody.WrapLevel = DiaryKeyCustodySecurityLevel.StrongBox;
        fixture.Custody.ForcedUnwrapExceptionTypeName =
            "Javax.Crypto.AEADBadTagException";

        Assert.Equal(
            EnableRememberedUnlockResult.TransientFailure,
            await fixture.Session.EnableRememberedUnlockAsync(DiaryPassword));
        Assert.False((await fixture.Session.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.Contains(
            fixture.Log, line => line.Contains("clear reason=StoreFailureCleanup"));
    }

    // ---- H5/H6: diagnostic log content red line --------------------

    [Fact]
    public async Task DiagnosticLog_CarriesClassifications_NeverSensitiveMaterial()
    {
        var fixture = await CreateFixtureAsync();
        var stateBytes = await File.ReadAllBytesAsync(fixture.StateFilePath);
        var wrappedHex = Convert.ToHexString(stateBytes.AsSpan(8));
        var wrappedBase64 = Convert.ToBase64String(stateBytes.AsSpan(8));

        fixture.Custody.ForcedUnwrapExceptionTypeName =
            "Android.Security.Keystore.KeyPermanentlyInvalidatedException";
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        await fresh.TryColdStartRememberedUnlockAsync();
        fixture.Custody.ForcedUnwrapExceptionTypeName = null;
        await fresh.UnlockAsync(DiaryPassword); // self-heal
        await fresh.DisableRememberedUnlockAsync();

        Assert.Contains(fixture.Log, line => line.Contains("store result=Stored"));
        Assert.Contains(fixture.Log, line => line.Contains("state-read kind="));
        Assert.Contains(
            fixture.Log, line => line.Contains("retrieve result=TransientFailure"));
        Assert.Contains(
            fixture.Log, line => line.Contains("clear reason=SwitchDisabled"));
        foreach (var line in fixture.Log)
        {
            Assert.DoesNotContain(wrappedHex, line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(wrappedBase64, line);
            Assert.DoesNotContain(fixture.BookId.ToString(), line);
            Assert.DoesNotContain(DiaryPassword, line);
        }
    }

    // ---- Production DI topology: sinks wired -----------------------

    [Fact]
    public void ProductionDi_DiagnosticSinksWired()
    {
        LocalizationTestHost.ReleaseUiObservers();
        using var provider = AppBootstrapper.BuildServiceProvider();
        Assert.NotNull(
            provider.GetRequiredService<IDiaryKeyCustodyService>().DiagnosticSink);
        Assert.NotNull(
            provider.GetRequiredService<IDiaryEncryptionSession>()
                .RememberedDiagnosticSink);
        Assert.Same(
            provider.GetRequiredService<IDiaryEncryptionSession>(),
            provider.GetRequiredService<IDiaryEncryptionSession>());
    }
}
