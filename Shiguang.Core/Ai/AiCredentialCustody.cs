using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiguang.Core.Ai;

/// <summary>Outcome of storing AI-channel credentials. Refusals are distinct codes, never a silent plaintext fallback (M13).</summary>
public enum AiCredentialStoreResult
{
    Stored,

    /// <summary>No platform secure storage (Linux/iOS): AI is unavailable, stated plainly. Plaintext storage is forbidden.</summary>
    Unsupported,

    /// <summary>Android without a secure lock screen: refused, mirroring remembered-unlock custody (M2 pattern).</summary>
    NoSecureLockScreen,

    /// <summary>The generated Keystore key is software-level: refused, never silently accepted (M5 pattern).</summary>
    SoftwareKeyRefused,

    /// <summary>Platform/IO failure; nothing persisted half-way, retry is safe.</summary>
    TransientFailure,
}

/// <summary>Outcome of one credential retrieval. Platform failures are transient and clear nothing (H1 pattern).</summary>
public enum AiCredentialRetrieveOutcome
{
    Retrieved,

    /// <summary>No credentials stored (AI not configured, or cleared).</summary>
    NotStored,

    /// <summary>
    /// The stored blob is locally provably corrupt (bad shape or
    /// unparseable plaintext). Retained, not auto-cleared: the
    /// wizard prompts for re-entry, which overwrites it.
    /// </summary>
    Corrupt,

    /// <summary>Platform unwrap/IO failure. Retained; the next attempt may succeed.</summary>
    TransientFailure,

    Unsupported,
}

public sealed record AiCredentialRetrieveResult(
    AiCredentialRetrieveOutcome Outcome,
    AiCredentials? Credentials)
{
    public static AiCredentialRetrieveResult Fail(AiCredentialRetrieveOutcome outcome) =>
        new(outcome, null);
}

/// <summary>Security level of the platform wrapping, recorded at store time. Mirrors the diary custody levels.</summary>
public enum AiCredentialSecurityLevel
{
    Unknown = 0,
    Software = 1,
    TrustedEnvironment = 2,
    StrongBox = 3,
    HardwareUnspecified = 4,

    /// <summary>Windows DPAPI CurrentUser — the weaker desktop tier, disclosed in the UI (M8 pattern).</summary>
    DpapiCurrentUser = 5,

    /// <summary>macOS login Keychain wrapping key; comparable desktop tier, disclosed in the UI.</summary>
    MacKeychain = 6,
}

/// <summary>
/// The wrapped credential blob format: one blob holds base URL +
/// API key + model together (the URL path may embed an account
/// name or a token). AAD/entropy label is frozen:
/// <c>shiguang/ai-credentials/v1</c> — an independent domain
/// from remembered-unlock and WebDAV custody, with its own
/// Keystore alias and state file, so clearing the AI channel
/// never touches sync or remembered unlock. Wrapped form: <c>version(1B) ‖ platform
/// ciphertext</c> (Android: IV ‖ AES-256-GCM ct ‖ tag; Windows:
/// DPAPI blob), length-bounded before any unwrap attempt.
/// </summary>
public static class AiCredentialCustodyFormat
{
    public const string Domain = "shiguang/ai-credentials/v1";
    public const byte FormatVersion = 1;
    public const int IvSizeBytes = 12;
    public const int TagSizeBytes = 16;
    public const int MaxWrappedBytes = 64 * 1024;

    /// <summary>AAD (Android) / additionalEntropy (Windows DPAPI): UTF-8 domain ‖ version byte.</summary>
    public static byte[] BuildAad()
    {
        var domain = Encoding.UTF8.GetBytes(Domain);
        var aad = new byte[domain.Length + 1];
        domain.CopyTo(aad, 0);
        aad[domain.Length] = FormatVersion;
        return aad;
    }

    public static bool IsWellFormed(ReadOnlySpan<byte> wrapped) =>
        wrapped.Length is > 1 and <= MaxWrappedBytes && wrapped[0] == FormatVersion;
}

/// <summary>
/// Platform custody for the BYOK AI channel: Android Keystore
/// AES-256-GCM under an independent alias, Windows DPAPI
/// CurrentUser, macOS login Keychain, every other platform
/// unsupported with AI unavailable and the reason stated —
/// plaintext fallback is forbidden by design, there is no code
/// path that writes the API key to settings, sync, or a log.
/// </summary>
public interface IAiCredentialCustodyService
{
    bool IsSupported { get; }

    /// <summary>Diagnostic lines carry result codes and exception type names only — never credential material or URLs.</summary>
    Action<string>? DiagnosticSink { get; set; }

    Task<AiCredentialStoreResult> StoreAsync(
        AiCredentials credentials, CancellationToken cancellationToken = default);

