namespace Shiguang.App.Views;

/// <summary>
/// The C# ↔ JavaScript contract of the WebView diary editor — the single
/// canonical definition of every bridge message type and every exec command
/// name. The editor itself is the HTML/JS shell in the embedded resources
/// <c>Assets/Editor/editor.html</c> + <c>editor.js</c> (loaded by
/// <see cref="EditorShell"/>); its script carries the mirror image of
/// these two tables (<c>BridgeMessage</c> / <c>EditorCommand</c> const
/// objects at the top of the script). The XAML toolbar buttons in
/// DiaryEditorView.axaml carry the command names in their <c>Tag</c>
/// attributes — the third surface of the same table.
///
/// Rules for changing the protocol:
/// 1. Add or rename a value here AND in the JS mirror table in the same
///    change. The two tables are the whole contract; nothing else in the
///    codebase may hard-code a message type or command name.
/// 2. Unknown message types arriving from JS are ignored by the C# side;
///    unknown commands sent to JS are ignored by <c>exec()</c>. Both sides
///    fail silently by design (a keystroke must never crash the editor),
///    which is exactly why the names live in one place: a drift between
///    the tables shows up as a dead button, not an error.
///
/// Message flow:
/// - JS → C#: JSON objects posted through the platform WebView bridge,
///   discriminated by <c>type</c> (see <see cref="EditorBridgeMessages"/>).
///   Payload fields: <c>html</c> (content-changed), <c>dataUrl</c> +
///   <c>mimeType</c> (paste-image / drop-image), <c>selectionState</c>
///   (selection-state, an object of booleans keyed by command name),
///   <c>attachmentId</c> (attachment-open).
/// - C# → JS: script invocations on <c>window.shiguang</c> —
///   <c>setContentFromBase64(base64)</c>, <c>getContent()</c>,
///   <c>setAppearance(fontFamily, fontSize)</c>,
///   <c>setTheme(paletteJson)</c> (global theme sync, Phase 2 F),
///   <c>exec(command)</c>
///   (see <see cref="EditorCommands"/>), <c>insertText(text)</c>,
///   <c>insertImage(url, alt, storedSource)</c>,
///   <c>insertAttachment(id, name, sizeText, href)</c>. Invocations are built
///   ONLY by <see cref="EditorScript"/> with JSON-encoded arguments;
///   document HTML is only ever pushed as Base64. Command dispatch is
///   table-driven on both sides (this table + the JS
///   <c>ExecHandlers</c> registry): adding a command is one const here,
///   one mirror const and one handler entry in editor.js.
/// </summary>
public static class EditorBridgeMessages
{
    /// <summary>The editor shell has loaded and is ready for content.</summary>
    public const string Ready = "ready";

    /// <summary>The document HTML changed (typing, exec commands, inserts).</summary>
    public const string ContentChanged = "content-changed";

    /// <summary>An image was pasted; payload carries its data URL.</summary>
    public const string PasteImage = "paste-image";

    /// <summary>An image file was dropped; payload carries its data URL.</summary>
    public const string DropImage = "drop-image";

    /// <summary>The caret/selection formatting state changed (toolbar highlighting).</summary>
    public const string SelectionState = "selection-state";

    /// <summary>An attachment card was tapped; payload carries the attachment id (Phase 2 package C).</summary>
    public const string AttachmentOpen = "attachment-open";
}

/// <summary>
/// Command names accepted by the JS editor's <c>window.shiguang.exec()</c>.
/// Sent from the desktop menus and toolbar, and from the mobile insert
/// bar, always through <c>DiaryEditorViewModel.RequestEditorCommand</c>.
/// </summary>
public static class EditorCommands
{
    /// <summary>Focus the body surface (caret + soft keyboard) — sent when a just-created entry opens.</summary>
    public const string Focus = "focus";
    public const string Undo = "undo";
    public const string Redo = "redo";
    public const string Heading = "heading";
    public const string Bold = "bold";
    public const string Italic = "italic";
    public const string Strike = "strike";
    public const string Bullet = "bullet";
    public const string Numbered = "numbered";
    public const string Quote = "quote";
    public const string Code = "code";
    public const string Divider = "divider";

    // Tables (phase 1): insert + row/column/delete operations.
    // The rich surface runs them as JS DOM operations (see
    // ExecHandlers in editor.js); the Markdown surfaces translate
    // the same names to source transforms.
    public const string TableInsert = "insert-table";
    public const string TableRowAbove = "insert-table-row-above";
    public const string TableRowBelow = "insert-table-row-below";
    public const string TableColumnLeft = "insert-table-column-left";
    public const string TableColumnRight = "insert-table-column-right";
    public const string TableRowDelete = "delete-table-row";
    public const string TableColumnDelete = "delete-table-column";
    public const string TableDelete = "delete-table";
}

/// <summary>
/// Wire shape of one JS → C# message on the rich-text channel
/// (discriminated by <see cref="Type"/>; see
/// <see cref="EditorBridgeMessages"/>). Deserialized with the
/// source-generated <see cref="EditorJsonContext"/> (Web defaults —
/// the same options the reflection call used before trimming
/// phase 2). Moved out of DiaryEditorView so the generated context
/// can name the type.
/// </summary>
public sealed class EditorBridgeMessage
{
    public string Type { get; set; } = string.Empty;

    public string? Html { get; set; }

    public string? DataUrl { get; set; }

    public EditorSelectionState? SelectionState { get; set; }

    // Attachment channel payload (attachment-open).
    public string? AttachmentId { get; set; }
}

/// <summary>Wire shape of the selection-state payload (toolbar highlighting booleans keyed by command).</summary>
public sealed class EditorSelectionState
{
    public bool Heading { get; set; }

    public bool Bold { get; set; }

    public bool Italic { get; set; }

    public bool Strike { get; set; }

    public bool Bullet { get; set; }

    public bool Numbered { get; set; }

    public bool Quote { get; set; }

    public bool Code { get; set; }

    /// <summary>Whether the caret sits inside a &lt;table&gt; (tables phase 1: drives the table-operation group's visibility).</summary>
    public bool InTable { get; set; }
}
