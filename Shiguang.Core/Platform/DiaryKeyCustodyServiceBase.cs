using System.Security.Cryptography;

namespace Shiguang.Core.Platform;

/// <summary>Platform wrap outcome reported by a custody implementation hook.</summary>
public enum DiaryKeyWrapOutcome
{
    Wrapped,
    SoftwareKeyRefused,
    NoSecureLockScreen,
    TransientFailure,
}

/// <summary>
/// Platform unwrap outcome reported by a custody implementation
/// hook. Review H1 invariant: a platform hook can NEVER report
/// permanent invalidation — platform exception types are not proof
/// of permanence (1.0.25 device bug: an environmental Keystore
/// failure was classified permanent and custody self-cleared).
/// Every platform failure is <see cref="PlatformFailure"/> and the
/// base class retains the wrapped key; clearing happens only on
/// locally provable evidence judged by the base class / session
/// (corrupt state file, non-32-byte plaintext, verification-blob
/// mismatch).
/// </summary>
public enum DiaryKeyUnwrapOutcome
{
    Unwrapped,

    /// <summary>Any platform unwrap failure: retain everything, fall back to the password, retry / self-heal (H1/H2).</summary>
    PlatformFailure,
}

/// <summary>
/// Shared custody machinery (plan §2.2, reviews M1–M5): the single
/// state file holding wrapped blob + enabled/suspended flags +
/// recorded security level, atomically replaced (temp file, fsync,
/// rename) so the blob and the flags can never disagree; the
/// permanent/transient failure classification; the secure-lock-screen
/// gate on enable and on every retrieval; and serialization of all
/// custody operations. A platform implementation supplies only the
/// wrapping-key hooks (Android Keystore in F1, Windows DPAPI in F2)
/// and the state file's directory (Android: the no-backup directory).
///
/// State file layout, frozen: magic "SGDU"(4B) ‖ version(1B) ‖
/// flags(1B: bit0 enabled, bit1 suspended) ‖ security level(1B) ‖
/// reserved(1B, must be 0) ‖ wrapped blob (61B, present exactly when
/// enabled). Anything else — wrong magic, wrong length, unknown flag
/// bits, suspended without enabled, malformed wrapped blob — is
/// corrupt and fails closed: no automatic entry, and retrieval
/// treats it as permanent invalidation (format-illegal, review M1).
/// </summary>
public abstract class DiaryKeyCustodyServiceBase : IDiaryKeyCustodyService
{
    private const byte StateFormatVersion = 1;
    private const int HeaderSizeBytes = 8;
    private const byte FlagEnabled = 0x01;
    private const byte FlagSuspended = 0x02;
    private static readonly byte[] Magic = "SGDU"u8.ToArray();

