namespace Shiguang.App.Views;

/// <summary>The kinds of script work the diary editor view owes its WebView.</summary>
public enum EditorWorkKind
{
    /// <summary>Push the view-model's current document into the page (setContentFromBase64).</summary>
    Document,

    /// <summary>Push the view-model's current font family/size into the page (setAppearance).</summary>
    Appearance,

    /// <summary>A one-shot script (format command, text/image insert), carried verbatim.</summary>
    Script,
}

/// <summary>One unit of WebView script work, in flush order.</summary>
public readonly record struct EditorWorkItem(EditorWorkKind Kind, string? Script)
{
    public static EditorWorkItem Document { get; } = new(EditorWorkKind.Document, null);

    public static EditorWorkItem Appearance { get; } = new(EditorWorkKind.Appearance, null);

    public static EditorWorkItem ForScript(string script) => new(EditorWorkKind.Script, script);
}

/// <summary>
/// Readiness gate between <see cref="DiaryEditorView"/> and its
/// NativeWebView's InvokeScript.
///
/// Why this exists (device crash, 2026-12-06 23:23, S23-class Android):
/// the view used to track readiness with a one-way latch
/// (<c>_isWebViewReady</c>) that was set on the first
/// NavigationCompleted / JS "ready" message and NEVER reset. The
/// editor view and its view-model are long-lived, but the platform
/// WebView adapter is not: on mobile the editor page collapses while
/// the entry-info page is open (so the native surface leaves
/// composition) and reappears afterwards, which tears the adapter
/// down and recreates it — starting a brand-new navigation with no
/// page loaded yet, while the latch still claimed "ready". A
/// LoadEntry in that window raised EditorDocumentReloadRequested,
/// passed the stale guard, and InvokeScript threw
/// InvalidOperationException ("Unable to invoke script before any
/// page was loaded") inside an async-void handler, which rethrew on
/// the dispatcher and killed the process.
///
/// The gate replaces the latch with an explicit state machine:
///
///  · Readiness follows the page, not history: MarkPageGone runs on
///    AdapterCreated (a new navigation is about to start),
///    NavigationStarted, AdapterDestroyed, ProcessTerminated and
///    failed navigations; MarkPageReady runs on a successful
///    NavigationCompleted and on the page's own JS "ready" message.
///  · Work requested while the page is gone is OWED, not dropped:
///    document and appearance applies coalesce into one pending
///    flag each (their payloads are read from the view-model at
///    execution time, so the flush always applies the LATEST
///    document — a reload requested three times while loading still
///    applies once, with the newest content); one-shot scripts
///    queue FIFO.
///  · DrainWork hands out the owed work in a fixed order —
///    document, appearance, then queued scripts — so an insert
///    queued during load lands in the loaded document, never in
///    the empty shell page that setContent is about to replace.
///  · If InvokeScript still reports the page gone mid-flush (the
///    last-resort net, e.g. a renderer death no event announced),
///    AbortWork re-pends the failed item and everything after it
///    and flips readiness off; the next ready transition retries.
///    The guard is the mechanism; the net only keeps a state lie
///    from becoming a crash.
///
/// Pure logic, no Avalonia types: the view wires NativeWebView
/// events to MarkPageReady/MarkPageGone and drives the flush; the
/// contract is unit-tested in Shiguang.Tests (EditorWebViewGateTests).
/// </summary>
public sealed class EditorWebViewGate
{
    private readonly List<string> _pendingScripts = [];
    private bool _documentApplyPending;
    private bool _appearanceApplyPending;

    /// <summary>True only while a page is actually loaded in the WebView.</summary>
    public bool IsPageReady { get; private set; }

    /// <summary>Number of one-shot scripts currently queued (diagnostics/tests).</summary>
    public int PendingScriptCount => _pendingScripts.Count;

    /// <summary>True while a document apply is owed (diagnostics/tests).</summary>
    public bool IsDocumentApplyPending => _documentApplyPending;

