using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Attachments;
using Shiguang.Infrastructure.Data;

namespace Shiguang.App.Views;

/// <summary>
/// The Vditor surface: a second WebView hosting the vendored
/// Vditor wysiwyg page — the production Markdown surface on both
/// shells. Owns its own gate and dirty tracker: the page's
/// lifecycle is independent of the rich shell's (either adapter
/// can be recreated while the other lives), and its save
/// semantics are dirty-gated (see <see cref="VditorDocumentSync"/>).
/// One of the three <see cref="IDocumentSurface"/> adapters the
/// editor view orchestrates (SOLID review item B1) — before the
/// abstraction this gate ran on a copy of the rich surface's
/// boilerplate inside the view, and the copy is where
/// DropQueuedScripts was once forgotten.
/// </summary>
public sealed class VditorSurfaceAdapter : IDocumentSurface
{
    private readonly NativeWebView _webView;
    private readonly IDocumentSurfaceHost _host;
    private readonly Func<bool> _isActive;
    private readonly EditorWebViewGate _gate = new();
    private readonly VditorDocumentSync _sync = new();
    private bool _isFlushing;
    private int _applyFailures;
    private int _appliedGeneration = -1;
    private string? _appliedSourceHash;

    public VditorSurfaceAdapter(NativeWebView webView, IDocumentSurfaceHost host, Func<bool> isActive)
    {
        _webView = webView;
        _host = host;
        _isActive = isActive;
        _webView.AdapterCreated += OnAdapterCreated;
        _webView.AdapterDestroyed += OnAdapterDestroyed;
        _webView.NavigationStarted += OnNavigationStarted;
        _webView.NavigationCompleted += OnNavigationCompleted;
        _webView.ProcessTerminated += OnProcessTerminated;
        _webView.WebMessageReceived += OnWebMessageReceived;
    }

    public DocumentSurfaceKind Kind => DocumentSurfaceKind.Vditor;

    /// <summary>Tables phase 1: raised when the page reports the caret entering or leaving a table.</summary>
    public event EventHandler<bool>? TableStateChanged;

    /// <summary>
    /// Raised when a document apply lands in the page (or the page
    /// is lost): the host re-evaluates whether the pane may show —
    /// it stays hidden while the page holds a previous entry's
    /// document (stale-content incident, 2026-12-20).
    /// </summary>
    public event EventHandler? DocumentApplied;

    /// <summary>
    /// The view-model document generation the page currently
    /// holds, or -1 while no page / no landed apply. Compared
    /// against <see cref="DiaryEditorViewModel.DocumentGeneration"/>
    /// by the host's visibility matrix.
    /// </summary>
    public int AppliedGeneration => _appliedGeneration;

