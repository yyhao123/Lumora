namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// A diary content save was refused because the entry failed to
/// decrypt (Phase 3 B4.5, plan §六.1 / M12): the in-memory
/// <c>Content</c> is the empty placeholder, and writing it over the
/// stored ciphertext would destroy the entry. The caller must tell
/// the user the entry 「无法解密」 and keep it dirty — the stored
/// bytes stay untouched, and a fresh read saves normally once the
/// row is decryptable again. Never caught-and-retried with the same
/// placeholder.
/// </summary>
public sealed class DiaryDecryptionFailedException : InvalidOperationException
{
    public DiaryDecryptionFailedException(string message)
        : base(message)
    {
    }
}
