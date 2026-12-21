using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// Regression evidence for the diary editor's device crash
/// (2026-12-06 23:23, user-supplied crash log):
///
///   InvalidOperationException: Unable to invoke script before any
///   page was loaded. Listen for NavigationCompleted event.
///     at DiaryEditorView.ApplyCurrentDocumentAsync()
///     at DiaryEditorView.OnEditorDocumentReloadRequested(...)
///
/// Root cause, verified against the pre-fix code: the view tracked
/// WebView readiness with a one-way latch (_isWebViewReady) that was
/// set on the first NavigationCompleted / JS "ready" and NEVER
/// reset. The editor view and view-model are long-lived, but the
/// platform adapter is not — on mobile the editor page collapses
/// while the entry-info page is open (native surface leaves
/// composition) and the adapter is recreated when it reappears,
/// starting a new navigation with no page loaded while the latch
/// still claimed "ready". A LoadEntry in that window raised
/// EditorDocumentReloadRequested, passed the stale guard, and
/// InvokeScript threw inside an async-void handler, which rethrew
/// on the dispatcher and killed the process.
///
/// The fix is EditorWebViewGate: readiness follows the page
/// (AdapterCreated / NavigationStarted / AdapterDestroyed /
/// ProcessTerminated / failed navigation all mark it gone), work
/// requested while the page is gone is owed — document/appearance
/// applies coalesce (payload read at execution time, so the flush
/// applies the LATEST document), one-shot scripts queue FIFO — and
/// a mid-flush InvalidOperationException re-pends the remainder
/// instead of escaping.
///
/// Headless boundary, stated plainly: a real NativeWebView has no
/// platform adapter under the headless host, so the view's wiring
/// (events → gate calls, gate → InvokeScript) cannot be exercised
/// end to end here. What CAN be pinned is the whole contract at the
/// state-machine layer, which is where the defect lived: the latch
/// had no "gone" transition and no owed-work semantics at all. The
/// simulated flush below drives the gate with exactly the loop the
/// view runs (DrainWork → execute → AbortWork on
/// InvalidOperationException), with a fake executor standing in for
/// InvokeScript.
/// </summary>
public sealed class EditorWebViewGateTests
{
    // ---------------------------------------------------- deferral

    [Fact]
    public void ReloadRequestedBeforePageReady_ProducesNoWork_UntilReady()
    {
        var gate = new EditorWebViewGate();

        gate.RequestDocumentApply();

        Assert.False(gate.IsPageReady);
        Assert.Empty(gate.DrainWork());
        Assert.True(gate.IsDocumentApplyPending, "the request must be owed, not dropped");

        gate.MarkPageReady();
        var work = gate.DrainWork();

        Assert.Equal([EditorWorkItem.Document], work);
        Assert.Empty(gate.DrainWork());
    }

    [Fact]
    public void RepeatedReloadsWhilePageGone_CoalesceIntoOneApply()
    {
        var gate = new EditorWebViewGate();

        // Three entry switches while the adapter is being recreated:
        // three reload requests, but the page can only ever need the
        // LATEST document — the payload is read when the apply
        // executes, so one apply is the whole obligation.
        gate.RequestDocumentApply();
        gate.RequestDocumentApply();
        gate.RequestDocumentApply();
        gate.RequestAppearanceApply();
        gate.RequestAppearanceApply();

        gate.MarkPageReady();
        var work = gate.DrainWork();

        Assert.Equal([EditorWorkItem.Document, EditorWorkItem.Appearance], work);
    }

    [Fact]
    public void DeferredApply_ExecutesWithTheLatestPayload_NotTheRequestedOne()
    {
        var gate = new EditorWebViewGate();
        var currentDocument = "doc-at-request-time";
        var appliedPayloads = new List<string>();

        // Mirrors the view: the Document work item carries no
        // payload; the executor reads the CURRENT document when it
        // runs (DiaryEditorView reads _currentViewModel.EditorHtml
        // inside ExecuteWorkItemAsync).
        Task Execute(EditorWorkItem item)
        {
            if (item.Kind == EditorWorkKind.Document)
            {
                appliedPayloads.Add(currentDocument);
            }

            return Task.CompletedTask;
        }

        gate.RequestDocumentApply();
        currentDocument = "doc-after-two-more-entry-switches";

        gate.MarkPageReady();
        RunFlush(gate, Execute);

        Assert.Equal(["doc-after-two-more-entry-switches"], appliedPayloads);
    }