    private void NotePageGone()
    {
        _gate.MarkPageGone();
        if (_appliedGeneration != -1)
        {
            _appliedGeneration = -1;
            _appliedSourceHash = null;
            DocumentApplied?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The Markdown source lives in the view-model (kept current
    /// by the page's edit reports), so auto-save never waits on
    /// the page.
    /// </summary>
    public bool IsReadyForAutoSave => true;

    /// <summary>Asks the live page whether the caret sits inside a table; false while no page is loaded.</summary>
    public async Task<bool> IsCaretInTableAsync()
    {
        if (!_gate.IsPageReady)
        {
            return false;
        }

        try
        {
            var raw = await _webView.InvokeScript(VditorScript.IsCaretInTable);
            var trimmed = raw?.Trim();
            return trimmed is not null &&
                (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(trimmed, "\"true\"", StringComparison.OrdinalIgnoreCase));
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// One-shot scripts currently queued for the Vditor page
    /// (inserts composed while no page is loaded). Exposed so the
    /// wiring tests can prove insert routing on hosts where the
    /// WebView never becomes ready; on device the queue drains the
    /// moment the page reports ready.
    /// </summary>
    public int PendingScriptCount => _gate.PendingScriptCount;

    public Task ApplyDocumentAsync()
    {
        // Coalesced like the rich gate: repeated requests while
        // the page is loading produce ONE apply, of the latest
        // document.
        _gate.RequestDocumentApply();
        return FlushGateAsync();
    }

    public Task ApplyAppearanceAsync()
    {
        _gate.RequestAppearanceApply();
        return FlushGateAsync();
    }

    public Task OnDocumentReloadedAsync()
    {
        // A fresh entry gets a fresh retry budget.
        _applyFailures = 0;
        return ApplyDocumentAsync();
    }

    /// <summary>
    /// The dirty-gated pull behind every save path: only a page
    /// that reported user edits is asked for its (authoritative,
    /// possibly normalised) value. An unedited document is never
    /// pulled, so its stored bytes survive a save untouched.
    /// </summary>
    public async Task PullContentForSaveAsync()
    {
        var viewModel = _host.ViewModel;
        if (viewModel is null || !_sync.ShouldPullForSave(_gate.IsPageReady))
        {
            return;
        }

        var value = await GetVditorValueAsync();
        viewModel.AcceptPulledMarkdownSource(value);
        _sync.NotePulled();
    }

    public async Task ExecuteCommandAsync(string command)
    {
        // The insert bar's commands, inserted into the Vditor
        // page as Markdown source at its caret. Commands the page
        // does not take from the host are ignored.
        switch (command)
        {
            case EditorCommands.Focus:
                await ExecuteScriptAsync(VditorScript.FocusEditor);
                break;
            case EditorCommands.Divider:
                await ExecuteScriptAsync(VditorScript.InsertValue("\n\n---\n\n"));
                break;
            case EditorCommands.Code:
                await ExecuteScriptAsync(VditorScript.InsertValue("\n```\n\n```\n"));
                break;
            case EditorCommands.TableInsert:
                // Vditor's own path: the pipe-table skeleton is
                // inserted as Markdown source and rendered as a
                // table by the page itself.
                await ExecuteScriptAsync(VditorScript.InsertValue(
                    "\n\n" + Shiguang.Core.Text.MarkdownTableEditing.Skeleton + "\n\n"));
                break;
            case EditorCommands.TableRowAbove:
                await ExecuteScriptAsync(VditorScript.TableOp("row-above"));
                break;
            case EditorCommands.TableRowBelow:
                await ExecuteScriptAsync(VditorScript.TableOp("row-below"));
                break;
            case EditorCommands.TableColumnLeft:
                await ExecuteScriptAsync(VditorScript.TableOp("column-left"));
                break;
            case EditorCommands.TableColumnRight:
                await ExecuteScriptAsync(VditorScript.TableOp("column-right"));
                break;
            case EditorCommands.TableRowDelete:
                await ExecuteScriptAsync(VditorScript.TableOp("delete-row"));
                break;
            case EditorCommands.TableColumnDelete:
                await ExecuteScriptAsync(VditorScript.TableOp("delete-column"));
                break;
            case EditorCommands.Undo:
            case EditorCommands.Redo:
            case EditorCommands.Heading:
            case EditorCommands.Bold:
            case EditorCommands.Italic:
            case EditorCommands.Strike:
            case EditorCommands.Bullet:
            case EditorCommands.Numbered:
            case EditorCommands.Quote:
                await ExecuteScriptAsync(VditorScript.ExecToolbar(command));
                break;
            case EditorCommands.TableDelete:
                await ExecuteScriptAsync(VditorScript.TableOp("delete-table"));
                break;
        }
    }

    public Task InsertTextAsync(string text) => ExecuteScriptAsync(VditorScript.InsertValue(text));

    public Task InsertImageAsync(EditorImageInsertResult result) =>
        // Display form (data URI): the page cannot resolve the
        // stored relative path. The pull path maps it back to
        // result.StoredSource by byte identity before saving.
        ExecuteScriptAsync(VditorScript.InsertValue($"![image]({result.DisplaySource})"));

    public Task InsertAttachmentAsync(EditorAttachmentInsertResult result) =>
        ExecuteScriptAsync(VditorScript.InsertValue(DocumentSurfaceText.AttachmentMarkdown(result)));

    public void DropQueuedScripts() => _gate.DropQueuedScripts();

    /// <summary>Queue a one-shot script for the page and flush what can run now.</summary>
    public Task ExecuteScriptAsync(string script)
    {
        _gate.EnqueueScript(script);
        return FlushGateAsync();
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        // Same contract as the rich shell: a (re)created adapter
        // is a brand-new navigation, so no page is scriptable
        // until the page itself reports ready.
        NotePageGone();
        if (OperatingSystem.IsWindows())
        {
            _webView.Navigate(VditorShell.WindowsPageUri);
        }
        else
        {
            _webView.NavigateToString(VditorShell.LoadPageHtml());
        }
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        NotePageGone();
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        NotePageGone();
    }

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        // Fallback ready signal (blank-editor incident 2026-12-18):
        // the rich shell always had this second trigger, the Vditor
        // surface relied on the page's vditor-ready message alone —
        // one lost message (bridge not yet injected when after()
        // fired, or no view-model bound at that moment) left a
        // loaded toolbar over an empty document, nothing owed, no
        // retry. NavigationCompleted may fire before Vditor itself
        // initialises; the page parks the source ('pending') and
        // the ready transition re-applies, so the double trigger is
        // idempotent.
        if (!e.IsSuccess)
        {
            NotePageGone();
            return;
        }

        CrashLog.Step("vditor-apply: navigation-completed");
        _gate.MarkPageReady();
        _gate.RequestAppearanceApply();
        await ApplyDocumentAsync();
    }

    private void OnProcessTerminated(object? sender, WebViewProcessTerminatedEventArgs e)
    {
        NotePageGone();
    }

    private async void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Body))
        {
            return;
        }

        VditorBridgeMessage? message;
        try
        {
            message = JsonSerializer.Deserialize(e.Body, EditorJsonContext.Default.VditorBridgeMessage);
        }
        catch
        {
            return;
        }

        if (message is null)
        {
            return;
        }

        // The ready transition is gate state, not view-model state:
        // it must land even when no view-model is bound yet, or the
        // owed document apply stays pending forever behind a page
        // that already loaded (blank-editor incident 2026-12-18).
        // Page diagnostics (long-press selection timeline) go
        // straight to the log, view-model or not; metadata only,
        // length-capped so a page bug cannot flood the log.
        if (message.Type == VditorBridgeMessages.VditorDiagnostic)
        {
            if (!string.IsNullOrWhiteSpace(message.Detail))
            {
                var detail = message.Detail.Length > 200
                    ? message.Detail[..200]
                    : message.Detail;
                CrashLog.Step($"vditor-diag: {detail}");
            }

            return;
        }

        // Selection-toolbar clipboard: the page cannot read or
        // reliably write the system clipboard from WebView, so
        // the host does it through the TopLevel clipboard.
        if (message.Type == VditorBridgeMessages.VditorClipboardCopy)
        {
            var clipboard = TopLevel.GetTopLevel(_webView)?.Clipboard;
            CrashLog.Step($"vditor-clipboard: copy len={message.Text?.Length ?? 0} clipboard={(clipboard is null ? "null" : "ok")}");
            if (clipboard is not null && !string.IsNullOrEmpty(message.Text))
            {
                await clipboard.SetTextAsync(message.Text);
            }

            return;
        }

        if (message.Type == VditorBridgeMessages.VditorClipboardPaste)
        {
            var clipboard = TopLevel.GetTopLevel(_webView)?.Clipboard;
            var text = clipboard is null ? null : await clipboard.TryGetTextAsync();
            CrashLog.Step($"vditor-clipboard: paste len={text?.Length ?? 0} clipboard={(clipboard is null ? "null" : "ok")}");
            if (!string.IsNullOrEmpty(text))
            {
                await ExecuteScriptAsync(VditorScript.PasteText(text));
            }

            return;
        }

        if (message.Type == VditorBridgeMessages.VditorReady)
        {
            CrashLog.Step("vditor-apply: vditor-ready");
            _gate.MarkPageReady();
            _gate.RequestAppearanceApply();
            await ApplyDocumentAsync();
            return;
        }

        var viewModel = _host.ViewModel;
        if (viewModel is null)
        {
            return;
        }

        switch (message.Type)
        {

            case VditorBridgeMessages.VditorContentChanged:
                if (!_isActive() || message.Source is null)
                {
                    return;
                }

                _sync.NoteContentChanged();
                if (!_sync.IsApplying)
                {
                    // Keep the view-model's source current: entry
                    // switches and the dirty indicator read it, and
                    // a save that finds the page gone still saves
                    // the latest reported text.
                    viewModel.AcceptPulledMarkdownSource(message.Source);
                }

                break;

            case VditorBridgeMessages.VditorSelectionChanged:
                TableStateChanged?.Invoke(this, message.InTable);
                break;

            case VditorBridgeMessages.VditorAttachmentOpen:
                if (_isActive() && !string.IsNullOrWhiteSpace(message.Href))
                {
                    await viewModel.OpenAttachmentByPathAsync(message.Href);
                }

                break;
        }
    }

    /// <summary>
    /// The Vditor counterpart of the rich surface's flush: drains
    /// the gate's owed work while it reports a loaded page, with
    /// the same abort-and-retry net.
    /// </summary>
    private async Task FlushGateAsync()
    {
        if (_isFlushing)
        {
            return;
        }

        _isFlushing = true;
        try
        {
            while (_gate.IsPageReady)
            {
                var work = _gate.DrainWork();
                if (work.Count == 0)
                {
                    break;
                }

                for (var i = 0; i < work.Count; i++)
                {
                    try
                    {
                        await ExecuteWorkItemAsync(work[i]);
                    }
                    catch (InvalidOperationException)
                    {
                        var remaining = new List<EditorWorkItem>(work.Count - i);
                        for (var j = i; j < work.Count; j++)
                        {
                            remaining.Add(work[j]);
                        }

                        _gate.AbortWork(remaining);
                        break;
                    }
                }
            }
        }
        finally
        {
            _isFlushing = false;
        }

        // A request that arrived while _isFlushing was still set
        // returned early trusting this flush to pick it up; if it
        // landed after the final drain, it is still pending now
        // and nobody else will drain it — flush again.
        if (_gate.IsPageReady && _gate.HasPendingWork)
        {
            await FlushGateAsync();
        }
    }

    private async Task ExecuteWorkItemAsync(EditorWorkItem item)
    {
        switch (item.Kind)
        {
            case EditorWorkKind.Document:
                if (_host.ViewModel is not { IsMarkdownMode: true } viewModel)
                {
                    return;
                }

                // Dedup: NavigationCompleted and the page's own
                // vditor-ready both request an apply, and every
                // appearance flush drains owed document work — for
                // an image-bearing entry each redundant apply
                // re-inlined and re-pushed megabytes (slow-open,
                // 2026-12-20). Same page, same generation, same
                // stored source, no unpulled edits: the page
                // already holds this document.
                var generation = viewModel.DocumentGeneration;
                var sourceHash = SourceHash(viewModel.MarkdownSource);
                if (_appliedGeneration == generation
                    && _appliedSourceHash == sourceHash
                    && !_sync.IsDirty)
                {
                    return;
                }

                _sync.BeginApply();
                var applyWatch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    // Conversion off the UI thread: a cache-miss
                    // thumbnail generation (decode + scale + encode)
                    // blocked the UI for hundreds of ms inside the
                    // apply, freezing the open animation (slow-open,
                    // 2026-12-20). The pane stays hidden behind the
                    // generation gate until the apply lands, so the
                    // wait shows the previous surface, never a stale
                    // document. If the entry changed under us, drop
                    // this apply and re-owe one for the new document.
                    var convertWatch = System.Diagnostics.Stopwatch.StartNew();
                    var (source, payload) = await Task.Run(() =>
                    {
                        var display = viewModel.DisplayMarkdownSource;
                        if (OperatingSystem.IsWindows())
                        {
                            // Recover pasted Mermaid in the editor without dirtying the saved entry.
                            display = MarkdownMermaidRecovery.RecoverNestedFlowcharts(display);
                        }

                        return (display,
                            Convert.ToBase64String(Encoding.UTF8.GetBytes(display)));
                    });
                    var convertMs = convertWatch.ElapsedMilliseconds;
                    if (viewModel.DocumentGeneration != generation
                        || SourceHash(viewModel.MarkdownSource) != sourceHash)
                    {
                        CrashLog.Step(
                            $"vditor-apply: superseded generation={generation} " +
                            $"current={viewModel.DocumentGeneration} convertMs={convertMs}");
                        _gate.RequestDocumentApply();
                        return;
                    }
                    // Shape-only diagnostic (lengths/counts, never
                    // content): distinguishes an unresolved
                    // attachment reference from a data-URI document
                    // whose apply never landed.
                    CrashLog.Step(
                        $"vditor-apply: sourceLength={source.Length} " +
                        $"dataImages={CountOccurrences(source, "](data:")} " +
                        $"attachmentRefs={CountOccurrences(source, "attachments/")} " +
                        $"htmlImages={CountOccurrences(source, "<img")}");
                    var scripts = VditorScript.SetContentFromBase64Chunked(payload);
                    var injectWatch = System.Diagnostics.Stopwatch.StartNew();
                    string? result = null;
                    foreach (var script in scripts)
                    {
                        result = await _webView.InvokeScript(script);
                    }
                    var injectMs = injectWatch.ElapsedMilliseconds;
                    if (!VditorApplyVerification.IsAccepted(result))
                    {
                        // The script did not land (JS exception, or
                        // window.shiguangVditor not defined yet):
                        // the owed flag is already consumed, so
                        // schedule a bounded delayed re-apply
                        // instead of leaving a blank editor.
                        NoteApplyFailure($"not-accepted result={(result is null ? "null" : "other")} sourceLength={source.Length}");
                    }
                    else if (!VditorApplyVerification.IsPending(result))
                    {
                        // 'applied': read back the trimmed LENGTH
                        // only. A non-empty source reading back
                        // empty never landed, whatever the script
                        // claimed. ('pending' parks the source; the
                        // ready transition re-applies and verifies
                        // then.) Pulling the full value here used to
                        // transfer the whole image-bearing document
                        // back across the bridge on every open.
                        var pageLength = await GetPageValueTrimmedLengthAsync();
                        if (VditorApplyVerification.NeedsRetryByLength(source, pageLength))
                        {
                            NoteApplyFailure($"readback-empty sourceLength={source.Length}");
                        }
                        else
                        {
                            _applyFailures = 0;
                            _appliedGeneration = generation;
                            _appliedSourceHash = sourceHash;
                            CrashLog.Step(
                                $"vditor-apply: landed generation={generation} " +
                                $"sourceLength={source.Length} chunks={scripts.Count} " +
                                $"convertMs={convertMs} injectMs={injectMs} " +
                                $"elapsedMs={applyWatch.ElapsedMilliseconds}");
                            DocumentApplied?.Invoke(this, EventArgs.Empty);
                        }
                    }
                }
                finally
                {
                    _sync.EndApply();
                }

                break;

            case EditorWorkKind.Appearance:
                await _webView.InvokeScript(VditorScript.SetTheme(_host.CurrentPalette));
                if (_host.ViewModel is { } appearanceViewModel)
                {
                    await _webView.InvokeScript(VditorScript.SetFontFamily(
                        EditorFont.CssStack(appearanceViewModel.SelectedFontFamily),
                        appearanceViewModel.SelectedFontSize));
                }
                await _webView.InvokeScript(VditorScript.SetDesktopChrome(_host.UseDesktopPaperLayout));
                break;

            case EditorWorkKind.Script:
                if (item.Script is not null)
                {
                    await _webView.InvokeScript(item.Script);
                }

                break;
        }
    }

