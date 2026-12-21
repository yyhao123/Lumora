using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Shiguang.Core.Attachments;

namespace Shiguang.App.Views;

/// <summary>
/// The rich-text surface: the WebView hosting the editor shell
/// (editor.html / editor.js). Owns the shell page's gate, flush
/// loop, document/appearance applies and page-message handling —
/// one of the three <see cref="IDocumentSurface"/> adapters the
/// editor view orchestrates (SOLID review item B1).
///
/// All script access to the WebView goes through the gate: it
/// tracks whether a page is ACTUALLY loaded right now (the old
/// one-way readiness latch never reset when the platform adapter
/// was recreated, and the resulting stale "ready" let
/// InvokeScript throw inside async-void handlers — the
/// 2026-12-06 device crash) and holds the work owed to the next
/// loaded page. See <see cref="EditorWebViewGate"/> for the full
/// contract.
/// </summary>
public sealed class RichTextSurfaceAdapter : IDocumentSurface
{
    private readonly NativeWebView _webView;
    private readonly IDocumentSurfaceHost _host;
    private readonly EditorWebViewGate _gate = new();
    private bool _isFlushing;
    private bool _isApplyingDocument;

    public RichTextSurfaceAdapter(NativeWebView webView, IDocumentSurfaceHost host)
    {
        _webView = webView;
        _host = host;
        _webView.AdapterCreated += OnAdapterCreated;
        _webView.AdapterDestroyed += OnAdapterDestroyed;
        _webView.NavigationStarted += OnNavigationStarted;
        _webView.NavigationCompleted += OnNavigationCompleted;
        _webView.ProcessTerminated += OnProcessTerminated;
        _webView.WebMessageReceived += OnWebMessageReceived;
    }

    /// <summary>
    /// The page reported a selection-state change; the host view
    /// reflects it onto its formatting toolbar buttons.
    /// </summary>
    public event EventHandler<EditorSelectionState?>? SelectionStateChanged;

    /// <summary>Tables phase 1: raised when the caret's in-table state changes (from the page's selection-state reports).</summary>
    public event EventHandler<bool>? TableStateChanged;

    private bool _lastInTable;

    public DocumentSurfaceKind Kind => DocumentSurfaceKind.RichText;

    public bool IsReadyForAutoSave => _gate.IsPageReady;

