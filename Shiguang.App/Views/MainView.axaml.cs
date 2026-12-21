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
    private Window? _terminalWindow;
    private Window? _readingWindow;
    private Window? _vaultWindow;
    private Window? _accountingWindow;
    private Window? _reportWindow;
    private Window? _aiChatWindow;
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
        SizeChanged += (_, e) => ApplyTitleBarWidth(e.NewSize.Width);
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
            ApplyTitleBarActivation();
        }

        ApplyTitleBarWidth(Bounds.Width);
    }

    private void OnDetachedFromVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= OnHostWindowActivationChanged;
            _hostWindow.Deactivated -= OnHostWindowActivationChanged;
            _hostWindow = null;
        }
    }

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
            _viewModel.SettingsRequested -= OnSettingsRequested;
            _viewModel.SyncRequested -= OnSyncRequested;
            _viewModel.EntryReadingRequested -= OnEntryReadingRequested;
            _viewModel.ServersRequested -= OnServersRequested;
            _viewModel.ReaderRequested -= OnReaderRequested;
            _viewModel.VaultRequested -= OnVaultRequested;
            _viewModel.AccountingRequested -= OnAccountingRequested;
            _viewModel.ReportRequested -= OnReportRequested;
            _viewModel.AiChatRequested -= OnAiChatRequested;
            _viewModel.VaultSshHostEditRequested -= OnVaultSshHostEditRequested;
            _viewModel.TerminalCloseRequested -= OnTerminalCloseRequested;
            _viewModel.AboutRequested -= OnAboutRequested;
            _viewModel.BookLoginRequested -= OnBookLoginRequested;
            _viewModel.BookSetupWizardRequested -= OnBookSetupWizardRequested;
            _viewModel.ExitRequested -= OnExitRequested;
            _viewModel.DiaryEditor.PropertyChanged -= OnEditorPropertyChanged;
            _viewModel.PropertyChanged -= OnShellPropertyChanged;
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
        _viewModel.SettingsRequested += OnSettingsRequested;
        _viewModel.SyncRequested += OnSyncRequested;
        _viewModel.EntryReadingRequested += OnEntryReadingRequested;
        _viewModel.ServersRequested += OnServersRequested;
        _viewModel.ReaderRequested += OnReaderRequested;
        _viewModel.VaultRequested += OnVaultRequested;
        _viewModel.AccountingRequested += OnAccountingRequested;
        _viewModel.ReportRequested += OnReportRequested;
        _viewModel.AiChatRequested += OnAiChatRequested;
        _viewModel.VaultSshHostEditRequested += OnVaultSshHostEditRequested;
        _viewModel.TerminalCloseRequested += OnTerminalCloseRequested;
        _viewModel.AboutRequested += OnAboutRequested;
        _viewModel.BookLoginRequested += OnBookLoginRequested;
        _viewModel.BookSetupWizardRequested += OnBookSetupWizardRequested;
        _viewModel.ExitRequested += OnExitRequested;
        _viewModel.DiaryEditor.PropertyChanged += OnEditorPropertyChanged;
        _viewModel.PropertyChanged += OnShellPropertyChanged;
        ApplyWorkspaceLayout();
        ApplySidebarVisibility(_viewModel.IsSidebarVisible);
        BuildFormatMenus();
        // The wizard check runs during shell initialization; if it
        // opened before this view subscribed, present it now.
        if (_viewModel.BookSetupWizard is { IsOpen: true } wizard)
        {
            OnBookSetupWizardRequested(this, wizard);
        }

        // Same late-subscription case for a startup book-login round.
        if (_viewModel is { IsBookLoginVisible: true, BookLogin: { } login })
        {
            OnBookLoginRequested(this, login);
        }
    }

    private void OnFocusSearchRequested(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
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

    private async void OnSettingsRequested(object? sender, SettingsViewModel settingsViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            settingsViewModel.Dispose();
            return;
        }

        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Settings.Title"),
            Content = new SettingsView { DataContext = settingsViewModel },
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        // The settings dialog's foot row opens the About page stacked
        // over THIS dialog (same z-order logic as servers → terminal).
        void OnSettingsAboutRequested(object? _, EventArgs __)
        {
            _ = ShowAboutDialogAsync(window);
        }

        // The diary-book management row (C1) stacks the management
        // page over THIS dialog the same way.
        void OnSettingsBookManagementRequested(object? _, EventArgs __)
        {
            _ = ShowBookManagementDialogAsync(window);
        }

        void OnSettingsSyncRequested(object? _, EventArgs __)
        {
            if (_viewModel?.SyncSettings is { } syncSettings)
            {
                OnSyncRequested(this, syncSettings);
            }
        }

        settingsViewModel.AboutRequested += OnSettingsAboutRequested;
        settingsViewModel.BookManagementRequested += OnSettingsBookManagementRequested;
        settingsViewModel.SyncRequested += OnSettingsSyncRequested;
        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            settingsViewModel.AboutRequested -= OnSettingsAboutRequested;
            settingsViewModel.BookManagementRequested -= OnSettingsBookManagementRequested;
            settingsViewModel.SyncRequested -= OnSettingsSyncRequested;
            settingsViewModel.Dispose();
        }
    }

    private async void OnSyncRequested(object? sender, SyncSettingsViewModel syncViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Sync.Title"),
            Content = new SyncSettingsView { DataContext = syncViewModel },
            Width = 860,
            Height = 820,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        await window.ShowDialog(owner);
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
        if (_bookLoginDialogOpen || TopLevel.GetTopLevel(this) is not Window owner)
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
    /// C1 first-use wizard dialog: closes when the wizard completes or
    /// is dismissed for the session (its IsOpen flag drops either way);
    /// closing the window itself dismisses the same way.
    /// </summary>
    private async void OnBookSetupWizardRequested(object? sender, BookSetupWizardViewModel wizard)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            wizard.DismissCommand.Execute(null);
            return;
        }

        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Book.Wizard.FirstSetup"),
            Content = new BookSetupWizardView { DataContext = wizard },
            Width = 500,
            Height = 820,
            CanResize = false,
            Background = ThemeBrush("SgBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        void OnWizardPropertyChanged(object? _, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(BookSetupWizardViewModel.IsOpen) && !wizard.IsOpen)
            {
                window.Close();
            }
        }

        wizard.PropertyChanged += OnWizardPropertyChanged;
        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            wizard.PropertyChanged -= OnWizardPropertyChanged;
            if (wizard.IsOpen)
            {
                wizard.DismissCommand.Execute(null);
            }
        }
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

    private async Task ShowAboutDialogAsync(Window owner)
    {
        if (_viewModel is null)
        {
            return;
        }

        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Window.About"),
            Content = new AboutView { DataContext = _viewModel.AboutPage },
            Width = 430,
            Height = 660,
            CanResize = false,
            Background = ThemeBrush("SgPanelBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        await window.ShowDialog(owner);
    }

    private async void OnReaderRequested(object? sender, ReaderShelfViewModel readerViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Window.ReaderShelf"),
            Content = new ReaderShelfView { DataContext = readerViewModel },
            Width = 560,
            Height = 680,
            MinWidth = 420,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        // The reading window (B2) stacks over THIS dialog, not over
        // the main window — the same z-order contract as the SSH
        // terminal over the servers dialog.
        async void OnReadingRequested(object? _, Guid bookId)
        {
            await OpenReadingAsync(window, bookId);
        }

        if (_viewModel is not null)
        {
            _viewModel.ReadingRequested += OnReadingRequested;
        }

        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            if (_viewModel is not null)
            {
                _viewModel.ReadingRequested -= OnReadingRequested;
            }
        }
    }

    private async Task OpenReadingAsync(Window owner, Guid bookId)
    {
        if (_viewModel is null || _readingWindow is not null)
        {
            return;
        }

        var session = _viewModel.ReaderSession;
        var readerView = new ReaderView { DataContext = session };
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Window.Reader"),
            Content = readerView,
            Width = 600,
            Height = 800,
            MinWidth = 380,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _readingWindow = window;
        readerView.Closed += () => window.Close();
        window.Closed += (_, _) =>
        {
            _readingWindow = null;
            // Closing the window directly (title-bar X) must end the
            // session like the in-page back button does (progress
            // flush + platform states restored).
            if (session.IsBookOpen)
            {
                _ = session.CloseBookAsync();
            }
        };

        var open = session.OpenBookAsync(bookId);
        await window.ShowDialog(owner);
        await open;
    }

    private async void OnAccountingRequested(object? sender, AccountingViewModel accountingViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _accountingWindow is not null)
        {
            return;
        }

        await accountingViewModel.PrepareAsync();
        var view = new AccountingView { DataContext = accountingViewModel };
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Window.Accounting"),
            Content = view,
            Width = 1180,
            Height = 760,
            MinWidth = 860,
            MinHeight = 560,
            Background = ThemeBrush("SgBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _accountingWindow = window;
        view.CloseRequested += (_, _) => window.Close();
        void OnAccountingSyncCenter(object? _, EventArgs __)
        {
            window.Close();
            if (_viewModel?.SyncSettings is { } syncSettings)
            {
                OnSyncRequested(this, syncSettings);
            }
        }

        accountingViewModel.SyncCenterRequested += OnAccountingSyncCenter;
        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            accountingViewModel.SyncCenterRequested -= OnAccountingSyncCenter;
            _accountingWindow = null;
        }
    }

    private async void OnReportRequested(object? sender, string? presetMonth)
    {
        // Stack over the accounting window when opened from its
        // statistics button, else over the main window.
        var owner = _accountingWindow
                    ?? TopLevel.GetTopLevel(this) as Window;
        if (owner is null || _reportWindow is not null
            || _viewModel?.Report is not { } reportViewModel)
        {
            return;
        }

        await reportViewModel.PrepareAsync(presetMonth);
        var view = new LocalReportView { DataContext = reportViewModel };
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Window.Report"),
            Content = view,
            Width = 860,
            Height = 760,
            MinWidth = 560,
            MinHeight = 520,
            Background = ThemeBrush("SgBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _reportWindow = window;
        view.CloseRequested += (_, _) => window.Close();
        async void OnEntryOpen(object? _, Guid entryId)
        {
            // 大事记 tap: close report (and accounting under it)
            // and open the entry in the main editor.
            window.Close();
            _accountingWindow?.Close();
            if (_viewModel is not null)
            {
                await _viewModel.OpenReportEntryAsync(entryId);
            }
        }

        reportViewModel.EntryOpenRequested += OnEntryOpen;
        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            reportViewModel.EntryOpenRequested -= OnEntryOpen;
            _reportWindow = null;
        }
    }

    private async void OnAiChatRequested(object? sender, EventArgs e)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null || _aiChatWindow is not null
            || _viewModel?.AiChat is not { } aiViewModel)
        {
            return;
        }

        await aiViewModel.PrepareAsync();
        var view = new AiChatView { DataContext = aiViewModel };
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Window.AiChat"),
            Content = view,
            Width = 760,
            Height = 780,
            MinWidth = 480,
            MinHeight = 520,
            Background = ThemeBrush("SgBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _aiChatWindow = window;
        view.CloseRequested += (_, _) => window.Close();
        async void OnEntryOpen(object? _, Guid entryId)
        {
            window.Close();
            if (_viewModel is not null)
            {
                await _viewModel.OpenAiChatEntryAsync(entryId);
            }
        }

        aiViewModel.EntryOpenRequested += OnEntryOpen;
        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            aiViewModel.EntryOpenRequested -= OnEntryOpen;
            _aiChatWindow = null;
        }
    }

    private async void OnVaultRequested(object? sender, VaultViewModel vaultViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _vaultWindow is not null)
        {
            return;
        }

        // Same prepare contract as the mobile overlay: the surface
        // decides create vs. unlock vs. list from the shared vault
        // session before the window shows.
        await vaultViewModel.PrepareAsync();
        var view = new VaultView { DataContext = vaultViewModel };
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Window.Vault"),
            Content = view,
            Width = 560,
            Height = 680,
            MinWidth = 420,
            MinHeight = 480,
            Background = ThemeBrush("SgBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _vaultWindow = window;
        view.CloseRequested += (_, _) => window.Close();
        void OnVaultSyncCenter(object? _, EventArgs __)
        {
            window.Close();
            if (_viewModel?.SyncSettings is { } syncSettings)
            {
                OnSyncRequested(this, syncSettings);
            }
        }

        vaultViewModel.SyncCenterRequested += OnVaultSyncCenter;
        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            vaultViewModel.SyncCenterRequested -= OnVaultSyncCenter;
            _vaultWindow = null;
        }
    }

    /// <summary>
    /// 编辑 on an ssh-host row inside the vault: close the vault
    /// dialog and land on that host's edit form in the servers
    /// dialog — the desktop twin of the mobile overlay swap.
    /// </summary>
    private async void OnVaultSshHostEditRequested(object? sender, Guid hostId)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _viewModel is null)
        {
            return;
        }

        if (_vaultWindow is { } vaultWindow)
        {
            // Wait for the modal vault dialog to fully close before
            // stacking the servers dialog on the same owner.
            var closed = new TaskCompletionSource();
            vaultWindow.Closed += (_, _) => closed.TrySetResult();
            vaultWindow.Close();
            await closed.Task;
        }

        var edited = await ShowServersDialogAsync(owner, _viewModel.Servers, hostId);
        if (!edited)
        {
            _viewModel.StatusMessage =
                LocalizationService.Instance.GetString("Vault.HostMissing");
        }
    }

    private async void OnServersRequested(object? sender, SshServersViewModel serversViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        await ShowServersDialogAsync(owner, serversViewModel);
    }

    /// <summary>
    /// The servers dialog, shared by the Tools menu and the vault's
    /// ssh-host edit jump. Returns whether the requested host's edit
    /// form was reached (always true when no host was requested).
    /// </summary>
    private async Task<bool> ShowServersDialogAsync(
        Window owner, SshServersViewModel serversViewModel, Guid? editHostId = null)
    {
        // Same prepare contract as the mobile overlay: the surface
        // decides locked vs. list from the shared vault session.
        await serversViewModel.PrepareAsync();
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Window.Servers"),
            Content = new SshServersView { DataContext = serversViewModel },
            Width = 560,
            Height = 680,
            MinWidth = 420,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        // The terminal window stacks over THIS dialog (its modal
        // owner), not over the main window, so the z-order matches
        // the navigation: list → terminal → back to list.
        void OnTerminalRequested(object? _, SshHostItemViewModel host)
        {
            _ = OpenTerminalAsync(window, host);
        }

        if (_viewModel is not null)
        {
            _viewModel.TerminalRequested += OnTerminalRequested;
        }

        // The vault jump lands on the edit form: resolve it after
        // Prepare (which would otherwise reset the page to the list)
        // and before the dialog shows.
        var edited = editHostId is null
            || await serversViewModel.EditHostByIdAsync(editHostId.Value);

        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            if (_viewModel is not null)
            {
                _viewModel.TerminalRequested -= OnTerminalRequested;
            }
        }

        return edited;
    }

    private async Task OpenTerminalAsync(Window owner, SshHostItemViewModel host)
    {
        if (_viewModel is null || _terminalWindow is not null)
        {
            return;
        }

        var terminal = _viewModel.Terminal;
        var window = new Window
        {
            Title = LocalizationService.Instance.GetFormatString("Window.Terminal", host.Name),
            Content = new SshTerminalView { DataContext = terminal },
            Width = 900,
            Height = 620,
            MinWidth = 560,
            MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _terminalWindow = window;
        window.Closed += (_, _) =>
        {
            _terminalWindow = null;
            // Closing the window directly (title-bar X) must end the
            // session like the in-page 断开/返回 does.
            terminal.CloseCommand.Execute(null);
        };

        var connect = terminal.ConnectAsync(host);
        await window.ShowDialog(owner);
        await connect;
    }

    private void OnTerminalCloseRequested(object? sender, EventArgs e)
    {
        _terminalWindow?.Close();
    }

    private async void OnAboutRequested(object? sender, EventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        await ShowAboutDialogAsync(owner);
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
        NavigationPane.Width = DesktopWritingLayout.RailWidth;
        EntryListPane.Width = DesktopWritingLayout.EntryListWidth;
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

        // Keep the compact capsule's tooltip on the live status.
        if (e.PropertyName == nameof(MainViewModel.SyncCapsuleText))
        {
            ApplyTitleBarWidth(Bounds.Width);
        }
    }

    private void ApplySidebarVisibility(bool showSidebar)
    {
        NavigationPane.IsVisible = showSidebar;
        EntryListPane.IsVisible = showSidebar;
        if (WorkspaceSidebar.IsChecked != showSidebar)
        {
            WorkspaceSidebar.IsChecked = showSidebar;
        }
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
