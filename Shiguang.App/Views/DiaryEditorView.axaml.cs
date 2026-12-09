using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using FuX.Core.Aot.Localization;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;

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
    /// Enables the desktop paper card for rich text and the document
    /// workspace for Vditor. Mobile uses its own full-width layout.
    /// </summary>
    public static readonly StyledProperty<bool> UsePaperLayoutProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(UsePaperLayout), defaultValue: true);

    public bool UsePaperLayout
    {
        get => GetValue(UsePaperLayoutProperty);
        set => SetValue(UsePaperLayoutProperty, value);
    }

    /// <summary>
    /// Whether Markdown mode may use the native Avalonia text
    /// surface (whole-source <see cref="TextBox"/>). Both shells
    /// set it to true, but it only takes effect as the fallback
    /// while <see cref="UseVditorMarkdownSurface"/> is off (see
    /// <see cref="MarkdownSurfaceSelection"/>): with Vditor
    /// preferred, the native pane stays wired and bound but hidden.
    /// Rich-text mode always uses the WebView, on every host.
    /// </summary>
    public static readonly StyledProperty<bool> UseNativeMarkdownSurfaceProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(UseNativeMarkdownSurface), defaultValue: false);

    public bool UseNativeMarkdownSurface
    {
        get => GetValue(UseNativeMarkdownSurfaceProperty);
        set => SetValue(UseNativeMarkdownSurfaceProperty, value);

    }

    /// <summary>
    /// Whether Markdown mode uses the Vditor page (a WebView
    /// hosting the vendored Vditor editor) instead of the native
    /// surface. Both shells set it from
    /// <see cref="MarkdownSurfaceSelection.PreferVditor"/> — the
    /// production default — and it takes precedence over
    /// <see cref="UseNativeMarkdownSurface"/> when both are set.
    /// Rich-text mode always uses the WebView shell, on every host.
    /// </summary>
    public static readonly StyledProperty<bool> UseVditorMarkdownSurfaceProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(UseVditorMarkdownSurface), defaultValue: false);

    public bool UseVditorMarkdownSurface
    {
        get => GetValue(UseVditorMarkdownSurfaceProperty);
        set => SetValue(UseVditorMarkdownSurfaceProperty, value);
    }

    /// <summary>
    /// Keyboard-slim mode (mobile editor page, keyboard up): the
    /// shell collapses its own chrome (meta chip row) and merges
    /// this view's native-Markdown toolbar row into the shell's
    /// single merged action bar, so the toolbar row inside the
    /// native pane hides and the text box reclaims its height.
    /// This concerns the native surface only: on the Vditor
    /// surface the merged bar never appears and the page needs no
    /// slimming signal — its toolbar is a single scrolling row
    /// permanently. Defaults to false; only the mobile shell ever
    /// sets it. Desktop hosts never set it — zero change there.
    /// </summary>
    public static readonly StyledProperty<bool> KeyboardSlimProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(KeyboardSlim), defaultValue: false);

    public bool KeyboardSlim
    {
        get => GetValue(KeyboardSlimProperty);
        set => SetValue(KeyboardSlimProperty, value);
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

    // The Vditor page runs on its own gate + sync tracker: its
    // page lifecycle is independent of the rich shell's (either
    // adapter can be recreated while the other lives), and its save
    // semantics are dirty-gated (see VditorDocumentSync).
    private readonly EditorWebViewGate _vditorGate = new();
    private readonly VditorDocumentSync _vditorSync = new();
    private bool _isFlushingVditor;
    private DiaryEditorViewModel? _currentViewModel;
    private bool _isApplyingDocument;
    private bool _isAutoSaving;
    private bool _isFlushing;

    // Native Markdown surface: whether the user
    // flipped the pane to its read-only preview half. The preview
    // WebView's effective visibility also depends on the surface
    // being active and no modal prompt being open (see
    // ApplyDocumentSurfaceState).
    private bool _nativeMdPreviewOn;

    // Native Markdown surface undo/redo history. The TextBox's own
    // undo stack only records real key input; every programmatic
    // edit this view makes (inserts, toolbar operators, Enter
    // continuation) assigns Text and records nothing there — and
    // the desktop Edit menu's undo/redo arrive as commands, not
    // keys. The surface therefore keeps its own history over the
    // view-model's MarkdownSource: every change to it that is not
    // a history application pushes the previous source. (The
    // recording hangs off the view-model, not the text box,
    // because a BOUND TextBox delivers its TextChanged
    // notifications deferred — measured in the headless probes:
    // both insert notifications arrived in one later dispatcher
    // pass, after the undo command had already run against an
    // empty stack. The view-model raises PropertyChanged
    // synchronously in its setter, and every surface edit flows
    // through that one property.) Ctrl+Z / Ctrl+Y are
    // tunnel-handled into the same stack, so keys and menu
    // commands can never disagree about what "undo" means.
    private readonly List<(string Text, int Caret)> _nativeUndoStack = [];
    private readonly List<(string Text, int Caret)> _nativeRedoStack = [];
    private string? _nativeHistoryShadow;
    private bool _nativeApplyingHistory;
    private const int NativeHistoryLimit = 100;

    // Global theme (package F): the palette comes from the view-model
    // (which owns the theme service); the editor palette is pushed
    // into the page with the appearance apply, the preview
    // re-navigates on palette changes.

    public DiaryEditorView()
    {
        InitializeComponent();
        RegisterToolbarButtons();
        DataContextChanged += OnDataContextChanged;
        ActualThemeVariantChanged += (_, _) => ApplyPaperLayout();

        EditorWebView.AdapterCreated += OnWebViewAdapterCreated;
        EditorWebView.AdapterDestroyed += OnWebViewAdapterDestroyed;
        EditorWebView.NavigationStarted += OnWebViewNavigationStarted;
        EditorWebView.NavigationCompleted += OnWebViewNavigationCompleted;
        EditorWebView.ProcessTerminated += OnWebViewProcessTerminated;
        EditorWebView.WebMessageReceived += OnWebViewMessageReceived;

        VditorWebView.AdapterCreated += OnVditorAdapterCreated;
        VditorWebView.AdapterDestroyed += OnVditorAdapterDestroyed;
        VditorWebView.NavigationStarted += OnVditorNavigationStarted;
        VditorWebView.ProcessTerminated += OnVditorProcessTerminated;
        VditorWebView.WebMessageReceived += OnVditorMessageReceived;

        // Native Markdown surface editing rules (list continuation,
        // auto-pairing): tunnel handlers so they can intercept Enter
        // and pair characters before the TextBox applies them.
        NativeMdTextBox.AddHandler(KeyDownEvent, OnNativeMdTextBoxKeyDown, RoutingStrategies.Tunnel);
        NativeMdTextBox.AddHandler(TextInputEvent, OnNativeMdTextBoxTextInput, RoutingStrategies.Tunnel);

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
            ApplyMetaBarVisibility();
        }

        if (change.Property == ShowFormatBarProperty)
        {
            ApplyFormatBarVisibility();
        }

        if (change.Property == ShowHeaderBarProperty)
        {
            HeaderBar.IsVisible = change.GetNewValue<bool>();
        }

        if (change.Property == UsePaperLayoutProperty)
        {
            ApplyDocumentSurfaceState();
        }
        if (change.Property == UseNativeMarkdownSurfaceProperty)
        {
            ApplyDocumentSurfaceState();
        }

        if (change.Property == UseVditorMarkdownSurfaceProperty)
        {
            ApplyDocumentSurfaceState();
            _ = ApplyVditorDocumentAsync();
        }

        if (change.Property == KeyboardSlimProperty)
        {
            NativeMdToolbar.IsVisible = !change.GetNewValue<bool>();
        }
    }

    /// <summary>
    /// Applies the paper (desktop) or flat (mobile) writing-surface
    /// layout. It re-runs on theme changes to resolve the pane brushes.
    /// </summary>
    private void ApplyPaperLayout()
    {
        var workspace = IsDesktopMarkdownWorkspace;
        var paperCard = UsePaperLayout && !workspace;
        EditorLayoutRoot.Classes.Set("document-workspace", workspace);
        EditorLayoutRoot.Classes.Set("flat-editor", !paperCard);
        if (paperCard)
        {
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
            NativeMdPane.Margin = new Thickness(28, 6, 28, 26);
            NativeMdPane.BorderThickness = new Thickness(0);
            NativeMdPane.Background = null;
            VditorPane.Margin = new Thickness(28, 6, 28, 26);
            VditorPane.BorderThickness = new Thickness(0);
            VditorPane.Background = null;
        }
        else
        {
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
            NativeMdPane.Margin = new Thickness(18, 16, 12, 12);
            NativeMdPane.BorderBrush = ThemeBrush("SgBorder");
            NativeMdPane.BorderThickness = new Thickness(1);
            NativeMdPane.CornerRadius = new CornerRadius(2);
            NativeMdPane.Background = ThemeBrush("SgSurface");
            VditorPane.Margin = new Thickness(0);
            VditorPane.BorderThickness = new Thickness(0);
            VditorPane.Background = null;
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
            _currentViewModel.AttachmentInsertRequested -= OnAttachmentInsertRequested;
            _currentViewModel.TextInsertRequested -= OnTextInsertRequested;
            _currentViewModel.ThemePaletteChanged -= OnThemePaletteChanged;
        }

        _currentViewModel = DataContext as DiaryEditorViewModel;

        // One-shot scripts queued against the previous view-model
        // (inserts composed for the previous entry) must never land
        // in the new one — on either page. The owed
        // document/appearance applies stay: their payloads are read
        // from the NEW view-model when the flush executes.
        _gate.DropQueuedScripts();
        _vditorGate.DropQueuedScripts();
        if (_currentViewModel is null)
        {
            ResetNativeHistory();
            return;
        }

        _currentViewModel.EditorDocumentReloadRequested += OnEditorDocumentReloadRequested;
        _currentViewModel.PropertyChanged += OnViewModelPropertyChanged;
        _currentViewModel.SaveRequested += OnSaveRequested;
        _currentViewModel.EditorCommandRequested += OnEditorCommandRequested;
        _currentViewModel.ImageInsertRequested += OnImageInsertRequested;
        _currentViewModel.AttachmentInsertRequested += OnAttachmentInsertRequested;
        _currentViewModel.TextInsertRequested += OnTextInsertRequested;
        _currentViewModel.ThemePaletteChanged += OnThemePaletteChanged;
        ResetNativeHistory();
        ApplyModeSwitchPromptOverlayState();
        ApplyAutoSaveSettings();
        _ = ApplyCurrentDocumentAsync();
        _ = ApplyEditorAppearanceAsync();
        _ = ApplyVditorDocumentAsync();
    }

    private async void OnSaveRequested(object? sender, EventArgs e)
    {
        if (_currentViewModel is null)
        {
            return;
        }

        if (_currentViewModel.IsMarkdownMode)
        {
            // Vditor page: pull only when the page reported edits
            // (an unedited document is never rewritten — see
            // VditorDocumentSync). Native surface: the binding
            // already keeps the source in the view-model, so there
            // is nothing to pull.
            if (IsVditorMarkdownActive)
            {
                await PullVditorValueIfDirtyAsync();
            }

            await _currentViewModel.SaveAsync();
            return;
        }

        var html = await GetEditorHtmlAsync();
        await _currentViewModel.SaveFromEditorAsync(html);
    }

    private async void OnEditorCommandRequested(object? sender, string command)
    {
        if (IsVditorMarkdownActive)
        {
            // The insert bar's commands, inserted into the
            // Vditor page as Markdown source at its caret.
            switch (command)
            {
                case EditorCommands.Divider:
                    await ExecuteVditorScriptAsync(VditorScript.InsertValue("\n\n---\n\n"));
                    break;
                case EditorCommands.Code:
                    await ExecuteVditorScriptAsync(VditorScript.InsertValue("\n```\n\n```\n"));
                    break;
            }

            return;
        }

        if (IsNativeMarkdownActive)
        {
            // Insert commands, translated to Markdown source; undo /
            // redo go to the text box's own undo stack (the desktop
            // Edit menu raises them on a native-surface host too —
            // Ctrl+Z alone is not the only route to them there).
            switch (command)
            {
                case EditorCommands.Divider:
                    InsertIntoNativeMd("\n\n---\n\n");
                    break;
                case EditorCommands.Code:
                    InsertIntoNativeMd("\n```\n\n```\n", caretBack: 5);
                    break;
                case EditorCommands.Undo:
                    NativeMdUndo();
                    break;
                case EditorCommands.Redo:
                    NativeMdRedo();
                    break;
            }

            return;
        }

        // Forward every command the JS editor understands (undo / redo from
        // the desktop menus; divider / code from the mobile insert bar). The
        // JS exec() dispatch table ignores anything it does not know.
        await ExecuteEditorScriptAsync(EditorScript.Exec(command));
    }

    private async void OnTextInsertRequested(object? sender, string text)
    {
        if (IsVditorMarkdownActive)
        {
            await ExecuteVditorScriptAsync(VditorScript.InsertValue(text));
            return;
        }

        if (IsNativeMarkdownActive)
        {
            InsertIntoNativeMd(text);
            return;
        }

        await ExecuteEditorScriptAsync(EditorScript.InsertText(text));
    }

    private async void OnImageInsertRequested(object? sender, Shiguang.Core.Attachments.EditorImageInsertResult result)
    {
        if (IsVditorMarkdownActive)
        {
            await ExecuteVditorScriptAsync(VditorScript.InsertValue($"![image]({result.StoredSource})"));
            return;
        }

        if (IsNativeMarkdownActive)
        {
            // Markdown form of the same attachment insert: the stored
            // (relative) source, which the render pipeline resolves
            // exactly like the rich channel's data-shiguang-src.
            InsertIntoNativeMd($"![image]({result.StoredSource})");
            return;
        }

        await ExecuteEditorScriptAsync(
            EditorScript.InsertImage(result.DisplaySource, "image", result.StoredSource));
    }

    private static string AttachmentMarkdown(Shiguang.Core.Attachments.EditorAttachmentInsertResult result)
    {
        var label = LocalizationService.Instance.GetFormatString("Export.Attachment", result.DisplayName);
        return $"[{label}]({result.StoredSource})";
    }

    private async void OnAttachmentInsertRequested(object? sender, Shiguang.Core.Attachments.EditorAttachmentInsertResult result)
    {
        if (IsVditorMarkdownActive)
        {
            await ExecuteVditorScriptAsync(
                VditorScript.InsertValue(AttachmentMarkdown(result)));
            return;
        }

        if (IsNativeMarkdownActive)
        {
            // Markdown form of the card: a labelled link the render
            // pipeline resolves exactly like the rich channel's card.
            InsertIntoNativeMd(AttachmentMarkdown(result));
            return;
        }

        await ExecuteEditorScriptAsync(
            EditorScript.InsertAttachment(
                result.AttachmentId.ToString(),
                result.DisplayName,
                Shiguang.Core.Text.FileSizeText.Format(result.SizeBytes),
                result.StoredSource));
    }

    private async void OnAutoSaveTimerTick(object? sender, EventArgs e)
    {
        if (_isAutoSaving || _currentViewModel is not { IsDirty: true } viewModel)
        {
            return;
        }

        // Surface Markdown (native pane or Vditor page) is not
        // served by the rich shell's page: the native binding / the
        // Vditor page's own reports keep the source in the
        // view-model, so readiness of the (hidden) shell page must
        // not gate its auto-save.
        var surfaceMd = viewModel.IsMarkdownMode
            && (IsNativeMarkdownActive || IsVditorMarkdownActive);
        if (!viewModel.AutoSaveEnabled || _isApplyingDocument || (!surfaceMd && !_gate.IsPageReady))
        {
            return;
        }

        _isAutoSaving = true;
        try
        {
            if (viewModel.IsMarkdownMode)
            {
                if (IsVditorMarkdownActive)
                {
                    await PullVditorValueIfDirtyAsync();
                }

                await viewModel.SaveAsync(isAutoSave: true);
                return;
            }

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
        // A fresh document always lands on the editing half of the
        // native surface (the preview is a deliberate detour), and
        // its undo history starts empty — undo must never reach
        // back into the previous document (or across a mode
        // switch's conversion, which also reloads).
        ResetNativeHistory();
        if (_nativeMdPreviewOn)
        {
            SetNativeMdPreview(false);
        }

        await ApplyCurrentDocumentAsync();
        await ApplyVditorDocumentAsync();
    }

    private async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DiaryEditorViewModel.IsModeSwitchPromptOpen))
        {
            ApplyModeSwitchPromptOverlayState();
        }

        if (e.PropertyName is nameof(DiaryEditorViewModel.IsMarkdownMode))
        {
            ApplyDocumentSurfaceState();
            _ = ApplyVditorDocumentAsync();
        }

        if (e.PropertyName is nameof(DiaryEditorViewModel.MarkdownSource))
        {
            RecordNativeHistory();
        }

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

            case EditorBridgeMessages.AttachmentOpen:
                if (Guid.TryParse(message.AttachmentId, out var attachmentId))
                {
                    var opened = await _currentViewModel.OpenAttachmentAsync(attachmentId);
                    if (!opened)
                    {
                        _currentViewModel.NotifyPasteState("Diary.Editor.Attachment.OpenFailed");
                    }
                }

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

        if (_currentViewModel.IsMarkdownMode)
        {
            if (IsVditorMarkdownActive)
            {
                await PullVditorValueIfDirtyAsync();
            }

            await _currentViewModel.SaveAsync();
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

    private void ApplyModeSwitchPromptOverlayState()
    {
        // While the mode-switch prompt is open, the document surface
        // is hidden. The WebView inside RichPane is a native
        // control: on Android the native view is composited above
        // Avalonia-rendered overlays, so the blank editor page
        // (plain SgEditorBackground) painted over the prompt card
        // and only the slivers of the card outside the WebView's
        // rect stayed visible — the prompt was unreadable and its
        // buttons unreachable (user report, S23 Ultra, MDLive B1;
        // the screenshot's occluding slab samples exactly
        // #2F3335). Hiding the pane drops the native view while
        // the modal is up; when the pane returns, the adapter is
        // recreated and the gate re-applies the document — the
        // same path the entry-info page collapse already exercises.
        // The visibility decision itself lives in
        // ApplyDocumentSurfaceState, which also accounts for the
        // native Markdown surface and its preview WebView.
        ApplyDocumentSurfaceState();
    }

    /// <summary>
    /// True while Markdown input is happening on the native surface.
    /// The Vditor page takes precedence when both surfaces are
    /// enabled (both shells set both; the switch decides).
    /// </summary>
    private bool IsNativeMarkdownActive =>
        !UseVditorMarkdownSurface && UseNativeMarkdownSurface && _currentViewModel is { IsMarkdownMode: true };

    /// <summary>True while Markdown input is happening on the Vditor page.</summary>
    private bool IsVditorMarkdownActive =>
        UseVditorMarkdownSurface && _currentViewModel is { IsMarkdownMode: true };

    private bool IsDesktopMarkdownWorkspace => UsePaperLayout && IsVditorMarkdownActive;

    private void ApplyMetaBarVisibility()
    {
        var workspace = IsDesktopMarkdownWorkspace;
        WorkspaceProperties.IsVisible = workspace && ShowMetaBar;
        MetaBar.IsVisible = ShowMetaBar && (!workspace || WorkspaceProperties.IsChecked == true);
    }

    private void WorkspaceProperties_Click(object? sender, RoutedEventArgs e) => ApplyMetaBarVisibility();

    /// <summary>
    /// The desktop format bar drives the WebView rich channel (font
    /// pickers feed the page appearance, its buttons send exec()
    /// scripts); on either Markdown surface it has nothing to act
    /// on — each surface carries its own toolbar — so it hides
    /// while a Markdown surface is active. Hosts that suppress the
    /// bar entirely (mobile) are unaffected.
    /// </summary>
    private void ApplyFormatBarVisibility()
    {
        FormatBar.IsVisible = ShowFormatBar && !IsNativeMarkdownActive && !IsVditorMarkdownActive;
    }

    /// <summary>
    /// Single source of truth for which document surface is visible:
    /// the Vditor page (Vditor hosts in Markdown mode), else the
    /// native Markdown pane (fallback hosts in Markdown mode),
    /// otherwise the WebView RichPane. Both WebView panes are hidden
    /// entirely while the mode-switch prompt is open (native-composition
    /// occlusion, see ApplyModeSwitchPromptOverlayState); the native
    /// preview WebView follows the same occlusion rule as the RichPane.
    /// Becoming natively active focuses the text box so the platform
    /// raises the keyboard on entry, like any other edit page.
    /// </summary>
    private void ApplyDocumentSurfaceState()
    {
        var vditor = IsVditorMarkdownActive;
        var native = IsNativeMarkdownActive;
        var promptOpen = _currentViewModel is { IsModeSwitchPromptOpen: true };
        var wasNativeVisible = NativeMdPane.IsVisible;
        var desktopWorkspace = IsDesktopMarkdownWorkspace;
        EditorHeaderDate.IsVisible = !desktopWorkspace;
        EditorHeaderMeta.IsVisible = !desktopWorkspace;
        WorkspaceDocumentTitle.IsVisible = desktopWorkspace;
        if (!desktopWorkspace)
        {
            WorkspaceProperties.IsChecked = false;
        }

        ApplyPaperLayout();
        ApplyMetaBarVisibility();
        TitleBorder.IsVisible = !vditor;
        VditorPane.IsVisible = vditor && !promptOpen;
        NativeMdPane.IsVisible = native;
        RichPane.IsVisible = !vditor && !native && !promptOpen;
        ApplyFormatBarVisibility();
        NativeMdPreviewWebView.IsVisible = native && _nativeMdPreviewOn && !promptOpen;
        NativeMdTextBox.IsVisible = !_nativeMdPreviewOn || !native;
        if (native && !wasNativeVisible)
        {
            Dispatcher.UIThread.Post(() => NativeMdTextBox.Focus());
        }
    }

    // ---- Vditor page -----------------------------------------------

    private void OnVditorAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        // Same contract as the rich shell: a (re)created adapter is a
        // brand-new navigation, so no page is scriptable until the
        // page itself reports ready.
        _vditorGate.MarkPageGone();
        if (OperatingSystem.IsWindows())
        {
            VditorWebView.Navigate(VditorShell.WindowsPageUri);
        }
        else
        {
            VditorWebView.NavigateToString(VditorShell.LoadPageHtml());
        }
    }

    private void OnVditorAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        _vditorGate.MarkPageGone();
    }

    private void OnVditorNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        _vditorGate.MarkPageGone();
    }

    private void OnVditorProcessTerminated(object? sender, WebViewProcessTerminatedEventArgs e)
    {
        _vditorGate.MarkPageGone();
    }

    private async void OnVditorMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (_currentViewModel is null || string.IsNullOrWhiteSpace(e.Body))
        {
            return;
        }

        VditorBridgeMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<VditorBridgeMessage>(e.Body, JsonOptions);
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
            case VditorBridgeMessages.VditorReady:
                _vditorGate.MarkPageReady();
                _vditorGate.RequestAppearanceApply();
                await ApplyVditorDocumentAsync();
                break;

            case VditorBridgeMessages.VditorContentChanged:
                if (!IsVditorMarkdownActive || message.Source is null)
                {
                    return;
                }

                _vditorSync.NoteContentChanged();
                if (!_vditorSync.IsApplying)
                {
                    // Keep the view-model's source current: entry
                    // switches and the dirty indicator read it, and
                    // a save that finds the page gone still saves
                    // the latest reported text.
                    _currentViewModel.AcceptPulledMarkdownSource(message.Source);
                }

                break;
        }
    }

    private Task ApplyVditorDocumentAsync()
    {
        // Coalesced like the rich gate: repeated requests while the
        // page is loading produce ONE apply, of the latest document.
        _vditorGate.RequestDocumentApply();
        return FlushVditorGateAsync();
    }

    private Task ExecuteVditorScriptAsync(string script)
    {
        _vditorGate.EnqueueScript(script);
        return FlushVditorGateAsync();
    }

    /// <summary>
    /// The Vditor counterpart of <see cref="FlushGateAsync"/>: drains
    /// the gate page's owed work while it reports a loaded page, with
    /// the same abort-and-retry net.
    /// </summary>
    private async Task FlushVditorGateAsync()
    {
        if (_isFlushingVditor)
        {
            return;
        }

        _isFlushingVditor = true;
        try
        {
            while (_vditorGate.IsPageReady)
            {
                var work = _vditorGate.DrainWork();
                if (work.Count == 0)
                {
                    break;
                }

                for (var i = 0; i < work.Count; i++)
                {
                    try
                    {
                        await ExecuteVditorWorkItemAsync(work[i]);
                    }
                    catch (InvalidOperationException)
                    {
                        var remaining = new List<EditorWorkItem>(work.Count - i);
                        for (var j = i; j < work.Count; j++)
                        {
                            remaining.Add(work[j]);
                        }

                        _vditorGate.AbortWork(remaining);
                        break;
                    }
                }
            }
        }
        finally
        {
            _isFlushingVditor = false;
        }
    }

    private async Task ExecuteVditorWorkItemAsync(EditorWorkItem item)
    {
        switch (item.Kind)
        {
            case EditorWorkKind.Document:
                if (_currentViewModel is null || !_currentViewModel.IsMarkdownMode)
                {
                    return;
                }

                _vditorSync.BeginApply();
                try
                {
                    var source = _currentViewModel.MarkdownSource;
                    if (OperatingSystem.IsWindows())
                    {
                        // Recover pasted Mermaid in the editor without dirtying the saved entry.
                        source = MarkdownMermaidRecovery.RecoverNestedFlowcharts(source);
                    }

                    var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(source));
                    await VditorWebView.InvokeScript(VditorScript.SetContentFromBase64(payload));
                }
                finally
                {
                    _vditorSync.EndApply();
                }

                break;

            case EditorWorkKind.Appearance:
                await VditorWebView.InvokeScript(VditorScript.SetTheme(CurrentPalette()));
                break;
            case EditorWorkKind.Script:
                if (item.Script is not null)
                {
                    await VditorWebView.InvokeScript(item.Script);
                }

                break;
        }
    }

    /// <summary>
    /// The dirty-gated pull behind every save path: only a page that
    /// reported user edits is asked for its (authoritative, possibly
    /// normalised) value. An unedited document is never pulled, so
    /// its stored bytes survive a save untouched.
    /// </summary>
    private async Task PullVditorValueIfDirtyAsync()
    {
        if (_currentViewModel is null || !_vditorSync.ShouldPullForSave(_vditorGate.IsPageReady))
        {
            return;
        }

        var value = await GetVditorValueAsync();
        _currentViewModel.AcceptPulledMarkdownSource(value);
        _vditorSync.NotePulled();
    }

    private async Task<string> GetVditorValueAsync()
    {
        if (!_vditorGate.IsPageReady || _currentViewModel is null)
        {
            return _currentViewModel?.MarkdownSource ?? string.Empty;
        }

        string? raw;
        try
        {
            raw = await VditorWebView.InvokeScript(VditorScript.GetValue);
        }
        catch (InvalidOperationException)
        {
            // The page died without an event reaching us: believe the
            // exception, re-pend the apply, save what the view-model
            // holds (kept current by the page's edit reports).
            _vditorGate.MarkPageGone();
            _vditorGate.RequestDocumentApply();
            return _currentViewModel.MarkdownSource;
        }

        if (string.IsNullOrEmpty(raw))
        {
            return _currentViewModel.MarkdownSource;
        }

        try
        {
            return JsonSerializer.Deserialize<string>(raw, JsonOptions) ?? _currentViewModel.MarkdownSource;
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private sealed class VditorBridgeMessage
    {
        public string Type { get; set; } = string.Empty;

        public string? Source { get; set; }
    }

    // ---- Native Markdown surface ----------------------------------

    /// <summary>
    /// Inserts text at the native surface's caret, replacing any
    /// selection. <paramref name="caretBack"/> moves the caret back
    /// from the end of the insertion (used to land inside a fenced
    /// code block's empty middle line).
    /// </summary>
    private void InsertIntoNativeMd(string text, int caretBack = 0)
    {
        var box = NativeMdTextBox;
        var current = box.Text ?? string.Empty;
        var start = Math.Clamp(box.SelectionStart, 0, current.Length);
        var end = Math.Clamp(box.SelectionEnd, start, current.Length);
        box.Text = current[..start] + text + current[end..];
        var caret = start + text.Length - Math.Clamp(caretBack, 0, text.Length);
        box.SelectionStart = caret;
        box.SelectionEnd = caret;
        box.Focus();
    }

    // ---- Native Markdown surface undo/redo -------------------------

    /// <summary>
    /// Clears the native surface's history for a new document.
    /// Runs from the reload notification, which the view-model
    /// raises AFTER the new source is already in place — so the
    /// load's own source change (recorded a moment earlier, before
    /// anyone knew a load was coming) is wiped here along with the
    /// previous document's history, and the shadow restarts at the
    /// loaded source.
    /// </summary>
    private void ResetNativeHistory()
    {
        _nativeUndoStack.Clear();
        _nativeRedoStack.Clear();
        _nativeHistoryShadow = _currentViewModel?.MarkdownSource;
    }

    private void RecordNativeHistory()
    {
        if (!UseNativeMarkdownSurface || _currentViewModel is null)
        {
            return;
        }

        var source = _currentViewModel.MarkdownSource;
        if (_nativeApplyingHistory)
        {
            _nativeHistoryShadow = source;
            return;
        }

        if (_nativeHistoryShadow is not null && source != _nativeHistoryShadow)
        {
            if (_nativeUndoStack.Count >= NativeHistoryLimit)
            {
                _nativeUndoStack.RemoveAt(0);
            }

            _nativeUndoStack.Add((_nativeHistoryShadow, NativeMdTextBox.CaretIndex));
            _nativeRedoStack.Clear();
        }

        _nativeHistoryShadow = source;
    }

    private void NativeMdUndo()
    {
        if (_nativeUndoStack.Count == 0)
        {
            return;
        }

        var state = _nativeUndoStack[^1];
        _nativeUndoStack.RemoveAt(_nativeUndoStack.Count - 1);
        _nativeRedoStack.Add((NativeMdTextBox.Text ?? string.Empty, NativeMdTextBox.CaretIndex));
        ApplyNativeHistoryState(state);
    }

    private void NativeMdRedo()
    {
        if (_nativeRedoStack.Count == 0)
        {
            return;
        }

        var state = _nativeRedoStack[^1];
        _nativeRedoStack.RemoveAt(_nativeRedoStack.Count - 1);
        _nativeUndoStack.Add((NativeMdTextBox.Text ?? string.Empty, NativeMdTextBox.CaretIndex));
        ApplyNativeHistoryState(state);
    }

    private void ApplyNativeHistoryState((string Text, int Caret) state)
    {
        _nativeApplyingHistory = true;
        try
        {
            // The view-model first: its synchronous PropertyChanged
            // is what the recorder listens to, so the application
            // must land inside the flag's scope. The text box is set
            // as well so the surface and the caret update now, not
            // whenever the binding's deferred pass gets to it (the
            // binding then writes the same value back — a no-op).
            if (_currentViewModel is not null)
            {
                _currentViewModel.MarkdownSource = state.Text;
            }

            NativeMdTextBox.Text = state.Text;
            var caret = Math.Clamp(state.Caret, 0, state.Text.Length);
            NativeMdTextBox.SelectionStart = caret;
            NativeMdTextBox.SelectionEnd = caret;
        }
        finally
        {
            _nativeApplyingHistory = false;
            _nativeHistoryShadow = state.Text;
        }

        NativeMdTextBox.Focus();
    }

    private void ApplyNativeMdResult((string Text, int SelStart, int SelEnd) result)
    {
        var box = NativeMdTextBox;
        box.Text = result.Text;
        box.SelectionStart = Math.Clamp(result.SelStart, 0, result.Text.Length);
        box.SelectionEnd = Math.Clamp(result.SelEnd, 0, result.Text.Length);
        box.Focus();
    }

    private void NativeMdBold_Click(object? sender, RoutedEventArgs e)
        => ApplyNativeMdResult(MarkdownTextEditing.WrapInline(
            NativeMdTextBox.Text ?? string.Empty,
            NativeMdTextBox.SelectionStart, NativeMdTextBox.SelectionEnd,
            "**", LocalizationService.Instance.GetString("Diary.Editor.Tool.Bold")));

    private void NativeMdItalic_Click(object? sender, RoutedEventArgs e)
        => ApplyNativeMdResult(MarkdownTextEditing.WrapInline(
            NativeMdTextBox.Text ?? string.Empty,
            NativeMdTextBox.SelectionStart, NativeMdTextBox.SelectionEnd,
            "*", LocalizationService.Instance.GetString("Diary.Editor.Tool.Italic")));

    private void NativeMdCode_Click(object? sender, RoutedEventArgs e)
        => ApplyNativeMdResult(MarkdownTextEditing.WrapInline(
            NativeMdTextBox.Text ?? string.Empty,
            NativeMdTextBox.SelectionStart, NativeMdTextBox.SelectionEnd,
            "`", LocalizationService.Instance.GetString("Diary.Editor.Tool.Code")));

    private void NativeMdLink_Click(object? sender, RoutedEventArgs e)
        => ApplyNativeMdResult(MarkdownTextEditing.MakeLink(
            NativeMdTextBox.Text ?? string.Empty,
            NativeMdTextBox.SelectionStart, NativeMdTextBox.SelectionEnd,
            LocalizationService.Instance.GetString("Diary.Editor.Tool.Link"),
            "https://"));

    private void NativeMdHeading_Click(object? sender, RoutedEventArgs e)
        => ApplyNativeMdCaret(MarkdownTextEditing.ApplyLinePrefix(
            NativeMdTextBox.Text ?? string.Empty,
            NativeMdTextBox.SelectionStart, NativeMdTextBox.SelectionEnd,
            MarkdownTextEditing.LinePrefixKind.Heading));

    private void NativeMdQuote_Click(object? sender, RoutedEventArgs e)
        => ApplyNativeMdCaret(MarkdownTextEditing.ApplyLinePrefix(
            NativeMdTextBox.Text ?? string.Empty,
            NativeMdTextBox.SelectionStart, NativeMdTextBox.SelectionEnd,
            MarkdownTextEditing.LinePrefixKind.Quote));

    private void NativeMdBullet_Click(object? sender, RoutedEventArgs e)
        => ApplyNativeMdCaret(MarkdownTextEditing.ApplyLinePrefix(
            NativeMdTextBox.Text ?? string.Empty,
            NativeMdTextBox.SelectionStart, NativeMdTextBox.SelectionEnd,
            MarkdownTextEditing.LinePrefixKind.Bullet));

    private void ApplyNativeMdCaret((string Text, int Caret) result)
    {
        var box = NativeMdTextBox;
        box.Text = result.Text;
        var caret = Math.Clamp(result.Caret, 0, result.Text.Length);
        box.SelectionStart = caret;
        box.SelectionEnd = caret;
        box.Focus();
    }

    private void NativeMdPreviewToggle_Click(object? sender, RoutedEventArgs e)
        => SetNativeMdPreview(!_nativeMdPreviewOn);

    /// <summary>Whether the native Markdown surface is currently showing its read-only preview half.</summary>
    public bool IsNativeMdPreviewOn => _nativeMdPreviewOn;

    /// <summary>
    /// Runs one of the native Markdown toolbar actions by name
    /// ("bold" / "italic" / "heading" / "bullet" / "quote" /
    /// "code" / "link" / "preview"). This is the entry point the
    /// mobile shell's merged keyboard-slim action bar uses while
    /// this view's own toolbar row is hidden: every action forwards
    /// to exactly the handler the built-in toolbar buttons run, so
    /// the editing semantics (selection handling, caret placement,
    /// focus return) are identical. No-op unless the native
    /// Markdown surface is the active document surface.
    /// </summary>
    public void ApplyNativeMdToolbarAction(string action)
    {
        if (!IsNativeMarkdownActive)
        {
            return;
        }

        // The toolbar handlers ignore their event args entirely;
        // a shared synthetic instance stands in for the real
        // button-click args on this forwarded path.
        switch (action)
        {
            case "bold":
                NativeMdBold_Click(null, SyntheticRoutedEventArgs);
                break;
            case "italic":
                NativeMdItalic_Click(null, SyntheticRoutedEventArgs);
                break;
            case "heading":
                NativeMdHeading_Click(null, SyntheticRoutedEventArgs);
                break;
            case "bullet":
                NativeMdBullet_Click(null, SyntheticRoutedEventArgs);
                break;
            case "quote":
                NativeMdQuote_Click(null, SyntheticRoutedEventArgs);
                break;
            case "code":
                NativeMdCode_Click(null, SyntheticRoutedEventArgs);
                break;
            case "link":
                NativeMdLink_Click(null, SyntheticRoutedEventArgs);
                break;
            case "preview":
                SetNativeMdPreview(!_nativeMdPreviewOn);
                break;
        }
    }

    private static readonly RoutedEventArgs SyntheticRoutedEventArgs = new();

    /// <summary>
    /// One-shot scripts currently queued for the Vditor page
    /// (inserts composed while no page is loaded). Exposed so the
    /// wiring tests can prove insert routing on hosts where the
    /// WebView never becomes ready; on device the queue drains the
    /// moment the page reports ready.
    /// </summary>
    public int PendingVditorScriptCount => _vditorGate.PendingScriptCount;

    /// <summary>
    /// Flips the native surface between its editing and preview
    /// halves. The preview document is rebuilt on every entry (the
    /// view-model's Markdig fragment for the current source, in the
    /// shared preview document with the active palette and editor
    /// font) and shown read-only; the source is never touched.
    /// </summary>
    private void SetNativeMdPreview(bool on)
    {
        _nativeMdPreviewOn = on;
        NativeMdPreviewToggle.Content = LocalizationService.Instance.GetString(
            on ? "Diary.Editor.Markdown.Edit" : "Diary.Editor.Markdown.Preview");
        if (on && _currentViewModel is not null)
        {
            var document = HtmlDocumentBuilder.BuildPreviewDocument(
                _currentViewModel.MarkdownPreviewFragment,
                CurrentPalette(),
                _currentViewModel.SelectedFontFamily,
                _currentViewModel.SelectedFontSize);
            NativeMdPreviewWebView.NavigateToString(document);
        }

        ApplyDocumentSurfaceState();
        if (!on)
        {
            Dispatcher.UIThread.Post(() => NativeMdTextBox.Focus());
        }
    }

    private void OnNativeMdTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        // Undo/redo keys go to the surface's own history (see the
        // history fields): the TextBox's built-in stack knows
        // nothing of the view's programmatic edits, so letting it
        // answer Ctrl+Z would undo a different edit than the menu
        // command does.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Z)
        {
            e.Handled = true;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                NativeMdRedo();
            }
            else
            {
                NativeMdUndo();
            }

            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Y)
        {
            e.Handled = true;
            NativeMdRedo();
            return;
        }

        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        var box = NativeMdTextBox;
        var text = box.Text ?? string.Empty;
        if (MarkdownTextEditing.TryHandleEnter(text, box.CaretIndex, out var newText, out var newCaret))
        {
            e.Handled = true;
            box.Text = newText;
            box.SelectionStart = newCaret;
            box.SelectionEnd = newCaret;
        }
    }

    private void OnNativeMdTextBoxTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text is not { Length: 1 } typed)
        {
            return;
        }

        var box = NativeMdTextBox;
        if (MarkdownTextEditing.TryAutoPair(
                box.Text ?? string.Empty, box.SelectionStart, box.SelectionEnd, typed[0],
                out var newText, out var selStart, out var selEnd))
        {
            e.Handled = true;
            box.Text = newText;
            box.SelectionStart = selStart;
            box.SelectionEnd = selEnd;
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

    private EditorPalette CurrentPalette() => _currentViewModel?.CurrentPalette ?? EditorPalette.Dark;

    private void OnThemePaletteChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => _ = ApplyEditorAppearanceAsync());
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
        _vditorGate.RequestAppearanceApply();
        return Task.WhenAll(FlushGateAsync(), FlushVditorGateAsync());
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
                    // Rich channel only: Markdown mode is served by
                    // the Vditor page / the native surface, never by
                    // this page, so a document apply here is always
                    // the rich document. (In Markdown mode the flush
                    // still runs — the owed apply simply re-pushes
                    // the rich form the hidden page will show if the
                    // mode flips back.)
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

        // Attachment channel payload (attachment-open).
        public string? AttachmentId { get; set; }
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