    /// <summary>
    /// One document apply did not land. Leaves a diagnostic line
    /// (lengths only, never content) and schedules a bounded
    /// delayed re-apply on the UI thread; the delay keeps a
    /// persistently failing page from spinning the flush loop.
    /// </summary>
    private void NoteApplyFailure(string detail)
    {
        _applyFailures++;
        CrashLog.Step($"vditor-apply: failure #{_applyFailures} {detail}");
        if (!VditorApplyVerification.ShouldScheduleRetry(_applyFailures))
        {
            CrashLog.Step("vditor-apply: retry budget exhausted; document stays in view-model");
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            Dispatcher.UIThread.Post(() => _ = ApplyDocumentAsync());
        });
    }

    /// <summary>
    /// Trimmed length of the page's own value, with NO view-model
    /// fallback — the read-back verification must see the page as
    /// it is. -1 when the length cannot be read (page gone /
    /// unparsable): verification treats that as landed rather than
    /// re-pushing a possibly multi-megabyte document on a guess.
    /// </summary>
    private async Task<int> GetPageValueTrimmedLengthAsync()
    {
        try
        {
            var raw = await _webView.InvokeScript(VditorScript.GetValueTrimmedLength);
            return int.TryParse(raw?.Trim().Trim('"'), out var length) ? length : -1;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    private static string SourceHash(string source)
        => Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    private async Task<string> GetVditorValueAsync()
    {
        var viewModel = _host.ViewModel;
        if (!_gate.IsPageReady || viewModel is null)
        {
            return viewModel?.MarkdownSource ?? string.Empty;
        }

        string? raw;
        try
        {
            raw = await _webView.InvokeScript(VditorScript.GetValue);
        }
        catch (InvalidOperationException)
        {
            // The page died without an event reaching us: believe
            // the exception, re-pend the apply, save what the
            // view-model holds (kept current by the page's edit
            // reports).
            NotePageGone();
            _gate.RequestDocumentApply();
            return viewModel.MarkdownSource;
        }

        if (string.IsNullOrEmpty(raw))
        {
            return viewModel.MarkdownSource;
        }

        try
        {
            return JsonSerializer.Deserialize(raw, EditorJsonContext.Default.String) ?? viewModel.MarkdownSource;
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
