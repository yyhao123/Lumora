using System.Text;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;

namespace Shiguang.Core.Services;

/// <summary>Outcome of setting the diary password.</summary>
public enum DiaryPasswordSetupResult
{
    Success,
    TooShort,
    PasswordMismatch,
    NotAcknowledged,
    AlreadySetup,
}

/// <summary>Outcome of changing the diary password.</summary>
public enum DiaryPasswordChangeResult
{
    Success,
    TooShort,
    PasswordMismatch,
    WrongCurrentPassword,
    NotUnlocked,
}

/// <summary>Outcome of the close-encryption flow.</summary>
public sealed record DiaryCloseEncryptionResult(
    bool Success,
    int RemainingEncryptedRows,
    string? FailureReason);

/// <summary>
/// A plaintext backup built while unlocked: the document plus the ids
/// of entries that could not be decrypted (skipped, listed, never
/// exported as base64 — plan §六.1/§六.4).
/// </summary>
public sealed record DiaryPlaintextBackup(string Text, IReadOnlyList<Guid> SkippedEntryIds);

/// <summary>
/// The diary-encryption flows (Phase 3 B3, plan §四/§五.2): password
/// setup, password change, close-encryption, and the plaintext-backup
/// export. This is the orchestration layer — the cryptography lives in
/// <see cref="DiaryKeyMaterial"/> / <see cref="DiaryCrypto"/>, the key
/// lives in the session, the rows live in the bulk store.
///
/// Setup and the bulk job are two steps on purpose: the setup page
/// chains <see cref="SetupAsync"/> → <see cref="StartBulkEncryptionAsync"/>
/// (the plan's "setting the password triggers one background batch
/// job"), while tests and the close flow await the job directly.
/// </summary>
public interface IDiaryEncryptionService
{
    DiaryBulkEncryptionJob BulkJob { get; }

    /// <summary>
    /// The unlock-triggered FTS index rebuild (Phase 3 B4, plan
    /// §六.3): started after a successful unlock and after a bulk
    /// run completes, so encrypted rows become searchable again.
    /// </summary>
    DiarySearchIndexRebuildJob RebuildJob { get; }

    /// <summary>
    /// Sets the password for one book (C1, alignment plan §2.3):
    /// <paramref name="bookId"/> is the single-book placeholder — today
    /// callers pass the sole book's id (or <see cref="Guid.Empty"/> for
    /// legacy callers) and the single meta row binds to that book; a
    /// non-empty id that is not the sole book is a programming error and
    /// throws instead of silently encrypting the wrong book later.
    /// </summary>
    Task<DiaryPasswordSetupResult> SetupAsync(
        string password,
        string confirmation,
        bool forgetAcknowledged,
        CancellationToken cancellationToken = default,
        Guid bookId = default);

    /// <summary>Changes one book's password; <paramref name="bookId"/> as in <see cref="SetupAsync"/>.</summary>
    Task<DiaryPasswordChangeResult> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        string confirmation,
        CancellationToken cancellationToken = default,
        Guid bookId = default);

    /// <summary>
    /// Runs the forward bulk job to completion (or pause). The caller
    /// usually fire-and-forgets this after setup and watches
    /// <see cref="DiaryBulkEncryptionJob.ProgressChanged"/>.
    /// </summary>
    Task<DiaryBulkJobResult> StartBulkEncryptionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes encryption: reverse-decrypts the whole library, then —
    /// only when <c>COUNT(Encryption = 1) = 0</c> — deletes the key
    /// material row and locks. Any residual ciphertext row refuses the
    /// close (the material stays, nothing is lost).
    /// </summary>
    Task<DiaryCloseEncryptionResult> CloseEncryptionAsync(
        CancellationToken cancellationToken = default,
        Guid bookId = default);

    /// <summary>
    /// Builds the plaintext backup (the only export the app offers,
    /// plan §四.3): requires the unlocked state, warns that the file is
    /// plaintext, skips undecryptable entries and lists them. Throws
    /// <see cref="DiaryEncryptionLockedException"/> while locked.
    /// </summary>
    Task<DiaryPlaintextBackup> BuildPlaintextBackupAsync(
        CancellationToken cancellationToken = default,
        Guid bookId = default);
}

