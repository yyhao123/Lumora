using System.Security.Cryptography;
using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Windows remembered-unlock custody (plan §2.4, review M8): the
/// desktop counterpart of the Android Keystore implementation, built
/// on DPAPI (<see cref="ProtectedData"/>) in
/// <see cref="DataProtectionScope.CurrentUser"/> scope — hardcoded,
/// never <see cref="DataProtectionScope.LocalMachine"/> (a
/// machine-scope blob would be unwrappable by every local user).
///
/// Shape: DPAPI output is variable-length, so it cannot itself be
/// the frozen 61-byte envelope the shared state file carries.
/// Instead this implementation mirrors the Android split — a random
/// AES-256 wrapping key wraps the Diary Key into the exact same
/// version-1 envelope (version ‖ IV ‖ ciphertext ‖ tag, AAD =
/// <see cref="RememberedDiaryKeyFormat.BuildAad"/>), and the wrapping
/// key is what DPAPI protects, with the same AAD bytes passed as
/// DPAPI <c>additionalEntropy</c> so the DPAPI blob is bound to the
/// domain string, the real book id and the key version: a blob
/// copied to another book, another user or another machine does not
/// unwrap. The DPAPI blob lives in its own file beside the state
/// file, both under <c>LocalApplicationData</c> (non-roaming, so
/// roaming profiles / folder redirection cannot carry it away),
/// never in the settings database and never synced. The wrapping
/// key file is written atomically (temp file, fsync, rename) before
/// the base class persists the enabled state, so an enabled state
/// never points at a missing key; clearing deletes both files.
///
/// Honest tier (review M8, disclosed in the UI): DPAPI has no
/// device-unlock equivalent — any process running as the same
/// Windows user can unwrap, workstation lock does not enforce
/// anything, and with no Windows password / auto-login the
/// protection is close to nil. This is the browser
/// "remembered login" tier, weaker than Android hardware custody,
/// and the recorded security level says so
/// (<see cref="DiaryKeyCustodySecurityLevel.DpapiCurrentUser"/>).
/// macOS / Linux / iOS have no implementation this batch and keep
/// the unsupported default (no switch is offered there).
///
/// Failure classification (reviews M1/H1): NO platform unwrap
/// failure clears custody — a missing or malformed wrapping-key
/// file, a DPAPI <see cref="CryptographicException"/> (wrong user,
/// wrong machine, wrong entropy or tampering — DPAPI does not
/// distinguish them), a non-32-byte unwrapped wrapping key, and an
/// AES-GCM tag failure are all retained and fall back to the
/// password, exactly like the Android Keystore classes (H1: one
/// rule, no platform exception; a blob copied from another
/// user/machine self-heals via H2 after a password entry).
/// Clearing happens only on the base class's locally provable
/// evidence. Enabling failures are all transient: nothing is
/// persisted half-way, the user can retry.
///
/// The real DPAPI calls sit behind an
/// <see cref="OperatingSystem.IsWindows"/> guard, so this assembly
/// compiles and its classification logic is unit-tested on any OS
/// through the internal seam constructor; the genuine DPAPI path
/// itself is verified on the user's Windows machine (F3).
/// </summary>
public sealed class WindowsDiaryKeyCustodyService : DiaryKeyCustodyServiceBase
{
    /// <summary>State file name, mirroring the Android custody file.</summary>
    public const string StateFileName = "diary-remembered-unlock.v1.bin";

    /// <summary>DPAPI-protected wrapping-key file name, beside the state file.</summary>
    public const string KeyFileName = "diary-remembered-unlock.v1.dpapi-key";

    /// <summary>Sanity bound for the DPAPI blob; anything larger is corrupt, not a key.</summary>
    private const int MaxProtectedKeyBytes = 64 * 1024;

    private readonly string _keyFilePath;
    private readonly bool _isWindows;
    private readonly Func<byte[], byte[], byte[]> _protect;
    private readonly Func<byte[], byte[], byte[]> _unprotect;

    public WindowsDiaryKeyCustodyService(string stateFilePath, string keyFilePath)
        : this(
            stateFilePath,
            keyFilePath,
            OperatingSystem.IsWindows(),
            DpapiProtect,
            DpapiUnprotect)
    {
    }

