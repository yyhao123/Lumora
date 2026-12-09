using System.Globalization;
using System.Text.Json;

namespace Shiguang.App.Views;

/// <summary>
/// Builds every C# → JS invocation the diary editor view sends to the
/// WebView (Phase 2 package A). Arguments are passed structurally:
/// each string argument is encoded with <see cref="JsonSerializer"/>
/// (a JSON string literal is a valid JS string literal), so quotes,
/// backslashes, newlines and arbitrary user text can never break out
/// of the call — the hand-rolled EscapeJs quoting this replaces had
/// exactly that class of bug surface. The invoked functions are the
/// host surface defined at the bottom of editor.js
/// (<c>window.shiguang</c>); this factory and that registry are the
/// whole C# → JS contract, mirrored by the protocol tests.
/// </summary>
public static class EditorScript
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The argument-free content pull used by save / auto-save.</summary>
    public const string GetContent = "window.shiguang.getContent();";

    /// <summary>The MD channel's content pull (save / auto-save in Markdown mode).</summary>
    public const string GetMdSource = "window.shiguang.getMdSource();";

    /// <summary>Select the visible channel root: 'rich' or 'markdown' (design §4.1).</summary>
    public static string SetDocumentMode(string mode)
        => $"window.shiguang.setDocumentMode({Json(mode)});";

    /// <summary>Load a whole Markdown document (Base64 of its UTF-8 source + document epoch).</summary>
    public static string SetMarkdownDocument(string base64Payload, long epoch)
        => $"window.shiguang.setMarkdownDocument({Json(base64Payload)}, {epoch.ToString(CultureInfo.InvariantCulture)});";

    /// <summary>Deliver one block's rendered HTML + span map back to the page (design §3.2).</summary>
    public static string ApplyMdBlockHtml(long blockId, long epoch, string htmlBase64, string spanMapJson)
        => $"window.shiguang.applyMdBlockHtml({blockId.ToString(CultureInfo.InvariantCulture)}, {epoch.ToString(CultureInfo.InvariantCulture)}, {Json(htmlBase64)}, {Json(spanMapJson)});";

    /// <summary>Run one MD command in the page (batch 2 operators; unknown names ignored by the page).</summary>
    public static string ExecMd(string command)
        => $"window.shiguang.execMd({Json(command)});";

    /// <summary>Push a whole document (Base64 of its UTF-8 HTML) into the page.</summary>
    public static string SetContentFromBase64(string base64Payload)
        => $"window.shiguang.setContentFromBase64({Json(base64Payload)});";

    /// <summary>Push the editor font family / size into the page.</summary>
    public static string SetAppearance(string fontFamily, int fontSize)
        => $"window.shiguang.setAppearance({Json(fontFamily)}, {fontSize.ToString(CultureInfo.InvariantCulture)});";

    /// <summary>
    /// Push the active global theme palette into the page (Phase 2
    /// package F). The palette record serializes to a JSON object
    /// whose keys the page's setTheme maps onto its CSS variables.
    /// </summary>
    public static string SetTheme(Theming.EditorPalette palette)
        => $"window.shiguang.setTheme({JsonSerializer.Serialize(palette, JsonOptions)});";

    /// <summary>Run one <see cref="EditorCommands"/> command in the page.</summary>
    public static string Exec(string command)
        => $"window.shiguang.exec({Json(command)});";

    /// <summary>Insert plain text at the caret.</summary>
    public static string InsertText(string text)
        => $"window.shiguang.insertText({Json(text)});";

    /// <summary>Insert an image at the caret (display source + stored source).</summary>
    public static string InsertImage(string displaySource, string alt, string storedSource)
        => $"window.shiguang.insertImage({Json(displaySource)}, {Json(alt)}, {Json(storedSource)});";

    /// <summary>Insert an attachment card at the caret (attachment id + display name + formatted size + stored href).</summary>
    public static string InsertAttachment(string attachmentId, string displayName, string sizeText, string storedSource)
        => $"window.shiguang.insertAttachment({Json(attachmentId)}, {Json(displayName)}, {Json(sizeText)}, {Json(storedSource)});";

    private static string Json(string value) => JsonSerializer.Serialize(value, JsonOptions);
}
