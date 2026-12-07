using FuX.Core.Aot.Localization;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One entry in the settings language selector. Only zh-CN and en-US are
/// offered. The display name comes from FUXGen2's <c>GetDisplayName()</c>
/// ("中文", "English") and does not itself change with the UI language.
/// </summary>
public sealed class LanguageOption
{
    public LanguageOption(LanguageType language)
    {
        Language = language;
        DisplayName = language.GetDisplayName();
    }

    public LanguageType Language { get; }

    public string DisplayName { get; }

    public override string ToString() => DisplayName;
}
