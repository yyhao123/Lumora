using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Shiguang.App.Diagnostics;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.Core.Services;

namespace Shiguang.App.Views;

/// <summary>
/// The diary editor host. Since the B1 surface abstraction
/// (SOLID review) this view only selects and orchestrates: the
/// three document surfaces — rich-text WebView, Vditor page,
/// native Markdown TextBox — each own their lifecycle behind
/// <see cref="IDocumentSurface"/> (see
/// <see cref="RichTextSurfaceAdapter"/>,
/// <see cref="VditorSurfaceAdapter"/> and
/// <see cref="NativeMarkdownSurfaceAdapter"/>), and this class
/// keeps the shell concerns: the visibility matrix, the paper
/// layout, the header/meta/format chrome, the auto-save timer
/// and the save/command routing onto whichever surface is
/// active.
/// </summary>
public partial class DiaryEditorView : UserControl, IDocumentSurfaceHost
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
    /// Whether the caret sits inside a table on the active surface
    /// (tables phase 1). The view aggregates the three surfaces'
    /// table-state reports into this one property and mirrors it
    /// onto the view-model, so the desktop Insert menu and the
    /// mobile insert bar bind one flag for the table-operation
    /// group's visibility. Defaults to false.
    /// </summary>
    public static readonly StyledProperty<bool> IsCaretInTableProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(IsCaretInTable), defaultValue: false);

    public bool IsCaretInTable
    {
        get => GetValue(IsCaretInTableProperty);
        set => SetValue(IsCaretInTableProperty, value);
    }

    /// <summary>
    /// Enables the desktop writing-first paper column (boxless 720,
    /// merged meta+format row) for both rich text and Markdown.
    /// Mobile uses its own full-width layout.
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

    /// <summary>
    /// Hides every native (WebView) document surface while a
    /// whole-window Avalonia overlay covers the shell — the
    /// desktop settings page. A NativeWebView is a native HWND
    /// (airspace): no Avalonia overlay, however late in the
    /// panel, can paint over it, so the editor paper showed
    /// through the settings page as a grey block covering the
    /// rows beneath (device report 2026-12-23). This reuses
    /// the pane-visibility rule the history panel already
    /// relies on: the panes hide, the WebViews and their
    /// in-page editing state stay alive, and clearing the flag
    /// re-shows the active pane through the same visibility
    /// matrix — no reload, no lost edits. The native Markdown
    /// text box is an Avalonia surface and stays as-is; the
    /// overlay covers it normally.
    /// </summary>
    public static readonly StyledProperty<bool> SuppressNativeSurfacesProperty =
        AvaloniaProperty.Register<DiaryEditorView, bool>(nameof(SuppressNativeSurfaces), defaultValue: false);

    public bool SuppressNativeSurfaces
    {
        get => GetValue(SuppressNativeSurfacesProperty);
        set => SetValue(SuppressNativeSurfacesProperty, value);
    }

    private readonly Dictionary<string, Button> _toolbarButtons = new();
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly RichTextSurfaceAdapter _richSurface;
    private readonly VditorSurfaceAdapter _vditorSurface;
    private readonly NativeMarkdownSurfaceAdapter _nativeSurface;
    private DiaryEditorViewModel? _currentViewModel;
    private bool _isAutoSaving;
    private bool _isDetached;

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private bool IsStale(DiaryEditorViewModel viewModel, int generation) =>
        _isDetached
        || !ReferenceEquals(_currentViewModel, viewModel)
        || viewModel.DocumentGeneration != generation;

    // Global theme (package F): the palette comes from the view-model
    // (which owns the theme service); the editor palette is pushed
    // into the pages with the appearance apply, the preview
    // re-navigates on palette changes.

    public DiaryEditorView()
    {
        InitializeComponent();
        _richSurface = new RichTextSurfaceAdapter(EditorWebView, this);
        _richSurface.SelectionStateChanged += (_, state) => RunOnUiThread(() => ApplyToolbarState(state));
        _richSurface.TableStateChanged += OnSurfaceTableStateChanged;
        _vditorSurface = new VditorSurfaceAdapter(VditorWebView, this, () => IsVditorMarkdownActive);
        _vditorSurface.TableStateChanged += OnSurfaceTableStateChanged;
        _vditorSurface.DocumentApplied += (_, _) => RunOnUiThread(() =>
        {
            if (!_isDetached && _currentViewModel is not null)
            {
                ApplyDocumentSurfaceState();
            }
        });
        _nativeSurface = new NativeMarkdownSurfaceAdapter(
            NativeMdTextBox, NativeMdPreviewWebView, NativeMdPreviewToggle, this,
            () => UseNativeMarkdownSurface, () => IsNativeMarkdownActive);
        _nativeSurface.TableStateChanged += OnSurfaceTableStateChanged;
        _nativeSurface.PreviewStateChanged += (_, _) => RunOnUiThread(() =>
        {
            if (!_isDetached && _currentViewModel is not null)
            {
                ApplyDocumentSurfaceState();
            }
        });
        RegisterToolbarButtons();
        AttachedToVisualTree += (_, _) => _isDetached = false;
        DetachedFromVisualTree += (_, _) => _isDetached = true;
        DataContextChanged += OnDataContextChanged;
        ActualThemeVariantChanged += (_, _) =>
        {
            ApplyPaperLayout();
            // The native shell follows ActualThemeVariant on its
            // own; the WebView pages only follow when the palette
            // is pushed. Re-push here too so a variant flip can
            // never leave the editing area on the old palette
            // (editor-theme incident, 2026-12-21).
            _ = ApplyEditorAppearanceAsync();
        };

        // Auto-save (Phase 0): while the document is dirty, a UI-thread timer
        // pulls the current content from the active surface and saves through
        // the same path as the Save button. Interval/enabled come from
        // settings via the view-model and are re-applied whenever they change.
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(SettingKeys.DefaultAutoSaveIntervalSeconds) };
        _autoSaveTimer.Tick += OnAutoSaveTimerTick;
        _autoSaveTimer.Start();
    }

    /// <summary>
    /// One surface reported the caret entering or leaving a table.
    /// Only the active surface's report counts — a hidden page's
    /// stale state must never flip the operation group.
    /// </summary>
    private void OnSurfaceTableStateChanged(object? sender, bool inTable)
    {
        RunOnUiThread(() =>
        {
            if (_isDetached || !ReferenceEquals(sender, ActiveSurface))
            {
                return;
            }

            SetCaretInTable(inTable);
        });
    }

    /// <summary>
    /// Re-asks the active surface for its in-table state (surface
    /// switches, mode switches and entry loads): the event channel
    /// only fires on change, so a switch needs an explicit query.
    /// </summary>
    private async Task RefreshTableStateAsync()
    {
        bool inTable;
        try
        {
            inTable = await ActiveSurface.IsCaretInTableAsync();
        }
        catch
        {
            inTable = false;
        }

        SetCaretInTable(inTable);
    }

    private void SetCaretInTable(bool value)
    {
        if (IsCaretInTable == value && _currentViewModel?.IsCaretInTable == value)
        {
            return;
        }

        IsCaretInTable = value;
        if (_currentViewModel is not null)
        {
            _currentViewModel.IsCaretInTable = value;
        }
    }

    DiaryEditorViewModel? IDocumentSurfaceHost.ViewModel => _currentViewModel;

    EditorPalette IDocumentSurfaceHost.CurrentPalette => CurrentPalette();

    bool IDocumentSurfaceHost.UseDesktopPaperLayout => UsePaperLayout;

    /// <summary>The three surfaces, in selection order (Vditor, native, rich fallback).</summary>
    private IEnumerable<IDocumentSurface> AllSurfaces
    {
        get
        {
            yield return _vditorSurface;
            yield return _nativeSurface;
            yield return _richSurface;
        }
    }

    /// <summary>
    /// The surface currently receiving input: the Vditor page in
    /// Markdown mode when the Vditor switch is on, else the native
    /// surface in Markdown mode when it is wired, else the
    /// rich-text shell (rich entries, and the degenerate Markdown
    /// configuration with neither Markdown surface enabled).
    /// </summary>
    private IDocumentSurface ActiveSurface =>
        IsVditorMarkdownActive ? _vditorSurface :
        IsNativeMarkdownActive ? _nativeSurface :
        _richSurface;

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
            _ = _vditorSurface.ApplyDocumentAsync();
        }

        if (change.Property == KeyboardSlimProperty)
        {
            NativeMdToolbar.IsVisible = !change.GetNewValue<bool>();
        }

        if (change.Property == SuppressNativeSurfacesProperty)
        {
            ApplyDocumentSurfaceState();
        }
    }

    /// <summary>
    /// Applies the paper (desktop) or flat (mobile) writing-surface
    /// layout. It re-runs on theme changes to resolve the pane brushes.
    /// </summary>
    private void ApplyPaperLayout()
    {
        // Writing-first (A 方案): rich text and Markdown wear the
        // same boxless 720 column on a same-colour stage — the old
        // Markdown "document workspace" (full-bleed paper, header
        // title swap, meta behind a Properties toggle, shell hiding
        // its sidebars) is retired; the Vditor page insets its text
        // to the same 720 (vditor.html), so both modes line up.
        // Mobile (UsePaperLayout=false) keeps its flat full-width
        // layout byte-for-byte.
        var paper = UsePaperLayout;
        EditorLayoutRoot.Classes.Set("paper-editor", paper);
        if (paper)
        {
            PaperCard.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            PaperCard.Background = ThemeBrush("SgEditorBackground");
            PaperCard.CornerRadius = new CornerRadius(0);
            PaperCard.MaxWidth = DesktopWritingLayout.PaperMaxWidth;
            PaperCard.Margin = new Thickness(0);
            PaperCard.BoxShadow = default;
            MetaFormatBar.MaxWidth = DesktopWritingLayout.PaperMaxWidth;
            TitleBorder.Background = null;
            TitleBorder.Padding = new Thickness(24, 28, 24, 2);
            TitleBorder.BorderThickness = new Thickness(0);
            TitleBox.FontSize = DesktopWritingLayout.PaperTitleFontSize;
            TitleBox.FontWeight = Avalonia.Media.FontWeight.Bold;
            TitleBox.TextAlignment = Avalonia.Media.TextAlignment.Left;
            RichPane.Margin = new Thickness(0, 2, 0, 18);
            RichPane.BorderThickness = new Thickness(0);
            RichPane.Background = null;
            NativeMdPane.Margin = new Thickness(0, 4, 0, 18);
            NativeMdPane.BorderThickness = new Thickness(0);
            NativeMdPane.Background = null;
            VditorPane.Margin = new Thickness(0, 4, 0, 18);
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
            MetaFormatBar.MaxWidth = double.PositiveInfinity;
            // Mobile mockup定版: flat uniform ground, title centred
            // above the body, no boxed panes or hairlines.
            TitleBorder.Background = null;
            TitleBorder.Padding = new Thickness(24, 20, 24, 4);
            TitleBorder.BorderThickness = new Thickness(0);
            TitleBox.FontSize = 20;
            TitleBox.FontWeight = Avalonia.Media.FontWeight.Normal;
            TitleBox.TextAlignment = Avalonia.Media.TextAlignment.Center;
            TitleBox.PlaceholderForeground = ThemeBrush("SgTextMuted");
            RichPane.Margin = new Thickness(0);
            RichPane.BorderThickness = new Thickness(0);
            RichPane.CornerRadius = new CornerRadius(0);
            RichPane.Background = null;
            NativeMdPane.Margin = new Thickness(0);
            NativeMdPane.BorderThickness = new Thickness(0);
            NativeMdPane.CornerRadius = new CornerRadius(0);
            NativeMdPane.Background = null;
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
        // in the new one — on ANY surface. Every surface answers
        // the same DropQueuedScripts call, so no surface can be
        // forgotten again. The owed document/appearance applies
        // stay: their payloads are read from the NEW view-model
        // when the flush executes.
        foreach (var surface in AllSurfaces)
        {
            surface.DropQueuedScripts();
        }

        if (_currentViewModel is null)
        {
            _nativeSurface.ResetHistory();
            SetCaretInTable(false);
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
        _nativeSurface.ResetHistory();
        SetCaretInTable(false);
        _ = RefreshTableStateAsync();
        ApplyDocumentSurfaceState();
        ApplyAutoSaveSettings();
        _ = _richSurface.ApplyDocumentAsync();
        _ = ApplyEditorAppearanceAsync();
        _ = _vditorSurface.ApplyDocumentAsync();
    }

    private async void OnSaveRequested(object? sender, EventArgs e)
    {
        await SaveCurrentAsync();
    }

    private async Task SaveCurrentAsync()
    {
        if (_currentViewModel is null)
        {
            return;
        }

        // Every surface answers the same pull; the save itself is
        // the view-model's alone. (The rich pull is exactly the
        // fetch half of the old SaveFromEditorAsync.)
        await ActiveSurface.PullContentForSaveAsync();
        await _currentViewModel.SaveAsync();
    }

    private async void OnEditorCommandRequested(object? sender, string command)
    {
        await ActiveSurface.ExecuteCommandAsync(command);
    }

    private async void OnTextInsertRequested(object? sender, string text)
    {
        await ActiveSurface.InsertTextAsync(text);
    }

    private async void OnImageInsertRequested(object? sender, Shiguang.Core.Attachments.EditorImageInsertResult result)
    {
        await ActiveSurface.InsertImageAsync(result);
    }

    private async void OnAttachmentInsertRequested(object? sender, Shiguang.Core.Attachments.EditorAttachmentInsertResult result)
    {
        await ActiveSurface.InsertAttachmentAsync(result);
    }

    private async void OnAutoSaveTimerTick(object? sender, EventArgs e)
    {
        if (_isAutoSaving || _currentViewModel is not { IsDirty: true } viewModel)
        {
            return;
        }

        // The readiness question is the active surface's own: the
        // rich shell must have a page loaded (its content lives
        // there), the Markdown surfaces keep their source in the
        // view-model and never wait. The rich surface's apply flag
        // stands the tick down even in Markdown mode, where the
        // hidden page still re-pushes the rich form.
        var surface = ActiveSurface;
        if (!viewModel.AutoSaveEnabled || _richSurface.IsApplyingDocument || !surface.IsReadyForAutoSave)
        {
            return;
        }

        _isAutoSaving = true;
        try
        {
            await surface.PullContentForSaveAsync();
            await viewModel.SaveAsync(isAutoSave: true);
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

    private async void OnEditorDocumentReloadRequested(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnEditorDocumentReloadRequested(sender, e));
            return;
        }

        if (_isDetached || _currentViewModel is not { } viewModel || !ReferenceEquals(sender, viewModel))
        {
            return;
        }

        var generation = viewModel.DocumentGeneration;
        try
        {
            // Hide the Vditor pane BEFORE pushing the new document:
            // until the apply lands it still shows the previous
            // entry (stale-content incident, 2026-12-20). The
            // adapter's DocumentApplied re-shows it.
            ApplyDocumentSurfaceState();
            await _nativeSurface.OnDocumentReloadedAsync();
            if (IsStale(viewModel, generation))
            {
                return;
            }

            await _richSurface.OnDocumentReloadedAsync();
            if (IsStale(viewModel, generation))
            {
                return;
            }

            await _vditorSurface.OnDocumentReloadedAsync();
            if (IsStale(viewModel, generation))
            {
                return;
            }

            await RefreshTableStateAsync();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("DiaryEditorView.OnEditorDocumentReloadRequested", ex);
        }
    }

    private async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnViewModelPropertyChanged(sender, e));
            return;
        }

        if (_isDetached || _currentViewModel is not { } viewModel || !ReferenceEquals(sender, viewModel))
        {
            return;
        }

        try
        {
            if (e.PropertyName is nameof(DiaryEditorViewModel.IsHistoryOpen))
            {
                // Same native-occlusion rule the retired mode-switch
                // prompt needed: hide the WebView panes while the
                // history panel is open.
                ApplyDocumentSurfaceState();
            }

            if (e.PropertyName is nameof(DiaryEditorViewModel.IsSourceView))
            {
                var generation = viewModel.DocumentGeneration;
                if (viewModel.IsSourceView)
                {
                    // Wysiwyg → source: pull the page first (dirty
                    // gate inside — an unedited document is never
                    // rewritten), then show the native source surface
                    // bound to the same MarkdownSource.
                    await _vditorSurface.PullContentForSaveAsync();
                    if (IsStale(viewModel, generation))
                    {
                        return;
                    }

                    ApplyDocumentSurfaceState();
                }
                else
                {
                    // Source → wysiwyg: re-apply the (possibly edited)
                    // source into the page.
                    ApplyDocumentSurfaceState();
                    await _vditorSurface.ApplyDocumentAsync();
                    if (IsStale(viewModel, generation))
                    {
                        return;
                    }
                }

                _ = RefreshTableStateAsync();
            }

            if (e.PropertyName is nameof(DiaryEditorViewModel.IsMarkdownMode))
            {
                ApplyDocumentSurfaceState();
                _ = _vditorSurface.ApplyDocumentAsync();
                _ = RefreshTableStateAsync();
            }

            if (e.PropertyName is nameof(DiaryEditorViewModel.MarkdownSource))
            {
                _nativeSurface.NoteSourceChanged();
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
        catch (Exception ex)
        {
            CrashLog.WriteCrash("DiaryEditorView.OnViewModelPropertyChanged", ex);
        }
    }

    private async void ToolbarButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string command)
        {
            return;
        }

        await _richSurface.ExecuteScriptAsync(EditorScript.Exec(command));
    }

    private async void SaveButton_Click(object? sender, RoutedEventArgs e)
    {
        await SaveCurrentAsync();
    }


    /// <summary>
    /// True while Markdown input is happening on the native surface.
    /// The Vditor page takes precedence when both surfaces are
    /// enabled (both shells set both; the switch decides).
    /// </summary>
    private bool IsNativeMarkdownActive =>
        UseNativeMarkdownSurface && _currentViewModel is { IsMarkdownMode: true }
        && (_currentViewModel.IsSourceView || !UseVditorMarkdownSurface);

    /// <summary>True while Markdown input is happening on the Vditor page.</summary>
    private bool IsVditorMarkdownActive =>
        UseVditorMarkdownSurface && _currentViewModel is { IsMarkdownMode: true, IsSourceView: false };

    /// <summary>
    /// The merged meta+format row's segment switches. Each segment
    /// keeps its own host switch exactly as the two stacked bars
    /// did — the mobile shell sets both false and renders its own
    /// chip row, so merging the desktop chrome cannot leak onto
    /// mobile; a host may still show either segment alone. The
    /// container row shows when either segment does.
    /// </summary>
    private void ApplyMetaBarVisibility() => ApplyChromeVisibility();

    /// <summary>
    /// The format segment stays on every surface: its font family /
    /// size pickers feed the appearance of all three surfaces (rich
    /// WebView, Vditor wysiwyg, native Markdown), so hiding the
    /// segment in Markdown mode left the desktop with no way to
    /// change the writing font. Only the rich-channel format
    /// buttons hide in Markdown mode (their own IsVisible binding);
    /// the Vditor page's toolbar carries those operations there.
    /// Hosts that suppress the segment entirely (mobile, where the
    /// settings page carries the same pickers) are unaffected.
    /// </summary>
    private void ApplyFormatBarVisibility() => ApplyChromeVisibility();

    private void ApplyChromeVisibility()
    {
        MetaBar.IsVisible = ShowMetaBar;
        FormatBar.IsVisible = ShowFormatBar;
        MetaFormatBar.IsVisible = MetaBar.IsVisible || FormatBar.IsVisible;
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
        var previewOn = _nativeSurface?.IsPreviewOn ?? false;
        // Native-occlusion rule: the history panel and a
        // whole-window overlay (desktop settings) both hide the
        // WebView panes — a native HWND paints over any Avalonia
        // surface stacked above it.
        var promptOpen = _currentViewModel is { IsHistoryOpen: true }
            || SuppressNativeSurfaces;
        var wasNativeVisible = NativeMdPane.IsVisible;
        ApplyPaperLayout();
        ApplyChromeVisibility();
        // Title lives in the body on every surface/shell (mockup:
        // top bar is only check + date/time + undo/redo + menu).
        TitleBorder.IsVisible = true;
        // The pane shows only once the page provably holds the
        // current document generation; while a new entry is
        // still being pushed in, the previous entry must not
        // show through (stale-content incident, 2026-12-20).
        var vditorHoldsCurrent = _currentViewModel is not null
            && _vditorSurface.AppliedGeneration == _currentViewModel.DocumentGeneration;
        VditorPane.IsVisible = vditor && !promptOpen && vditorHoldsCurrent;
        NativeMdPane.IsVisible = native;
        RichPane.IsVisible = !vditor && !native && !promptOpen;
        NativeMdPreviewWebView.IsVisible = native && previewOn && !promptOpen;
        NativeMdTextBox.IsVisible = !previewOn || !native;
        if (native && !wasNativeVisible)
        {
            Dispatcher.UIThread.Post(() => NativeMdTextBox.Focus());
        }
    }

    // ---- Native Markdown surface forwards -----------------------
    // The XAML toolbar buttons keep their handlers here; each one
    // forwards to the same operation the mobile shell's merged bar
    // reaches through ApplyNativeMdToolbarAction, so the editing
    // semantics live in exactly one place (the adapter).

    private void NativeMdBold_Click(object? sender, RoutedEventArgs e) => _nativeSurface.ApplyBold();

    private void NativeMdItalic_Click(object? sender, RoutedEventArgs e) => _nativeSurface.ApplyItalic();

    private void NativeMdCode_Click(object? sender, RoutedEventArgs e) => _nativeSurface.ApplyCode();

    private void NativeMdLink_Click(object? sender, RoutedEventArgs e) => _nativeSurface.ApplyLink();

    private void NativeMdHeading_Click(object? sender, RoutedEventArgs e) => _nativeSurface.ApplyHeading();

    private void NativeMdQuote_Click(object? sender, RoutedEventArgs e) => _nativeSurface.ApplyQuote();

    private void NativeMdBullet_Click(object? sender, RoutedEventArgs e) => _nativeSurface.ApplyBullet();

    private void NativeMdPreviewToggle_Click(object? sender, RoutedEventArgs e)
        => _nativeSurface.SetPreview(!_nativeSurface.IsPreviewOn);

    /// <summary>Whether the native Markdown surface is currently showing its read-only preview half.</summary>
    public bool IsNativeMdPreviewOn => _nativeSurface.IsPreviewOn;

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
    public void ApplyNativeMdToolbarAction(string action) => _nativeSurface.ApplyToolbarAction(action);

    /// <summary>
    /// One-shot scripts currently queued for the Vditor page
    /// (inserts composed while no page is loaded). Exposed so the
    /// wiring tests can prove insert routing on hosts where the
    /// WebView never becomes ready; on device the queue drains the
    /// moment the page reports ready.
    /// </summary>
    public int PendingVditorScriptCount => _vditorSurface.PendingScriptCount;

    /// <summary>
    /// Re-pushes the current editor appearance (palette + fonts)
    /// into both WebView pages. The mobile shell calls this on
    /// every editor open: the view is a reused single instance, so
    /// an appearance push lost while the page was hidden or its
    /// adapter was torn down would otherwise never be retried and
    /// the editing area would keep the previous theme
    /// (editor-theme incident, 2026-12-21).
    /// </summary>
    public void RefreshEditorAppearance() => _ = ApplyEditorAppearanceAsync();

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

    private Task ApplyEditorAppearanceAsync()
    {
        ApplyNativeSurfaceFonts();

        // Both WebView pages take the appearance (the rich page its
        // fonts + palette, the Vditor page its palette + font); each
        // adapter's flush also drains any document work owed.
        return Task.WhenAll(_richSurface.ApplyAppearanceAsync(), _vditorSurface.ApplyAppearanceAsync());
    }

    /// <summary>
    /// Title and native-Markdown source follow the editor font
    /// setting like the WebView surfaces (WenKai by default: Medium
    /// title, Regular source). This also fixes the long-standing
    /// "font family does nothing on the native surface" gap — the
    /// source box was hard-coded Consolas.
    /// </summary>
    private void ApplyNativeSurfaceFonts()
    {
        var selected = _currentViewModel?.SelectedFontFamily;
        var family = EditorFont.AvaloniaFamily(selected);
        TitleBox.FontFamily = family;
        TitleBox.FontWeight = EditorFont.IsWenKai(selected)
            ? Avalonia.Media.FontWeight.Medium
            : Avalonia.Media.FontWeight.SemiBold;
        NativeMdTextBox.FontFamily = family;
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
}
