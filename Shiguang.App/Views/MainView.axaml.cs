using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class MainView : UserControl
{
    private MainViewModel? _viewModel;
    private readonly List<MenuItem> _fontFamilyItems = [];
    private readonly List<MenuItem> _fontSizeItems = [];

    public MainView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
    }

    private void OnAttachedToVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        // The file picker service needs a TopLevel to reach the StorageProvider.
        StorageProviderFilePickerService.TopLevel = TopLevel.GetTopLevel(this);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.FocusSearchRequested -= OnFocusSearchRequested;
            _viewModel.SettingsRequested -= OnSettingsRequested;
            _viewModel.AboutRequested -= OnAboutRequested;
            _viewModel.ExitRequested -= OnExitRequested;
            _viewModel.DiaryEditor.PropertyChanged -= OnEditorPropertyChanged;
        }

        _viewModel = DataContext as MainViewModel;
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.FocusSearchRequested += OnFocusSearchRequested;
        _viewModel.SettingsRequested += OnSettingsRequested;
        _viewModel.AboutRequested += OnAboutRequested;
        _viewModel.ExitRequested += OnExitRequested;
        _viewModel.DiaryEditor.PropertyChanged += OnEditorPropertyChanged;
        BuildFormatMenus();
    }

    private void OnFocusSearchRequested(object? sender, EventArgs e)
    {
        SearchTextBox.Focus();
        SearchTextBox.SelectAll();
    }

    private async void OnSettingsRequested(object? sender, SettingsViewModel settingsViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var window = new Window
        {
            Title = "Settings",
            Content = new SettingsView { DataContext = settingsViewModel },
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        await window.ShowDialog(owner);
    }

    private async void OnAboutRequested(object? sender, EventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var window = new Window
        {
            Title = "About Shiguang",
            Content = new AboutView(),
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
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
