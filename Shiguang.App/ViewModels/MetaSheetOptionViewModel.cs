namespace Shiguang.App.ViewModels;

/// <summary>
/// One large tappable row in the mobile editor's meta bottom sheets
/// (category / mood / weather pickers). <see cref="Value"/> carries the
/// option object to apply on selection: a <see cref="CategoryChoice"/> for
/// the category sheet or an <see cref="EntryMetaOption"/> for the mood /
/// weather sheets.
/// </summary>
public sealed class MetaSheetOptionViewModel
{
    public MetaSheetOptionViewModel(string text, bool isChecked, object? value)
    {
        Text = text;
        IsChecked = isChecked;
        Value = value;
    }

    public string Text { get; }

    public bool IsChecked { get; }

    public string CheckMark => IsChecked ? "✓" : string.Empty;

    public object? Value { get; }
}
