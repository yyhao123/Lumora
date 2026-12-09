using System.Globalization;
using System.Text.Json;
using FuX.Core.Aot.Localization;

namespace Shiguang.App.Localization;

/// <summary>
/// Makes <see cref="LocalizationService.Instance"/> ready to resolve
/// AppTranslations. The app bootstrap already does this. A process that
/// was started only to deliver a reminder configures the same resources
/// and reads language.json beside the database before it posts.
/// </summary>
public static class LocalizationBootstrap
{
    private const string ProbeKey = "Settings.Language";

    public static IFuXLocalizer Ensure(string? preferencePath = null)
    {
        var localizer = LocalizationService.Instance;
        if (localizer.GetString(ProbeKey) != ProbeKey)
        {
            return localizer;
        }

        localizer.ConfigureResources(
            LanguageModel.Create<App>("Shiguang.App.Localization.Resources", "AppTranslations"),
            CultureInfo.GetCultureInfo("zh-CN"));
        var language = ReadLanguage(preferencePath) ?? LanguageType.zh;
        if (!localizer.SetLanguage(language))
        {
            localizer.SetLanguage(LanguageType.zh);
        }

        return localizer;
    }

    private static LanguageType? ReadLanguage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var name = document.RootElement.GetProperty("LanguageType").GetString();
            return name == "en" ? LanguageType.en : LanguageType.zh;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }
}
