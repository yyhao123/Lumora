namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// A diary content save was refused because the diary is locked (or
/// its key material is missing). The caller must prompt for unlock
/// (plan §六.5): the entry is NOT written, NOT written as plaintext,
/// and NOT kept as a memory/disk draft — it stays dirty in the editor
/// and the next save retries after unlock.
/// </summary>
public sealed class DiaryEncryptionLockedException : InvalidOperationException
{
    public DiaryEncryptionLockedException(string message)
        : base(message)
    {
    }
}
