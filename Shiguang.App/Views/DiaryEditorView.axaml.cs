using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Shiguang.App.Theming;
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

    /// <summary>
    /// Desktop redesign: the writing surface is a centered paper card
    /// on a darker stage. Defaults to true (desktop); the mobile shell
    /// sets it to false and <see cref="ApplyPaperLayout"/> restores the
    /// pre-redesign full-bleed layout value-for-value, so the mobile
    /// editor is untouched by the redesign.
    /// </summary>
    public static readonly StyledProperty<bool> UsePaperLayoutProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(UsePaperLayout), defaultValue: true);

    public bool UsePaperLayout
    {
        get => GetValue(UsePaperLayoutProperty);
        set => SetValue(UsePaperLayoutProperty, value);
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

    // Markdown preview (package D): the preview WebView is only ever
    // navigated, never scripted, so it tracks its adapter with a plain
    // flag and a pending marker instead of a gate.
    private readonly DispatcherTimer _previewTimer;
    private bool _isPreviewAdapterReady;
    private string _markdownPaneMode = "split";

    // Global theme (package F): the palette comes from the view-model
    // (which owns the theme service); the editor palette is pushed
    // into the page with the appearance apply, the preview
    // re-navigates on palette changes.

    public DiaryEditorView()
    {
        InitializeComponent();
        RegisterToolbarButtons();
        DataContextChanged += OnDataContextChanged;
        // Flat mode sets resolved brush snapshots; re-resolve them when
        // the app theme flips so the mobile surface follows the palette.
        ActualThemeVariantChanged += (_, _) =>
        {
            if (!UsePaperLayout)
            {
                ApplyPaperLayout();
            }
        };
        PreviewWebView.AdapterCreated += OnPreviewAdapterCreated;
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _previewTimer.Tick += (_, _) => NavigatePreview();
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

            // The mobile shell (no format bar) gets the edit-only
            // Markdown pane by default; desktop gets the split view.
            _markdownPaneMode = change.GetNewValue<bool>() ? "split" : "edit";
            ApplyMarkdownPaneMode();
        }

        if (change.Property == ShowHeaderBarProperty)
        {
            HeaderBar.IsVisible = change.GetNewValue<bool>();
        }

        if (change.Property == UsePaperLayoutProperty)
        {
            ApplyPaperLayout();
        }
    }

    /// <summary>
    /// Applies the paper (desktop) or flat (mobile) writing-surface
    /// layout. Flat mode reproduces the pre-redesign values exactly;
    /// it runs imperatively because the two shapes differ in too many
    /// small properties for style classes, and it re-runs on theme
    /// flips because the brushes it sets are resolved snapshots.
    /// </summary>
    private void ApplyPaperLayout()
    {
        if (UsePaperLayout)
        {
            StageBorder.Background = ThemeBrush("SgEditorStageBackground");
            PaperCard.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
            PaperCard.Background = ThemeBrush("SgEditorBackground");
            PaperCard.CornerRadius = new CornerRadius(18);
            PaperCard.MaxWidth = 828;
            PaperCard.Margin = new Thickness(0, 18);
            PaperCard.BoxShadow = new Avalonia.Media.BoxShadows(new Avalonia.Media.BoxShadow
            {
                OffsetX = 0, OffsetY = 12, Blur = 36, Spread = 0,
                Color = Avalonia.Media.Color.Parse("#59000000")
            });
            TitleBorder.Background = null;
            TitleBorder.Padding = new Thickness(36, 26, 36, 4);
            TitleBorder.BorderThickness = new Thickness(0);
            TitleBox.FontSize = 31;
            RichPane.Margin = new Thickness(28, 2, 28, 26);
            RichPane.BorderThickness = new Thickness(0);
            RichPane.Background = null;
            MdPane.Margin = new Thickness(28, 6, 28, 26);
        }
        else
        {
            StageBorder.Background = ThemeBrush("SgEditorBackground");
            PaperCard.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            PaperCard.Background = null;
            PaperCard.CornerRadius = new CornerRadius(0);
            PaperCard.MaxWidth = double.PositiveInfinity;
            PaperCard.Margin = new Thickness(0);
            PaperCard.BoxShadow = default;
            TitleBorder.Background = ThemeBrush("SgSurfaceAlt");
            TitleBorder.Padding = new Thickness(18, 14);
            TitleBorder.BorderBrush = ThemeBrush("SgBorder");
            TitleBorder.BorderThickness = new Thickness(0, 0, 0, 1);
            TitleBox.FontSize = 20;
            RichPane.Margin = new Thickness(18, 16, 12, 12);
            RichPane.BorderBrush = ThemeBrush("SgBorder");
            RichPane.BorderThickness = new Thickness(1);
            RichPane.CornerRadius = new CornerRadius(2);
            RichPane.Background = ThemeBrush("SgSurface");
            MdPane.Margin = new Thickness(18, 16, 12, 12);
        }
    }

    private Avalonia.Media.IBrush ThemeBrush(string key)
    {
        return this.TryFindResource(key, ActualThemeVariant, out var value) && value is Avalonia.Media.IBrush brush
            ? brush
            : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#2B2F31"));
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
            _currentViewModel.ThemePaletteChanged -= OnThemePaletteChanged;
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
        _currentViewModel.ThemePaletteChanged += OnThemePaletteChanged;
        ApplyAutoSaveSettings();
        _ = ApplyCurrentDocumentAsync();
        _ = ApplyEditorAppearanceAsync();
        SchedulePreviewRefresh();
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
        // JS exec() dispatch table ignores anything it does not know.
        await ExecuteEditorScriptAsync(EditorScript.Exec(command));
    }

    private async void OnTextInsertRequested(object? sender, string text)
    {
        await ExecuteEditorScriptAsync(EditorScript.InsertText(text));
    }

    private async void OnImageInsertRequested(object? sender, Shiguang.Core.Attachments.EditorImageInsertResult result)
    {
        await ExecuteEditorScriptAsync(
            EditorScript.InsertImage(result.DisplaySource, "image", result.StoredSource));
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
        EditorWebView.NavigateToString(EditorShell.LoadShellHtml());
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
            SchedulePreviewRefresh();
        }

        if (e.PropertyName is nameof(DiaryEditorViewModel.MarkdownPreviewFragment) or nameof(DiaryEditorViewModel.IsMarkdownMode))
        {
            SchedulePreviewRefresh();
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
                    EditorScript.InsertImage(image.DisplaySource, "image", image.StoredSource));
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
                    EditorScript.InsertImage(droppedImage.DisplaySource, "image", droppedImage.StoredSource));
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

        await ExecuteEditorScriptAsync(EditorScript.Exec(command));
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

    private void ModeSwitchButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _currentViewModel?.RequestModeSwitch(toMarkdown: tag == "md");
        }
    }

    private void ReadingButton_Click(object? sender, RoutedEventArgs e)
    {
        _currentViewModel?.RequestReading();
    }

    private void PinToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentViewModel is not null)
        {
            _currentViewModel.IsPinned = !_currentViewModel.IsPinned;
        }
    }

    private void FavoriteToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentViewModel is not null)
        {
            _currentViewModel.IsFavorite = !_currentViewModel.IsFavorite;
        }
    }

    private void SaveAsTemplateMenu_Click(object? sender, RoutedEventArgs e)
    {
        _currentViewModel?.RequestSaveAsTemplate();
    }

    private void DeleteEntryMenu_Click(object? sender, RoutedEventArgs e)
    {
        _currentViewModel?.RequestDeleteEntry();
    }

    private void MarkdownPaneMode_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _markdownPaneMode = tag;
            ApplyMarkdownPaneMode();
            NavigatePreview();
        }
    }

    private void ApplyMarkdownPaneMode()
    {
        var showSource = _markdownPaneMode is "edit" or "split";
        var showPreview = _markdownPaneMode is "preview" or "split";
        MdSourcePane.IsVisible = showSource;
        MdPreviewPane.IsVisible = showPreview;
        MdColumns.ColumnDefinitions[0].Width = showSource ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        MdColumns.ColumnDefinitions[1].Width = showSource && showPreview ? new GridLength(8) : new GridLength(0);
        MdColumns.ColumnDefinitions[2].Width = showPreview ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void OnPreviewAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        _isPreviewAdapterReady = true;
        NavigatePreview();
    }

    private void SchedulePreviewRefresh()
    {
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private void NavigatePreview()
    {
        if (_currentViewModel is not { IsMarkdownMode: true } viewModel || _markdownPaneMode == "edit")
        {
            return;
        }

        if (!_isPreviewAdapterReady)
        {
            // The adapter-created handler navigates when it appears.
            return;
        }

        var document = HtmlDocumentBuilder.BuildPreviewDocument(
            viewModel.MarkdownPreviewFragment,
            CurrentPalette(),
            viewModel.SelectedFontFamily,
            viewModel.SelectedFontSize);
        try
        {
            PreviewWebView.NavigateToString(document);
        }
        catch (InvalidOperationException)
        {
            // Adapter vanished mid-call; the next adapter-created or
            // fragment change navigates again.
        }
    }

    private EditorPalette CurrentPalette() => _currentViewModel?.CurrentPalette ?? EditorPalette.Dark;

    private void OnThemePaletteChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _ = ApplyEditorAppearanceAsync();
            SchedulePreviewRefresh();
        });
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
            raw = await EditorWebView.InvokeScript(EditorScript.GetContent);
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
                    await EditorWebView.InvokeScript(EditorScript.SetContentFromBase64(payload));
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
                    EditorScript.SetAppearance(_currentViewModel.SelectedFontFamily, _currentViewModel.SelectedFontSize));

                // Theme sync rides the appearance apply (package F):
                // one coalesced slot carries font + palette, both read
                // at execution time, so a theme flip while the page is
                // loading still lands with the latest palette.
                await EditorWebView.InvokeScript(EditorScript.SetTheme(CurrentPalette()));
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
