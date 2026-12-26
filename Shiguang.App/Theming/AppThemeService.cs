using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using Shiguang.Core.Services;

namespace Shiguang.App.Theming;

/// <summary>
/// Owns the global theme (Phase 2 package F): loads the persisted
/// choice at startup, applies it as the application's
/// <see cref="Application.RequestedThemeVariant"/>, and notifies
/// subscribers (settings UI, the editor view's WebView palette sync)
/// whenever the choice or the effective variant changes — including
/// when the OS theme flips while following the system.
///
/// The mobile default is Dark (the shipped定版）; every platform
/// obeys the one global setting once the user changes it.
/// </summary>
public sealed class AppThemeService
{
    private readonly ISettingsService _settingsService;
    private bool _initialized;

    public AppThemeService(ISettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    /// <summary>The persisted choice; Dark until loaded or first changed.</summary>
    public AppThemeChoice Choice { get; private set; } = AppThemeChoice.Dark;

    /// <summary>Raised after the choice or the effective variant changed and was applied.</summary>
    public event EventHandler? ThemeChanged;

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        var stored = await _settingsService
            .GetAsync(SettingKeys.AppTheme, SettingKeys.DefaultAppTheme)
            .ConfigureAwait(true);
        Choice = Enum.TryParse<AppThemeChoice>(stored, ignoreCase: true, out var parsed)
            ? parsed
            : AppThemeChoice.Dark;
        Apply();

        if (Application.Current is { } app)
        {
            app.ActualThemeVariantChanged += OnActualThemeVariantChanged;
        }
    }

    public async Task SetChoiceAsync(AppThemeChoice choice)
    {
        // Notify BEFORE persisting, and notify even when the choice
        // is unchanged (editor-theme incident, 2026-12-21): Apply()
        // flips the native UI immediately, so subscribers that sync
        // non-native surfaces (the editor WebView palette) must hear
        // about it at the same moment — waiting for the settings
        // write left the editing area dark under a light shell when
        // the write was slow, and a same-choice re-select (the
        // user's natural retry) never notified at all.
        Choice = choice;
        Apply();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
        await _settingsService.SetAsync(SettingKeys.AppTheme, choice.ToString()).ConfigureAwait(true);
    }

    /// <summary>The variant actually in effect (resolves the follow-system choice).</summary>
    public ThemeVariant EffectiveVariant => Choice switch
    {
        AppThemeChoice.Light => ThemeVariant.Light,
        AppThemeChoice.Dark => ThemeVariant.Dark,
        AppThemeChoice.EyeCare => AppThemeVariants.EyeCare,
        AppThemeChoice.Navy => AppThemeVariants.Navy,
        _ => ReadActualVariant(),
    };

    private static ThemeVariant ReadActualVariant()
    {
        try
        {
            return Application.Current?.ActualThemeVariant ?? ThemeVariant.Dark;
        }
        catch (InvalidOperationException)
        {
            // Foreign-thread ambient Application (multi-setup test
            // hosts): treat as unknown and fall back to the定版.
            return ThemeVariant.Dark;
        }
    }

    /// <summary>The WebView palette matching the effective variant.</summary>
    public EditorPalette GetEditorPalette() => EffectiveVariant.Key switch
    {
        "Light" => EditorPalette.Light,
        "EyeCare" => EditorPalette.EyeCare,
        "Navy" => EditorPalette.Navy,
        _ => EditorPalette.Dark,
    };

    private void Apply()
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        var variant = Choice switch
        {
            AppThemeChoice.Light => ThemeVariant.Light,
            AppThemeChoice.Dark => ThemeVariant.Dark,
            AppThemeChoice.EyeCare => AppThemeVariants.EyeCare,
            AppThemeChoice.Navy => AppThemeVariants.Navy,
            _ => ThemeVariant.Default,
        };

        // RequestedThemeVariant is a styled property: it may only be
        // set on the UI thread. Initialization is fire-and-forget and
        // settings loads can complete on any thread, so marshal.
        // The try/catch covers multi-setup test hosts, where the
        // ambient Application can belong to a different setup's
        // dispatcher than Dispatcher.UIThread (the suite's known
        // dual-setup race): applying is best-effort there. Production
        // has exactly one application and one UI thread.
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                app.RequestedThemeVariant = variant;
            }
            else
            {
                Dispatcher.UIThread.Post(() => app.RequestedThemeVariant = variant);
            }
        }
        catch (InvalidOperationException)
        {
            // Foreign ambient application: nothing sensible to apply to.
        }
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (Choice == AppThemeChoice.System)
        {
            ThemeChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
