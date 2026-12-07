namespace FuX.Core.Aot.Localization;

/// <summary>
///     Application-facing localization service. It shares all state with
///     <see cref="LanguageHandler"/> and <see cref="LocExtension"/>.
/// </summary>
public interface IFuXLocalizer
{
    LanguageType CurrentLanguage { get; }

    bool SetLanguage(LanguageType language);

    string GetString(string key);

    string GetString(string key, LanguageModel languageModel);

    string GetFormatString(string key, params object?[] args);

    string GetFormatString(string key, LanguageModel languageModel, params object?[] args);

    IObservable<string> Observe(string key);

    IObservable<string> Observe(string key, LanguageModel languageModel);

    void RegisterModule(LanguageModel languageModel);
}
