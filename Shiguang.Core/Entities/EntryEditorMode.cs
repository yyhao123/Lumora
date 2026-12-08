namespace Shiguang.Core.Entities;

/// <summary>
/// The editing mode a diary entry is authored in (Phase 2 package D).
/// Persisted as its integer value in DiaryEntries.EditorMode; pre-v11
/// rows are all <see cref="RichText"/> by construction (the column
/// defaults to 0). The stored <see cref="DiaryEntry.Content"/> is HTML
/// for RichText entries and raw Markdown source for Markdown entries —
/// the mode is what tells every consumer (editor, statistics, export,
/// reading view) how to interpret the content.
/// </summary>
public enum EntryEditorMode
{
    RichText = 0,
    Markdown = 1,
}
