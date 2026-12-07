using System.Globalization;
using System.Text.Json;
using FuX.Core.Aot.Localization;
using FuX.Core.Aot.Localization.Data;

namespace Microsoft.Extensions.DependencyInjection;

public static class FuXLocalizationServiceCollectionExtensions
{
    /// <summary>
    ///     Adds and immediately initializes FuX localization using the anchor assembly's RESX resources.
    /// </summary>
    public static IServiceCollection AddFuXLocalization<TResourceAnchor>(
        this IServiceCollection services,
        Action<FuXLocalizationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IFuXLocalizer)))
            throw new InvalidOperationException("FuX localization has already been added to this service collection.");

        var options = new FuXLocalizationOptions();
        configure?.Invoke(options);

        ArgumentException.ThrowIfNullOrWhiteSpace(options.Dictionary);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.NeutralCultureName);
        _ = CultureInfo.GetCultureInfo(options.NeutralCultureName);

        var source = options.Source;
        if (string.IsNullOrWhiteSpace(source))
        {
            var anchorNamespace = typeof(TResourceAnchor).Namespace;
            if (string.IsNullOrWhiteSpace(anchorNamespace))
                throw new InvalidOperationException($"The resource anchor '{typeof(TResourceAnchor).FullName}' must have a namespace.");

            source = $"{anchorNamespace}.Localization.Resources";
        }

        var model = LanguageModel.Create<TResourceAnchor>(source, options.Dictionary);
        var preferencePath = options.PersistLanguage ? ResolvePreferencePath<TResourceAnchor>(options) : null;
        var localizer = LocalizationService.Instance;

        localizer.ApplyToCurrentProcess = options.ApplyToCurrentProcess;
        localizer.ConfigureResources(model, CultureInfo.GetCultureInfo(options.NeutralCultureName));

        var language = LoadLanguagePreference(preferencePath, options.DefaultLanguage);
        if (!localizer.SetLanguage(language))
            localizer.SetLanguage(options.DefaultLanguage);

        SaveLanguagePreference(preferencePath, localizer.CurrentLanguage);

        if (preferencePath is not null)
            localizer.CultureChanged += (_, _) => SaveLanguagePreference(preferencePath, localizer.CurrentLanguage);

        services.AddSingleton(options);
        services.AddSingleton(model);
        services.AddSingleton(localizer);
        services.AddSingleton<IFuXLocalizer>(localizer);
        return services;
    }

    private static string ResolvePreferencePath<TResourceAnchor>(FuXLocalizationOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PreferencePath)) return options.PreferencePath;

        var applicationId = options.ApplicationId;
        if (string.IsNullOrWhiteSpace(applicationId))
            applicationId = typeof(TResourceAnchor).Assembly.GetName().Name ?? typeof(TResourceAnchor).Namespace ?? "FuXApplication";

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            applicationId,
            "language.json");
    }

    private static LanguageType LoadLanguagePreference(string? filePath, LanguageType fallback)
    {
        if (filePath is null) return fallback;

        try
        {
            if (!File.Exists(filePath)) return fallback;

            var json = File.ReadAllText(filePath);
            var preference = JsonSerializer.Deserialize(json, LanguageJsonContext.Default.UseLanguageModel);
            return preference?.LanguageType ?? fallback;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return fallback;
        }
    }

    private static bool SaveLanguagePreference(string? filePath, LanguageType language)
    {
        if (filePath is null) return false;

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(new UseLanguageModel(language), LanguageJsonContext.Default.UseLanguageModel);
            File.WriteAllText(fullPath, json);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
