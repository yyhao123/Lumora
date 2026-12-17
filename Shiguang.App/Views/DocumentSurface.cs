using FuX.Core.Aot.Localization;
using Shiguang.App.ViewModels;
using Shiguang.Core.Attachments;

namespace Shiguang.App.Views;

/// <summary>The document surfaces <see cref="DiaryEditorView"/> can host.</summary>
public enum DocumentSurfaceKind
{
    /// <summary>The WebView rich-text shell (editor.html / editor.js).</summary>
    RichText,

    /// <summary>The vendored Vditor wysiwyg page (Markdown mode, production surface).</summary>
    Vditor,

    /// <summary>The native Avalonia whole-source TextBox (Markdown fallback surface).</summary>
    NativeMarkdown,
}

/// <summary>
/// One document surface of the diary editor, behind a single
/// contract (SOLID review item B1). <see cref="DiaryEditorView"/>
/// used to carry all three surfaces' state machines inline —
/// 1,800 lines, two near-identical gate/flush/drop boilerplates —
/// and the one time the two copies diverged (the Vditor gate
/// missing its DropQueuedScripts), queued insert scripts could
/// land in the NEXT entry. Each surface now owns its lifecycle
/// behind this interface and the view only selects and
/// orchestrates:
///
///  · the WebView surfaces own their
///    <see cref="EditorWebViewGate"/> (readiness, owed-work
///    coalescing, flush, abort-and-retry) and their page-message
///    handling;
///  · the native surface owns its undo/redo history, its
///    editing rules and its preview half;
///  · every surface answers the same save question
///    (<see cref="PullContentForSaveAsync"/>), so the view's save
///    and auto-save paths no longer branch per surface.
///
/// Adding a fourth surface means adding one adapter; the view's
/// selection matrix is the only place that learns about it.
/// </summary>
public interface IDocumentSurface
{
    /// <summary>Which surface this adapter hosts.</summary>
    DocumentSurfaceKind Kind { get; }

    /// <summary>
    /// Whether an auto-save tick may proceed while this surface is
    /// active. The rich shell requires its page to be loaded (its
    /// content lives in the page); the Markdown surfaces keep
    /// their source in the view-model, so their auto-save never
    /// waits on a page.
    /// </summary>
    bool IsReadyForAutoSave { get; }

    /// <summary>
    /// Push the view-model's current document into the surface
    /// (coalesced behind the page gate on the WebView surfaces;
    /// the native surface is bound, so this is a no-op there).
    /// </summary>
    Task ApplyDocumentAsync();

    /// <summary>
    /// Push the current editor appearance (fonts / palette) into
    /// the surface. No-op on surfaces without a page.
    /// </summary>
    Task ApplyAppearanceAsync();

    /// <summary>
    /// A new document was loaded into the view-model (entry switch
    /// or mode-switch conversion): the WebView surfaces re-apply
    /// the document; the native surface resets its per-document
    /// state (undo history, preview half).
    /// </summary>
    Task OnDocumentReloadedAsync();

    /// <summary>
    /// Bring the surface's authoritative content into the
    /// view-model ahead of a save. The rich surface fetches the
    /// page HTML into <see cref="DiaryEditorViewModel.EditorHtml"/>;
    /// the Vditor surface pulls its value ONLY when the page
    /// reported edits (an unedited document is never rewritten —
    /// see <see cref="VditorDocumentSync"/>); the native surface
    /// is bound, so this is a no-op there. After this call the
    /// view saves through the view-model alone.
    /// </summary>
    Task PullContentForSaveAsync();

    /// <summary>
    /// Run one editor command (an <see cref="EditorCommands"/>
    /// value) in this surface's own terms; commands a surface
    /// does not carry are ignored.
    /// </summary>
    Task ExecuteCommandAsync(string command);

    /// <summary>Insert plain text at the surface's caret.</summary>
    Task InsertTextAsync(string text);

    /// <summary>
    /// Whether the caret currently sits inside a table (tables
    /// phase 1: the table-operation group shows only while this is
    /// true). The WebView surfaces answer from the live page; the
    /// native surface from its caret and source.
    /// </summary>
    Task<bool> IsCaretInTableAsync();

    /// <summary>
    /// Raised when the caret's in-table state changes. The host
    /// view listens on every surface and reflects the active
    /// surface's state onto the table-operation group's visibility.
    /// </summary>
    event EventHandler<bool>? TableStateChanged;

    /// <summary>Insert an uploaded image at the surface's caret, in the surface's own form.</summary>
    Task InsertImageAsync(EditorImageInsertResult result);

    /// <summary>Insert an uploaded attachment at the surface's caret, in the surface's own form.</summary>
    Task InsertAttachmentAsync(EditorAttachmentInsertResult result);

    /// <summary>
    /// Drop one-shot work queued against the previous entry
    /// (inserts composed for it must never land in the next one).
    /// Owed document/appearance applies are NOT dropped: their
    /// payloads re-read from the new view-model at execution time.
    /// </summary>
    void DropQueuedScripts();
}

/// <summary>
/// What a document surface needs from its hosting view: the
/// current view-model (surfaces are long-lived across entry
/// switches, the view-model instance is not) and the active
/// editor palette.
/// </summary>
public interface IDocumentSurfaceHost
{
    /// <summary>The view-model the editor is currently bound to, or null between bindings.</summary>
    DiaryEditorViewModel? ViewModel { get; }

    /// <summary>The active editor palette (the view-model's, or the dark default while unbound).</summary>
    Theming.EditorPalette CurrentPalette { get; }

    /// <summary>
    /// True on the desktop writing-first paper: surfaces align to
    /// its 24px left axis (the Vditor page raises its inset floor
    /// from the mobile 18px to 24px and drops its toolbar rule).
    /// </summary>
    bool UseDesktopPaperLayout => false;
}

/// <summary>Shared text forms used by more than one surface.</summary>
public static class DocumentSurfaceText
{
    /// <summary>
    /// The Markdown form of an attachment card: a labelled link
    /// the render pipeline resolves exactly like the rich
    /// channel's card.
    /// </summary>
    public static string AttachmentMarkdown(EditorAttachmentInsertResult result)
    {
        var label = LocalizationService.Instance.GetFormatString("Export.Attachment", result.DisplayName);
        return $"[{label}]({result.StoredSource})";
    }
}
