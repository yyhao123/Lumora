using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Remembered-unlock fix round 2 (device 1.0.26 feedback): enabling
/// failed deterministically with custody self-test
/// <c>exception=KeyAliasMissing</c> on both StrongBox and TEE while
/// the password had verified — the user read the shared failure
/// copy as "my password is wrong" and asked for an eye toggle.
/// Root cause: the Android unwrap path cast
/// <c>KeyStore.GetKey(...)</c> (declared to return <c>IKey</c>) with
/// <c>as ISecretKey</c>; the hidden runtime class has no managed
/// peer implementing <c>ISecretKey</c>, so the cast yielded null
/// and a healthy alias reported missing. The sandbox has no
/// Keystore, so the alias lifecycle is pinned by a source-shape
/// test over the Android implementation (single alias constant at
/// generation / lookup / deletion, no ISecretKey cast on the
/// lookup path), and the copy distinction, eye toggles and switch
/// snap-back are pinned on the real view-model and view.
/// </summary>
public sealed class RememberedUnlockFix2Tests
{
    private const string DiaryPassword = "correct horse battery staple";
    private const string WrongPassword = "wrong horse battery staple";

    private static readonly HeadlessUnitTestSession HostedSession =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    // ---- Fake custody over the production base ---------------------

    private sealed class FakeCustody : DiaryKeyCustodyServiceBase
    {
        private readonly byte[] _wrapKey = RandomNumberGenerator.GetBytes(32);

        public FakeCustody(string stateFilePath) : base(stateFilePath)
        {
        }

        public bool FailWrap { get; set; }

        public override bool IsSupported => true;

        protected override bool HasSecureLockScreen() => true;

        protected override Task<(DiaryKeyWrapOutcome, byte[]?, DiaryKeyCustodySecurityLevel, string?)>
            WrapKeyAsync(
                Guid bookId, int keyVersion, ReadOnlyMemory<byte> diaryKey,
                bool allowStrongBox, CancellationToken cancellationToken)
        {
            if (FailWrap)
            {
                return Task.FromResult((
                    DiaryKeyWrapOutcome.TransientFailure,
                    (byte[]?)null,
                    DiaryKeyCustodySecurityLevel.Unknown,
                    (string?)"FakeWrapFailure"));
            }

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
            return Task.FromResult((
                DiaryKeyWrapOutcome.Wrapped,
                (byte[]?)wrapped,
                DiaryKeyCustodySecurityLevel.TrustedEnvironment,
                (string?)null));
        }

        protected override Task<(DiaryKeyUnwrapOutcome, byte[]?, string?)> UnwrapKeyAsync(
            Guid bookId, int keyVersion, ReadOnlyMemory<byte> wrapped,
            CancellationToken cancellationToken)
        {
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
                return Task.FromResult(
                    (DiaryKeyUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return Task.FromResult(
                    (DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null,
                        (string?)ex.GetType().FullName));
            }
        }

        protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed record Fixture(
        FakeCustody Custody,
        DiaryEncryptionSession Session,
        DiaryEncryptionViewModel Management);

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var options = new StorageOptions(Path.Combine(directory, "diary.db"));
        var repository = new SqliteDiaryRepository(options);
        var custody = new FakeCustody(Path.Combine(directory, "custody.bin"));
        var session = new DiaryEncryptionSession(
            repository,
            custody,
            async cancellationToken =>
                (await repository.GetDefaultBookAsync(cancellationToken)).Id);
        repository.EncryptionSession = session;
        var coordinator = new DiaryLockCoordinator();
        repository.LockCoordinator = coordinator;
        var service = new DiaryEncryptionService(
            session,
            repository,
            repository,
            repository,
            new DiaryBulkEncryptionJob(session, repository),
            new DiarySearchIndexRebuildJob(session, repository));
        var management = new DiaryEncryptionViewModel(
            session, service, lockCoordinator: coordinator, repository: repository);
        await session.InitializeAsync();
        await session.SetupAsync(DiaryPassword, FastParameters());
        await management.PrepareAsync();
        return new Fixture(custody, session, management);
    }

