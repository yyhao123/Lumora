namespace Shiguang.Core.Entities;

public sealed class DiaryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Title { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    /// <summary>
    /// The mode this entry is authored in (Phase 2 package D). Decides
    /// how <see cref="Content"/> is interpreted: stored HTML for
    /// <see cref="EntryEditorMode.RichText"/>, raw Markdown source for
    /// <see cref="EntryEditorMode.Markdown"/>. Remembered per entry —
    /// reopening an entry restores the mode it was written in.
    /// </summary>
    public EntryEditorMode EditorMode { get; set; } = EntryEditorMode.RichText;

    /// <summary>
    /// The calendar date this entry belongs to. Deliberately separate from
    /// <see cref="CreatedAt"/> so back-dated entries and multiple entries per
    /// day work: lists and the calendar filter on DiaryDate.
    /// default(DateOnly) means "unset"; the repository fills it from
    /// CreatedAt when persisting.
    /// </summary>
    public DateOnly DiaryDate { get; set; }

    public Guid BookId { get; set; }

    public Guid? CategoryId { get; set; }

    /// <summary>
    /// The user directory this entry belongs to (exactly one).
    /// Defaults to the life-diary directory; knowledge-directory
    /// entries stay out of the diary timeline/statistics. Moving an
    /// entry between directories is a user-only action — it changes
    /// the AI authorization boundary, so external AI clients can
    /// never move entries.
    /// </summary>
    public Guid DirectoryId { get; set; } = DirectoryDefaults.LifeDiaryId;

    /// <summary>
    /// Who created the entry: "user", "import", or "ai:&lt;clientId&gt;"
    /// for entries written through the AI access layer. Rendered as a
    /// source badge (e.g. 「Codex 写入」) so AI-written knowledge is
    /// never mistaken for the user's own writing.
    /// </summary>
    public string Source { get; set; } = EntrySources.User;

    public string? Mood { get; set; }

    public string? Weather { get; set; }

    public bool IsPinned { get; set; }

    public bool IsFavorite { get; set; }

    /// <summary>Soft-delete marker. Null = live entry; set = recycled (recycle-bin UI arrives in a later phase).</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>
    /// L7 freeze (Phase 3 B2, plan §六.1): the single encryption marker —
    /// there is exactly one name for it, and it maps to the
    /// <c>DiaryEntries.Encryption</c> column (0 = plaintext,
    /// 1 = AES-256-GCM envelope in <see cref="Content"/>). No second
    /// field (no <c>Encryption</c> property alongside this one) exists
    /// anywhere: the repository reads/writes the column into this
    /// property, and every other layer only ever sees this name.
    /// </summary>
    public bool IsEncrypted { get; set; }

    /// <summary>
    /// Transient read state, never persisted: true when this row is
    /// encrypted and decryption failed under the current key (tampered
    /// ciphertext, ciphertext moved to another entry, unknown key
    /// version). The UI renders 「无法解密」 for such rows; <see
    /// cref="Content"/> stays empty and the stored ciphertext is never
    /// overwritten or deleted (plan §六.1).
    /// </summary>
    public bool DecryptionFailed { get; set; }

    /// <summary>
    /// Transient read state, never persisted: false when this instance
    /// came from a metadata-only list read (unlock-performance fix) —
    /// <see cref="Content"/> was never selected or decrypted and is
    /// empty, NOT the entry's real body. A full save of such an
    /// instance is refused by the repository so the empty placeholder
    /// can never overwrite the stored body/ciphertext; open the entry
    /// through <c>GetByIdAsync</c> to hydrate it first. Metadata-only
    /// updates (pin/favorite/category/…) stay allowed. Defaults true:
    /// freshly authored and fully-read entries carry their content.
    /// </summary>
    public bool ContentLoaded { get; set; } = true;

    /// <summary>Word count of the plain-text content, maintained by the repository on save.</summary>
    public int WordCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
