using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// The WebDAV sync settings/wizard page (B3). Hosted by the
/// mobile shell inside the 我的 tab and by a desktop dialog;
/// all state lives in <see cref="SyncSettingsViewModel"/>.
/// </summary>
public partial class SyncSettingsView : UserControl
{
    public SyncSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is SyncSettingsViewModel viewModel)
            {
                _ = viewModel.OnShownAsync();
            }
        };
    }
}

/// <summary>RadioButton choice ↔ int index (three-way options never pre-select the dangerous arm).</summary>
public sealed class SyncChoiceConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int choice
        && int.TryParse(parameter?.ToString(), out var index)
        && choice == index;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true && int.TryParse(parameter?.ToString(), out var index)
            ? index
            : Avalonia.Data.BindingOperations.DoNothing;
}
