using Avalonia.Controls;
using Avalonia.Interactivity;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// The desktop template dialog content (Phase 2 package B). One view
/// serves the picker (pick a template / blank for a new entry) and the
/// manager (set default, rename, delete); the hosting window sets
/// <see cref="IsPickerMode"/> — manager mode hides the pick buttons.
/// Row actions run in code-behind against the shared
/// <see cref="TemplateLibraryViewModel"/>, following the format-menu
/// precedent in MainView.
/// </summary>
public partial class TemplatesView : UserControl
{
    public TemplatesView()
    {
        InitializeComponent();
    }

    public bool IsPickerMode
    {
        set
        {
            BlankButton.IsVisible = value;
            UseButton.IsVisible = value;
        }
    }

    private TemplateLibraryViewModel? Library => DataContext as TemplateLibraryViewModel;

    private void UseButton_Click(object? sender, RoutedEventArgs e)
    {
        if (Library is null || TemplateList.SelectedItem is not TemplateItemViewModel item)
        {
            return;
        }

        Library.Choose(item);
        CloseHostWindow();
    }

    private void BlankButton_Click(object? sender, RoutedEventArgs e)
    {
        Library?.ChooseBlank();
        CloseHostWindow();
    }

    private async void SetDefaultButton_Click(object? sender, RoutedEventArgs e)
    {
        if (Library is null || (sender as Control)?.DataContext is not TemplateItemViewModel item)
        {
            return;
        }

        if (item.IsDefault)
        {
            await Library.ClearDefaultAsync();
        }
        else
        {
            await Library.SetDefaultAsync(item);
        }
    }

    private async void DeleteButton_Click(object? sender, RoutedEventArgs e)
    {
        if (Library is null || (sender as Control)?.DataContext is not TemplateItemViewModel item)
        {
            return;
        }

        await Library.DeleteAsync(item);
    }

    private async void RenameButton_Click(object? sender, RoutedEventArgs e)
    {
        if (Library is null || TemplateList.SelectedItem is not TemplateItemViewModel item || item.IsBuiltIn)
        {
            return;
        }

        await Library.RenameAsync(item, RenameTextBox.Text ?? string.Empty);
        RenameTextBox.Text = string.Empty;
    }

    private void CloseHostWindow()
    {
        (TopLevel.GetTopLevel(this) as Window)?.Close();
    }
}
