using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FuX.Core.Aot.Localization;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class MainView : UserControl
{
    private MainViewModel? _viewModel;
    private Window? _terminalWindow;
    private Window? _readingWindow;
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
            var showSidebar = WorkspaceSidebar.IsChecked == true;
            NavigationPane.IsVisible = showSidebar;
            EntryListPane.IsVisible = showSidebar;
        };
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
    }

    private void OnAttachedToVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        // The file picker service needs a TopLevel to reach the StorageProvider.
        StorageProviderFilePickerService.TopLevel = TopLevel.GetTopLevel(this);
        TopLevelExternalLinkService.TopLevel = TopLevel.GetTopLevel(this);
        TopLevelFileOpenService.TopLevel = TopLevel.GetTopLevel(this);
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
            _viewModel.EntryReadingRequested -= OnEntryReadingRequested;
            _viewModel.ServersRequested -= OnServersRequested;
            _viewModel.ReaderRequested -= OnReaderRequested;
            _viewModel.TerminalCloseRequested -= OnTerminalCloseRequested;
            _viewModel.AboutRequested -= OnAboutRequested;
            _viewModel.DiaryUnlockRequested -= OnDiaryUnlockRequested;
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
        _viewModel.EntryReadingRequested += OnEntryReadingRequested;
        _viewModel.ServersRequested += OnServersRequested;
        _viewModel.ReaderRequested += OnReaderRequested;
        _viewModel.TerminalCloseRequested += OnTerminalCloseRequested;
        _viewModel.AboutRequested += OnAboutRequested;
        _viewModel.DiaryUnlockRequested += OnDiaryUnlockRequested;
        _viewModel.ExitRequested += OnExitRequested;
        _viewModel.DiaryEditor.PropertyChanged += OnEditorPropertyChanged;
        _viewModel.PropertyChanged += OnShellPropertyChanged;
        ApplyWorkspaceLayout();
        BuildFormatMenus();
    }

    private void OnFocusSearchRequested(object? sender, EventArgs e)
    {
        WorkspaceSidebar.IsChecked = true;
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

        // The diary-encryption row (Phase 3 B4) stacks the encryption
        // page over THIS dialog the same way.
        void OnSettingsDiaryEncryptionRequested(object? _, EventArgs __)
        {
            _ = ShowDiaryEncryptionDialogAsync(window);
        }

        settingsViewModel.AboutRequested += OnSettingsAboutRequested;
        settingsViewModel.DiaryEncryptionRequested += OnSettingsDiaryEncryptionRequested;
        try
        {
            await window.ShowDialog(owner);
        }
        finally
        {
            settingsViewModel.AboutRequested -= OnSettingsAboutRequested;
            settingsViewModel.DiaryEncryptionRequested -= OnSettingsDiaryEncryptionRequested;
            settingsViewModel.Dispose();
        }
    }

    /// <summary>
    /// Phase 3 B4: a locked encrypted entry (list click, search
    /// result, on-this-day, reading mode) opens the unlock page
    /// over the main window instead of an editor holding the empty
    /// placeholder.
    /// </summary>
    private async void OnDiaryUnlockRequested(object? sender, EventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        await ShowDiaryEncryptionDialogAsync(owner);
    }

    private async Task ShowDiaryEncryptionDialogAsync(Window owner)
    {
        if (_viewModel?.DiaryEncryption is null)
        {
            return;
        }

        await _viewModel.DiaryEncryption.PrepareAsync();
        var window = new Window
        {
            Title = LocalizationService.Instance.GetString("Diary.Encryption.Title"),
            Content = new DiaryEncryptionView { DataContext = _viewModel.DiaryEncryption },
            Width = 430,
            Height = 660,
            CanResize = false,
            Background = ThemeBrush("SgPanelBackground"),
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

    private async void OnServersRequested(object? sender, SshServersViewModel serversViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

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
        if (e.PropertyName == nameof(DiaryEditorViewModel.IsMarkdownMode))
        {
            ApplyWorkspaceLayout();
        }

        if (e.PropertyName is nameof(DiaryEditorViewModel.SelectedFontFamily) or nameof(DiaryEditorViewModel.SelectedFontSize))
        {
            RefreshFormatMenuChecks();
        }
    }

    private void ApplyWorkspaceLayout()
    {
        var documentWorkspace = EditorView.UseVditorMarkdownSurface
            && _viewModel?.DiaryEditor.IsMarkdownMode == true;
        NavigationPane.Width = documentWorkspace ? 208 : 272;
        EntryListPane.Width = documentWorkspace ? 280 : 356;
        WorkspaceSidebar.IsChecked = !documentWorkspace;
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

    // ---- Redesign: calendar collapse, search Enter, category menus ----

    private void CalendarToggle_Click(object? sender, RoutedEventArgs e)
    {
        CalendarBody.IsVisible = !CalendarBody.IsVisible;
        if (_viewModel is not null)
        {
            _viewModel.IsCalendarExpanded = CalendarBody.IsVisible;
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The Calendar nav destination expands the card from the VM side.
        if (e.PropertyName == nameof(MainViewModel.IsCalendarExpanded) && _viewModel is not null)
        {
            CalendarBody.IsVisible = _viewModel.IsCalendarExpanded;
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
