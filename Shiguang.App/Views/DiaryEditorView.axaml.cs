using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Shiguang.App.ViewModels;
using Shiguang.Core.Services;

namespace Shiguang.App.Views;

public partial class DiaryEditorView : UserControl
{
    /// <summary>
    /// Whether the built-in desktop meta bar (category / mood / weather
    /// pickers + pin / favorite toggles, the second row of the view) is
    /// shown. Defaults to true so desktop rendering is unchanged; the mobile
    /// shell sets it to false and renders its own chip-based meta UI bound
    /// to the same view-model properties instead.
    /// </summary>
    public static readonly StyledProperty<bool> ShowMetaBarProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(ShowMetaBar), defaultValue: true);

    public bool ShowMetaBar
    {
        get => GetValue(ShowMetaBarProperty);
        set => SetValue(ShowMetaBarProperty, value);
    }

    /// <summary>
    /// Whether the desktop formatting toolbar row (font pickers, format
    /// buttons, Save) is shown. Defaults to true so desktop rendering is
    /// unchanged; the mobile shell sets it to false for a clean eDiary-style
    /// editing surface — the mobile insert bar below the editor covers the
    /// insert actions instead.
    /// </summary>
    public static readonly StyledProperty<bool> ShowFormatBarProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(ShowFormatBar), defaultValue: true);

    public bool ShowFormatBar
    {
        get => GetValue(ShowFormatBarProperty);
        set => SetValue(ShowFormatBarProperty, value);
    }

    /// <summary>
    /// Whether the header status row (date / meta / tag hint / editor mode,
    /// the first row of the view) is shown. Defaults to true so desktop
    /// rendering is unchanged; the mobile shell sets it to false because
    /// its editor page top bar already shows the date and save state, and
    /// the row's desktop-oriented hints ("(click to add tags)", "Rich
    /// text") have no mobile meaning.
    /// </summary>
    public static readonly StyledProperty<bool> ShowHeaderBarProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(ShowHeaderBar), defaultValue: true);

    public bool ShowHeaderBar
    {
        get => GetValue(ShowHeaderBarProperty);
        set => SetValue(ShowHeaderBarProperty, value);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, Button> _toolbarButtons = new();
    private readonly DispatcherTimer _autoSaveTimer;

    // All script access to the WebView goes through this gate: it
    // tracks whether a page is ACTUALLY loaded right now (the old
    // one-way _isWebViewReady latch never reset when the platform
    // adapter was recreated, and the resulting stale "ready" let
    // InvokeScript throw inside async-void handlers — the
    // 2026-12-06 device crash) and holds the work owed to the next
    // loaded page. See EditorWebViewGate for the full contract.
    private readonly EditorWebViewGate _gate = new();
    private DiaryEditorViewModel? _currentViewModel;
    private bool _isApplyingDocument;
    private bool _isAutoSaving;
    private bool _isFlushing;

    public DiaryEditorView()
    {
        InitializeComponent();
        RegisterToolbarButtons();
        DataContextChanged += OnDataContextChanged;
        EditorWebView.AdapterCreated += OnWebViewAdapterCreated;
        EditorWebView.AdapterDestroyed += OnWebViewAdapterDestroyed;
        EditorWebView.NavigationStarted += OnWebViewNavigationStarted;
        EditorWebView.NavigationCompleted += OnWebViewNavigationCompleted;
        EditorWebView.ProcessTerminated += OnWebViewProcessTerminated;
        EditorWebView.WebMessageReceived += OnWebViewMessageReceived;

        // Auto-save (Phase 0): while the document is dirty, a UI-thread timer
        // pulls the current HTML from the WebView and saves through the same
        // path as the Save button. Interval/enabled come from settings via
        // the view-model and are re-applied whenever they change.
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(SettingKeys.DefaultAutoSaveIntervalSeconds) };
        _autoSaveTimer.Tick += OnAutoSaveTimerTick;
        _autoSaveTimer.Start();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowMetaBarProperty)
        {
            MetaBar.IsVisible = change.GetNewValue<bool>();
        }

        if (change.Property == ShowFormatBarProperty)
        {
            FormatBar.IsVisible = change.GetNewValue<bool>();
        }

        if (change.Property == ShowHeaderBarProperty)
        {
            HeaderBar.IsVisible = change.GetNewValue<bool>();
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_currentViewModel is not null)
        {
            _currentViewModel.EditorDocumentReloadRequested -= OnEditorDocumentReloadRequested;
            _currentViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _currentViewModel.SaveRequested -= OnSaveRequested;
            _currentViewModel.EditorCommandRequested -= OnEditorCommandRequested;
            _currentViewModel.ImageInsertRequested -= OnImageInsertRequested;
            _currentViewModel.TextInsertRequested -= OnTextInsertRequested;
        }

        _currentViewModel = DataContext as DiaryEditorViewModel;

        // One-shot scripts queued against the previous view-model
        // (inserts composed for the previous entry) must never land
        // in the new one. The owed document/appearance applies stay:
        // their payloads are read from the NEW view-model when the
        // flush executes.
        _gate.DropQueuedScripts();
        if (_currentViewModel is null)
        {
            return;
        }

        _currentViewModel.EditorDocumentReloadRequested += OnEditorDocumentReloadRequested;
        _currentViewModel.PropertyChanged += OnViewModelPropertyChanged;
        _currentViewModel.SaveRequested += OnSaveRequested;
        _currentViewModel.EditorCommandRequested += OnEditorCommandRequested;
        _currentViewModel.ImageInsertRequested += OnImageInsertRequested;
        _currentViewModel.TextInsertRequested += OnTextInsertRequested;
        ApplyAutoSaveSettings();
        _ = ApplyCurrentDocumentAsync();
        _ = ApplyEditorAppearanceAsync();
    }

    private async void OnSaveRequested(object? sender, EventArgs e)
    {
        if (_currentViewModel is null)
        {
            return;
        }

        var html = await GetEditorHtmlAsync();
        await _currentViewModel.SaveFromEditorAsync(html);
    }

    private async void OnEditorCommandRequested(object? sender, string command)
    {
        // Forward every command the JS editor understands (undo / redo from
        // the desktop menus; divider / code from the mobile insert bar). The
        // JS exec() switch ignores anything it does not know.
        await ExecuteEditorScriptAsync($"window.shiguang.exec('{EscapeJs(command)}');");
    }

    private async void OnTextInsertRequested(object? sender, string text)
    {
        await ExecuteEditorScriptAsync($"window.shiguang.insertText('{EscapeJs(text)}');");
    }

    private async void OnImageInsertRequested(object? sender, Shiguang.Core.Attachments.EditorImageInsertResult result)
    {
        await ExecuteEditorScriptAsync(
            $"window.shiguang.insertImage('{EscapeJs(result.DisplaySource)}', 'image', '{EscapeJs(result.StoredSource)}');");
    }

    private async void OnAutoSaveTimerTick(object? sender, EventArgs e)
    {
        if (_isAutoSaving || _currentViewModel is not { IsDirty: true } viewModel)
        {
            return;
        }

        if (!viewModel.AutoSaveEnabled || !_gate.IsPageReady || _isApplyingDocument)
        {
            return;
        }

        _isAutoSaving = true;
        try
        {
            var html = await GetEditorHtmlAsync();
            await viewModel.SaveFromEditorAsync(html, isAutoSave: true);
        }
        catch
        {
            // Auto-save failures are transient (e.g. WebView mid-navigation);
            // the document stays dirty and the next tick retries.
        }
        finally
        {
            _isAutoSaving = false;
        }
    }

    private void ApplyAutoSaveSettings()
    {
        if (_currentViewModel is null)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Clamp(_currentViewModel.AutoSaveIntervalSeconds, 5, 300));
        if (_autoSaveTimer.Interval != interval)
        {
            _autoSaveTimer.Interval = interval;
        }
    }

    private void OnWebViewAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        // A (re)created adapter means a brand-new navigation: until it
        // completes there is NO page to script, however ready a
        // previous adapter's page once was. This reset is the exact
        // step the old one-way readiness latch was missing — on
        // mobile the editor page collapses while the entry-info page
        // is open and the adapter is recreated when it reappears, so
        // a LoadEntry landing in that window used to call
        // InvokeScript against a page-less WebView and crash.
        _gate.MarkPageGone();

        // NativeWebView has no HtmlContent property; navigate to the editor
        // shell only once the platform adapter exists.
        EditorWebView.NavigateToString(BuildEditorShell());
    }

    private void OnWebViewAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        _gate.MarkPageGone();
    }

    private void OnWebViewNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        _gate.MarkPageGone();
    }

    private void OnWebViewProcessTerminated(object? sender, WebViewProcessTerminatedEventArgs e)
    {
        // The WebView process died (e.g. the Android renderer was
        // reclaimed): the page is gone even if no navigation event
        // ever announces the reload that follows.
        _gate.MarkPageGone();
    }

    private async void OnWebViewNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            _gate.MarkPageGone();
            return;
        }

        _gate.MarkPageReady();
        await ApplyCurrentDocumentAsync();
        await ApplyEditorAppearanceAsync();
    }

    private async void OnEditorDocumentReloadRequested(object? sender, EventArgs e)
    {
        await ApplyCurrentDocumentAsync();
    }

    private async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DiaryEditorViewModel.SelectedFontFamily) or nameof(DiaryEditorViewModel.SelectedFontSize))
        {
            await ApplyEditorAppearanceAsync();
        }

        if (e.PropertyName is nameof(DiaryEditorViewModel.AutoSaveIntervalSeconds) or nameof(DiaryEditorViewModel.AutoSaveEnabled))
        {
            ApplyAutoSaveSettings();
        }
    }

    private async void OnWebViewMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (_currentViewModel is null || string.IsNullOrWhiteSpace(e.Body))
        {
            return;
        }

        EditorBridgeMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<EditorBridgeMessage>(e.Body, JsonOptions);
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
                await ApplyCurrentDocumentAsync();
                await ApplyEditorAppearanceAsync();
                break;

            case EditorBridgeMessages.ContentChanged:
                if (_isApplyingDocument || string.IsNullOrWhiteSpace(message.Html))
                {
                    return;
                }

                _currentViewModel.UpdateEditorHtml(message.Html);
                break;

            case EditorBridgeMessages.PasteImage:
                if (string.IsNullOrWhiteSpace(message.DataUrl))
                {
                    _currentViewModel.NotifyPasteState("Diary.Editor.Paste.NoImage");
                    return;
                }

                var image = await _currentViewModel.SavePastedImageAsync(message.DataUrl);
                if (image is null)
                {
                    _currentViewModel.NotifyPasteState("Diary.Editor.Paste.Failed");
                    return;
                }

                await ExecuteEditorScriptAsync(
                    $"window.shiguang.insertImage('{EscapeJs(image.DisplaySource)}', 'image', '{EscapeJs(image.StoredSource)}');");
                _currentViewModel.NotifyPasteState("Diary.Editor.Paste.Done");
                break;

            case EditorBridgeMessages.DropImage:
                if (string.IsNullOrWhiteSpace(message.DataUrl))
                {
                    _currentViewModel.NotifyDropState("Diary.Editor.Drop.Failed");
                    return;
                }

                var droppedImage = await _currentViewModel.SavePastedImageAsync(message.DataUrl);
                if (droppedImage is null)
                {
                    _currentViewModel.NotifyDropState("Diary.Editor.Drop.Failed");
                    return;
                }

                await ExecuteEditorScriptAsync(
                    $"window.shiguang.insertImage('{EscapeJs(droppedImage.DisplaySource)}', 'image', '{EscapeJs(droppedImage.StoredSource)}');");
                _currentViewModel.NotifyDropState("Diary.Editor.Drop.Done");
                break;

            case EditorBridgeMessages.SelectionState:
                ApplyToolbarState(message.SelectionState);
                break;
        }
    }

    private async void ToolbarButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string command)
        {
            return;
        }

        await ExecuteEditorScriptAsync($"window.shiguang.exec('{EscapeJs(command)}');");
    }

    private async void SaveButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentViewModel is null)
        {
            return;
        }

        var html = await GetEditorHtmlAsync();
        await _currentViewModel.SaveFromEditorAsync(html);
    }

    private Task ApplyCurrentDocumentAsync()
    {
        // Never call InvokeScript from here: record the request with
        // the gate (coalesced — repeated reload requests while the
        // page is loading still produce ONE apply, of the latest
        // document) and let the flush run it when a page is actually
        // loaded. This handler used to be the crash site: it trusted
        // the stale readiness latch and called InvokeScript against
        // a page-less WebView.
        _gate.RequestDocumentApply();
        return FlushGateAsync();
    }

    private Task ApplyEditorAppearanceAsync()
    {
        _gate.RequestAppearanceApply();
        return FlushGateAsync();
    }

    private async Task<string> GetEditorHtmlAsync()
    {
        if (!_gate.IsPageReady || _currentViewModel is null)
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
            raw = await EditorWebView.InvokeScript("window.shiguang.getContent();");
        }
        catch (InvalidOperationException)
        {
            // Last-resort net (the guards in the gate are the
            // mechanism; this only keeps a state lie from crashing a
            // save): the page died without an event reaching us.
            // Believe the exception, re-pend the applies so the next
            // loaded page is restored, and save what the view-model
            // holds.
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
            return JsonSerializer.Deserialize<string>(raw, JsonOptions) ?? "<p><br></p>";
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
        var html = _currentViewModel?.EditorHtml;
        return string.IsNullOrWhiteSpace(html) ? "<p><br></p>" : html;
    }

    private Task ExecuteEditorScriptAsync(string script)
    {
        // One-shot scripts (format commands, text/image inserts,
        // toolbar buttons) queue behind the owed document/appearance
        // applies when no page is loaded — the mobile insert bar is
        // tappable the moment the editor page opens, well before the
        // WebView's first navigation completes — and run immediately
        // when a page is ready.
        _gate.EnqueueScript(script);
        return FlushGateAsync();
    }

    /// <summary>
    /// The only place InvokeScript is called for queued work. Drains
    /// the gate while it reports a loaded page; work requested
    /// mid-flush is picked up by the next loop iteration, and work
    /// requested after the drain empties starts a fresh flush (the
    /// segment between the final drain and clearing
    /// <see cref="_isFlushing"/> contains no await, so no request can
    /// be lost between the two on the UI thread).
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
    }

    private async Task ExecuteWorkItemAsync(EditorWorkItem item)
    {
        switch (item.Kind)
        {
            case EditorWorkKind.Document:
                if (_currentViewModel is null)
                {
                    return;
                }

                _isApplyingDocument = true;
                try
                {
                    var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(_currentViewModel.EditorHtml));
                    await EditorWebView.InvokeScript($"window.shiguang.setContentFromBase64('{payload}');");
                }
                finally
                {
                    _isApplyingDocument = false;
                }

                break;

            case EditorWorkKind.Appearance:
                if (_currentViewModel is null)
                {
                    return;
                }

                await EditorWebView.InvokeScript(
                    $"window.shiguang.setAppearance('{EscapeJs(_currentViewModel.SelectedFontFamily)}', {_currentViewModel.SelectedFontSize});");
                break;

            case EditorWorkKind.Script:
                if (item.Script is not null)
                {
                    await EditorWebView.InvokeScript(item.Script);
                }

                break;
        }
    }

    private void RegisterToolbarButtons()
    {
        // Keys are the EditorCommands values; the XAML buttons carry the
        // same names in their Tag attributes (see EditorBridgeProtocol).
        _toolbarButtons[EditorCommands.Heading] = HeadingButton;
        _toolbarButtons[EditorCommands.Bold] = BoldButton;
        _toolbarButtons[EditorCommands.Italic] = ItalicButton;
        _toolbarButtons[EditorCommands.Strike] = StrikeButton;
        _toolbarButtons[EditorCommands.Bullet] = BulletButton;
        _toolbarButtons[EditorCommands.Numbered] = NumberedButton;
        _toolbarButtons[EditorCommands.Quote] = QuoteButton;
        _toolbarButtons[EditorCommands.Code] = CodeButton;
        _toolbarButtons[EditorCommands.Divider] = DividerButton;
    }

    private void ApplyToolbarState(EditorSelectionState? state)
    {
        foreach (var pair in _toolbarButtons)
        {
            pair.Value.Classes.Set("active", IsCommandActive(pair.Key, state));
        }
    }

    private static bool IsCommandActive(string command, EditorSelectionState? state)
    {
        if (state is null)
        {
            return false;
        }

        return command switch
        {
            EditorCommands.Heading => state.Heading,
            EditorCommands.Bold => state.Bold,
            EditorCommands.Italic => state.Italic,
            EditorCommands.Strike => state.Strike,
            EditorCommands.Bullet => state.Bullet,
            EditorCommands.Numbered => state.Numbered,
            EditorCommands.Quote => state.Quote,
            EditorCommands.Code => state.Code,
            _ => false
        };
    }

    private static string EscapeJs(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
    }

    private static string BuildEditorShell()
    {
        return """
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <style>
    html, body {
      margin: 0;
      padding: 0;
      height: 100%;
      background: #2f3335;
      color: #e7ebef;
      font-family: "Segoe UI", "Microsoft YaHei UI", sans-serif;
      font-size: 15px;
    }

    body {
      overflow: auto;
    }

    #editor {
      min-height: 100%;
      box-sizing: border-box;
      padding: 22px 24px 96px;
      outline: none;
      line-height: 1.85;
      caret-color: #f59e0b;
      white-space: normal;
      word-break: break-word;
    }

    #editor p,
    #editor h2 {
      margin: 0 0 14px;
    }

    #editor blockquote {
      margin: 0 0 14px;
      padding: 8px 14px;
      border-left: 3px solid #f59e0b;
      background: rgba(245, 158, 11, 0.08);
      color: #d9dde0;
    }

    #editor pre {
      margin: 0 0 14px;
      padding: 14px 16px;
      background: #202325;
      border: 1px solid #171a1c;
      border-radius: 4px;
      overflow-x: auto;
      font-family: "Consolas", monospace;
    }

    #editor hr {
      border: 0;
      border-top: 1px solid #50565a;
      margin: 20px 0;
    }

    #editor img {
      display: block;
      max-width: 100%;
      margin: 14px 0;
      border-radius: 4px;
      box-shadow: 0 0 0 1px rgba(255, 255, 255, 0.06);
    }

    #editor.dragover {
      box-shadow: inset 0 0 0 2px rgba(245, 158, 11, 0.75);
      background: rgba(245, 158, 11, 0.06);
    }

    #editor ul,
    #editor ol {
      margin: 0 0 14px 20px;
      padding-left: 18px;
    }
  </style>
</head>
<body>
  <div id="editor" contenteditable="true" spellcheck="true"></div>
  <script>
    (() => {
      const editor = document.getElementById('editor');

      // Bridge protocol: these two tables are the JS mirror of
      // EditorBridgeProtocol.cs (EditorBridgeMessages / EditorCommands in
      // Shiguang.App/Views). They are the whole C# <-> JS contract — keep
      // both sides in sync in the same change; never hard-code a message
      // type or command name anywhere else.
      const BridgeMessage = {
        Ready: 'ready',
        ContentChanged: 'content-changed',
        PasteImage: 'paste-image',
        DropImage: 'drop-image',
        SelectionState: 'selection-state'
      };
      const EditorCommand = {
        Undo: 'undo',
        Redo: 'redo',
        Heading: 'heading',
        Bold: 'bold',
        Italic: 'italic',
        Strike: 'strike',
        Bullet: 'bullet',
        Numbered: 'numbered',
        Quote: 'quote',
        Code: 'code',
        Divider: 'divider'
      };

      function postMessage(message) {
        const payload = JSON.stringify(message);
        if (typeof invokeCSharpAction === 'function') {
          invokeCSharpAction(payload);
          return;
        }
        if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
          window.chrome.webview.postMessage(payload);
          return;
        }
        if (window.external && window.external.sendMessage) {
          window.external.sendMessage(payload);
          return;
        }
        if (window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.webview) {
          window.webkit.messageHandlers.webview.postMessage(payload);
        }
      }

      function ensureDocumentShape() {
        if (!editor.innerHTML || editor.innerHTML === '<br>') {
          editor.innerHTML = '<p><br></p>';
        }
      }

      function notifyChange() {
        ensureDocumentShape();
        postMessage({ type: BridgeMessage.ContentChanged, html: editor.innerHTML });
      }

      function findAncestorTag(node, tags) {
        let current = node && node.nodeType === Node.TEXT_NODE ? node.parentElement : node;
        while (current && current !== editor) {
          if (current.tagName && tags.includes(current.tagName.toLowerCase())) {
            return current.tagName.toLowerCase();
          }
          current = current.parentElement;
        }
        return null;
      }

      function notifySelectionState() {
        const selection = document.getSelection();
        const anchor = selection && selection.anchorNode ? selection.anchorNode : editor;
        const blockTag = findAncestorTag(anchor, ['h1', 'h2', 'h3', 'blockquote', 'pre', 'li']);
        const listAncestor = findAncestorTag(anchor, ['ul', 'ol']);

        postMessage({
          type: BridgeMessage.SelectionState,
          selectionState: {
            heading: blockTag === 'h1' || blockTag === 'h2' || blockTag === 'h3',
            bold: document.queryCommandState('bold'),
            italic: document.queryCommandState('italic'),
            strike: document.queryCommandState('strikeThrough'),
            bullet: listAncestor === 'ul',
            numbered: listAncestor === 'ol',
            quote: blockTag === 'blockquote',
            code: blockTag === 'pre'
          }
        });
      }

      function decodeBase64(value) {
        return decodeURIComponent(escape(window.atob(value)));
      }

      window.shiguang = {
        setContentFromBase64(value) {
          editor.innerHTML = decodeBase64(value) || '<p><br></p>';
          ensureDocumentShape();
        },
        getContent() {
          ensureDocumentShape();
          return editor.innerHTML;
        },
        setAppearance(fontFamily, fontSize) {
          editor.style.fontFamily = fontFamily === 'Default'
            ? '"Segoe UI", "Microsoft YaHei UI", sans-serif'
            : fontFamily;
          editor.style.fontSize = `${fontSize}px`;
        },
        exec(command) {
          editor.focus();
          switch (command) {
            case EditorCommand.Undo:
              document.execCommand('undo');
              break;
            case EditorCommand.Redo:
              document.execCommand('redo');
              break;
            case EditorCommand.Heading:
              document.execCommand('formatBlock', false, 'h2');
              break;
            case EditorCommand.Bold:
              document.execCommand('bold');
              break;
            case EditorCommand.Italic:
              document.execCommand('italic');
              break;
            case EditorCommand.Strike:
              document.execCommand('strikeThrough');
              break;
            case EditorCommand.Bullet:
              document.execCommand('insertUnorderedList');
              break;
            case EditorCommand.Numbered:
              document.execCommand('insertOrderedList');
              break;
            case EditorCommand.Quote:
              document.execCommand('formatBlock', false, 'blockquote');
              break;
            case EditorCommand.Code:
              document.execCommand('insertHTML', false, '<pre><code>code</code></pre><p><br></p>');
              break;
            case EditorCommand.Divider:
              document.execCommand('insertHTML', false, '<hr /><p><br></p>');
              break;
          }
          notifyChange();
          notifySelectionState();
        },
        insertText(text) {
          editor.focus();
          if (!document.execCommand('insertText', false, text)) {
            const escaped = text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
            document.execCommand('insertHTML', false, escaped);
          }
          notifyChange();
          notifySelectionState();
        },
        insertImage(url, alt, storedSource) {
          editor.focus();
          const storedAttribute = storedSource ? ` data-shiguang-src="${storedSource}"` : '';
          document.execCommand('insertHTML', false, `<p><img src="${url}"${storedAttribute} alt="${alt || 'image'}" /></p><p><br></p>`);
          notifyChange();
          notifySelectionState();
        }
      };

      editor.addEventListener('input', notifyChange);
      editor.addEventListener('keyup', notifySelectionState);
      editor.addEventListener('mouseup', notifySelectionState);
      editor.addEventListener('focus', notifySelectionState);
      document.addEventListener('selectionchange', () => {
        if (document.activeElement === editor) {
          notifySelectionState();
        }
      });
      editor.addEventListener('paste', event => {
        const items = event.clipboardData ? Array.from(event.clipboardData.items || []) : [];
        const imageItem = items.find(item => item.type && item.type.startsWith('image/'));
        if (!imageItem) {
          return;
        }

        event.preventDefault();
        const file = imageItem.getAsFile();
        if (!file) {
          postMessage({ type: BridgeMessage.PasteImage });
          return;
        }

        const reader = new FileReader();
        reader.onload = () => postMessage({ type: BridgeMessage.PasteImage, dataUrl: reader.result, mimeType: file.type });
        reader.readAsDataURL(file);
      });
      editor.addEventListener('dragenter', event => {
        event.preventDefault();
        editor.classList.add('dragover');
      });
      editor.addEventListener('dragover', event => {
        event.preventDefault();
        editor.classList.add('dragover');
      });
      editor.addEventListener('dragleave', event => {
        if (event.target === editor) {
          editor.classList.remove('dragover');
        }
      });
      editor.addEventListener('drop', event => {
        event.preventDefault();
        editor.classList.remove('dragover');
        const files = event.dataTransfer ? Array.from(event.dataTransfer.files || []) : [];
        const imageFile = files.find(file => file.type && file.type.startsWith('image/'));
        if (!imageFile) {
          return;
        }

        const reader = new FileReader();
        reader.onload = () => postMessage({ type: BridgeMessage.DropImage, dataUrl: reader.result, mimeType: imageFile.type });
        reader.readAsDataURL(imageFile);
      });

      ensureDocumentShape();
      postMessage({ type: BridgeMessage.Ready });
      notifySelectionState();
    })();
  </script>
</body>
</html>
""";
    }

    private sealed class EditorBridgeMessage
    {
        public string Type { get; set; } = string.Empty;

        public string? Html { get; set; }

        public string? DataUrl { get; set; }

        public EditorSelectionState? SelectionState { get; set; }
    }

    private sealed class EditorSelectionState
    {
        public bool Heading { get; set; }

        public bool Bold { get; set; }

        public bool Italic { get; set; }

        public bool Strike { get; set; }

        public bool Bullet { get; set; }

        public bool Numbered { get; set; }

        public bool Quote { get; set; }

        public bool Code { get; set; }
    }
}
