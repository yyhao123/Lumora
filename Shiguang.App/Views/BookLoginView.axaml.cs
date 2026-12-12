using Avalonia.Controls;
using Avalonia.Input;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// Whole-book login page (C2). Enter in the password box submits —
/// the view-model's single-flight guard makes repeat Enter harmless
/// while the Argon2id derivation runs.
/// </summary>
public partial class BookLoginView : UserControl
{
    public BookLoginView()
    {
        InitializeComponent();
        PasswordBox.KeyDown += OnPasswordKeyDown;
    }

    private void OnPasswordKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is BookLoginViewModel viewModel)
        {
            e.Handled = true;
            viewModel.SubmitCommand.Execute(null);
        }
    }
}
