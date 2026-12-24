using System.Text.Json;

namespace Shiguang.App.Views;

/// <summary>
/// The C# ↔ JavaScript contract of the Vditor page — a parallel
/// channel next to <see cref="EditorBridgeMessages"/> (the rich-text
/// shell): the rich channel's tables stay untouched, this page
/// carries its own. The JS mirror of this table lives at the top of
/// <c>Assets/Editor/Vditor/vditor-init.js</c>; the protocol tests pin
/// the two against each other. C# → JS invocations are built only by
/// <see cref="VditorScript"/> against <c>window.shiguangVditor</c>.
/// </summary>
public static class VditorBridgeMessages
{
    /// <summary>The Vditor instance finished initialising (its <c>after</c> callback fired).</summary>
    public const string VditorReady = "vditor-ready";

    /// <summary>The user edited the document; payload carries the full current Markdown source.</summary>
    public const string VditorContentChanged = "vditor-content-changed";

    /// <summary>
    /// The caret/selection moved; payload carries whether it sits
    /// inside a table (tables phase 1: drives the table-operation
    /// group's visibility, mirroring the rich channel's selection
    /// state). The page posts only on change.
    /// </summary>
    public const string VditorSelectionChanged = "vditor-selection-changed";

    /// <summary>An attachment link (attachments/…) was tapped; payload carries its stored href.</summary>
    public const string VditorAttachmentOpen = "vditor-attachment-open";

    /// <summary>
    /// A diagnostic line from the page (long-press selection
    /// gesture timeline, 2026-12-21); payload carries event
    /// metadata only — never diary text. The host writes it to
    /// the diagnostic log verbatim (length-capped).
    /// </summary>
    public const string VditorDiagnostic = "vditor-diagnostic";

    /// <summary>
    /// The in-page selection toolbar's copy/cut: payload carries
    /// the selected text for the host clipboard (execCommand
    /// copy is unreliable in the Android WebView).
    /// </summary>
    public const string VditorClipboardCopy = "vditor-clipboard-copy";

    /// <summary>
    /// The in-page selection toolbar's paste: the host reads its
    /// clipboard and answers with <see cref="VditorScript.PasteText"/>
    /// (page-side paste is blocked in WebView).
    /// </summary>
    public const string VditorClipboardPaste = "vditor-clipboard-paste";
}

/// <summary>
/// Builds every C# → JS invocation sent to the Vditor page.
/// Arguments are JSON-encoded exactly like <see cref="EditorScript"/>:
/// a JSON string literal is a valid JS string literal, so arbitrary
/// user text can never break out of the call.
/// </summary>
public static class VditorScript
{
    /// <summary>The argument-free value pull used by save / auto-save (dirty-gated by the view).</summary>
    public const string GetValue = "window.shiguangVditor.getValue();";

    /// <summary>
    /// Trimmed length of the page value, for apply read-back
    /// verification. Pulling the full value back just to check it
    /// is non-empty re-transferred the whole document — megabytes
    /// of inlined images — on every open (slow-open, 2026-12-20).
    /// </summary>
    public const string GetValueTrimmedLength =
        "(window.shiguangVditor.getValue() || '').trim().length;";

    /// <summary>Push a whole document (Base64 of its UTF-8 source) into the page.</summary>
    public static string SetContentFromBase64(string base64Payload)
        => $"window.shiguangVditor.setContentFromBase64({Json(base64Payload)});";

    /// <summary>
    /// Chunked variant for large documents (an inlined image makes
    /// the display source megabytes): a single multi-megabyte
    /// InvokeScript string can fail silently in the platform
    /// WebView, leaving a blank editor. Parts accumulate in a page
    /// variable; the final script applies the joined payload and
    /// answers exactly like <see cref="SetContentFromBase64"/>.
    /// </summary>
    public static IReadOnlyList<string> SetContentFromBase64Chunked(string base64Payload)
    {
        const int chunkSize = 128 * 1024;
        if (base64Payload.Length <= chunkSize)
        {
            return [SetContentFromBase64(base64Payload)];
        }

        var scripts = new List<string> { "window.__shiguangContentParts = [];" };
        for (var offset = 0; offset < base64Payload.Length; offset += chunkSize)
        {
            var length = Math.Min(chunkSize, base64Payload.Length - offset);
            scripts.Add(
                $"window.__shiguangContentParts.push({Json(base64Payload.Substring(offset, length))});");
        }

        scripts.Add(
            "(function(){var r=window.shiguangVditor.setContentFromBase64(" +
            "window.__shiguangContentParts.join(''));window.__shiguangContentParts=[];return r;})();");
        return scripts;
    }