    /// <summary>
    /// Asks the live page whether the caret sits inside a table.
    /// False while no page is loaded (the view's refresh also
    /// covers surface switches, so a stale true never survives
    /// one). The script result is a JSON boolean; some hosts
    /// return the raw string instead, so both spellings parse.
    /// </summary>
    public async Task<bool> IsCaretInTableAsync()
    {
        if (!_gate.IsPageReady)
        {
            return false;
        }

        try
        {
            var raw = await _webView.InvokeScript(EditorScript.IsCaretInTable);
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
    /// True while a document apply is being pushed into the page.
    /// The host's auto-save stands down during an apply even when
    /// another surface is active: the hidden page still re-pushes
    /// the rich form in Markdown mode, and a save must not race it.
    /// </summary>
    public bool IsApplyingDocument => _isApplyingDocument;

    public Task ApplyDocumentAsync()
    {
        // Never call InvokeScript from here: record the request
        // with the gate (coalesced — repeated reload requests
        // while the page is loading still produce ONE apply, of
        // the latest document) and let the flush run it when a
        // page is actually loaded. This used to be the crash site:
        // it trusted the stale readiness latch and called
        // InvokeScript against a page-less WebView.
        _gate.RequestDocumentApply();
        return FlushGateAsync();
    }

    public Task ApplyAppearanceAsync()
    {
        _gate.RequestAppearanceApply();
        return FlushGateAsync();
    }

    public Task OnDocumentReloadedAsync() => ApplyDocumentAsync();

    public async Task PullContentForSaveAsync()
    {
        var viewModel = _host.ViewModel;
        if (viewModel is null)
        {
            return;
        }

        // SaveFromEditorAsync is UpdateEditorHtml + SaveAsync:
        // the pull half lives here, the view runs the save half
        // uniformly for every surface.
        var html = await GetEditorHtmlAsync();
        // Save-time pull, not a user edit: normalized page HTML
        // alone must not mark a legacy entry's body as edited.
        viewModel.UpdateEditorHtml(html, fromUserEdit: false);
    }

    public Task ExecuteCommandAsync(string command)
    {
        // Forward every command the JS editor understands (undo /
        // redo from the desktop menus; divider / code from the
        // mobile insert bar). The JS exec() dispatch table ignores
        // anything it does not know.
        return ExecuteScriptAsync(EditorScript.Exec(command));
    }

    public Task InsertTextAsync(string text) => ExecuteScriptAsync(EditorScript.InsertText(text));

    public Task InsertImageAsync(EditorImageInsertResult result) =>
        ExecuteScriptAsync(EditorScript.InsertImage(result.DisplaySource, "image", result.StoredSource));

    public Task InsertAttachmentAsync(EditorAttachmentInsertResult result) =>
        ExecuteScriptAsync(EditorScript.InsertAttachment(
            result.AttachmentId.ToString(),
            result.DisplayName,
            Shiguang.Core.Text.FileSizeText.Format(result.SizeBytes),
            result.StoredSource));

    public void DropQueuedScripts() => _gate.DropQueuedScripts();

    /// <summary>
    /// Queue a one-shot script (format commands, text/image
    /// inserts, toolbar buttons) behind the owed
    /// document/appearance applies when no page is loaded — the
    /// mobile insert bar is tappable the moment the editor page
    /// opens, well before the WebView's first navigation
    /// completes — and run it immediately when a page is ready.
    /// </summary>
    public Task ExecuteScriptAsync(string script)
    {
        _gate.EnqueueScript(script);
        return FlushGateAsync();
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        // A (re)created adapter means a brand-new navigation: until
        // it completes there is NO page to script, however ready a
        // previous adapter's page once was. This reset is the exact
        // step the old one-way readiness latch was missing — on
        // mobile the editor page collapses while the entry-info
        // page is open and the adapter is recreated when it
        // reappears, so a LoadEntry landing in that window used to
        // call InvokeScript against a page-less WebView and crash.
        _gate.MarkPageGone();

        // NativeWebView has no HtmlContent property; navigate to
        // the editor shell only once the platform adapter exists.
        // Windows loads the bundled page from disk: WebView2 caps
        // NavigateToString at 2 MiB and the inlined WenKai data URI
        // alone exceeds it (2026-12-16 crash). Same pattern as the
        // Vditor surface.
        if (OperatingSystem.IsWindows())
        {
            _webView.Navigate(EditorShell.WindowsPageUri);
        }
        else
        {
            _webView.NavigateToString(EditorShell.LoadShellHtml());
        }
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        _gate.MarkPageGone();
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        _gate.MarkPageGone();
    }

    private void OnProcessTerminated(object? sender, WebViewProcessTerminatedEventArgs e)
    {
        // The WebView process died (e.g. the Android renderer was
        // reclaimed): the page is gone even if no navigation event
        // ever announces the reload that follows.
        _gate.MarkPageGone();
    }

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            _gate.MarkPageGone();
            return;
        }

        _gate.MarkPageReady();
        await ApplyDocumentAsync();
        await ApplyAppearanceAsync();
    }

    private async void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        var viewModel = _host.ViewModel;
        if (viewModel is null || string.IsNullOrWhiteSpace(e.Body))
        {
            return;
        }

        EditorBridgeMessage? message;
        try
        {
            message = JsonSerializer.Deserialize(e.Body, EditorJsonContext.Default.EditorBridgeMessage);
        }
        catch
        {
            return;
        }

        if (message is null)
        {
            return;
        }