    // -------------------------------------------------- script queue

    [Fact]
    public void ScriptsQueuedWhilePageGone_FlushAfterDocumentAndAppearance_InFifoOrder()
    {
        var gate = new EditorWebViewGate();

        // Mobile insert-bar shape: the user taps insert buttons the
        // moment the editor page opens, before the first navigation
        // completes, and the entry load requests its applies in
        // between. The inserts must land in the LOADED document, so
        // the drain orders document → appearance → scripts FIFO.
        gate.EnqueueScript("insert-divider");
        gate.RequestDocumentApply();
        gate.EnqueueScript("insert-date");
        gate.RequestAppearanceApply();

        Assert.Empty(gate.DrainWork());

        gate.MarkPageReady();
        var work = gate.DrainWork();

        Assert.Equal(
            [
                EditorWorkItem.Document,
                EditorWorkItem.Appearance,
                EditorWorkItem.ForScript("insert-divider"),
                EditorWorkItem.ForScript("insert-date"),
            ],
            work);
    }

    [Fact]
    public void RequestsWhilePageReady_DrainImmediately()
    {
        var gate = new EditorWebViewGate();
        gate.MarkPageReady();

        gate.RequestDocumentApply();
        gate.EnqueueScript("exec-bold");

        var work = gate.DrainWork();
        Assert.Equal([EditorWorkItem.Document, EditorWorkItem.ForScript("exec-bold")], work);
        Assert.Empty(gate.DrainWork());
    }

    // ------------------------------------------------- page lifecycle

    [Fact]
    public void PageGoneAfterReady_DefersAgainUntilNextReady()
    {
        var gate = new EditorWebViewGate();
        gate.MarkPageReady();
        Assert.Empty(gate.DrainWork());

        // Adapter recreated (the crash window): readiness must fall
        // with the page — this transition is what the old latch did
        // not have.
        gate.MarkPageGone();
        gate.RequestDocumentApply();
        gate.EnqueueScript("insert-image");

        Assert.Empty(gate.DrainWork());

        gate.MarkPageReady();
        var work = gate.DrainWork();
        Assert.Equal([EditorWorkItem.Document, EditorWorkItem.ForScript("insert-image")], work);
    }

    [Fact]
    public void DropQueuedScripts_KeepsOwedAppliesForTheNewViewModel()
    {
        var gate = new EditorWebViewGate();

        gate.EnqueueScript("insert-meant-for-previous-entry");
        gate.RequestDocumentApply();
        gate.RequestAppearanceApply();

        // DataContext switch: inserts composed against the previous
        // entry are dropped; the applies survive because their
        // payloads re-read from the new view-model at execution.
        gate.DropQueuedScripts();

        gate.MarkPageReady();
        var work = gate.DrainWork();
        Assert.Equal([EditorWorkItem.Document, EditorWorkItem.Appearance], work);
    }

    // ------------------------------------------------ mid-flush death

    [Fact]
    public void AbortedFlush_RependsTheRemainderInOrder_AndMarksPageGone()
    {
        var gate = new EditorWebViewGate();
        gate.RequestDocumentApply();
        gate.RequestAppearanceApply();
        gate.EnqueueScript("script-x");
        gate.EnqueueScript("script-y");
        gate.MarkPageReady();
        var work = gate.DrainWork();
        Assert.Equal(4, work.Count);

        // Document executed; appearance reported the page gone.
        // Everything from the failed item on must be owed again.
        gate.AbortWork(work.Skip(1).ToList());

        Assert.False(gate.IsPageReady);
        Assert.True(gate.IsAppearanceApplyPending);
        Assert.False(gate.IsDocumentApplyPending, "the executed document apply is not owed twice");
        Assert.Equal(2, gate.PendingScriptCount);

        // A script queued after the abort lines up BEHIND the
        // re-pended ones, not ahead of them.
        gate.EnqueueScript("script-z");
        gate.MarkPageReady();
        var retried = gate.DrainWork();

        Assert.Equal(
            [
                EditorWorkItem.Appearance,
                EditorWorkItem.ForScript("script-x"),
                EditorWorkItem.ForScript("script-y"),
                EditorWorkItem.ForScript("script-z"),
            ],
            retried);
    }

