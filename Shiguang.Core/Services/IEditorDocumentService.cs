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
    /// (<c>![image](attachments/…)</c>) become data URIs
    /// (a downscaled thumbnail for large photos), because a
    /// WebView page (NavigateToString on Android, a file page under
    /// Assets on Windows) cannot resolve the relative stored path.
    /// The stored source itself is never rewritten.
    /// </summary>
    string ToDisplayMarkdown(string storedMarkdown);

    /// <summary>
    /// Inverse of <see cref="ToDisplayMarkdown"/> for source pulled
    /// back from the wysiwyg surface: a data-URI image whose bytes
    /// match a stored attachment file — or a display thumbnail
    /// derived from one — becomes the stored relative reference
    /// again, so saving never bloats the body with base64 (or a
    /// thumbnail) or churns the sync hash. Unmatched data URIs
    /// pass through.
    /// </summary>
    string FromDisplayMarkdown(string displayMarkdown, Guid? entryId = null);

    /// <summary>
    /// Display data URI (downscaled thumbnail for large photos)
    /// for one stored attachment reference, or null when it does
    /// not resolve. The insert path uses this so a picked photo
    /// enters the page small; the pull path maps it back.
    /// </summary>
    string? ToDisplayImageDataUri(string storedSource);
}
