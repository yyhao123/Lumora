using Avalonia;
using Avalonia.Markup.Xaml;

namespace FuX.Core.Aot.Localization;

public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    public string Key { get; set; } = string.Empty;

    public string? Catalog { get; set; }

    #region Public Methods

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Key);
        return LocalizationService.Instance.Observe(Key, Catalog).ToBinding();
    }

    #endregion
}