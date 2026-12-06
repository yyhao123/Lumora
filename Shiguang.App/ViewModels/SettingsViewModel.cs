using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Backing view-model for the Settings dialog (Tools → Settings). Edits the
/// four Phase 0 settings and persists them through
/// <see cref="ISettingsService"/>; the editor picks the new values up via the
/// service's SettingsChanged event.
/// </summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settingsService;
    private bool _isLoaded;

    [ObservableProperty]
    private string _editorFontFamily = SettingKeys.DefaultEditorFontFamily;

    [ObservableProperty]
    private int _editorFontSize = SettingKeys.DefaultEditorFontSize;

    [ObservableProperty]
    private bool _autoSaveEnabled = SettingKeys.DefaultAutoSaveEnabled;

    [ObservableProperty]
    private int _autoSaveIntervalSeconds = SettingKeys.DefaultAutoSaveIntervalSeconds;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public SettingsViewModel(ISettingsService settingsService)
    {
        _settingsService = settingsService;
        _ = LoadAsync();
    }

    public IReadOnlyList<string> FontFamilies { get; } = ["Default", "Consolas", "Segoe UI", "Microsoft YaHei UI"];

    public IReadOnlyList<int> FontSizes { get; } = [14, 15, 16, 18, 20];

    /// <summary>Raised when the dialog should close (saved or cancelled).</summary>
    public event EventHandler? RequestClose;

    /// <summary>
    /// Raised by the dialog's foot row: the About page entry lives at the
    /// bottom of the settings dialog (plan §2 — same placement as the
    /// mobile settings page), and the shell stacks the About window over
    /// this dialog.
    /// </summary>
    public event EventHandler? AboutRequested;

    [RelayCommand]
    private void OpenAbout()
    {
        AboutRequested?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadAsync()
    {
        try
        {
            EditorFontFamily = await _settingsService.GetAsync(SettingKeys.EditorFontFamily, SettingKeys.DefaultEditorFontFamily);
            EditorFontSize = await _settingsService.GetAsync(SettingKeys.EditorFontSize, SettingKeys.DefaultEditorFontSize);
            AutoSaveEnabled = await _settingsService.GetAsync(SettingKeys.AutoSaveEnabled, SettingKeys.DefaultAutoSaveEnabled);
            AutoSaveIntervalSeconds = await _settingsService.GetAsync(SettingKeys.AutoSaveIntervalSeconds, SettingKeys.DefaultAutoSaveIntervalSeconds);
            _isLoaded = true;
        }
        catch (Exception ex)
        {
            // LoadAsync is fire-and-forget from the constructor, so a failure
            // must never surface as an unobserved exception: record it in the
            // crash log and keep the defaults (SaveAsync stays a no-op until
            // a load has succeeded).
            CrashLog.WriteCrash("SettingsViewModel.LoadAsync", ex);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (!_isLoaded)
        {
            return;
        }

        var interval = Math.Clamp(AutoSaveIntervalSeconds, 5, 300);
        await _settingsService.SetAsync(SettingKeys.EditorFontFamily, EditorFontFamily);
        await _settingsService.SetAsync(SettingKeys.EditorFontSize, EditorFontSize);
        await _settingsService.SetAsync(SettingKeys.AutoSaveEnabled, AutoSaveEnabled);
        await _settingsService.SetAsync(SettingKeys.AutoSaveIntervalSeconds, interval);
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel()
    {
        RequestClose?.Invoke(this, EventArgs.Empty);
    }
}