    [Fact]
    public async Task SimulatedFlush_PageDiesMidFlush_NothingEscapes_AndTheNextReadyCompletesTheWork()
    {
        var gate = new EditorWebViewGate();
        var executed = new List<string>();
        var dieOnScript = "insert-image";

        // Fake InvokeScript: records executions, and reports the
        // page gone (the exact exception Avalonia throws) for one
        // chosen script — the renderer-death-without-an-event case
        // the gate's AbortWork net exists for.
        Task Execute(EditorWorkItem item)
        {
            var label = item.Kind == EditorWorkKind.Script ? item.Script! : item.Kind.ToString();
            if (label == dieOnScript)
            {
                throw new InvalidOperationException("Unable to invoke script before any page was loaded.");
            }

            executed.Add(label);
            return Task.CompletedTask;
        }

        gate.RequestDocumentApply();
        gate.EnqueueScript("insert-divider");
        gate.EnqueueScript(dieOnScript);
        gate.EnqueueScript("insert-date");
        gate.MarkPageReady();

        // The flush loop the view runs: the exception must be
        // contained here — in the real view this is the difference
        // between re-pending the work and the process dying inside
        // an async-void event handler.
        await RunFlushAsync(gate, Execute);

        Assert.Equal(["Document", "insert-divider"], executed);
        Assert.False(gate.IsPageReady);
        Assert.Equal(2, gate.PendingScriptCount);

        // The page comes back (the platform reloads it after the
        // renderer death): the owed remainder completes, in order.
        dieOnScript = "<none>";
        gate.MarkPageReady();
        await RunFlushAsync(gate, Execute);

        Assert.Equal(["Document", "insert-divider", "insert-image", "insert-date"], executed);
        Assert.Empty(gate.DrainWork());
    }

    [Fact]
    public void HasPendingWork_TracksOwedWorkForPostFlushRecheck()
    {
        var gate = new EditorWebViewGate();
        Assert.False(gate.HasPendingWork);

        gate.RequestAppearanceApply();
        Assert.True(gate.HasPendingWork);

        gate.MarkPageReady();
        Assert.Single(gate.DrainWork());
        Assert.False(gate.HasPendingWork);

        gate.EnqueueScript("insert-date");
        Assert.True(gate.HasPendingWork);
        gate.DropQueuedScripts();
        Assert.False(gate.HasPendingWork);
    }

    // ------------------------------------------------------ helpers

    /// <summary>
    /// The view's flush loop (DiaryEditorView.FlushGateAsync),
    /// mirrored over a fake executor: drain while ready, execute in
    /// order, and on InvalidOperationException re-pend the failed
    /// item and everything after it.
    /// </summary>
    private static void RunFlush(EditorWebViewGate gate, Func<EditorWorkItem, Task> execute)
        => RunFlushAsync(gate, execute).GetAwaiter().GetResult();

    private static async Task RunFlushAsync(EditorWebViewGate gate, Func<EditorWorkItem, Task> execute)
    {
        while (gate.IsPageReady)
        {
            var work = gate.DrainWork();
            if (work.Count == 0)
            {
                break;
            }

            for (var i = 0; i < work.Count; i++)
            {
                try
                {
                    await execute(work[i]);
                }
                catch (InvalidOperationException)
                {
                    gate.AbortWork(work.Skip(i).ToList());
                    break;
                }
            }
        }
    }
}
