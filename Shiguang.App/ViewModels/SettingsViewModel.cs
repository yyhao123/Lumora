using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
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
    private readonly bool _persistLanguageInPackage;
    private readonly ISecureClipboardService? _clipboard;
    private readonly Theming.AppThemeService? _themeService;
    private readonly Services.IFactoryResetService? _factoryReset;
    private readonly Action? _exitApplication;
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

    public SettingsViewModel(
        ISettingsService settingsService,
        IFuXLocalizer localizer,
        Theming.AppThemeService? themeService = null,
        Services.IFactoryResetService? factoryReset = null,
        Action? exitApplication = null,
        Shiguang.Infrastructure.Options.StorageOptions? storage = null,
        ISecureClipboardService? clipboard = null)
        : base(localizer)
    {
        // The settings page points to the folder containing the active package.
        DataDirectory = (storage
            ?? Shiguang.Infrastructure.Options.StorageOptions.CreateDefault()).DatabaseDirectory;
        _settingsService = settingsService;
        _persistLanguageInPackage = storage?.IsPackage == true;
        _clipboard = clipboard;
        _themeService = themeService;
        _factoryReset = factoryReset;
        _exitApplication = exitApplication;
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
                if (_persistLanguageInPackage)
                {
                    _ = _settingsService.SetAsync(SettingKeys.UiLanguage, value.Language.ToString());
                }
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

            OnPropertyChanged(nameof(ThemeSegments));
            OnPropertyChanged(nameof(IsDarkTheme));
            OnPropertyChanged(nameof(IsLightTheme));
            OnPropertyChanged(nameof(IsNavyTheme));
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
        new ThemeOption(Theming.AppThemeChoice.Navy, Localizer),
    ];

    public IReadOnlyList<string> FontFamilies { get; } = ["Default", "LXGW WenKai", "Consolas", "Segoe UI", "Microsoft YaHei UI"];

    // Mockup range 14–22 (desktop settings appearance page).
    public IReadOnlyList<int> FontSizes { get; } = [14, 15, 16, 17, 18, 19, 20, 21, 22];

    /// <summary>
    /// Mobile settings page (approved mockup v2, 2026-12-21): every
    /// edit persists the moment it changes — there is no Save button
    /// and no ready/saved status line. The desktop dialog keeps its
    /// explicit Save/Cancel, so this stays off there.
    /// </summary>
    public bool InstantApply { get; set; }

    private void PersistInstant<T>(string key, T value)
    {
        if (!InstantApply || !_isLoaded)
        {
            return;
        }

        _ = PersistInstantAsync(key, value);
    }

    private async Task PersistInstantAsync<T>(string key, T value)
    {
        try
        {
            await _settingsService.SetAsync(key, value);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SettingsViewModel.PersistInstant", ex);
        }
    }

    partial void OnEditorFontFamilyChanged(string value)
    {
        OnPropertyChanged(nameof(EditorFontDisplayName));
        OnPropertyChanged(nameof(EditorFontSubName));
        PersistInstant(SettingKeys.EditorFontFamily, value);
    }

    partial void OnEditorFontSizeChanged(int value) =>
        PersistInstant(SettingKeys.EditorFontSize, value);

    partial void OnAutoSaveEnabledChanged(bool value) =>
        PersistInstant(SettingKeys.AutoSaveEnabled, value);

    partial void OnAutoSaveIntervalSecondsChanged(int value)
    {
        OnPropertyChanged(nameof(IntervalChips));
        PersistInstant(SettingKeys.AutoSaveIntervalSeconds, Math.Clamp(value, 5, 300));
    }

    /// <summary>Font row's two-line value (mockup: 霞鹜文楷 / LXGW WenKai).</summary>
    public string EditorFontDisplayName => EditorFontFamily switch
    {
        "LXGW WenKai" => Localizer.GetString("Settings.Font.WenKai"),
        "Default" => Localizer.GetString("Settings.Font.SystemDefault"),
        _ => EditorFontFamily,
    };

    public string EditorFontSubName =>
        EditorFontDisplayName == EditorFontFamily ? string.Empty : EditorFontFamily;

    [RelayCommand]
    private void DecreaseFontSize() =>
        EditorFontSize = Math.Max(14, EditorFontSize - 1);

    [RelayCommand]
    private void IncreaseFontSize() =>
        EditorFontSize = Math.Min(22, EditorFontSize + 1);

    /// <summary>Save-interval chips (mockup: 5 秒 / 10 秒 / 30 秒 / 1 分钟).</summary>
    public IReadOnlyList<IntervalChipOption> IntervalChips =>
        new[] { 5, 10, 30, 60 }
            .Select(seconds => new IntervalChipOption(
                seconds,
                seconds >= 60
                    ? Localizer.GetString("Settings.Interval.Minute")
                    : string.Format(
                        Localizer.GetString("Settings.Interval.Seconds"), seconds),
                seconds == AutoSaveIntervalSeconds))
            .ToList();

    [RelayCommand]
    private void SelectInterval(int seconds) => AutoSaveIntervalSeconds = seconds;

    /// <summary>
    /// Theme segments (mockup: 跟随系统 / 深色 / 浅色). Eye-care stays
    /// a desktop-dialog choice; if it is the current choice no segment
    /// highlights until the user picks one of the three.
    /// </summary>
    public IReadOnlyList<ThemeSegmentOption> ThemeSegments =>
        new[]
        {
            Theming.AppThemeChoice.System,
            Theming.AppThemeChoice.Dark,
            Theming.AppThemeChoice.Navy,
            Theming.AppThemeChoice.Light,
        }
        .Select(choice => new ThemeSegmentOption(
            choice,
            ThemeOptions.First(option => option.Choice == choice).Display,
            SelectedThemeOption.Choice == choice))
        .ToList();

    public bool IsDarkTheme => SelectedThemeOption.Choice == Theming.AppThemeChoice.Dark;
    public bool IsLightTheme => SelectedThemeOption.Choice == Theming.AppThemeChoice.Light;
    public bool IsNavyTheme => SelectedThemeOption.Choice == Theming.AppThemeChoice.Navy;

    [RelayCommand]
    private void SelectTheme(Theming.AppThemeChoice choice) =>
        SelectedThemeOption = ThemeOptions.First(option => option.Choice == choice);

    // ---- Secondary sheets (font / language / reminder times) ----
    // The mockup shows rows with › and time capsules; the pickers
    // themselves were not drawn, so they open as in-page sheets over
    // the one-screen settings page instead of new pages.

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFontSheetOpen))]
    [NotifyPropertyChangedFor(nameof(IsLanguageSheetOpen))]
    [NotifyPropertyChangedFor(nameof(IsWritingTimeSheetOpen))]
    [NotifyPropertyChangedFor(nameof(IsOnThisDayTimeSheetOpen))]
    [NotifyPropertyChangedFor(nameof(IsAnySheetOpen))]
    private string _openSheet = string.Empty;

    public bool IsFontSheetOpen => OpenSheet == "font";
    public bool IsLanguageSheetOpen => OpenSheet == "language";
    public bool IsWritingTimeSheetOpen => OpenSheet == "writing-time";
    public bool IsOnThisDayTimeSheetOpen => OpenSheet == "on-this-day-time";
    public bool IsAnySheetOpen => OpenSheet.Length > 0;

    [RelayCommand]
    private void OpenSheetNamed(string name) => OpenSheet = name;

    [RelayCommand]
    private void CloseSheet() => OpenSheet = string.Empty;

    [RelayCommand]
    private void SelectFontFamily(string family)
    {
        EditorFontFamily = family;
        CloseSheet();
    }

    [RelayCommand]
    private void SelectLanguage(LanguageOption option)
    {
        SelectedLanguageOption = option;
        CloseSheet();
    }

    // ---- Data-directory copy (mockup: 复制 capsule, 已复制 feedback) ----

    [ObservableProperty]
    private bool _dataDirectoryCopied;

    private int _copyVersion;

    [RelayCommand]
    private async Task CopyDataDirectoryAsync()
    {
        if (_clipboard is null)
        {
            return;
        }

        await _clipboard.CopyTextAsync(DataDirectory);
        DataDirectoryCopied = true;
        var version = ++_copyVersion;
        _ = Task.Delay(1600).ContinueWith(
            _ =>
            {
                if (_copyVersion == version)
                {
                    DataDirectoryCopied = false;
                }
            },
            TaskScheduler.Default);
    }

    /// <summary>Sync scope disclosure (bodies/attachments ciphertext; titles/metadata plaintext).</summary>
    public string DiaryEncryptionSyncNotice => DiaryEncryptionCopy.SyncScopeNotice;

    /// <summary>Absolute data-directory path, displayed on the settings page.</summary>
    public string DataDirectory { get; }

    /// <summary>
    /// Android's data directory is the user-visible external one, so
    /// its disclosure adds uninstall-deletes and other-apps-can-read;
    /// desktop shows the plain do-not-edit wording.
    /// </summary>
    public bool IsExternalDataDirectory => OperatingSystem.IsAndroid();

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
            var storedFontSize = await _settingsService.GetAsync(SettingKeys.EditorFontSize, SettingKeys.DefaultEditorFontSize);
            // Range is 14–22 now: a stored 12/13 clamps to 14 on
            // load and the clamped value is written back, so the
            // editor (which reloads on SettingsChanged) follows.
            EditorFontSize = Math.Clamp(storedFontSize, 14, 22);
            if (EditorFontSize != storedFontSize)
            {
                await _settingsService.SetAsync(SettingKeys.EditorFontSize, EditorFontSize);
            }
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

    // ---- Factory reset (danger zone, both shells) ----

    /// <summary>False in fixtures without the service; the danger zone hides then.</summary>
    public bool IsFactoryResetAvailable => _factoryReset is not null;

    [ObservableProperty]
    private bool _isFactoryResetConfirming;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmFactoryResetCommand))]
    private bool _factoryResetAcknowledged;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmFactoryResetCommand))]
    private bool _isFactoryResetting;

    [ObservableProperty]
    private string _factoryResetStatus = string.Empty;

    [RelayCommand]
    private void BeginFactoryReset()
    {
        FactoryResetAcknowledged = false;
        FactoryResetStatus = string.Empty;
        IsFactoryResetConfirming = true;
    }

    [RelayCommand]
    private void CancelFactoryReset()
    {
        IsFactoryResetConfirming = false;
        FactoryResetAcknowledged = false;
    }

    private bool CanConfirmFactoryReset() =>
        _factoryReset is not null && FactoryResetAcknowledged && !IsFactoryResetting;

    [RelayCommand(CanExecute = nameof(CanConfirmFactoryReset))]
    private async Task ConfirmFactoryResetAsync()
    {
        if (_factoryReset is null)
        {
            return;
        }

        IsFactoryResetting = true;
        FactoryResetStatus = Localizer.GetString("Settings.FactoryReset.Working");
        try
        {
            var result = await _factoryReset.ResetAsync();
            // Whatever remains (locked files) is wiped by the pending
            // marker on next launch; either way this process must not
            // keep running against a half-erased install, so exit and
            // let the next launch land on the first-run wizard.
            FactoryResetStatus = Localizer.GetString(
                result.PendingNextLaunch
                    ? "Settings.FactoryReset.DonePending"
                    : "Settings.FactoryReset.Done");
            (_exitApplication ?? ExitApplication)();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SettingsViewModel.ConfirmFactoryReset", ex);
            FactoryResetStatus = Localizer.GetString("Settings.FactoryReset.Failed");
            IsFactoryResetting = false;
        }
    }

    private static void ExitApplication()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime
            is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
        else
        {
            // Single-view (Android/iOS): there is no graceful lifetime
            // shutdown; ending the process is the factory-reset exit,
            // and the next launch starts from the wiped directory.
            Environment.Exit(0);
        }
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
        OnPropertyChanged(nameof(ThemeSegments));
        OnPropertyChanged(nameof(IntervalChips));
        OnPropertyChanged(nameof(EditorFontDisplayName));
        OnPropertyChanged(nameof(EditorFontSubName));

        base.OnLanguageChanged();
    }
}

/// <summary>One save-interval chip on the mobile settings page.</summary>
public sealed record IntervalChipOption(int Seconds, string Label, bool IsSelected);

/// <summary>One theme segment on the mobile settings page.</summary>
public sealed record ThemeSegmentOption(
    Theming.AppThemeChoice Choice, string Display, bool IsSelected);