    public static string SetTheme(Theming.EditorPalette palette)
        => $"window.shiguangVditor.setTheme({JsonSerializer.Serialize(palette, EditorJsonContext.Default.EditorPalette)});";

    /// <summary>
    /// Host chrome axis: desktop paper raises the page's inset
    /// floor to 24px (the shared left axis) and drops the toolbar
    /// rule; mobile keeps its 18px inset and toolbar hairline.
    /// </summary>
    /// <summary>Editor font stack + size for the writing surface.</summary>
    public static string SetFontFamily(string cssStack, int fontSize)
        => $"window.shiguangVditor.setFontFamily({Json(cssStack)}, {fontSize});";

    public static string SetDesktopChrome(bool desktop)
        => $"window.shiguangVditor.setDesktopChrome({(desktop ? "true" : "false")});";

    /// <summary>Run a Vditor toolbar action by name (mobile keyboard panels; toolbar row hidden).</summary>
    public static string ExecToolbar(string name)
        => $"window.shiguangVditor.execToolbar({Json(name)});";

    /// <summary>Focus the writing surface (caret + soft keyboard) when a just-created entry opens.</summary>
    public const string FocusEditor = "window.shiguangVditor.focusEditor();";

    /// <summary>Insert Markdown source at the caret (the insert bar while the Vditor page is active).</summary>
    public static string InsertValue(string markdown)
        => $"window.shiguangVditor.insertValue({Json(markdown)});";

    /// <summary>Insert clipboard text at the selection toolbar's snapshotted range.</summary>
    public static string PasteText(string text)
        => $"window.shiguangVditor.pasteText({Json(text)});";

    /// <summary>Whether the caret sits inside a table (the table-operation group's visibility query).</summary>
    public const string IsCaretInTable = "window.shiguangVditor.isCaretInTable();";

    /// <summary>
    /// Run one table operation on the wysiwyg DOM (row-above,
    /// row-below, column-left, column-right, delete-row,
    /// delete-column, delete-table). The page reports the fresh
    /// value afterwards, so the dirty gate sees it like an edit.
    /// </summary>
    public static string TableOp(string operation)
        => $"window.shiguangVditor.tableOp({Json(operation)});";

    private static string Json(string value) => JsonSerializer.Serialize(value, EditorJsonContext.Default.String);
}

/// <summary>
/// The dirty gate between the Vditor page and the save paths:
/// Vditor's serializer normalises an edited document wholesale on
/// the first save, so a document the user never touched must never
/// be pulled back at all — pulling <c>getValue()</c> on an unedited
/// document would rewrite its bytes with the normalised form. The
/// view feeds this tracker from the page's messages:
///
///  · <see cref="NoteContentChanged"/> — the page reported a user
///    edit (its <c>input</c> callback). Reports arriving while a
///    document apply is in flight are dropped: a programmatic
///    <c>setValue</c> is not an edit (Vditor also runs it with
///    enableInput:false, so this is a second net, not the mechanism).
///  · <see cref="BeginApply"/> / <see cref="EndApply"/> — a document
///    push into the page. A completed apply re-baselines the tracker:
///    the page now holds exactly the view-model's source.
///  · <see cref="ShouldPullForSave"/> — the only question the save
///    paths ask. Dirty + page ready → pull the authoritative value;
///    anything else → save what the view-model already holds (its
///    source is kept current by the content-changed reports, and an
///    unedited document stays byte-identical by construction).
///
/// Pure logic, no Avalonia types; unit-tested in Shiguang.Tests.
/// </summary>
public sealed class VditorDocumentSync
{
    /// <summary>True while the page holds edits the last save has not pulled.</summary>
    public bool IsDirty { get; private set; }

    /// <summary>True while a document apply is being pushed into the page.</summary>
    public bool IsApplying { get; private set; }

    /// <summary>A document apply starts: reports from the page are stale until it lands.</summary>
    public void BeginApply() => IsApplying = true;

    /// <summary>
    /// A document apply landed (or failed and re-pended — the caller
    /// re-applies on the next ready transition): the tracker
    /// re-baselines to the view-model's source.
    /// </summary>
    public void EndApply()
    {
        IsApplying = false;
        IsDirty = false;
    }

    /// <summary>The page reported a user edit. Ignored while an apply is in flight.</summary>
    public void NoteContentChanged()
    {
        if (!IsApplying)
        {
            IsDirty = true;
        }
    }

