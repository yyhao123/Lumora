using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IEditorDocumentService
{
    EditorDocumentStatus GetStatus(string content, bool isDirty);

    /// <summary>
    /// Status for a Markdown-mode entry (Phase 2 package D): the same
    /// character / word / line counts, computed over the Markdown
    /// source reduced to plain text so syntax markers do not inflate
    /// the numbers.
    /// </summary>
    EditorDocumentStatus GetMarkdownStatus(string markdownSource, bool isDirty);

    string ToEditableHtml(string storedContent);

    string NormalizeStoredHtml(string editorHtml);
}
