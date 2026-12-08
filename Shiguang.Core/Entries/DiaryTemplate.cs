namespace Shiguang.Core.Entries;

/// <summary>
/// A diary template (Phase 2 package B).
///
/// Model decisions (architecture review point):
/// - Templates are their own aggregate, NOT diary entries: a template
///   never appears in lists, calendars, statistics or search, and an
///   entry created from a template is a plain independent entry (no
///   back-reference — editing or deleting the template afterwards
///   never touches entries already created from it).
/// - <see cref="Content"/> uses the SAME stored format as
///   <see cref="Entities.DiaryEntry.Content"/> (the editor's
///   normalized HTML), so applying a template is just seeding a new
///   entry's Content and letting the editor bridge's document channel
///   (setContentFromBase64) carry it into the WebView — no format
///   conversion anywhere. (The pre-Phase-2 DiaryTemplate record held
///   Markdown, from before the editor settled on stored HTML; that
///   shape is gone.)
/// - Built-in templates carry a stable <see cref="Key"/> and are
///   seeded by the template service on first use; user templates have
///   a null key. Built-ins cannot be edited or deleted (duplicate one
///   by creating an entry from it and saving that entry as a new
///   template). At most one template has <see cref="IsDefault"/> set;
///   the plain "new entry" action applies it.
/// </summary>
public sealed record DiaryTemplate(
    Guid Id,
    string? Key,
    string Name,
    string Content,
    bool IsBuiltIn,
    bool IsDefault,
    int SortOrder,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
