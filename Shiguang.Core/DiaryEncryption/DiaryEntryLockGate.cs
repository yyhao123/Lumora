using Shiguang.Core.Entities;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// Pure lock predicates only (Phase 3 B4, plan §六/§六.4; C2 review
/// R3): this type never routes, presents or holds a pending action —
/// that is the shells' book-gate coordination. Call sites may ask the
/// predicate, but the unlock request itself is a typed intent the
/// shell owns (see BookUnlockIntent in the App layer).
/// </summary>
public static class DiaryEntryLockGate
{
    /// <summary>True when a diary password exists and the session is currently locked.</summary>
    public static bool IsLocked(IDiaryEncryptionSession? session)
    {
        return session is { HasEncryption: true, IsUnlocked: false };
    }

    /// <summary>
    /// The whole-book gate predicate (C2, D1): encryption is set up
    /// and the book is not unlocked, so book surfaces (diary /
    /// favorites / search tabs, recycle bin, whole-book export) show
    /// the book login page instead of any diary-derived content —
    /// regardless of whether an individual row is ciphertext yet.
    /// </summary>
    public static bool IsBookLocked(IDiaryEncryptionSession? session) => IsLocked(session);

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
