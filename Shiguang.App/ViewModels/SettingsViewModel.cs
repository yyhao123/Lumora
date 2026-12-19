using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Backing view-model for the Settings dialog (Tools → Settings) and the
/// mobile settings sub-page. Edits the four Phase 0 settings and persists
/// them through <see cref="ISettingsService"/>; the editor picks the new
/// values up via the service's SettingsChanged event. The language selector
/// is separate: choosing a language calls <see cref="IFuXLocalizer.SetLanguage"/>
/// immediately and the localization service writes language.json. It does
/// not wait for Save and it is not stored in the settings database.
/// </summary>
public sealed partial class SettingsViewModel : LocalizedViewModelBase
{
    private readonly ISettingsService _settingsService;
    private readonly Theming.AppThemeService? _themeService;
    private bool _isLoaded;
    private bool _applyingThemeSelection;
    private LanguageOption _selectedLanguageOption = null!;
    private ThemeOption _selectedThemeOption = null!;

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

    public SettingsViewModel(ISettingsService settingsService, IFuXLocalizer localizer, Theming.AppThemeService? themeService = null)
        : base(localizer)
    {
        _settingsService = settingsService;
        _themeService = themeService;
        ThemeOptions = BuildThemeOptions();
        _selectedThemeOption = ThemeOptions.First(option => option.Choice == (themeService?.Choice ?? Theming.AppThemeChoice.Dark));
        LanguageOptions =
        [
            new LanguageOption(LanguageType.zh),
            new LanguageOption(LanguageType.en),
        ];
        var language = localizer.CurrentLanguage is LanguageType.zh or LanguageType.en
            ? localizer.CurrentLanguage
            : LanguageType.zh;
        _selectedLanguageOption = LanguageOptions.First(option => option.Language == language);
        if (localizer.CurrentLanguage != language)
        {
            localizer.SetLanguage(language);
        }

        _ = LoadAsync();
    }

    /// <summary>zh-CN and en-US, in that order. Display names are 中文 / English.</summary>
    public IReadOnlyList<LanguageOption> LanguageOptions { get; }

    /// <summary>
    /// The language shown in the selector. Assigning it switches the UI
    /// language immediately.
    /// </summary>
    public LanguageOption SelectedLanguageOption
    {
        get => _selectedLanguageOption;
        set
        {
            if (!SetProperty(ref _selectedLanguageOption, value))
            {
                return;
            }

            if (Localizer.CurrentLanguage != value.Language)
            {
                Localizer.SetLanguage(value.Language);
            }
        }
    }

    /// <summary>Follow-system / light / dark / eye-care, in that order (Phase 2 package F).</summary>
    public IReadOnlyList<ThemeOption> ThemeOptions { get; private set; }

    /// <summary>
    /// The theme shown in the selector. Assigning it applies the theme
    /// immediately (and persists it) — like the language selector, it
    /// does not wait for Save.
    /// </summary>
    public ThemeOption SelectedThemeOption
    {
        get => _selectedThemeOption;
        set
        {
            if (!SetProperty(ref _selectedThemeOption, value))
            {
                return;
            }

            if (!_applyingThemeSelection && _themeService is not null && _themeService.Choice != value.Choice)
            {
                _ = _themeService.SetChoiceAsync(value.Choice);
            }
        }
    }

    private IReadOnlyList<ThemeOption> BuildThemeOptions() =>
    [
        new ThemeOption(Theming.AppThemeChoice.System, Localizer),
        new ThemeOption(Theming.AppThemeChoice.Light, Localizer),
        new ThemeOption(Theming.AppThemeChoice.Dark, Localizer),
        new ThemeOption(Theming.AppThemeChoice.EyeCare, Localizer),
    ];

    public IReadOnlyList<string> FontFamilies { get; } = ["Default", "LXGW WenKai", "Consolas", "Segoe UI", "Microsoft YaHei UI"];

    public IReadOnlyList<int> FontSizes { get; } = [14, 15, 16, 18, 20];

    /// <summary>Sync scope disclosure (bodies ciphertext; metadata/attachments plaintext; vault excluded).</summary>
    public string DiaryEncryptionSyncNotice => DiaryEncryptionCopy.SyncScopeNotice;

    /// <summary>The forget = unrecoverable wording, repeated on the sync-settings page (§四.3 item 3).</summary>
    public string DiaryEncryptionForgetNotice => DiaryEncryptionCopy.ForgetIsUnrecoverable;

    /// <summary>Raised when the dialog should close (saved or cancelled).</summary>
    public event EventHandler? RequestClose;

    /// <summary>
    /// Raised by the dialog's foot row: the About page entry lives at the
    /// bottom of the settings dialog (plan §2 — same placement as the
    /// mobile settings page), and the shell stacks the About window over
    /// this dialog.
    /// </summary>
    public event EventHandler? AboutRequested;

    /// <summary>
    /// Raised by the diary-book management row (C1; this row replaced
    /// the old diary-encryption row — one entry, not two): the shell
    /// opens the diary-book management page (book card, set / unlock /
    /// change password, close, plaintext backup) over this dialog,
    /// like the About page.
    /// </summary>
    public event EventHandler? BookManagementRequested;

    /// <summary>Raised by the sync row: the single sync entry (one master switch, three lines).</summary>
    public event EventHandler? SyncRequested;

    [RelayCommand]
    private void OpenAbout()
    {
        AboutRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenSync()
    {
        SyncRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenBookManagement()
    {
        BookManagementRequested?.Invoke(this, EventArgs.Empty);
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

    /// <summary>
    /// Keeps the selector aligned when the language changes, including a
    /// change that did not come from this view-model.
    /// </summary>
    protected override void OnLanguageChanged()
    {
        var match = LanguageOptions.FirstOrDefault(option => option.Language == Localizer.CurrentLanguage);
        if (match is not null && !ReferenceEquals(match, _selectedLanguageOption))
        {
            _selectedLanguageOption = match;
        }

        // Theme option labels are localized; rebuild the list so the
        // new instances carry the new language, keeping the selection.
        _applyingThemeSelection = true;
        var choice = _selectedThemeOption.Choice;
        ThemeOptions = BuildThemeOptions();
        OnPropertyChanged(nameof(ThemeOptions));
        _selectedThemeOption = ThemeOptions.First(option => option.Choice == choice);
        OnPropertyChanged(nameof(SelectedThemeOption));
        _applyingThemeSelection = false;

        base.OnLanguageChanged();
    }
}
