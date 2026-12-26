using Avalonia.Styling;

namespace Shiguang.App.Theming;

/// <summary>
/// The user's global theme choice (Phase 2 package F, decision 5 as
/// confirmed by the user): follow the system, or pin one of the three
/// palettes. Persisted by name through
/// <see cref="Core.Services.SettingKeys.AppTheme"/>.
/// </summary>
public enum AppThemeChoice
{
    System,
    Light,
    Dark,
    EyeCare,
    Navy,
}

/// <summary>
/// Theme variants beyond Avalonia's built-ins. The eye-care palette is
/// a custom variant inheriting from Dark (Fluent internals keep their
/// dark behavior; the app palette dictionaries supply the eye-care
/// colors). The novel reader's three themes are a separate, private
/// system (Shiguang.App.Reader.ReaderTheme) and never interact with
/// these.
/// </summary>
public static class AppThemeVariants
{
    public static readonly ThemeVariant EyeCare = new("EyeCare", ThemeVariant.Dark);

    /// <summary>藏青 navy palette, inheriting Dark like EyeCare.</summary>
    public static readonly ThemeVariant Navy = new("Navy", ThemeVariant.Dark);
}