    // ---- Alias lifecycle (source-shape pin) -------------------------

    [Fact]
    public void AndroidCustody_SingleAliasConstant_NoSecretKeyCastOnLookup()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepoRoot(), "Shiguang.Android", "AndroidDiaryKeyCustodyService.cs"));

        // One alias constant, used verbatim at generation, lookup
        // and deletion — no second spelling can drift.
        Assert.Contains(
            "public const string KeyAlias = \"shiguang.diary.remembered.v1\";", source);
        Assert.Contains("new KeyGenParameterSpec.Builder(\n                KeyAlias,", source);
        Assert.Contains("keyStore.GetKey(KeyAlias, null)", source);
        Assert.Contains("keyStore.ContainsAlias(KeyAlias)", source);
        Assert.Contains("keyStore.DeleteEntry(KeyAlias)", source);

        // The root-cause cast must never come back: GetKey returns
        // IKey and Cipher.Init takes IKey.
        Assert.DoesNotContain("GetKey(KeyAlias, null) as", source);
        Assert.Contains("\"KeyNullButAliasPresent\"", source);
    }

    // ---- Failure copy distinction -----------------------------------

    [Fact]
    public async Task EnableFailure_StoreFailure_ExplicitCopy_SwitchReturnsOff()
    {
        var fixture = await CreateFixtureAsync();
        var management = fixture.Management;

        // Custody store fails on a direct enable: the copy says
        // the key custody failed (never a wrong-password line —
        // no password is asked any more) and the switch returns
        // to off with the reason shown, not silently.
        fixture.Custody.FailWrap = true;
        management.RememberedUnlockEnabled = true;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!management.HasRememberedEnableError && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(management.HasRememberedEnableError);
        Assert.Contains("密钥保管失败", management.RememberedEnableError);
        Assert.DoesNotContain("口令", management.RememberedEnableError);
        Assert.False(management.RememberedUnlockEnabled);
    }

    // ---- Eye toggles -------------------------------------------------

    [Fact]
    public async Task EyeToggles_DefaultHidden_Flip()
    {
        var fixture = await CreateFixtureAsync();
        var management = fixture.Management;

        Assert.False(management.ShowUnlockPassword);
        Assert.False(management.ShowChangePassword);

        management.ToggleShowUnlockPasswordCommand.Execute(null);
        management.ToggleShowChangePasswordCommand.Execute(null);
        Assert.True(management.ShowUnlockPassword);
        Assert.True(management.ShowChangePassword);
    }

    // ---- View-level binding + switch snap-back -----------------------

    [HostedFact]
    public void DiaryEncryptionView_FlipSwitch_EnablesDirectly_NoPasswordPanel()
    {
        var fixture = CreateFixtureAsync().GetAwaiter().GetResult();
        var management = fixture.Management;
        RunSync(() =>
        {
            var view = new DiaryEncryptionView { DataContext = management };
            var window = new Window { Content = view, Width = 420, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            // Flip the switch like a tap: already unlocked, so it
            // enables directly and holds on — no password box.
            var toggle = view.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            toggle.IsChecked = true;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!management.RememberedUnlockEnabled && DateTime.UtcNow < deadline)
            {
                PumpDispatcher(50);
            }

            Assert.True(management.RememberedUnlockEnabled);
            Assert.True(toggle.IsChecked);
            Assert.DoesNotContain(
                view.GetVisualDescendants().OfType<TextBox>(),
                box => box.IsEffectivelyVisible && box.PasswordChar == '●');
            window.Close();
        });
    }

    // ---- Helpers ------------------------------------------------------

    private static void RunSync(Action scenario) =>
        HostedSession.Dispatch(() =>
        {
            scenario();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();

    private static void PumpDispatcher(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "Could not locate the repository root from the test output directory.");
    }
}
