using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Core.Platform;

/// <summary>
/// Opens a stored local file with the operating system's handler —
/// the platform seam behind attachment-card taps (Phase 2 package C).
/// The app only stores files and hands them to the system; it never
/// renders or executes them itself. Returns <c>false</c> when the
/// file is missing or no system handler accepted it, so callers can
/// surface an honest failure instead of a dead tap.
/// </summary>
public interface IFileOpenService
{
    Task<bool> OpenFileAsync(string localPath, string? contentType = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens an encrypted attachment (stage 2) with the system
    /// handler WITHOUT writing a plaintext temp file. Android
    /// serves the decrypted bytes in memory through a
    /// grant-protected content provider; platforms with no such
    /// mechanism (desktop) return <c>false</c> and the caller
    /// surfaces the honest alternative (view in-app, or export —
    /// an export is plaintext and is labelled as such).
    /// </summary>
    Task<bool> OpenEncryptedAttachmentAsync(
        EncryptedAttachmentOpenRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

/// <summary>
/// Everything a platform opener needs to serve one encrypted
/// attachment's plaintext from memory: the ciphertext path, the
/// wrapped DEK and the unlocked session that unwraps it at read
/// time (a lock between tap and read fails the read, never serves
/// stale plaintext). The display name/type are what the receiving
/// app sees.
/// </summary>
public sealed record EncryptedAttachmentOpenRequest(
    Guid AttachmentId,
    Guid EntryId,
    string CiphertextPath,
    string FileName,
    string? ContentType,
    long? PlaintextSizeBytes,
    byte[] WrappedDek,
    IDiaryEncryptionSession Session)
{
    public Func<Task<byte[]>>? ReadPlaintextAsync { get; init; }
}