/// <inheritdoc cref="IDiaryEncryptionService"/>
public sealed class DiaryEncryptionService : IDiaryEncryptionService
{
    private readonly IDiaryEncryptionSession _session;
    private readonly IDiaryEncryptionMetaStore _metaStore;
    private readonly IDiaryBulkEncryptionStore _bulkStore;
    private readonly IDiaryRepository _repository;

    public DiaryBulkEncryptionJob BulkJob { get; }

    public DiarySearchIndexRebuildJob RebuildJob { get; }

    public DiaryEncryptionService(
        IDiaryEncryptionSession session,
        IDiaryEncryptionMetaStore metaStore,
        IDiaryBulkEncryptionStore bulkStore,
        IDiaryRepository repository,
        DiaryBulkEncryptionJob bulkJob,
        DiarySearchIndexRebuildJob rebuildJob)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _metaStore = metaStore ?? throw new ArgumentNullException(nameof(metaStore));
        _bulkStore = bulkStore ?? throw new ArgumentNullException(nameof(bulkStore));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        BulkJob = bulkJob ?? throw new ArgumentNullException(nameof(bulkJob));
        RebuildJob = rebuildJob ?? throw new ArgumentNullException(nameof(rebuildJob));
    }

    public async Task<DiaryPasswordSetupResult> SetupAsync(
        string password,
        string confirmation,
        bool forgetAcknowledged,
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        await EnsureSoleBookAsync(bookId, cancellationToken).ConfigureAwait(false);

        if (!forgetAcknowledged)
        {
            return DiaryPasswordSetupResult.NotAcknowledged;
        }

        if (DiaryPasswordPolicy.ValidateNewPassword(password, confirmation) is not null)
        {
            return !DiaryPasswordPolicy.IsLongEnough(password)
                ? DiaryPasswordSetupResult.TooShort
                : DiaryPasswordSetupResult.PasswordMismatch;
        }

        try
        {
            await _session.SetupAsync(password, cancellationToken: cancellationToken, bookId: bookId).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return DiaryPasswordSetupResult.AlreadySetup;
        }

        return DiaryPasswordSetupResult.Success;
    }

    public async Task<DiaryPasswordChangeResult> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        string confirmation,
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        await EnsureSoleBookAsync(bookId, cancellationToken).ConfigureAwait(false);

        if (!_session.IsUnlocked)
        {
            return DiaryPasswordChangeResult.NotUnlocked;
        }

        if (DiaryPasswordPolicy.ValidateNewPassword(newPassword, confirmation) is not null)
        {
            return !DiaryPasswordPolicy.IsLongEnough(newPassword)
                ? DiaryPasswordChangeResult.TooShort
                : DiaryPasswordChangeResult.PasswordMismatch;
        }

        var changed = await _session.ChangePasswordAsync(currentPassword, newPassword, cancellationToken: cancellationToken, bookId: bookId)
            .ConfigureAwait(false);
        return changed ? DiaryPasswordChangeResult.Success : DiaryPasswordChangeResult.WrongCurrentPassword;
    }

    public async Task<DiaryBulkJobResult> StartBulkEncryptionAsync(CancellationToken cancellationToken = default)
    {
        var (started, result) = await BulkJob.RunEncryptAsync(cancellationToken).ConfigureAwait(false);
        if (!started)
        {
            throw new InvalidOperationException("A bulk encryption job is already running.");
        }

        // Phase 3 B4 (plan §六.3): the rows this run just encrypted
        // had their index rows removed, so a completed bulk run
        // chains the FTS rebuild — fire-and-forget, like the unlock
        // path; a rebuild already running simply reports not-started.
        if (result.FinalState == DiaryBulkJobState.Completed)
        {
            _ = RebuildJob.RunAsync(CancellationToken.None);
        }

        return result;
    }

    public async Task<DiaryCloseEncryptionResult> CloseEncryptionAsync(
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        await EnsureSoleBookAsync(bookId, cancellationToken).ConfigureAwait(false);

        if (!_session.IsUnlocked)
        {
            return new DiaryCloseEncryptionResult(false, -1, "须先解锁日记才能关闭加密。");
        }

        var (started, _) = await BulkJob.RunDecryptAsync(cancellationToken).ConfigureAwait(false);
        if (!started)
        {
            return new DiaryCloseEncryptionResult(false, -1, "已有批量作业在运行，请等待它完成后再关闭加密。");
        }

        // The gate (plan §五.2, M9(f)): never delete the key material
        // while a ciphertext row remains — that row would be lost
        // forever. Undecryptable rows (corrupt envelope) fail their
        // reverse step and stay encrypted, so the gate catches them.
        var remaining = await _bulkStore.CountEncryptedRowsAsync(cancellationToken).ConfigureAwait(false);
        if (remaining > 0)
        {
            return new DiaryCloseEncryptionResult(
                false, remaining, $"仍有 {remaining} 篇未解密回明文，密钥材料未删除。");
        }

        await _metaStore.DeleteMetaAsync(cancellationToken).ConfigureAwait(false);
        await _session.ReloadMetaAsync(cancellationToken).ConfigureAwait(false);
        return new DiaryCloseEncryptionResult(true, 0, null);
    }

    public async Task<DiaryPlaintextBackup> BuildPlaintextBackupAsync(
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        await EnsureSoleBookAsync(bookId, cancellationToken).ConfigureAwait(false);

        if (_session.HasEncryption && !_session.IsUnlocked)
        {
            throw new DiaryEncryptionLockedException("The diary is locked. Unlock it before exporting a plaintext backup.");
        }

        var entries = await _repository.ListAsync(cancellationToken).ConfigureAwait(false);
        var skipped = new List<Guid>();
        var builder = new StringBuilder();
        builder.AppendLine("# 时光日记 · 明文备份");
        builder.AppendLine();
        builder.AppendLine(DiaryEncryptionCopy.PlaintextExportWarning);
        builder.AppendLine();

        foreach (var entry in entries)
        {
            // B4核对 (§六.1/§六.4): only an undecryptable row is
            // skipped — a genuinely empty encrypted entry decrypts
            // fine (DecryptionFailed false) and belongs in the backup
            // with its title and date. The earlier
            // "IsEncrypted && empty Content" clause also skipped
            // those, silently dropping them from the backup.
            if (entry.DecryptionFailed)
            {
                skipped.Add(entry.Id);
                continue;
            }

            var title = string.IsNullOrWhiteSpace(entry.Title) ? "无标题" : entry.Title.Trim();
            builder.Append("## ").Append(title).Append("（").Append(entry.DiaryDate.ToString("yyyy-MM-dd")).AppendLine("）");
            builder.AppendLine();
            builder.AppendLine(entry.Content);
            builder.AppendLine();
            builder.AppendLine("---");
            builder.AppendLine();
        }

        if (skipped.Count > 0)
        {
            builder.AppendLine($"（跳过 {skipped.Count} 篇无法解密的条目，未导出。）");
        }

        return new DiaryPlaintextBackup(builder.ToString(), skipped);
    }

    /// <summary>
    /// Single-book placeholder guard (C1 §2.3): the meta row, the bulk
    /// job and the session all belong to the sole diary book today. An
    /// explicit bookId must name that book; <see cref="Guid.Empty"/>
    /// (legacy callers) means the sole book. When multi-book lands, this
    /// becomes the per-book routing point instead of a guard.
    /// </summary>
    private async Task EnsureSoleBookAsync(Guid bookId, CancellationToken cancellationToken)
    {
        if (bookId == Guid.Empty)
        {
            return;
        }

        var book = await _repository.GetDefaultBookAsync(cancellationToken).ConfigureAwait(false);
        if (book.Id != bookId)
        {
            throw new ArgumentException(
                "The diary password flows are bound to the sole diary book today; the supplied bookId names a different book.",
                nameof(bookId));
        }
    }
}