    private readonly string _stateFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    protected DiaryKeyCustodyServiceBase(string stateFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFilePath);
        _stateFilePath = stateFilePath;
    }

    public abstract bool IsSupported { get; }

    /// <inheritdoc/>
    public Action<string>? DiagnosticSink { get; set; }

    /// <summary>
    /// Emits one diagnostic line (reviews H5/H6): result codes,
    /// exception type full names, security levels and clear-reason
    /// enums only — never key material, wrapped bytes, IVs,
    /// passwords, book ids or exception messages. A throwing sink
    /// must never break custody.
    /// </summary>
    protected void LogDiagnostic(string line)
    {
        try
        {
            DiagnosticSink?.Invoke(line);
        }
        catch
        {
            // Diagnostics are best-effort by definition.
        }
    }

    /// <summary>True when the device currently has a secure lock screen (review M2).</summary>
    protected abstract bool HasSecureLockScreen();

    /// <summary>
    /// Generates a fresh platform wrapping key (deleting any
    /// same-alias key first, review M5) and wraps the Diary Key into
    /// the frozen 61-byte format. Implementations must refuse a
    /// software-level key with
    /// <see cref="DiaryKeyWrapOutcome.SoftwareKeyRefused"/> after
    /// deleting it, and report the generated key's security level.
    /// </summary>
    /// <param name="allowStrongBox">
    /// False on the review-H4 downgrade retry: generate in the TEE
    /// even where StrongBox exists. Platforms without StrongBox
    /// ignore it.
    /// </param>
    protected abstract Task<(DiaryKeyWrapOutcome Outcome, byte[]? Wrapped, DiaryKeyCustodySecurityLevel Level, string? ExceptionTypeName)>
        WrapKeyAsync(Guid bookId, int keyVersion, ReadOnlyMemory<byte> diaryKey, bool allowStrongBox, CancellationToken cancellationToken);

    /// <summary>
    /// Unwraps a well-formed wrapped blob. Every platform failure
    /// is <see cref="DiaryKeyUnwrapOutcome.PlatformFailure"/> (H1);
    /// <c>ExceptionTypeName</c> carries the exception type's full
    /// name (or a fixed marker such as <c>KeyAliasMissing</c> when
    /// there is no exception) for the diagnostic log — never the
    /// exception message (H6). The returned plaintext buffer's
    /// ownership passes to the caller.
    /// </summary>
    protected abstract Task<(DiaryKeyUnwrapOutcome Outcome, byte[]? DiaryKey, string? ExceptionTypeName)>
        UnwrapKeyAsync(Guid bookId, int keyVersion, ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken);

    /// <summary>Deletes the platform wrapping key. Best effort; must not throw.</summary>
    protected abstract Task DeletePlatformKeyAsync(CancellationToken cancellationToken);

    public async Task<DiaryKeyCustodyState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return DiaryKeyCustodyState.Unsupported;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var read = await ReadStateFileAsync(cancellationToken).ConfigureAwait(false);
            return read.Kind switch
            {
                StateReadKind.Missing => DiaryKeyCustodyState.Disabled,
                StateReadKind.Corrupt => new DiaryKeyCustodyState(
                    true, false, false, DiaryKeyCustodySecurityLevel.Unknown, IsCorrupt: true),
                StateReadKind.IoFailure => new DiaryKeyCustodyState(
                    true, false, false, DiaryKeyCustodySecurityLevel.Unknown, IsCorrupt: true),
                _ => new DiaryKeyCustodyState(
                    true,
                    read.State!.Enabled,
                    read.State.Suspended,
                    read.State.Level,
                    IsCorrupt: false),
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DiaryKeyCustodyStoreResult> StoreAsync(
        Guid bookId,
        int keyVersion,
        ReadOnlyMemory<byte> diaryKey,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            LogDiagnostic("custody: store result=Unsupported");
            return DiaryKeyCustodyStoreResult.Unsupported;
        }

        if (bookId == Guid.Empty)
        {
            throw new ArgumentException("Custody binds the real book id, never Guid.Empty.", nameof(bookId));
        }

        if (diaryKey.Length != RememberedDiaryKeyFormat.DiaryKeySizeBytes)
        {
            throw new ArgumentException("Only a 32-byte Diary Key can be remembered.", nameof(diaryKey));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // M2: no secure lock screen, no remembered unlock — the
            // protection boundary IS the lock screen.
            if (!HasSecureLockScreen())
            {
                LogDiagnostic("custody: store result=NoSecureLockScreen");
                return DiaryKeyCustodyStoreResult.NoSecureLockScreen;
            }

            var (result, level) = await StoreCoreAsync(
                bookId, keyVersion, diaryKey, allowStrongBox: true, cancellationToken)
                .ConfigureAwait(false);
            LogDiagnostic($"custody: store result={result} level={level}");
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// One store attempt including the review-H3 round-trip
    /// self-test: wrap, immediately unwrap, constant-time compare
    /// against the Diary Key, zero the copy. A self-test failure at
    /// StrongBox level downgrades to the TEE and retries once
    /// (review H4 — E5 already approved StrongBox-preferred with
    /// fallback; this only widens the fallback trigger from
    /// "generation threw" to "generated but cannot unwrap", and the
    /// recorded level is the level actually persisted). Refusals
    /// with their own result codes (no secure lock screen,
    /// software key) never enter the retry. Honest boundary: an
    /// in-process self-test catches wrap/unwrap asymmetry at enable
    /// time; it cannot catch environment failures that only appear
    /// at cold start — those are covered by H1 retention, H2
    /// self-heal and H5 diagnostics, and must not be claimed away.
    /// </summary>
    private async Task<(DiaryKeyCustodyStoreResult Result, DiaryKeyCustodySecurityLevel Level)>
        StoreCoreAsync(
            Guid bookId,
            int keyVersion,
            ReadOnlyMemory<byte> diaryKey,
            bool allowStrongBox,
            CancellationToken cancellationToken)
    {
        var (outcome, wrapped, level, wrapExceptionTypeName) = await WrapKeyAsync(
            bookId, keyVersion, diaryKey, allowStrongBox, cancellationToken)
            .ConfigureAwait(false);
        if (outcome != DiaryKeyWrapOutcome.Wrapped)
        {
            // H5/H6: a wrap failure logs its exception type full
            // name (or fixed marker) exactly like an unwrap
            // failure — the 1.0.26 device log could classify the
            // self-test failure but a wrap-side failure would have
            // been a bare result code.
            LogDiagnostic(
                $"custody: store wrap result={outcome} level={level}"
                + (wrapExceptionTypeName is null
                    ? string.Empty
                    : $" exception={wrapExceptionTypeName}"));
        }

        switch (outcome)
        {
            case DiaryKeyWrapOutcome.SoftwareKeyRefused:
                return (DiaryKeyCustodyStoreResult.SoftwareKeyRefused, level);
            case DiaryKeyWrapOutcome.NoSecureLockScreen:
                return (DiaryKeyCustodyStoreResult.NoSecureLockScreen, level);
            case DiaryKeyWrapOutcome.TransientFailure:
                return (DiaryKeyCustodyStoreResult.TransientFailure, level);
        }

        if (wrapped is null || !RememberedDiaryKeyFormat.IsWellFormed(wrapped))
        {
            // A platform hook returning a malformed blob is a bug;
            // fail closed and leave no orphan key behind.
            await ClearCoreAsync(
                DiaryKeyCustodyClearReason.StoreFailureCleanup, cancellationToken)
                .ConfigureAwait(false);
            return (DiaryKeyCustodyStoreResult.TransientFailure, level);
        }

        if (!await SelfTestAsync(bookId, keyVersion, diaryKey, wrapped, cancellationToken)
                .ConfigureAwait(false))
        {
            if (allowStrongBox && level == DiaryKeyCustodySecurityLevel.StrongBox)
            {
                LogDiagnostic("custody: store self-test failed level=StrongBox retry=TrustedEnvironment");
                return await StoreCoreAsync(
                    bookId, keyVersion, diaryKey, allowStrongBox: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            // H3: never a fake On — enabling fails, the switch
            // stays off, and no orphan key/state is left behind.
            await ClearCoreAsync(
                DiaryKeyCustodyClearReason.StoreFailureCleanup, cancellationToken)
                .ConfigureAwait(false);
            return (DiaryKeyCustodyStoreResult.TransientFailure, level);
        }

        try
        {
            await PersistStateAsync(
                new PersistedState(Enabled: true, Suspended: false, level, wrapped),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The wrapped blob never landed; clear state and key
            // together so no enabled state points at a dead key.
            // Transient: the user can retry enabling.
            await ClearCoreAsync(
                DiaryKeyCustodyClearReason.StoreFailureCleanup, cancellationToken)
                .ConfigureAwait(false);
            return (DiaryKeyCustodyStoreResult.TransientFailure, level);
        }

        return (DiaryKeyCustodyStoreResult.Stored, level);
    }

    private async Task<bool> SelfTestAsync(
        Guid bookId,
        int keyVersion,
        ReadOnlyMemory<byte> diaryKey,
        byte[] wrapped,
        CancellationToken cancellationToken)
    {
        var (outcome, unwrapped, exceptionTypeName) = await UnwrapKeyAsync(
            bookId, keyVersion, wrapped, cancellationToken).ConfigureAwait(false);
        try
        {
            var ok = outcome == DiaryKeyUnwrapOutcome.Unwrapped
                && unwrapped is not null
                && unwrapped.Length == diaryKey.Length
                && CryptographicOperations.FixedTimeEquals(unwrapped, diaryKey.Span);
            LogDiagnostic(
                $"custody: store self-test result={(ok ? "Passed" : "Failed")}"
                + (exceptionTypeName is null ? string.Empty : $" exception={exceptionTypeName}"));
            return ok;
        }
        finally
        {
            if (unwrapped is not null)
            {
                CryptographicOperations.ZeroMemory(unwrapped);
            }
        }
    }

    public async Task<DiaryKeyCustodyRetrieveResult> TryRetrieveAsync(
        Guid bookId,
        int keyVersion,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            LogDiagnostic("custody: retrieve result=Unsupported");
            return DiaryKeyCustodyRetrieveResult.Fail(DiaryKeyCustodyRetrieveOutcome.Unsupported);
        }

        if (bookId == Guid.Empty)
        {
            throw new ArgumentException("Custody binds the real book id, never Guid.Empty.", nameof(bookId));
        }

        // Phase 1 (serialized): read + classify the state file.
        // Phase 2 (unserialized): the platform unwrap itself, so a
        // manual-lock suspension or a disable can persist while an
        // unwrap is in flight instead of queueing behind it
        // (reviews M3/M4 — the session's generation check discards
        // the late result; a permanent-invalidation clear re-enters
        // the gate in phase 3). Store vs retrieve ordering is the
        // session gate's job.
        byte[] wrapped;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var read = await ReadStateFileAsync(cancellationToken).ConfigureAwait(false);
            switch (read.Kind)
            {
                case StateReadKind.Missing:
                    LogDiagnostic("custody: retrieve result=NotEnabled");
                    return DiaryKeyCustodyRetrieveResult.Fail(DiaryKeyCustodyRetrieveOutcome.NotEnabled);
                case StateReadKind.IoFailure:
                    // M1: an IO failure reading the blob is transient.
                    LogDiagnostic("custody: retrieve result=TransientFailure exception=StateFileIoFailure");
                    return DiaryKeyCustodyRetrieveResult.Fail(DiaryKeyCustodyRetrieveOutcome.TransientFailure);
                case StateReadKind.Corrupt:
                    // H1 locally provable evidence: clear.
                    await ClearCoreAsync(
                        DiaryKeyCustodyClearReason.CorruptState, cancellationToken)
                        .ConfigureAwait(false);
                    LogDiagnostic("custody: retrieve result=PermanentlyInvalidated");
                    return DiaryKeyCustodyRetrieveResult.Fail(
                        DiaryKeyCustodyRetrieveOutcome.PermanentlyInvalidated);
            }

            var state = read.State!;
            if (!state.Enabled)
            {
                LogDiagnostic("custody: retrieve result=NotEnabled");
                return DiaryKeyCustodyRetrieveResult.Fail(DiaryKeyCustodyRetrieveOutcome.NotEnabled);
            }

            if (state.Suspended)
            {
                LogDiagnostic("custody: retrieve result=Suspended");
                return DiaryKeyCustodyRetrieveResult.Fail(DiaryKeyCustodyRetrieveOutcome.Suspended);
            }

            // M2 re-check on every automatic / one-tap attempt: a
            // removed lock screen suspends remembered unlock until a
            // secure lock screen exists again AND the password has
            // been entered once. Nothing is deleted.
            if (!HasSecureLockScreen())
            {
                try
                {
                    await PersistStateAsync(state with { Suspended = true }, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Fail closed anyway: this attempt is refused and
                    // the next attempt re-checks the lock screen.
                }

                LogDiagnostic("custody: retrieve result=NoSecureLockScreen");
                return DiaryKeyCustodyRetrieveResult.Fail(
                    DiaryKeyCustodyRetrieveOutcome.NoSecureLockScreen);
            }

            // M5: strict shape before any unwrap attempt. A
            // malformed wrapped blob inside an otherwise parseable
            // state file is format-illegal local evidence (H1).
            if (state.Wrapped is null || !RememberedDiaryKeyFormat.IsWellFormed(state.Wrapped))
            {
                await ClearCoreAsync(
                    DiaryKeyCustodyClearReason.CorruptState, cancellationToken)
                    .ConfigureAwait(false);
                LogDiagnostic("custody: retrieve result=PermanentlyInvalidated");
                return DiaryKeyCustodyRetrieveResult.Fail(
                    DiaryKeyCustodyRetrieveOutcome.PermanentlyInvalidated);
            }

            wrapped = state.Wrapped;
        }
        finally
        {
            _gate.Release();
        }

        // Short bounded retry on platform failure: the unwrap
        // hook also reads platform key material (Windows: the
        // DPAPI key file), so a momentary IO lock or a transient
        // platform error must not bounce a healthy cold start to
        // the password page. A genuinely dead key fails all three
        // attempts within ~200 ms and lands in the same retained
        // transient as before (H1 unchanged).
        DiaryKeyUnwrapOutcome outcome;
        byte[]? diaryKey;
        string? exceptionTypeName;
        for (var attempt = 1; ; attempt++)
        {
            (outcome, diaryKey, exceptionTypeName) = await UnwrapKeyAsync(
                bookId, keyVersion, wrapped, cancellationToken).ConfigureAwait(false);
            if (outcome != DiaryKeyUnwrapOutcome.PlatformFailure || attempt >= 3)
            {
                break;
            }

            if (diaryKey is not null)
            {
                CryptographicOperations.ZeroMemory(diaryKey);
                diaryKey = null;
            }

            LogDiagnostic(
                $"custody: retrieve retry attempt={attempt}"
                + (exceptionTypeName is null ? string.Empty : $" exception={exceptionTypeName}"));
            await Task.Delay(
                attempt == 1 ? 50 : 150, cancellationToken).ConfigureAwait(false);
        }

        if (outcome == DiaryKeyUnwrapOutcome.PlatformFailure)
        {
            // H1 invariant: a platform failure is never proof of
            // permanence. Retain the wrapped blob, the platform key
            // and the switch; fall back to the password this time
            // and let H2 self-heal / the next cold start retry.
            if (diaryKey is not null)
            {
                CryptographicOperations.ZeroMemory(diaryKey);
            }

            LogDiagnostic(
                "custody: retrieve result=TransientFailure"
                + (exceptionTypeName is null ? string.Empty : $" exception={exceptionTypeName}"));
            return DiaryKeyCustodyRetrieveResult.Fail(
                DiaryKeyCustodyRetrieveOutcome.TransientFailure);
        }

        if (diaryKey is null || diaryKey.Length != RememberedDiaryKeyFormat.DiaryKeySizeBytes)
        {
            // M5: plaintext that is not exactly one Diary Key is
            // permanent invalidation, never a session key.
            if (diaryKey is not null)
            {
                CryptographicOperations.ZeroMemory(diaryKey);
            }

            await ClearSerializedAsync(
                DiaryKeyCustodyClearReason.VerificationMismatch, cancellationToken)
                .ConfigureAwait(false);
            LogDiagnostic("custody: retrieve result=PermanentlyInvalidated");
            return DiaryKeyCustodyRetrieveResult.Fail(
                DiaryKeyCustodyRetrieveOutcome.PermanentlyInvalidated);
        }

        LogDiagnostic("custody: retrieve result=Retrieved");
        return new DiaryKeyCustodyRetrieveResult(
            DiaryKeyCustodyRetrieveOutcome.Retrieved, diaryKey);
    }

    private async Task ClearSerializedAsync(
        DiaryKeyCustodyClearReason reason,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ClearCoreAsync(reason, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> SetSuspendedAsync(
        bool suspended,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return true; // Nothing remembered, nothing to suspend.
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var read = await ReadStateFileAsync(cancellationToken).ConfigureAwait(false);
            switch (read.Kind)
            {
                case StateReadKind.Missing:
                    return true;
                case StateReadKind.IoFailure:
                    return false;
                case StateReadKind.Corrupt:
                    // A corrupt state file cannot carry a suspension
                    // promise; report failure so the caller degrades
                    // to clearing custody (review M3).
                    return false;
            }

            var state = read.State!;
            if (!state.Enabled || state.Suspended == suspended)
            {
                return true;
            }

            // M2: the suspension only lifts once a secure lock
            // screen exists again (the password entry that calls
            // this is the other half of the condition).
            if (!suspended && !HasSecureLockScreen())
            {
                return false;
            }

            try
            {
                await PersistStateAsync(state with { Suspended = suspended }, cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ClearAsync(
        CancellationToken cancellationToken = default,
        DiaryKeyCustodyClearReason reason = DiaryKeyCustodyClearReason.SwitchDisabled)
    {
        if (!IsSupported)
        {
            return true;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ClearCoreAsync(reason, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> ClearCoreAsync(
        DiaryKeyCustodyClearReason reason,
        CancellationToken cancellationToken)
    {
        var gone = true;
        try
        {
            if (File.Exists(_stateFilePath))
            {
                File.Delete(_stateFilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            gone = false;
        }

        try
        {
            await DeletePlatformKeyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            gone = false;
        }

        LogDiagnostic($"custody: clear reason={reason} gone={gone}");
        return gone;
    }

    private enum StateReadKind
    {
        Missing,
        Ok,
        Corrupt,
        IoFailure,
    }

    protected sealed record PersistedState(
        bool Enabled,
        bool Suspended,
        DiaryKeyCustodySecurityLevel Level,
        byte[]? Wrapped);

    private sealed record StateRead(StateReadKind Kind, PersistedState? State);

    private async Task<StateRead> ReadStateFileAsync(CancellationToken cancellationToken)
    {
        byte[] bytes;
        // Short bounded retry on IO failure: another instance
        // mid-write or an antivirus scan holding the file for a
        // few milliseconds must not fail a cold-start remembered
        // attempt whose wrapped key is perfectly healthy
        // (Windows occasional unlock page, 2026-12-20). Missing
        // and corrupt are verdicts, never retried.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (!File.Exists(_stateFilePath))
                {
                    LogDiagnostic("custody: state-read kind=Missing");
                    return new StateRead(StateReadKind.Missing, null);
                }

                bytes = await ReadStateFileBytesAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (FileNotFoundException)
            {
                LogDiagnostic("custody: state-read kind=Missing");
                return new StateRead(StateReadKind.Missing, null);
            }
            catch (DirectoryNotFoundException)
            {
                LogDiagnostic("custody: state-read kind=Missing");
                return new StateRead(StateReadKind.Missing, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogDiagnostic(
                    $"custody: state-read kind=IoFailure attempt={attempt} "
                    + $"exception={ex.GetType().FullName}");
                if (attempt >= 3)
                {
                    return new StateRead(StateReadKind.IoFailure, null);
                }

                await Task.Delay(
                    attempt == 1 ? 50 : 150, cancellationToken).ConfigureAwait(false);
            }
        }

        var read = TryParseState(bytes, out var state)
            ? new StateRead(StateReadKind.Ok, state)
            : new StateRead(StateReadKind.Corrupt, null);
        LogDiagnostic(
            $"custody: state-read kind={read.Kind}"
            + (read.State is { } parsed
                ? $" enabled={parsed.Enabled} suspended={parsed.Suspended} level={parsed.Level}"
                : string.Empty));
        return read;
    }

    private static bool TryParseState(byte[] bytes, out PersistedState? state)
    {
        state = null;
        if (bytes.Length < HeaderSizeBytes
            || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic)
            || bytes[4] != StateFormatVersion
            || bytes[7] != 0)
        {
            return false;
        }

        var flags = bytes[5];
        if ((flags & ~(FlagEnabled | FlagSuspended)) != 0)
        {
            return false;
        }

        var enabled = (flags & FlagEnabled) != 0;
        var suspended = (flags & FlagSuspended) != 0;
        if (suspended && !enabled)
        {
            return false;
        }

        var level = (DiaryKeyCustodySecurityLevel)bytes[6];
        if (!Enum.IsDefined(level))
        {
            return false;
        }

        if (!enabled)
        {
            if (bytes.Length != HeaderSizeBytes)
            {
                return false;
            }

            state = new PersistedState(false, false, DiaryKeyCustodySecurityLevel.Unknown, null);
            return true;
        }

        if (bytes.Length != HeaderSizeBytes + RememberedDiaryKeyFormat.WrappedSizeBytes)
        {
            return false;
        }

        var wrapped = bytes.AsSpan(HeaderSizeBytes).ToArray();
        if (!RememberedDiaryKeyFormat.IsWellFormed(wrapped))
        {
            return false;
        }

        state = new PersistedState(true, suspended, level, wrapped);
        return true;
    }

    /// <summary>
    /// Reads the raw state file bytes. Virtual as a test seam for
    /// transient IO-failure retry classification, mirroring
    /// <see cref="PersistStateAsync"/>.
    /// </summary>
    protected virtual Task<byte[]> ReadStateFileBytesAsync(
        CancellationToken cancellationToken) =>
        File.ReadAllBytesAsync(_stateFilePath, cancellationToken);

    /// <summary>
    /// Atomic replace: write the whole state to a temp file in the
    /// same directory, fsync it, then rename over the state file.
    /// The suspension flag therefore reaches durable storage before
    /// any lock that depends on it (review M3). Virtual as a test
    /// seam for persistence-failure classification.
    /// </summary>
    protected virtual async Task PersistStateAsync(
        PersistedState state,
        CancellationToken cancellationToken)
    {
        var bytes = new byte[HeaderSizeBytes + (state.Enabled ? RememberedDiaryKeyFormat.WrappedSizeBytes : 0)];
        Magic.CopyTo(bytes, 0);
        bytes[4] = StateFormatVersion;
        bytes[5] = (byte)((state.Enabled ? FlagEnabled : 0) | (state.Suspended ? FlagSuspended : 0));
        bytes[6] = (byte)state.Level;
        bytes[7] = 0;
        state.Wrapped?.CopyTo(bytes, HeaderSizeBytes);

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
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            // fsync before rename: a kill between the suspension
            // write and the lock must not resurrect automatic entry.
            stream.Flush(flushToDisk: true);
        }

        File.Move(tempPath, _stateFilePath, overwrite: true);
    }
}
