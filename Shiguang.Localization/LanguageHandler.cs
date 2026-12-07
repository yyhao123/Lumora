using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuX.Core.Aot.Localization.Data;

namespace FuX.Core.Aot.Localization;

public enum LanguageType
{
    zh = 0,
    en = 1,
    es = 2,
    fr = 3,
    pt = 4,
    de = 5,
    ar = 6,
    ru = 7,
    ja = 8
}

public sealed class LanguageChangedEventArgs : EventArgs
{
    internal LanguageChangedEventArgs(LanguageType previousLanguage, LanguageType currentLanguage, CultureInfo previousCulture, CultureInfo currentCulture)
    {
        PreviousLanguage = previousLanguage;
        CurrentLanguage = currentLanguage;
        PreviousCulture = previousCulture;
        CurrentCulture = currentCulture;
    }

    public LanguageType PreviousLanguage { get; }

    public LanguageType CurrentLanguage { get; }

    public CultureInfo PreviousCulture { get; }

    public CultureInfo CurrentCulture { get; }
}

/// <summary>
///     Compatibility facade for the original FuX language API. All state is owned by
///     <see cref="LocalizationService" />, so this API and <see cref="LocExtension" /> stay synchronized.
/// </summary>
public static class LanguageHandler
{
    public const string DefaultCatalog = LocalizationService.DefaultCatalog;

    private static readonly LocalizationService Service = LocalizationService.Instance;

    static LanguageHandler()
    {
        Service.ApplyToCurrentProcess = true;
        Service.TranslationsChanged += OnTranslationsChanged;
        Service.CultureChanged += OnCultureChanged;
    }

    public static event EventHandler<LanguageChangedEventArgs>? OnLanguageEvent;

    public static event EventHandler? TranslationsChanged;

    /// <summary>
    ///     When true, switching languages also changes the process formatting culture.
    /// </summary>
    public static bool ApplyToCurrentProcess
    {
        get => Service.ApplyToCurrentProcess;
        set => Service.ApplyToCurrentProcess = value;
    }

    #region Public Methods

    public static LanguageType GetLanguage()
    {
        return Service.CurrentLanguage;
    }

    public static CultureInfo GetCulture()
    {
        return Service.CurrentCulture;
    }

    public static string GetLanguageValue(this string key, LanguageModel? languageModel = null)
    {
        var found = languageModel is null
            ? Service.TryGetString(key, out var value)
            : Service.TryGetString(key, out value, languageModel);
        return found ? value : key;
    }

    

    
    public static string FormatLanguageValue(string key, LanguageModel languageModel, params object?[] args)
    {
        return Service.GetString(key, languageModel, args);
    }

    public static bool SetLanguage(this LanguageType language)
    {
        try
        {
            Service.SetCulture(language.GetCultureInfo());
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    

   
    

    #endregion

    #region Private Methods

    private static void OnTranslationsChanged(object? sender, EventArgs e)
    {
        TranslationsChanged?.Invoke(null, EventArgs.Empty);
    }

    private static void OnCultureChanged(object? sender, LocalizationCultureChangedEventArgs e)
    {
        var previousLanguage = e.PreviousCulture.GetLanguageType();
        var currentLanguage = e.CurrentCulture.GetLanguageType(previousLanguage);
        OnLanguageEvent?.Invoke(null, new LanguageChangedEventArgs(previousLanguage, currentLanguage, e.PreviousCulture, e.CurrentCulture));
    }

    #endregion
}

public static class LanguageTypeExtensions
{
    #region Public Methods

    public static string GetCultureName(this LanguageType language)
    {
        return language switch
        {
            LanguageType.zh => "zh-CN",
            LanguageType.en => "en-US",
            LanguageType.es => "es-ES",
            LanguageType.fr => "fr-FR",
            LanguageType.pt => "pt-PT",
            LanguageType.de => "de-DE",
            LanguageType.ar => "ar-SA",
            LanguageType.ru => "ru-RU",
            LanguageType.ja => "ja-JP",
            _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unsupported language.")
        };
    }

    public static CultureInfo GetCultureInfo(this LanguageType language)
    {
        return CultureInfo.GetCultureInfo(language.GetCultureName());
    }

    public static LanguageType GetLanguageType(this CultureInfo culture, LanguageType fallback = LanguageType.zh)
    {
        ArgumentNullException.ThrowIfNull(culture);

        foreach (var language in Enum.GetValues<LanguageType>())
            if (string.Equals(language.GetCultureName(), culture.Name, StringComparison.OrdinalIgnoreCase))
                return language;

        return fallback;
    }

    public static string GetDisplayName(this LanguageType language)
    {
        return language switch
        {
            LanguageType.zh => "中文",
            LanguageType.en => "English",
            LanguageType.es => "Español",
            LanguageType.fr => "Français",
            LanguageType.pt => "Português",
            LanguageType.de => "Deutsch",
            LanguageType.ar => "العربية",
            LanguageType.ru => "Русский",
            LanguageType.ja => "日本語",
            _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unsupported language.")
        };
    }

    #endregion
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(UseLanguageModel))]
internal sealed partial class LanguageJsonContext : JsonSerializerContext;