        switch (message.Type)
        {
            case EditorBridgeMessages.Ready:
                _gate.MarkPageReady();
                await ApplyDocumentAsync();
                await ApplyAppearanceAsync();
                break;

            case EditorBridgeMessages.ContentChanged:
                if (_isApplyingDocument || string.IsNullOrWhiteSpace(message.Html))
                {
                    return;
                }

                viewModel.UpdateEditorHtml(message.Html);
                break;

            case EditorBridgeMessages.PasteImage:
                if (string.IsNullOrWhiteSpace(message.DataUrl))
                {
                    viewModel.NotifyPasteState("Diary.Editor.Paste.NoImage");
                    return;
                }

                var image = await viewModel.SavePastedImageAsync(message.DataUrl);
                if (image is null)
                {
                    viewModel.NotifyPasteState("Diary.Editor.Paste.Failed");
                    return;
                }

                await ExecuteScriptAsync(
                    EditorScript.InsertImage(image.DisplaySource, "image", image.StoredSource));
                viewModel.NotifyPasteState("Diary.Editor.Paste.Done");
                break;

            case EditorBridgeMessages.DropImage:
                if (string.IsNullOrWhiteSpace(message.DataUrl))
                {
                    viewModel.NotifyDropState("Diary.Editor.Drop.Failed");
                    return;
                }

                var droppedImage = await viewModel.SavePastedImageAsync(message.DataUrl);
                if (droppedImage is null)
                {
                    viewModel.NotifyDropState("Diary.Editor.Drop.Failed");
                    return;
                }

                await ExecuteScriptAsync(
                    EditorScript.InsertImage(droppedImage.DisplaySource, "image", droppedImage.StoredSource));
                viewModel.NotifyDropState("Diary.Editor.Drop.Done");
                break;

            case EditorBridgeMessages.SelectionState:
                SelectionStateChanged?.Invoke(this, message.SelectionState);
                if (message.SelectionState is { } state && state.InTable != _lastInTable)
                {
                    _lastInTable = state.InTable;
                    TableStateChanged?.Invoke(this, state.InTable);
                }

                break;

            case EditorBridgeMessages.AttachmentOpen:
                if (Guid.TryParse(message.AttachmentId, out var attachmentId))
                {
                    var opened = await viewModel.OpenAttachmentAsync(attachmentId);
                    if (!opened)
                    {
                        viewModel.NotifyPasteState("Diary.Editor.Attachment.OpenFailed");
                    }
                }

                break;
        }
    }

    private async Task<string> GetEditorHtmlAsync()
    {
        var viewModel = _host.ViewModel;
        if (!_gate.IsPageReady || viewModel is null)
        {
            // No page loaded, so the page holds no edits the
            // view-model does not already have (a loaded page syncs
            // every edit back via ContentChanged). Saving now saves
            // the view-model's document; the old code called
            // InvokeScript here unguarded and hit the same
            // page-not-loaded exception as the reload path.
            return FallbackEditorHtml();
        }

        string? raw;
        try
        {
            raw = await _webView.InvokeScript(EditorScript.GetContent);
        }
        catch (InvalidOperationException)
        {
            // Last-resort net (the guards in the gate are the
            // mechanism; this only keeps a state lie from crashing
            // a save): the page died without an event reaching us.
            // Believe the exception, re-pend the applies so the
            // next loaded page is restored, and save what the
            // view-model holds.
            _gate.MarkPageGone();
            _gate.RequestDocumentApply();
            _gate.RequestAppearanceApply();
            return FallbackEditorHtml();
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return "<p><br></p>";
        }

        try
        {
            // Most platforms JSON-encode the script result; some return the raw string.
            return JsonSerializer.Deserialize(raw, EditorJsonContext.Default.String) ?? "<p><br></p>";
        }
        catch (JsonException)
        {
            // raw is known non-null here: the whitespace check above
            // already returned for null/empty results.
            return raw!;
        }
    }

    private string FallbackEditorHtml()
    {
        var html = _host.ViewModel?.EditorHtml;
        return string.IsNullOrWhiteSpace(html) ? "<p><br></p>" : html;
    }

    /// <summary>
    /// The only place InvokeScript is called for queued work.
    /// Drains the gate while it reports a loaded page; work
    /// requested mid-flush is picked up by the next loop
    /// iteration, and the post-flush pending re-check below
    /// covers a request that landed after the final drain while
    /// <see cref="_isFlushing"/> was still set (its caller saw
    /// "already flushing" and returned).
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
                        // Last-resort net: Avalonia says the page is
                        // gone although the gate believed it ready
                        // (e.g. a renderer death no event announced).
                        // Re-pend the failed item and everything
                        // after it; the next ready transition retries
                        // instead of the exception escaping into an
                        // async-void handler and killing the process.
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
                if (_host.ViewModel is null || _host.ViewModel.IsMarkdownMode)
                {
                    // Markdown mode is served by the Vditor / native
                    // surface; pushing the rich form into this hidden
                    // page re-inlined every attachment image for a
                    // surface nobody sees (slow-open, 2026-12-20).
                    // A legacy entry is not in Markdown mode, so its
                    // rich document still applies exactly as before;
                    // the lazy conversion reload re-applies through
                    // the Markdown surface.
                    return;
                }

                _isApplyingDocument = true;
                try
                {
                    var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(_host.ViewModel.EditorHtml));
                    await _webView.InvokeScript(EditorScript.SetContentFromBase64(payload));
                }
                finally
                {
                    _isApplyingDocument = false;
                }

                break;

            case EditorWorkKind.Appearance:
                if (_host.ViewModel is null)
                {
                    return;
                }

                await _webView.InvokeScript(
                    EditorScript.SetAppearance(
                        EditorFont.CssStack(_host.ViewModel.SelectedFontFamily),
                        _host.ViewModel.SelectedFontSize));

                // Theme sync rides the appearance apply (package F):
                // one coalesced slot carries font + palette, both
                // read at execution time, so a theme flip while the
                // page is loading still lands with the latest palette.
                await _webView.InvokeScript(EditorScript.SetTheme(_host.CurrentPalette));
                break;

            case EditorWorkKind.Script:
                if (item.Script is not null)
                {
                    await _webView.InvokeScript(item.Script);
                }

                break;
        }
    }
}