    Task<AiCredentialRetrieveResult> TryRetrieveAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the wrapped blob and the platform key. Does not affect remembered-unlock custody.</summary>
    Task<bool> ClearAsync(CancellationToken cancellationToken = default);
}

public enum AiCredentialWrapOutcome
{
    Wrapped,
    NoSecureLockScreen,
    SoftwareKeyRefused,
    TransientFailure,
}

public enum AiCredentialUnwrapOutcome
{
    Unwrapped,
    PlatformFailure,
}

/// <summary>
/// Shared custody state machine mirroring the WebDAV credential
/// custody (same M13 discipline): one
/// atomically-replaced state file in the platform no-backup
/// directory, operations serialized, store self-tests
/// wrap→unwrap→constant-time-compare before persisting (the
/// 1.0.26 lesson: a wrap that cannot unwrap must fail at store
/// time, not at next cold start), and every platform unwrap
/// failure is transient — nothing is cleared on platform
/// evidence (H1). Subclasses supply only the platform hooks.
/// </summary>
public abstract class AiCredentialCustodyServiceBase : IAiCredentialCustodyService
{
    private readonly string _stateFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    protected AiCredentialCustodyServiceBase(string stateFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFilePath);
        _stateFilePath = stateFilePath;
    }

    public abstract bool IsSupported { get; }

    public Action<string>? DiagnosticSink { get; set; }

    protected void LogDiagnostic(string line)
    {
        try
        {
            DiagnosticSink?.Invoke(line);
        }
        catch
        {
            // Diagnostics must never break custody.
        }
    }

    protected abstract bool HasSecureLockScreen();

    protected abstract Task<(AiCredentialWrapOutcome Outcome, byte[]? Wrapped,
        AiCredentialSecurityLevel Level, string? ExceptionTypeName)> WrapAsync(
        ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken);

    protected abstract Task<(AiCredentialUnwrapOutcome Outcome, byte[]? Plaintext,
        string? ExceptionTypeName)> UnwrapAsync(
        ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken);

    protected abstract Task DeletePlatformKeyAsync(CancellationToken cancellationToken);

    public async Task<AiCredentialStoreResult> StoreAsync(
        AiCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (!IsSupported)
        {
            LogDiagnostic("ai-custody: store result=Unsupported");
            return AiCredentialStoreResult.Unsupported;
        }

        if (!HasSecureLockScreen())
        {
            LogDiagnostic("ai-custody: store result=NoSecureLockScreen");
            return AiCredentialStoreResult.NoSecureLockScreen;
        }

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(
            new AiCredentialBlob
            {
                BaseUrl = credentials.BaseUrl,
                ApiKey = credentials.ApiKey,
                Model = credentials.Model,
            },
            AiJsonContext.Default.AiCredentialBlob);
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (outcome, wrapped, level, exceptionType) =
                    await WrapAsync(plaintext, cancellationToken).ConfigureAwait(false);
                if (outcome != AiCredentialWrapOutcome.Wrapped || wrapped is null)
                {
                    LogDiagnostic(
                        $"ai-custody: store result={outcome} exception={exceptionType ?? "-"}");
                    return outcome switch
                    {
                        AiCredentialWrapOutcome.NoSecureLockScreen
                            => AiCredentialStoreResult.NoSecureLockScreen,
                        AiCredentialWrapOutcome.SoftwareKeyRefused
                            => AiCredentialStoreResult.SoftwareKeyRefused,
                        _ => AiCredentialStoreResult.TransientFailure,
                    };
                }

                if (!AiCredentialCustodyFormat.IsWellFormed(wrapped))
                {
                    LogDiagnostic("ai-custody: store result=TransientFailure exception=WrapShapeMismatch");
                    await DeletePlatformKeyAsync(cancellationToken).ConfigureAwait(false);
                    return AiCredentialStoreResult.TransientFailure;
                }

                // Self-test before persisting: unwrap what we just
                // wrapped and compare in constant time. A platform
                // path that wraps but cannot unwrap (the 1.0.26
                // ISecretKey-cast class of bug) fails here, while
                // the user is present, not at the next sync.
                var (unwrapOutcome, roundTrip, unwrapException) =
                    await UnwrapAsync(wrapped, cancellationToken).ConfigureAwait(false);
                var selfTestOk = unwrapOutcome == AiCredentialUnwrapOutcome.Unwrapped
                    && roundTrip is not null
                    && CryptographicOperations.FixedTimeEquals(roundTrip, plaintext);
                if (roundTrip is not null)
                {
                    CryptographicOperations.ZeroMemory(roundTrip);
                }

                if (!selfTestOk)
                {
                    LogDiagnostic(
                        $"ai-custody: store result=TransientFailure selftest=failed exception={unwrapException ?? "-"}");
                    await DeletePlatformKeyAsync(cancellationToken).ConfigureAwait(false);
                    return AiCredentialStoreResult.TransientFailure;
                }

                try
                {
                    await PersistStateAsync(wrapped, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogDiagnostic(
                        $"ai-custody: store result=TransientFailure exception={ex.GetType().FullName}");
                    await DeletePlatformKeyAsync(cancellationToken).ConfigureAwait(false);
                    return AiCredentialStoreResult.TransientFailure;
                }

                LogDiagnostic($"ai-custody: store result=Stored level={level}");
                return AiCredentialStoreResult.Stored;
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task<AiCredentialRetrieveResult> TryRetrieveAsync(
        CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return AiCredentialRetrieveResult.Fail(
                AiCredentialRetrieveOutcome.Unsupported);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] wrapped;
            try
            {
                wrapped = await File.ReadAllBytesAsync(_stateFilePath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                LogDiagnostic("ai-custody: retrieve result=NotStored");
                return AiCredentialRetrieveResult.Fail(
                    AiCredentialRetrieveOutcome.NotStored);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogDiagnostic(
                    $"ai-custody: retrieve result=TransientFailure exception={ex.GetType().FullName}");
                return AiCredentialRetrieveResult.Fail(
                    AiCredentialRetrieveOutcome.TransientFailure);
            }

            if (!AiCredentialCustodyFormat.IsWellFormed(wrapped))
            {
                // Locally provable corruption. Retained: re-entry
                // overwrites, nothing is silently destroyed.
                LogDiagnostic("ai-custody: retrieve result=Corrupt");
                return AiCredentialRetrieveResult.Fail(
                    AiCredentialRetrieveOutcome.Corrupt);
            }

            var (outcome, plaintext, exceptionType) =
                await UnwrapAsync(wrapped, cancellationToken).ConfigureAwait(false);
            if (outcome != AiCredentialUnwrapOutcome.Unwrapped || plaintext is null)
            {
                // H1: every platform failure is transient.
                LogDiagnostic(
                    $"ai-custody: retrieve result=TransientFailure exception={exceptionType ?? "-"}");
                return AiCredentialRetrieveResult.Fail(
                    AiCredentialRetrieveOutcome.TransientFailure);
            }

            try
            {
                var blob = JsonSerializer.Deserialize(
                    plaintext, AiJsonContext.Default.AiCredentialBlob);
                if (blob is null
                    || string.IsNullOrWhiteSpace(blob.BaseUrl)
                    || string.IsNullOrWhiteSpace(blob.ApiKey)
                    || string.IsNullOrWhiteSpace(blob.Model))
                {
                    LogDiagnostic("ai-custody: retrieve result=Corrupt");
                    return AiCredentialRetrieveResult.Fail(
                        AiCredentialRetrieveOutcome.Corrupt);
                }

                LogDiagnostic("ai-custody: retrieve result=Retrieved");
                return new AiCredentialRetrieveResult(
                    AiCredentialRetrieveOutcome.Retrieved,
                    new AiCredentials(blob.BaseUrl, blob.ApiKey, blob.Model));
            }
            catch (JsonException)
            {
                LogDiagnostic("ai-custody: retrieve result=Corrupt");
                return AiCredentialRetrieveResult.Fail(
                    AiCredentialRetrieveOutcome.Corrupt);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cleared = true;
            try
            {
                if (File.Exists(_stateFilePath))
                {
                    File.Delete(_stateFilePath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                cleared = false;
            }

            await DeletePlatformKeyAsync(cancellationToken).ConfigureAwait(false);
            LogDiagnostic($"ai-custody: clear result={(cleared ? "Cleared" : "PartialFailure")}");
            return cleared;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PersistStateAsync(byte[] wrapped, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_stateFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = _stateFilePath + ".tmp";
        await using (var stream = new FileStream(
            tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 4096, useAsync: true))
        {
            await stream.WriteAsync(wrapped, cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        File.Move(tempPath, _stateFilePath, overwrite: true);
    }
}

/// <summary>
/// No-platform-secure-storage default: AI is unavailable and the UI
/// states why. There is deliberately no plaintext fallback —
/// storing an API key unprotected would be worse than not offering
/// the feature.
/// </summary>
public sealed class UnsupportedAiCredentialCustodyService
    : IAiCredentialCustodyService
{
    public bool IsSupported => false;

    public Action<string>? DiagnosticSink { get; set; }

    public Task<AiCredentialStoreResult> StoreAsync(
        AiCredentials credentials, CancellationToken cancellationToken = default) =>
        Task.FromResult(AiCredentialStoreResult.Unsupported);

    public Task<AiCredentialRetrieveResult> TryRetrieveAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AiCredentialRetrieveResult.Fail(
            AiCredentialRetrieveOutcome.Unsupported));

    public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);
}
