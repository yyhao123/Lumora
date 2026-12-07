namespace FuX.Core.Aot.Localization;

/// <summary>
///     Startup options for <c>AddFuXLocalization&lt;TResourceAnchor&gt;()</c>.
/// </summary>
public sealed class FuXLocalizationOptions
{
    /// <summary>
    ///     Resource namespace without the dictionary name. By default it is
    ///     <c>{TResourceAnchor.Namespace}.Localization.Resources</c>.
    /// </summary>
    public string? Source { get; set; }

    /// <summary>
    ///     Neutral RESX file name without the extension.
    /// </summary>
    public string Dictionary { get; set; } = "Strings";

    public LanguageType DefaultLanguage { get; set; } = LanguageType.zh;

    public string NeutralCultureName { get; set; } = "zh-CN";

    /// <summary>
    ///     Saves the selected language to a JSON file and restores it on the next startup.
    /// </summary>
    public bool PersistLanguage { get; set; } = true;

    /// <summary>
    ///     Optional full path of the language preference file.
    /// </summary>
    public string? PreferencePath { get; set; }

    /// <summary>
    ///     Directory name below LocalApplicationData when PreferencePath is not set.
    /// </summary>
    public string? ApplicationId { get; set; }

    /// <summary>
    ///     Also changes CurrentCulture in addition to CurrentUICulture.
    /// </summary>
    public bool ApplyToCurrentProcess { get; set; } = true;
}