    /// <summary>
    /// A save path pulled the page's value into the view-model: the
    /// page no longer holds unpulled edits.
    /// </summary>
    public void NotePulled() => IsDirty = false;

    /// <summary>The save paths' only question: pull the page's value before saving?</summary>
    public bool ShouldPullForSave(bool isPageReady) => IsDirty && isPageReady;
}

/// <summary>
/// Verification for one document apply into the Vditor page
/// (blank-editor incident, 2026-12-18: word count present, body
/// empty, occasional). The apply used to be fire-and-forget: the
/// gate's owed-work flag was consumed by the flush even when the
/// script never landed — a lost <c>vditor-ready</c> message (the
/// Vditor surface, unlike the rich shell, had no
/// NavigationCompleted fallback), a JS exception inside
/// <c>setValue</c>, or <c>window.shiguangVditor</c> not yet defined
/// all left a loaded toolbar over an empty document with nothing
/// owed and no retry until the next entry switch.
///
/// The page now answers <c>setContentFromBase64</c> with
/// <c>'applied'</c> (setValue ran) or <c>'pending'</c> (editor not
/// initialised yet; the source is parked and the ready transition
/// re-applies). Anything else — null, empty, an exception result —
/// means the document did not land. After an <c>'applied'</c> the
/// host also reads the value back: a non-empty source whose page
/// value is whitespace-only did not land either, whatever the
/// script claimed. Failures schedule a bounded delayed re-apply
/// instead of being silently consumed.
///
/// Pure logic, no Avalonia types; unit-tested in Shiguang.Tests.
/// </summary>
public static class VditorApplyVerification
{
    /// <summary>Delayed re-applies allowed per document before giving up (diagnostic line left).</summary>
    public const int MaxRetries = 5;

    /// <summary>True when the page acknowledged the document ('applied' or parked 'pending').</summary>
    public static bool IsAccepted(string? scriptResult)
        => scriptResult is not null &&
           (scriptResult.Contains("applied", StringComparison.Ordinal) ||
            scriptResult.Contains("pending", StringComparison.Ordinal));

    /// <summary>True only for the parked answer: read-back verification must wait for ready.</summary>
    public static bool IsPending(string? scriptResult)
        => scriptResult is not null && scriptResult.Contains("pending", StringComparison.Ordinal);

    /// <summary>
    /// A non-empty source must not read back whitespace-only. An
    /// empty source legitimately reads back empty; a source of
    /// pure markup that serialises away (e.g. an HTML comment) is
    /// the accepted false-positive cost — the bounded retry ends
    /// with a diagnostic line, never a loop.
    /// </summary>
    public static bool NeedsRetry(string expectedSource, string? pageValue)
        => !string.IsNullOrWhiteSpace(expectedSource) && string.IsNullOrWhiteSpace(pageValue);

    /// <summary>
    /// Length-only form of <see cref="NeedsRetry"/>: the page
    /// reports its trimmed value length instead of the value
    /// itself, so verifying a multi-megabyte image document does
    /// not transfer it back across the bridge. A negative length
    /// means the length could not be read — treated as landed,
    /// never as a reason to re-push the whole document.
    /// </summary>
    public static bool NeedsRetryByLength(string expectedSource, int pageTrimmedLength)
        => !string.IsNullOrWhiteSpace(expectedSource) && pageTrimmedLength == 0;

    /// <summary>Whether failure number <paramref name="failures"/> (1-based) may schedule another re-apply.</summary>
    public static bool ShouldScheduleRetry(int failures) => failures >= 1 && failures <= MaxRetries;
}

/// <summary>
/// Wire shape of one JS → C# message on the Vditor channel
/// (discriminated by <see cref="Type"/>; see
/// <see cref="VditorBridgeMessages"/>). Deserialized with the
/// source-generated <see cref="EditorJsonContext"/> (Web defaults —
/// the same options the reflection call used before trimming
/// phase 2). Moved out of DiaryEditorView so the generated context
/// can name the type.
/// </summary>
public sealed class VditorBridgeMessage
{
    public string Type { get; set; } = string.Empty;

    public string? Source { get; set; }

    /// <summary>Whether the caret sits inside a table (vditor-selection-changed only).</summary>
    public bool InTable { get; set; }

    /// <summary>Stored attachment href (vditor-attachment-open only).</summary>
    public string? Href { get; set; }

    /// <summary>Diagnostic metadata line (vditor-diagnostic only); never diary text.</summary>
    public string? Detail { get; set; }

    /// <summary>Selected text for the host clipboard (vditor-clipboard-copy only).</summary>
    public string? Text { get; set; }
}
