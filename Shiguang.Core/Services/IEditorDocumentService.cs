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

    /// <summary>
    /// Markdown source as the wysiwyg/preview surface must see it:
    /// image references to stored attachments
    /// (<c>![image](attachments/…)</c>) become data URIs, because a
    /// WebView page (NavigateToString on Android, a file page under
    /// Assets on Windows) cannot resolve the relative stored path.
    /// The stored source itself is never rewritten.
    /// </summary>
    string ToDisplayMarkdown(string storedMarkdown);

    /// <summary>
    /// Inverse of <see cref="ToDisplayMarkdown"/> for source pulled
    /// back from the wysiwyg surface: a data-URI image whose bytes
    /// match a stored attachment file becomes the stored relative
    /// reference again, so saving never bloats the body with base64
    /// or churns the sync hash. Unmatched data URIs pass through.
    /// </summary>
    string FromDisplayMarkdown(string displayMarkdown, Guid? entryId = null);
}
