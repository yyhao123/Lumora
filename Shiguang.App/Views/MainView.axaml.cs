using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FuX.Core.Aot.Localization;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class MainView : UserControl
{
    private MainViewModel? _viewModel;
    private Window? _hostWindow;
    private bool _settingsOverlayOpen;
    private readonly List<MenuItem> _fontFamilyItems = [];
    private readonly List<MenuItem> _fontSizeItems = [];

    public MainView()
    {
        InitializeComponent();
        // The desktop shell routes Markdown mode by the same
        // switch as mobile (MarkdownSurfaceSelection): Vditor is
        // the production Markdown surface; the axaml-declared
        // native surface stays wired as the fallback.
        EditorView.UseVditorMarkdownSurface = MarkdownSurfaceSelection.PreferVditor;
        WorkspaceSidebar.IsCheckedChanged += (_, _) =>
        {
            // The toggle writes the persisted preference on the VM;
            // the VM property drives the panes (one source of truth,
            // restored at startup before the view subscribes).
            if (_viewModel is not null)
            {
                _viewModel.IsSidebarVisible = WorkspaceSidebar.IsChecked == true;
            }
            else
            {
                ApplySidebarVisibility(WorkspaceSidebar.IsChecked == true);
            }
        };
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;

        // Merged title bar (沈清和 2026-12-16): reserve the system
        // caption buttons' 138px on Windows (route 1, see
        // MainWindow); elsewhere the row ends at the capsule.
        if (OperatingSystem.IsWindows())
        {
            CaptionSpacer.Width = DesktopWritingLayout.CaptionButtonsReserveWidth;
        }

        TitleBarBorder.PointerPressed += OnTitleBarPointerPressed;
        SizeChanged += (_, e) =>
        {
            ApplyTitleBarWidth(e.NewSize.Width);
            ApplySshLayout(e.NewSize.Width);
            ApplyDirectoryWorkspaceWidth(e.NewSize.Width);
        };
    }

    private void OnAttachedToVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        // The file picker service needs a TopLevel to reach the StorageProvider.
        StorageProviderFilePickerService.TopLevel = TopLevel.GetTopLevel(this);
        TopLevelExternalLinkService.TopLevel = TopLevel.GetTopLevel(this);
        TopLevelFileOpenService.TopLevel = TopLevel.GetTopLevel(this);
        // The vault's copy + 30-second compare-and-clear runs through
        // this registration on desktop (Android registers its native
        // sensitive-clipboard implementation instead); without it the
        // desktop vault's copy buttons would silently do nothing.
        TopLevelSecureClipboardService.TopLevel = TopLevel.GetTopLevel(this);

        // Inactive-window dimming for the merged title-bar row.
        _hostWindow = TopLevel.GetTopLevel(this) as Window;
        if (_hostWindow is not null)
        {
            _hostWindow.Activated += OnHostWindowActivationChanged;
            _hostWindow.Deactivated += OnHostWindowActivationChanged;
            _hostWindow.Opened += OnHostWindowOpened;
            ApplyTitleBarActivation();
            ShowPendingBookLogin();
        }

        ApplyTitleBarWidth(Bounds.Width);
    }

    private void OnDetachedFromVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= OnHostWindowActivationChanged;
            _hostWindow.Deactivated -= OnHostWindowActivationChanged;
            _hostWindow.Opened -= OnHostWindowOpened;
            _hostWindow = null;
        }
    }

    private void OnHostWindowOpened(object? sender, EventArgs e) =>
        ShowPendingBookLogin();

    private void OnHostWindowActivationChanged(object? sender, EventArgs e) =>
        ApplyTitleBarActivation();

    private void ApplyTitleBarActivation() =>
        TitleBarBorder.Classes.Set("inactive", _hostWindow is { IsActive: false });

    /// <summary>
    /// Narrow-window degradation (design §四): below 1000px the
    /// sync capsule collapses to status dot + icon with the full
    /// status as its tooltip; below 900px menu padding tightens.
    /// The menu itself never collapses.
    /// </summary>
    private void ApplyTitleBarWidth(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var capsuleCompact = DesktopWritingLayout.IsCapsuleCompact(width);
        SyncCapsuleLabel.IsVisible = !capsuleCompact;
        SyncCapsuleIcon.IsVisible = capsuleCompact;
        ToolTip.SetTip(
            SyncCapsule,
            capsuleCompact ? _viewModel?.SyncCapsuleText : null);
        TitleMenu.Classes.Set("compact", DesktopWritingLayout.IsMenuCompact(width));
    }

    /// <summary>
    /// Drag fallback for the merged title-bar row. On Windows the
    /// ElementRole=TitleBar marking makes the non-interactive
    /// parts native caption (drag, double-click maximize, snap,
    /// system menu) and this handler never sees those presses;
    /// where the press does reach the client area (other
    /// platforms, or if the native hit-test lets it through),
    /// route it through the system move loop via BeginMoveDrag —
    /// never manual Position changes, which would lose snap.
    /// Interactive children (menus, sidebar toggle, capsule)
    /// keep their own input.
    /// </summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(TitleBarBorder).Properties.IsLeftButtonPressed ||
            TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        if (e.Source is Avalonia.Visual source &&
            source.GetSelfAndVisualAncestors().Any(
                ancestor => ancestor is Button or ToggleButton or MenuItem))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            e.Handled = true;
            return;
        }

        window.BeginMoveDrag(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.FocusSearchRequested -= OnFocusSearchRequested;
            _viewModel.TemplatePickerRequested -= OnTemplatePickerRequested;
            _viewModel.TemplateManagerRequested -= OnTemplateManagerRequested;
            _viewModel.SaveAsTemplateRequested -= OnSaveAsTemplateRequested;
            _viewModel.DesktopSettingsRequested -= OnDesktopSettingsRequested;
            _viewModel.EntryReadingRequested -= OnEntryReadingRequested;
            _viewModel.BookLoginRequested -= OnBookLoginRequested;
            if (_viewModel.BookSetupWizard is { } oldWizard)
            {
                oldWizard.PropertyChanged -= OnBookSetupWizardPropertyChanged;
            }

            _viewModel.ExitRequested -= OnExitRequested;
            _viewModel.DiaryEditor.PropertyChanged -= OnEditorPropertyChanged;
            _viewModel.PropertyChanged -= OnShellPropertyChanged;
            if (_viewModel.Directories is { } oldDirectories)
            {
                oldDirectories.PropertyChanged -= OnDirectoriesPropertyChanged;
            }
        }

        _viewModel = DataContext as MainViewModel;
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.FocusSearchRequested += OnFocusSearchRequested;
        _viewModel.TemplatePickerRequested += OnTemplatePickerRequested;
        _viewModel.TemplateManagerRequested += OnTemplateManagerRequested;
        _viewModel.SaveAsTemplateRequested += OnSaveAsTemplateRequested;
        _viewModel.DesktopSettingsRequested += OnDesktopSettingsRequested;
        _viewModel.EntryReadingRequested += OnEntryReadingRequested;
        _viewModel.BookLoginRequested += OnBookLoginRequested;
        if (_viewModel.BookSetupWizard is { } wizard)
        {
            wizard.PropertyChanged += OnBookSetupWizardPropertyChanged;
        }

        _viewModel.ExitRequested += OnExitRequested;
        _viewModel.DiaryEditor.PropertyChanged += OnEditorPropertyChanged;
        _viewModel.PropertyChanged += OnShellPropertyChanged;
        if (_viewModel.Directories is { } directories)
        {
            directories.PropertyChanged += OnDirectoriesPropertyChanged;
        }

        ApplyDirectoryWorkspaceWidth(Bounds.Width);
        ApplyWorkspaceLayout();
        ApplySidebarVisibility(_viewModel.IsSidebarVisible);
        BuildFormatMenus();
        // The wizard check runs during shell initialization; if it
        // opened before this view subscribed, the overlay binding
        // already shows it — just suppress the editor's native
        // surfaces underneath (airspace) to match.
        ApplyNativeSurfaceSuppression();

        ShowPendingBookLogin();
    }

    // A lock can arrive before attachment, while in the tray, or during
    // shutdown. Only a visible shell can present the pending login.
    private void ShowPendingBookLogin()
    {
        if (_viewModel is { IsBookLoginVisible: true, BookLogin: { } login })
        {
            OnBookLoginRequested(this, login);
        }
    }

    private void OnFocusSearchRequested(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            // Ctrl+F is the global search: leave the directory
            // workspace so the search box it focuses is on screen.
            _viewModel.ExitDirectoryWorkspace();
            _viewModel.IsSidebarVisible = true;
        }
        else
        {
            WorkspaceSidebar.IsChecked = true;
        }
        SearchTextBox.Focus();
        SearchTextBox.SelectAll();
    }

    // ---- Template dialogs (Phase 2 package B) ----

    private async void OnTemplatePickerRequested(object? sender, TemplateLibraryViewModel library)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _viewModel is null)
        {
            return;
        }

        var view = new TemplatesView { DataContext = library, IsPickerMode = true };
        var window = BuildTemplatesWindow(view);
        await window.ShowDialog(owner);
        if (library.ChosenTemplate is not null)
        {
            await _viewModel.CreateEntryFromTemplateAsync(library.ChosenTemplate);
        }
        else if (library.BlankChosen)
        {
            await _viewModel.CreateEntryFromTemplateAsync(null);
        }
    }

    private async void OnTemplateManagerRequested(object? sender, TemplateLibraryViewModel library)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var view = new TemplatesView { DataContext = library, IsPickerMode = false };
        await BuildTemplatesWindow(view).ShowDialog(owner);
    }

    private async void OnSaveAsTemplateRequested(object? sender, TemplateLibraryViewModel library)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _viewModel is null)
        {
            return;
        }

        var localizer = LocalizationService.Instance;
        var nameBox = new TextBox { Margin = new Avalonia.Thickness(0, 8, 0, 12) };
        // Phase 3 B5: shown only when the open entry failed to
        // decrypt — its editor content is the empty placeholder,
        // and saving it would persist an empty template.
        var warning = new TextBlock
        {
            Foreground = ThemeBrush("SgDanger"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            IsVisible = false,
            Margin = new Avalonia.Thickness(0, 0, 0, 12)
        };
        var saveButton = new Button
        {
            Content = localizer.GetString("Templates.Save"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        var window = new Window
        {
            Title = localizer.GetString("Templates.SaveAsHint"),
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(18),
                Width = 360,
                Children =
                {
                    new TextBlock { Text = localizer.GetString("Templates.NameLabel"), Foreground = ThemeBrush("SgTextPrimary") },
                    nameBox,
                    warning,
                    saveButton
                }
            },
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            Background = ThemeBrush("SgPanelBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        saveButton.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text))
            {
                return;
            }

            if (_viewModel.DiaryEditor.IsDecryptionFailed)
            {
                warning.Text = localizer.GetString("Diary.Editor.DecryptionFailed");
                warning.IsVisible = true;
                return;
            }

            await library.SaveEntryAsTemplateAsync(nameBox.Text.Trim(), _viewModel.DiaryEditor.GetTemplateContent());
            _viewModel.NotifyTemplateSaved();
            window.Close();
        };
        await window.ShowDialog(owner);
    }

    /// <summary>
    /// Resolves a global theme brush (Phase 2 package F) at window
    /// build time, so code-built dialogs follow the active palette.
    /// </summary>
    private Avalonia.Media.IBrush ThemeBrush(string key)
    {
        return this.TryFindResource(key, ActualThemeVariant, out var value) && value is Avalonia.Media.IBrush brush
            ? brush
            : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#2B2F31"));
    }

    private Window BuildTemplatesWindow(TemplatesView view)
    {
        return new Window
        {
            Title = LocalizationService.Instance.GetString("Window.Templates"),
            Content = view,
            Width = 480,
            Height = 580,
            CanResize = false,
            Background = ThemeBrush("SgPanelBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
    }

    private async void OnEntryReadingRequested(object? sender, ReadingViewModel readingViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var view = new ReadingView { DataContext = readingViewModel };
        var window = new Window
        {
            Title = readingViewModel.Title,
            Content = view,
            Width = 760,
            Height = 840,
            Background = ThemeBrush("SgPanelBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        view.CloseRequested += (_, _) => window.Close();
        await window.ShowDialog(owner);
    }

    private void OnDesktopSettingsRequested(object? sender, EventArgs e)
    {
        if (_viewModel?.DesktopSettings is not { } settings)
        {
            return;
        }

        if (!ReferenceEquals(DesktopSettingsOverlay.DataContext, settings))
        {
            DesktopSettingsOverlay.DataContext = settings;
            settings.CloseRequested += (_, _) =>
            {
                // Hide the overlay first, then let the editor's
                // native surface back — restoring it first would
                // paint the WebView over the still-visible page
                // for a frame. Back to whichever module page was
                // showing: the editor surface only returns on the
                // diary page.
                DesktopSettingsOverlay.IsVisible = false;
                _settingsOverlayOpen = false;
                ApplyNativeSurfaceSuppression();
            };
        }

        // The editor's NativeWebView is a native HWND (airspace):
        // the settings overlay cannot paint over it, so the
        // editor paper showed through as a grey block covering
        // settings rows (device report 2026-12-23). Suppress the
        // native surfaces before the overlay shows; the panes
        // hide without unloading the WebViews, so editing state
        // survives and closing restores the active pane as-is.
        _settingsOverlayOpen = true;
        ApplyNativeSurfaceSuppression();
        DesktopSettingsOverlay.IsVisible = true;
    }

    private bool _bookLoginDialogOpen;

    /// <summary>
    /// Whole-book login dialog (C2 R1.3): presented once per login
    /// round by the shell gate — repeat gated actions merge into
    /// the pending intent and never stack dialogs. The dialog
    /// closes itself when the round ends (unlock success consumes
    /// the pending intent); closing it by hand cancels the round.
    /// </summary>
    private async void OnBookLoginRequested(object? sender, BookLoginViewModel login)
    {
        if (_bookLoginDialogOpen || TopLevel.GetTopLevel(this) is not Window { IsVisible: true } owner)
        {
            return;
        }

        _bookLoginDialogOpen = true;
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Book.Login.Title"),
            Content = new BookLoginView { DataContext = login },
            Width = 440,
            Height = 780,
            CanResize = false,
            Background = ThemeBrush("SgBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        void OnShellPropertyChanged(object? _, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.IsBookLoginVisible)
                && _viewModel is { IsBookLoginVisible: false })
            {
                window.Close();
            }
        }

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnShellPropertyChanged;
        }

        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            _bookLoginDialogOpen = false;
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnShellPropertyChanged;
                if (_viewModel.IsBookLoginVisible)
                {
                    // Closed by hand while still locked: cancel.
                    _viewModel.CancelBookLogin();
                }
            }
        }
    }

    /// <summary>
    /// First-run onboarding is a whole-window overlay declared in
    /// axaml (bound to IsBookSetupWizardOpen) — no dialog and no
    /// dismiss path; closing the main window quits. The only
    /// code-behind duty is the editor's native-surface airspace:
    /// suppress while the overlay is up, restore on completion
    /// (same mechanism as the settings overlay).
    /// </summary>
    private void OnBookSetupWizardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BookSetupWizardViewModel.IsOpen))
        {
            ApplyNativeSurfaceSuppression();
        }
    }

    /// <summary>
    /// Single source for EditorView.SuppressNativeSurfaces: the
    /// native WebView panes hide while the settings page or the
    /// onboarding overlay covers the shell, or while a non-diary
    /// module page shows; hidden, never unloaded.
    /// </summary>
    private void ApplyNativeSurfaceSuppression()
    {
        // Directory workspace: browse state hides the editor,
        // the narrow inspector drawer and the directory overlays
        // (menu/move/confirm/editor cards) sit over the diary
        // page — all of them need the native WebView out of the
        // way (airspace), hidden never unloaded.
        var directories = _viewModel?.Directories;
        EditorView.SuppressNativeSurfaces =
            _settingsOverlayOpen
            || _viewModel is { IsBookSetupWizardOpen: true }
            || _viewModel is { IsDiaryModule: false }
            || _viewModel is { IsDirectoryBrowseState: true }
            || _viewModel is { ShowInspectorDrawer: true }
            || directories is { IsMenuOpen: true }
            || directories is { IsMoveOpen: true }
            || directories is { IsEditorOpen: true }
            || directories is { IsConfirmOpen: true };
    }

    private void OnDirectoriesPropertyChanged(
        object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DirectoriesViewModel.IsMenuOpen)
            or nameof(DirectoriesViewModel.IsMoveOpen)
            or nameof(DirectoriesViewModel.IsEditorOpen)
            or nameof(DirectoriesViewModel.IsConfirmOpen))
        {
            ApplyNativeSurfaceSuppression();
        }
    }

    /// <summary>
    /// Feed the window width to the workspace state: below the
    /// drawer thresholds the inspector overlays as a drawer
    /// instead of taking a column (860px narrow window).
    /// </summary>
    private void ApplyDirectoryWorkspaceWidth(double width)
    {
        if (_viewModel is null || width <= 0)
        {
            return;
        }

        _viewModel.DesktopWindowWidth = width;
        ApplyNativeSurfaceSuppression();
    }

    private async Task ShowBookManagementDialogAsync(Window owner)
    {
        if (_viewModel?.DiaryEncryption is null)
        {
            return;
        }

        await _viewModel.DiaryEncryption.PrepareAsync();
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Book.Management.Title"),
            Content = new DiaryEncryptionView { DataContext = _viewModel.DiaryEncryption },
            Width = 440,
            Height = 720,
            CanResize = false,
            Background = ThemeBrush("SgBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        await window.ShowDialog(owner);
    }

    private void OnExitRequested(object? sender, EventArgs e)
    {
        (TopLevel.GetTopLevel(this) as Window)?.Close();
    }

    // The Format submenus are populated in code-behind: their items come from
    // the editor's font family/size lists and check-mark the current values.
    private void BuildFormatMenus()
    {
        _fontFamilyItems.Clear();
        _fontSizeItems.Clear();
        FontFamilyMenu.Items.Clear();
        FontSizeMenu.Items.Clear();

        if (_viewModel is null)
        {
            return;
        }

        foreach (var family in _viewModel.DiaryEditor.FontFamilies)
        {
            var item = new MenuItem { Header = family, Tag = family };
            item.Click += OnFontFamilyItemClick;
            _fontFamilyItems.Add(item);
            FontFamilyMenu.Items.Add(item);
        }

        foreach (var size in _viewModel.DiaryEditor.FontSizes)
        {
            var item = new MenuItem { Header = size.ToString(), Tag = size };
            item.Click += OnFontSizeItemClick;
            _fontSizeItems.Add(item);
            FontSizeMenu.Items.Add(item);
        }

        RefreshFormatMenuChecks();
    }

    private void OnFontFamilyItemClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { Tag: string family })
        {
            _viewModel.SetFontFamilyCommand.Execute(family);
        }
    }

    private void OnFontSizeItemClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { Tag: int size })
        {
            _viewModel.SetFontSizeCommand.Execute(size);
        }
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {

        if (e.PropertyName is nameof(DiaryEditorViewModel.SelectedFontFamily) or nameof(DiaryEditorViewModel.SelectedFontSize))
        {
            RefreshFormatMenuChecks();
        }
    }

    /// <summary>
    /// Writing-first columns are constant across editor modes:
    /// Markdown no longer hides or narrows the sidebars (the old
    /// document-workspace immersion is retired — the 62px rail and
    /// 300px list already leave the paper its share, and rich text
    /// and Markdown wear the same chrome). Sidebar visibility is
    /// the user's toggle alone.
    /// </summary>
    private void ApplyWorkspaceLayout()
    {
        // Column widths (tree/entries/editor/inspector) are fixed
        // GridLengths on the VM; only the 62px rail is set here.
        NavigationPane.Width = DesktopWritingLayout.RailWidth;
    }

    private void RefreshFormatMenuChecks()
    {
        if (_viewModel is null)
        {
            return;
        }

        foreach (var item in _fontFamilyItems)
        {
            var family = (string)item.Tag!;
            item.Header = family == _viewModel.DiaryEditor.SelectedFontFamily ? $"✓ {family}" : family;
        }

        foreach (var item in _fontSizeItems)
        {
            var size = (int)item.Tag!;
            item.Header = size == _viewModel.DiaryEditor.SelectedFontSize ? $"✓ {size}" : size.ToString();
        }
    }

    // ---- Search Enter, category menus ----

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // IsCalendarExpanded is the month flyout's IsOpen (bound in
        // axaml). The Calendar nav destination raises it from the VM
        // side; the flyout anchors on the week strip, so make sure
        // the columns it hangs from are on screen first.
        if (e.PropertyName == nameof(MainViewModel.IsCalendarExpanded)
            && _viewModel is { IsCalendarExpanded: true })
        {
            _viewModel.IsSidebarVisible = true;
        }

        if (e.PropertyName == nameof(MainViewModel.IsSidebarVisible) && _viewModel is not null)
        {
            ApplySidebarVisibility(_viewModel.IsSidebarVisible);
        }

        if (e.PropertyName == nameof(MainViewModel.UiFontFamily)
            && _viewModel is not null)
        {
            if (_viewModel.UiFontFamily is { Length: > 0 } font
                && font != "Default")
            {
                Avalonia.Controls.Documents.TextElement.SetFontFamily(
                    this, new Avalonia.Media.FontFamily(font));
            }
            else
            {
                ClearValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty);
            }
        }

        // Keep the compact capsule's tooltip on the live status.
        if (e.PropertyName == nameof(MainViewModel.SyncCapsuleText))
        {
            ApplyTitleBarWidth(Bounds.Width);
        }

        // Module switch: the editor's NativeWebView (airspace)
        // must hide whenever another module page shows, and come
        // back on the diary page — hidden, never unloaded, so
        // cursor/scroll/editing state survive (same mechanism as
        // the settings overlay).
        if (e.PropertyName == nameof(MainViewModel.CurrentModule)
            && _viewModel is not null)
        {
            ApplyNativeSurfaceSuppression();
            ApplySshLayout(Bounds.Width);
        }

        if (e.PropertyName == nameof(MainViewModel.IsSshTerminalPage))
        {
            ApplySshLayout(Bounds.Width);
        }

        if (e.PropertyName is nameof(MainViewModel.ShowInspectorDrawer)
            or nameof(MainViewModel.IsDirectoryBrowseState)
            or nameof(MainViewModel.IsDirectoryWorkspace))
        {
            ApplyNativeSurfaceSuppression();
        }
    }

    private void ApplySidebarVisibility(bool showSidebar)
    {
        // The 62px module rail never hides (it is the navigation);
        // the toggle folds only the diary list column, whose
        // visibility is bound to IsSidebarVisible in axaml.
        NavigationPane.IsVisible = true;
        if (WorkspaceSidebar.IsChecked != showSidebar)
        {
            WorkspaceSidebar.IsChecked = showSidebar;
        }
    }

    /// <summary>SSH page two-pane vs single-pane: below 1040px
    /// window width the host list and terminal take turns
    /// full-width; the session itself is never touched.</summary>
    private void ApplySshLayout(double width)
    {
        if (_viewModel is null || width <= 0)
        {
            return;
        }

        _viewModel.IsSshNarrowLayout = width < 1040;
        _viewModel.SshHostPaneWidth =
            _viewModel.IsSshNarrowLayout && _viewModel.IsSshHostListPage
                ? Math.Max(0, width - DesktopWritingLayout.RailWidth)
                : 380;
    }

    private void SearchTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel is not null)
        {
            _viewModel.SearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void CategoryAddToggle_Click(object? sender, RoutedEventArgs e)
    {
        CategoryEditor.IsVisible = !CategoryEditor.IsVisible;
        if (CategoryEditor.IsVisible)
        {
            CategoryNameBox.Focus();
        }
    }

    /// <summary>
    /// The category row's "⋯" menu (redesign): rename opens the
    /// collapsed editor row with the category selected (its name is
    /// already in the edit box via the panel's selection sync);
    /// delete selects and runs the panel's own delete command.
    /// </summary>
    private void CategoryMore_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CategoryItemViewModel item } button || _viewModel is null)
        {
            return;
        }

        if (!item.IsRealCategory)
        {
            return;
        }

        var localizer = LocalizationService.Instance;
        var flyout = new MenuFlyout();
        var rename = new MenuItem { Header = localizer.GetString("Panel.Rename") };
        rename.Click += (_, _) =>
        {
            _viewModel.Categories.SelectCommand.Execute(item);
            CategoryEditor.IsVisible = true;
            CategoryNameBox.Focus();
            CategoryNameBox.SelectAll();
        };
        var delete = new MenuItem { Header = localizer.GetString("Common.Delete") };
        delete.Click += async (_, _) =>
        {
            _viewModel.Categories.SelectCommand.Execute(item);
            await _viewModel.Categories.DeleteCommand.ExecuteAsync(null);
        };
        flyout.Items.Add(rename);
        flyout.Items.Add(delete);
        flyout.ShowAt(button);
    }

    private void ArchiveTree_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (e.Source is not Control { DataContext: ArchiveNodeViewModel node })
        {
            return;
        }

        if (viewModel.OpenArchiveNodeCommand.CanExecute(node))
        {
            viewModel.OpenArchiveNodeCommand.Execute(node);
            e.Handled = true;
        }
    }
}