    /// <summary>
    /// Test seam: the protect/unprotect delegates stand in for DPAPI
    /// (entropy-bound, throwing <see cref="CryptographicException"/>
    /// on mismatch, exactly like the real thing) so the envelope,
    /// entropy binding and M1 classification run on Linux CI. The
    /// production constructor always wires the real DPAPI calls.
    /// </summary>
    internal WindowsDiaryKeyCustodyService(
        string stateFilePath,
        string keyFilePath,
        bool isWindows,
        Func<byte[], byte[], byte[]> protect,
        Func<byte[], byte[], byte[]> unprotect)
        : base(stateFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyFilePath);
        _keyFilePath = keyFilePath;
        _isWindows = isWindows;
        _protect = protect ?? throw new ArgumentNullException(nameof(protect));
        _unprotect = unprotect ?? throw new ArgumentNullException(nameof(unprotect));
    }

    public override bool IsSupported => _isWindows;

    /// <summary>
    /// DPAPI has no lock-screen enforcement to gate on (review M8):
    /// the M2 secure-lock-screen gate is an Android concept, and on
    /// Windows the weaker tier is disclosed in the UI instead of
    /// pretending a gate exists. Always true so enabling is never
    /// refused on a ground this platform cannot check.
    /// </summary>
    protected override bool HasSecureLockScreen() => true;

    protected override async Task<(DiaryKeyWrapOutcome, byte[]?, DiaryKeyCustodySecurityLevel, string?)>
        WrapKeyAsync(
            Guid bookId,
            int keyVersion,
            ReadOnlyMemory<byte> diaryKey,
            bool allowStrongBox,
            CancellationToken cancellationToken)
    {
        // The AAD bytes double as the DPAPI additionalEntropy: one
        // binding (domain ‖ version ‖ real book id ‖ key version)
        // for both layers, so neither blob can be replayed against
        // another book or key version.
        var aad = RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion);
        var wrapKey = RandomNumberGenerator.GetBytes(RememberedDiaryKeyFormat.DiaryKeySizeBytes);
        try
        {
            byte[] protectedKey;
            try
            {
                protectedKey = _protect((byte[])wrapKey.Clone(), aad);
            }
            catch (Exception ex) when (ex is CryptographicException
                                       or PlatformNotSupportedException)
            {
                return TransientWrap(ex);
            }

            if (protectedKey.Length == 0 || protectedKey.Length > MaxProtectedKeyBytes)
            {
                return TransientWrap();
            }

            var iv = RandomNumberGenerator.GetBytes(RememberedDiaryKeyFormat.IvSizeBytes);
            var ciphertext = new byte[diaryKey.Length];
            var tag = new byte[RememberedDiaryKeyFormat.TagSizeBytes];
            using (var aes = new AesGcm(wrapKey, RememberedDiaryKeyFormat.TagSizeBytes))
            {
                aes.Encrypt(iv, diaryKey.Span, ciphertext, tag, aad);
            }

            var wrapped = new byte[RememberedDiaryKeyFormat.WrappedSizeBytes];
            wrapped[0] = RememberedDiaryKeyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertext.CopyTo(wrapped, 1 + iv.Length);
            tag.CopyTo(wrapped, 1 + iv.Length + ciphertext.Length);

            // Key file last, atomically: until the rename lands, any
            // previous key file still matches any previous state; if
            // the state persist afterwards fails, the base class
            // clears state and key together.
            try
            {
                await PersistKeyFileAsync(protectedKey, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return TransientWrap(ex);
            }

            return (
                DiaryKeyWrapOutcome.Wrapped,
                wrapped,
                DiaryKeyCustodySecurityLevel.DpapiCurrentUser,
                null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }

        static (DiaryKeyWrapOutcome, byte[]?, DiaryKeyCustodySecurityLevel, string?) TransientWrap(
            Exception? ex = null) =>
            (DiaryKeyWrapOutcome.TransientFailure, null,
                DiaryKeyCustodySecurityLevel.Unknown, ex?.GetType().FullName);
    }

    protected override async Task<(DiaryKeyUnwrapOutcome, byte[]?, string?)> UnwrapKeyAsync(
        Guid bookId,
        int keyVersion,
        ReadOnlyMemory<byte> wrapped,
        CancellationToken cancellationToken)
    {
        byte[] protectedKey;
        try
        {
            protectedKey = await File.ReadAllBytesAsync(_keyFilePath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // H1: the alias-missing equivalent — retained, not cleared.
            return (DiaryKeyUnwrapOutcome.PlatformFailure, null, "KeyFileMissing");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (DiaryKeyUnwrapOutcome.PlatformFailure, null, ex.GetType().FullName);
        }

        if (protectedKey.Length == 0 || protectedKey.Length > MaxProtectedKeyBytes)
        {
            return (DiaryKeyUnwrapOutcome.PlatformFailure, null, "KeyFileMalformed");
        }

        var aad = RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion);
        byte[] wrapKey;
        try
        {
            wrapKey = _unprotect(protectedKey, aad);
        }
        catch (Exception ex)
        {
            // H1: DPAPI CryptographicException included — retained.
            return (DiaryKeyUnwrapOutcome.PlatformFailure, null, ex.GetType().FullName);
        }

        try
        {
            if (wrapKey.Length != RememberedDiaryKeyFormat.DiaryKeySizeBytes)
            {
                return (DiaryKeyUnwrapOutcome.PlatformFailure, null, "WrapKeyLengthInvalid");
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
                using var aes = new AesGcm(wrapKey, RememberedDiaryKeyFormat.TagSizeBytes);
                aes.Decrypt(iv.Span, ciphertext.Span, tag.Span, plaintext, aad);
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return (DiaryKeyUnwrapOutcome.PlatformFailure, null, ex.GetType().FullName);
            }

            return (DiaryKeyUnwrapOutcome.Unwrapped, plaintext, null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (File.Exists(_keyFilePath))
            {
                File.Delete(_keyFilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort per the base contract; a leftover DPAPI
            // blob without a state file unwraps nothing on its own
            // and is overwritten by the next enable.
        }

        return Task.CompletedTask;
    }

    private async Task PersistKeyFileAsync(byte[] protectedKey, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_keyFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = _keyFilePath + ".tmp";
        await using (var stream = new FileStream(
            tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 4096, useAsync: true))
        {
            await stream.WriteAsync(protectedKey, cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        File.Move(tempPath, _keyFilePath, overwrite: true);
    }

    private static byte[] DpapiProtect(byte[] plaintext, byte[] entropy)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "DPAPI remembered-unlock custody is Windows-only.");
        }

        // CurrentUser, hardcoded (review M8): LocalMachine would let
        // every local account unwrap the Diary Key.
        return ProtectedData.Protect(plaintext, entropy, DataProtectionScope.CurrentUser);
    }

    private static byte[] DpapiUnprotect(byte[] protectedData, byte[] entropy)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "DPAPI remembered-unlock custody is Windows-only.");
        }

        return ProtectedData.Unprotect(protectedData, entropy, DataProtectionScope.CurrentUser);
    }
}
