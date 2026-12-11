using Shiguang.Core.Entities;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// The single "does this entry need the unlock page first?" decision
/// (Phase 3 B4, plan §六/§六.4): an encrypted row while the diary is
/// locked. Plaintext rows never need it; the unlocked state never
/// needs it. Every open / reading / export / copy / share gate in both
/// shells calls this so the rule cannot drift apart per call site.
/// </summary>
public static class DiaryEntryLockGate
{
    /// <summary>True when a diary password exists and the session is currently locked.</summary>
    public static bool IsLocked(IDiaryEncryptionSession? session)
    {
        return session is { HasEncryption: true, IsUnlocked: false };
    }

    /// <summary>
    /// True when opening (or reading / exporting / copying / sharing)
    /// <paramref name="entry"/> must go through the unlock page first:
    /// the row is ciphertext and the diary is locked.
    /// </summary>
    public static bool RequiresUnlock(DiaryEntry entry, IDiaryEncryptionSession? session)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.IsEncrypted && IsLocked(session);
    }
}
