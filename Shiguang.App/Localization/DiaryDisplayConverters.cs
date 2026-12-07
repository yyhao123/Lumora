using System.Globalization;
using Avalonia.Data.Converters;
using FuX.Core.Aot.Localization;

namespace Shiguang.App.Localization;

/// <summary>
/// Shows the stored "Untitled" sentinel as the current language's label.
/// The value written on the entry is left unchanged.
/// </summary>
public sealed class DiaryTitleConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        UiFormat.Title(LocalizationService.Instance, value as string);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Formats an entry timestamp with the current language's date pattern.</summary>
public sealed class DiaryTimestampConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTimeOffset stamp
            ? UiFormat.DateTime(LocalizationService.Instance, stamp)
            : string.Empty;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