    /// <summary>True while an appearance apply is owed (diagnostics/tests).</summary>
    public bool IsAppearanceApplyPending => _appearanceApplyPending;

    /// <summary>
    /// True while any work is owed. Flush drivers re-check this
    /// after clearing their flushing flag: a request that arrived
    /// while the flag was still set saw "already flushing" and
    /// returned, so without the re-check it would sit pending
    /// with nobody left to drain it.
    /// </summary>
    public bool HasPendingWork =>
        _documentApplyPending || _appearanceApplyPending || _pendingScripts.Count > 0;

    /// <summary>A page finished loading (NavigationCompleted success, or the page's JS ready message).</summary>
    public void MarkPageReady() => IsPageReady = true;

    /// <summary>
    /// The page is gone or going: a new adapter/navigation started, the
    /// adapter was destroyed, the WebView process terminated, or a
    /// navigation failed. Owed work stays owed; it flushes on the next
    /// MarkPageReady.
    /// </summary>
    public void MarkPageGone() => IsPageReady = false;

    /// <summary>
    /// Request a document apply. Coalesced: any number of requests
    /// while the page is gone (or between drains) produce ONE apply,
    /// whose payload is read at execution time — always the latest
    /// document.
    /// </summary>
    public void RequestDocumentApply() => _documentApplyPending = true;

    /// <summary>Request an appearance apply. Coalesced like the document apply.</summary>
    public void RequestAppearanceApply() => _appearanceApplyPending = true;

    /// <summary>Queue a one-shot script (format command, text/image insert), FIFO.</summary>
    public void EnqueueScript(string script) => _pendingScripts.Add(script);

    /// <summary>
    /// Drop queued one-shot scripts without touching the owed
    /// document/appearance applies. Used when the view's view-model
    /// changes: an insert composed against the previous entry must
    /// never land in the next one, while the applies re-read their
    /// payloads from the NEW view-model at execution time and stay
    /// valid.
    /// </summary>
    public void DropQueuedScripts() => _pendingScripts.Clear();

    /// <summary>
    /// Take the owed work out of the gate, in flush order (document,
    /// appearance, scripts FIFO). Returns empty while the page is
    /// gone — the work stays owed — and empty when nothing is owed.
    /// </summary>
    public IReadOnlyList<EditorWorkItem> DrainWork()
    {
        if (!IsPageReady)
        {
            return [];
        }

        if (!_documentApplyPending && !_appearanceApplyPending && _pendingScripts.Count == 0)
        {
            return [];
        }

        var work = new List<EditorWorkItem>(_pendingScripts.Count + 2);
        if (_documentApplyPending)
        {
            work.Add(EditorWorkItem.Document);
            _documentApplyPending = false;
        }

        if (_appearanceApplyPending)
        {
            work.Add(EditorWorkItem.Appearance);
            _appearanceApplyPending = false;
        }

        foreach (var script in _pendingScripts)
        {
            work.Add(EditorWorkItem.ForScript(script));
        }

        _pendingScripts.Clear();
        return work;
    }

    /// <summary>
    /// A flush died partway (InvokeScript reported the page gone):
    /// re-pend the failed item and everything after it — document /
    /// appearance flags re-arm, scripts go back to the HEAD of the
    /// queue in their original relative order, ahead of anything
    /// queued since the drain — and mark the page gone so nothing
    /// else is handed out until the next ready transition.
    /// </summary>
    public void AbortWork(IReadOnlyList<EditorWorkItem> remaining)
    {
        IsPageReady = false;

        var scripts = new List<string>();
        foreach (var item in remaining)
        {
            switch (item.Kind)
            {
                case EditorWorkKind.Document:
                    _documentApplyPending = true;
                    break;
                case EditorWorkKind.Appearance:
                    _appearanceApplyPending = true;
                    break;
                case EditorWorkKind.Script:
                    if (item.Script is not null)
                    {
                        scripts.Add(item.Script);
                    }

                    break;
            }
        }

        if (scripts.Count > 0)
        {
            _pendingScripts.InsertRange(0, scripts);
        }
    }
}
