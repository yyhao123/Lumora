using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Services;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>The nine desktop-settings categories, in mockup order.</summary>
public enum DesktopSettingsCategory
{
    General,
    Appearance,
    Book,
    Accounting,
    Vault,
    Sync,
    Ai,
    Storage,
    About,
}

public sealed record DesktopSettingsNavItem(
    DesktopSettingsCategory Category, string GroupKey, string TitleKey, string IconData)
{
    public string Title { get; init; } = string.Empty;
    public bool IsSelected { get; init; }
    public bool ShowDot { get; init; }
}

public sealed record DesktopSettingsNavGroup(
    string GroupKey, IReadOnlyList<DesktopSettingsNavItem> Items)
{
    public string Title { get; init; } = string.Empty;
}

/// <summary>
/// Whole-window desktop settings page (approved mockup
/// shi-guang-pc-she-zhi-jie-mian-xiao-guo-tu): left grouped nav +
/// right row-style content. It aggregates the existing sub
/// view-models (settings / sync / reminders / about / accounting /
/// vault / AI / diary book) instead of re-implementing their logic;
/// settings and sync never open as dialogs on desktop any more.
/// </summary>
public sealed partial class DesktopSettingsViewModel : LocalizedViewModelBase
{
    // 17px line icons (mockup), drawn on a 24-unit grid and
    // stroked with the nav row's foreground — amber when
    // selected, grey otherwise. Circles are Bézier curves,
    // never arc (A) commands: Avalonia deforms arc-based icon
    // data (2026-12-18, PR #60).
    public static readonly IReadOnlyList<DesktopSettingsNavItem> AllNavItems =
    [
        // Sliders.
        new(DesktopSettingsCategory.General, "PcSettings.Group.App", "PcSettings.Cat.General",
            "M3,7 L6.7,7 M11.3,7 L21,7 M6.7,7 C6.7,5.73 7.73,4.7 9,4.7 C10.27,4.7 11.3,5.73 11.3,7 C11.3,8.27 10.27,9.3 9,9.3 C7.73,9.3 6.7,8.27 6.7,7 Z "
            + "M3,12 L12.7,12 M17.3,12 L21,12 M12.7,12 C12.7,10.73 13.73,9.7 15,9.7 C16.27,9.7 17.3,10.73 17.3,12 C17.3,13.27 16.27,14.3 15,14.3 C13.73,14.3 12.7,13.27 12.7,12 Z "
            + "M3,17 L5.7,17 M10.3,17 L21,17 M5.7,17 C5.7,15.73 6.73,14.7 8,14.7 C9.27,14.7 10.3,15.73 10.3,17 C10.3,18.27 9.27,19.3 8,19.3 C6.73,19.3 5.7,18.27 5.7,17 Z"),
        // Sun.
        new(DesktopSettingsCategory.Appearance, "PcSettings.Group.App", "PcSettings.Cat.Appearance",
            "M8,12 C8,9.79 9.79,8 12,8 C14.21,8 16,9.79 16,12 C16,14.21 14.21,16 12,16 C9.79,16 8,14.21 8,12 Z "
            + "M12,2.5 L12,5 M12,19 L12,21.5 M2.5,12 L5,12 M19,12 L21.5,12 "
            + "M5.3,5.3 L7,7 M17,17 L18.7,18.7 M18.7,5.3 L17,7 M7,17 L5.3,18.7"),
        // Journal with spine.
        new(DesktopSettingsCategory.Book, "PcSettings.Group.Data", "PcSettings.Cat.Book",
            "M6,3 L17,3 C18.1,3 19,3.9 19,5 L19,19 C19,20.1 18.1,21 17,21 L6,21 C4.9,21 4,20.1 4,19 L4,5 C4,3.9 4.9,3 6,3 Z M8,3 L8,21"),
        // Calculator.
        new(DesktopSettingsCategory.Accounting, "PcSettings.Group.Data", "PcSettings.Cat.Accounting",
            "M7,3 L17,3 C18.1,3 19,3.9 19,5 L19,19 C19,20.1 18.1,21 17,21 L7,21 C5.9,21 5,20.1 5,19 L5,5 C5,3.9 5.9,3 7,3 Z "
            + "M8.5,7 L15.5,7 M8.5,11.5 L8.6,11.5 M12,11.5 L12.1,11.5 M15.4,11.5 L15.5,11.5 "
            + "M8.5,15 L8.6,15 M12,15 L12.1,15 M15.4,15 L15.5,15 "
            + "M8.5,18.5 L8.6,18.5 M12,18.5 L12.1,18.5 M15.4,18.5 L15.5,18.5"),
        // Lock.
        new(DesktopSettingsCategory.Vault, "PcSettings.Group.Data", "PcSettings.Cat.Vault",
            "M5,11 L19,11 C19.6,11 20,11.4 20,12 L20,20 C20,20.6 19.6,21 19,21 L5,21 C4.4,21 4,20.6 4,20 L4,12 C4,11.4 4.4,11 5,11 Z "
            + "M8,11 L8,8 C8,5.2 9.8,3.5 12,3.5 C14.2,3.5 16,5.2 16,8 L16,11 "
            + "M10.4,14.8 C10.4,13.92 11.12,13.2 12,13.2 C12.88,13.2 13.6,13.92 13.6,14.8 C13.6,15.68 12.88,16.4 12,16.4 C11.12,16.4 10.4,15.68 10.4,14.8 Z M12,16.4 L12,17.8"),
        // Two circular arrows.
        new(DesktopSettingsCategory.Sync, "PcSettings.Group.SyncAi", "PcSettings.Cat.Sync",
            "M20,12 C20,16.4 16.4,20 12,20 C8.5,20 5.6,17.9 4.4,14.8 M4.2,18.5 L4.4,14.8 L8,15 "
            + "M4,12 C4,7.6 7.6,4 12,4 C15.5,4 18.4,6.1 19.6,9.2 M19.8,5.5 L19.6,9.2 L16,9"),
        // Sparkle.
        new(DesktopSettingsCategory.Ai, "PcSettings.Group.SyncAi", "PcSettings.Cat.Ai",
            "M12,3 C12.8,7.5 16.5,11.2 21,12 C16.5,12.8 12.8,16.5 12,21 C11.2,16.5 7.5,12.8 3,12 C7.5,11.2 11.2,7.5 12,3 Z"),
        // Database cylinder.
        new(DesktopSettingsCategory.Storage, "PcSettings.Group.System", "PcSettings.Cat.Storage",
            "M12,3 C16.4,3 20,4.3 20,6 C20,7.7 16.4,9 12,9 C7.6,9 4,7.7 4,6 C4,4.3 7.6,3 12,3 Z "
            + "M4,6 L4,18 C4,19.7 7.6,21 12,21 C16.4,21 20,19.7 20,18 L20,6 "
            + "M4,12 C4,13.7 7.6,15 12,15 C16.4,15 20,13.7 20,12"),
        // Info.
        new(DesktopSettingsCategory.About, "PcSettings.Group.System", "PcSettings.Cat.About",
            "M3,12 C3,7.03 7.03,3 12,3 C16.97,3 21,7.03 21,12 C21,16.97 16.97,21 12,21 C7.03,21 3,16.97 3,12 Z "
            + "M12,11 L12,16 M12,7.8 L12,8.2"),
    ];

    private readonly ISettingsService _settingsService;
    private readonly Action? _openAccounting;
    private readonly Action? _openVault;
    private readonly Action<string>? _uiFontChanged;
    private bool _loaded;
    private bool _vaultConflictDismissed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGeneral))]
    [NotifyPropertyChangedFor(nameof(IsAppearance))]
    [NotifyPropertyChangedFor(nameof(IsBook))]
    [NotifyPropertyChangedFor(nameof(IsAccounting))]
    [NotifyPropertyChangedFor(nameof(IsVault))]
    [NotifyPropertyChangedFor(nameof(IsSync))]
    [NotifyPropertyChangedFor(nameof(IsAi))]
    [NotifyPropertyChangedFor(nameof(IsAiPage))]
    [NotifyPropertyChangedFor(nameof(IsAiAuditPage))]
    [NotifyPropertyChangedFor(nameof(IsStorage))]
    [NotifyPropertyChangedFor(nameof(IsAbout))]
    [NotifyPropertyChangedFor(nameof(PageTitle))]
    [NotifyPropertyChangedFor(nameof(PageSubtitle))]
    [NotifyPropertyChangedFor(nameof(NavGroups))]
    private DesktopSettingsCategory _category = DesktopSettingsCategory.General;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavGroups))]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _showShortcuts;

    [ObservableProperty]
    private bool _showSyncFlow;

    [ObservableProperty]
    private bool _showBookFlow;

    [ObservableProperty]
    private bool _showUnlockPanel;

    [ObservableProperty]
    private bool _showVaultFlow;

    // PC About page panels (donate / changelog / FAQ / privacy /
    // licenses expand in-page in settings row style; the mobile
    // AboutView is never embedded here — that showed a second,
    // phone-style About page under the PC one).
    [ObservableProperty]
    private bool _showAboutDonate;

    [ObservableProperty]
    private bool _showAboutChangelog;

    [ObservableProperty]
    private bool _showAboutFaq;

    [ObservableProperty]
    private bool _showAboutPrivacy;

    [ObservableProperty]
    private bool _showAboutLicenses;

    [ObservableProperty]
    private bool _showBudgetEditor;

    [ObservableProperty]
    private bool _showAiEditor;

    [ObservableProperty]
    private bool _startPageIsHome;

    [ObservableProperty]
    private bool _autoStart;

    // Mockup default: closing minimises to the tray (tray
    // platforms only). A stored preference overrides this on
    // load; it is never overwritten by the default.
    [ObservableProperty]
    private bool _closeToTray;

    [ObservableProperty]
    private string _uiFontFamily = "Default";

    [ObservableProperty]
    private bool _editorSourceMode;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public DesktopSettingsViewModel(
        SettingsViewModel settings,
        AboutViewModel about,
        ISettingsService settingsService,
        IFuXLocalizer? localizer = null,
        SyncSettingsViewModel? sync = null,
        ReminderSettingsViewModel? reminders = null,
        DiaryEncryptionViewModel? book = null,
        AccountingViewModel? accounting = null,
        VaultViewModel? vault = null,
        AiChatViewModel? ai = null,
        DirectoriesViewModel? directories = null,
        Action? openAccounting = null,
        Action? openVault = null,
        Action<string>? uiFontChanged = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        Settings = settings;
        Settings.InstantApply = true;
        About = about;
        _settingsService = settingsService;
        Sync = sync;
        Reminders = reminders;
        Book = book;
        Accounting = accounting;
        Vault = vault;
        Ai = ai;
        Directories = directories;
        if (Directories is not null)
        {
            // Desktop settings AI page is the pairing/token/audit
            // surface only (batch 1 slimming): per-directory grants
            // live in the diary workspace inspector, not here.
            Directories.ShowPairing = true;
            Directories.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DirectoriesViewModel.IsDesktopAuditOpen))
                {
                    OnPropertyChanged(nameof(IsAiPage));
                    OnPropertyChanged(nameof(IsAiAuditPage));
                }
            };
        }
        _openAccounting = openAccounting;
        _openVault = openVault;
        _uiFontChanged = uiFontChanged;
        if (Sync is not null)
        {
            Sync.PropertyChanged += (_, _) => NotifySyncState();
        }

        if (Vault is not null)
        {
            Vault.PropertyChanged += (_, _) => NotifySyncState();
        }

        if (Book is not null)
        {
            Book.PropertyChanged += (_, _) => NotifyBookState();
        }

        _ = LoadAsync();
    }

    public SettingsViewModel Settings { get; }
    public AboutViewModel About { get; }
    public SyncSettingsViewModel? Sync { get; }
    public ReminderSettingsViewModel? Reminders { get; }
    public DiaryEncryptionViewModel? Book { get; }
    public AccountingViewModel? Accounting { get; }
    public VaultViewModel? Vault { get; }
    public AiChatViewModel? Ai { get; }
    public DirectoriesViewModel? Directories { get; }

    public event EventHandler? CloseRequested;

    public bool IsGeneral => Category == DesktopSettingsCategory.General;
    public bool IsAppearance => Category == DesktopSettingsCategory.Appearance;
    public bool IsBook => Category == DesktopSettingsCategory.Book;
    public bool IsAccounting => Category == DesktopSettingsCategory.Accounting;
    public bool IsVault => Category == DesktopSettingsCategory.Vault;
    public bool IsSync => Category == DesktopSettingsCategory.Sync;
    public bool IsAi => Category == DesktopSettingsCategory.Ai;

    /// <summary>AI page proper (channel + pairing); hidden while the
    /// batch-3 audit subpage is open inside the settings shell.</summary>
    public bool IsAiPage => IsAi && Directories?.IsDesktopAuditOpen != true;

    public bool IsAiAuditPage => IsAi && Directories?.IsDesktopAuditOpen == true;
    public bool IsStorage => Category == DesktopSettingsCategory.Storage;
    public bool IsAbout => Category == DesktopSettingsCategory.About;

    public string PageTitle => Localizer.GetString(
        AllNavItems.First(item => item.Category == Category).TitleKey);

    public string PageSubtitle => Localizer.GetString(Category switch
    {
        DesktopSettingsCategory.General => "PcSettings.General.Sub",
        DesktopSettingsCategory.Appearance => "PcSettings.Appearance.Sub",
        DesktopSettingsCategory.Book => "PcSettings.Book.Sub",
        DesktopSettingsCategory.Accounting => "PcSettings.Accounting.Sub",
        DesktopSettingsCategory.Vault => "PcSettings.Vault.Sub",
        DesktopSettingsCategory.Sync => "PcSettings.Sync.Sub",
        DesktopSettingsCategory.Ai => "PcSettings.Ai.Sub",
        DesktopSettingsCategory.Storage => "PcSettings.Storage.Sub",
        _ => "PcSettings.About.Sub",
    });

    /// <summary>Grouped nav filtered by the search box; empty groups hide.</summary>
    public IReadOnlyList<DesktopSettingsNavGroup> NavGroups
    {
        get
        {
            var query = SearchText.Trim();
            return AllNavItems
                .Where(item => query.Length == 0
                    || Localizer.GetString(item.TitleKey)
                        .Contains(query, StringComparison.OrdinalIgnoreCase))
                .GroupBy(item => item.GroupKey)
                .Select(group => new DesktopSettingsNavGroup(
                    group.Key,
                    group.Select(item => item with
                    {
                        Title = Localizer.GetString(item.TitleKey),
                        IsSelected = item.Category == Category,
                        ShowDot = item.Category == DesktopSettingsCategory.Sync
                            && ShowSyncPendingDot,
                    }).ToList())
                {
                    Title = Localizer.GetString(group.Key),
                })
                .ToList();
        }
    }

    public string VersionFooterText => Localizer.GetFormatString(
        "PcSettings.VersionFooter", About.VersionText.TrimStart('v'));

    /// <summary>Amber dot on the sync nav row while the vault join is pending.</summary>
    public bool ShowSyncPendingDot =>
        Sync?.ShowVaultJoinPending == true || Vault?.ShowForeignVaultPanel == true;

    /// <summary>
    /// In-page vault-conflict panel (never a dialog): shown while a
    /// server vault is waiting to join or a foreign vault was refused.
    /// </summary>
    public bool ShowVaultConflict =>
        !_vaultConflictDismissed && ShowSyncPendingDot;

    public bool SyncIsEnabled => Sync?.IsEnabled == true;
    public bool ShowDisableConfirm => Sync?.ConfirmingDisable == true;
    public bool SyncCanSyncNow => Sync?.CanSyncNow == true;
    public bool BookIsUnlocked => Book?.IsUnlocked == true;
    public bool BookIsLocked => Book is not null && !Book.IsUnlocked;

    private void NotifyBookState()
    {
        OnPropertyChanged(nameof(BookIsUnlocked));
        OnPropertyChanged(nameof(BookIsLocked));
        OnPropertyChanged(nameof(BookStatusText));
        OnPropertyChanged(nameof(RememberUnlockAvailable));
        if (BookIsUnlocked)
        {
            ShowUnlockPanel = false;
        }
    }
    /// <summary>
    /// Remember-unlock switch enabled only while unlocked (and
    /// custody supported) and not mid-operation; locked = disabled.
    /// </summary>
    public bool RememberUnlockAvailable =>
        Book?.ShowRememberedUnlockSection == true && Book.IsBusy == false;

    public bool IsAutoStartSupported => OperatingSystem.IsWindows();
    public bool IsTraySupported => OperatingSystem.IsWindows();

    public string AiProviderText => Ai is null || Ai.BaseUrl.Length == 0
        ? Localizer.GetString("PcSettings.NotSet")
        : Ai.BaseUrl;

    private void NotifySyncState()
    {
        OnPropertyChanged(nameof(ShowSyncPendingDot));
        OnPropertyChanged(nameof(ShowVaultConflict));
        OnPropertyChanged(nameof(NavGroups));
        OnPropertyChanged(nameof(AiProviderText));
    }

    /// <summary>
    /// Default landing: sync entry → sync page; settings entry →
    /// sync page while a vault join is pending, else general.
    /// </summary>
    public void OpenAt(bool fromSyncEntry)
    {
        Category = fromSyncEntry || ShowSyncPendingDot
            ? DesktopSettingsCategory.Sync
            : DesktopSettingsCategory.General;
        _ = PrepareCategoryAsync(Category);
    }

    [RelayCommand]
    private void SelectCategory(DesktopSettingsCategory category)
    {
        Category = category;
        _ = PrepareCategoryAsync(category);
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    private async Task PrepareCategoryAsync(DesktopSettingsCategory category)
    {
        try
        {
            switch (category)
            {
                case DesktopSettingsCategory.Sync when Sync is not null:
                    await Sync.OnShownAsync();
                    break;
                case DesktopSettingsCategory.Book when Book is not null:
                    await Book.PrepareAsync();
                    break;
                case DesktopSettingsCategory.Accounting when Accounting is not null:
                    await Accounting.PrepareAsync(autoSync: false);
                    break;
                case DesktopSettingsCategory.Vault when Vault is not null:
                    await Vault.PrepareAsync();
                    break;
                case DesktopSettingsCategory.Ai:
                    if (Ai is not null)
                    {
                        await Ai.PrepareAsync();
                    }

                    if (Directories is not null)
                    {
                        await Directories.LoadAsync();
                    }

                    OnPropertyChanged(nameof(AiProviderText));
                    break;
            }
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLog.WriteCrash("DesktopSettings.PrepareCategory", ex);
        }

        NotifySyncState();
    }

    private async Task LoadAsync()
    {
        try
        {
            StartPageIsHome = await _settingsService.GetAsync(
                SettingKeys.DesktopStartPage, "Last") == "Home";
            CloseToTray = await DesktopWindowBehavior.ReadCloseToTrayAsync(_settingsService);
            DesktopWindowBehavior.CloseToTray = CloseToTray;
            UiFontFamily = await _settingsService.GetAsync(
                SettingKeys.DesktopUiFontFamily, "Default");
            EditorSourceMode = await _settingsService.GetAsync(
                SettingKeys.NewEntryEditorMode, "RichText") == "Markdown";
            AutoStart = DesktopAutoStart.IsEnabled();
            if (Reminders is not null)
            {
                await Reminders.LoadAsync();
            }

            _loaded = true;
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLog.WriteCrash("DesktopSettings.Load", ex);
            _loaded = true;
        }
    }

    partial void OnStartPageIsHomeChanged(bool value)
    {
        OnPropertyChanged(nameof(StartPageIsLast));
        if (_loaded)
        {
            _ = _settingsService.SetAsync(
                SettingKeys.DesktopStartPage, value ? "Home" : "Last");
        }
    }

    partial void OnCloseToTrayChanged(bool value)
    {
        OnPropertyChanged(nameof(CloseToExit));
        DesktopWindowBehavior.CloseToTray = value && IsTraySupported;
        if (_loaded)
        {
            _ = _settingsService.SetAsync(
                SettingKeys.DesktopCloseAction, value ? "Tray" : "Exit");
        }
    }

    partial void OnAutoStartChanged(bool value)
    {
        if (_loaded && IsAutoStartSupported)
        {
            DesktopAutoStart.SetEnabled(value);
        }
    }

    partial void OnUiFontFamilyChanged(string value)
    {
        if (!_loaded)
        {
            return;
        }

        _ = _settingsService.SetAsync(SettingKeys.DesktopUiFontFamily, value);
        _uiFontChanged?.Invoke(value);
    }

    partial void OnEditorSourceModeChanged(bool value)
    {
        OnPropertyChanged(nameof(EditorWysiwygMode));
        if (_loaded)
        {
            _ = _settingsService.SetAsync(
                SettingKeys.NewEntryEditorMode, value ? "Markdown" : "RichText");
        }
    }

    // ---- sync page ----

    [RelayCommand]
    private void ToggleSync()
    {
        if (Sync is null)
        {
            return;
        }

        if (Sync.IsEnabled)
        {
            Sync.AskDisableCommand.Execute(null);
        }
        else if (Sync.ShowEnableButton)
        {
            Sync.EnableCommand.Execute(null);
        }
        else
        {
            ShowSyncFlow = true;
            Sync.OpenConfigureCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void EditWebDav()
    {
        if (Sync is null)
        {
            return;
        }

        ShowSyncFlow = true;
        Sync.OpenConfigureCommand.Execute(null);
    }

    [RelayCommand]
    private void TestConnection()
    {
        if (Sync is null)
        {
            return;
        }

        // A real round when sync is live; otherwise the configure
        // flow's probe (which needs the app password re-entered).
        if (Sync.CanSyncNow)
        {
            Sync.SyncNowCommand.Execute(null);
        }
        else
        {
            EditWebDav();
        }
    }

    [RelayCommand]
    private void VaultConflictJoin()
    {
        // No local vault: master-password verification in the sync
        // flow. Local vault exists: the vault surface owns unlock +
        // foreign-vault adjudication.
        if (Sync is { VaultJoinLocalExists: false, ShowVaultJoinPending: true })
        {
            ShowSyncFlow = true;
            Sync.OpenVaultJoinCommand.Execute(null);
        }
        else
        {
            _openVault?.Invoke();
        }
    }

    [RelayCommand]
    private void VaultConflictKeepLocal()
    {
        Vault?.KeepLocalOnlyCommand.Execute(null);
        _vaultConflictDismissed = true;
        NotifySyncState();
    }

    [RelayCommand]
    private async Task VaultConflictDestroy()
    {
        // The destroy path (confirm + both passwords + candidate
        // choice) lives in the vault surface; embed it in-page.
        if (Vault is not null)
        {
            await Vault.PrepareAsync();
            Vault.ShowForeignVaultPanel = true;
        }

        ShowVaultFlow = true;
    }

    // ---- module jumps ----

    [RelayCommand]
    private void OpenAccountingModule() => _openAccounting?.Invoke();

    [RelayCommand]
    private void OpenVaultModule() => _openVault?.Invoke();

    [RelayCommand]
    private async Task OpenBookFlow()
    {
        if (Book is not null)
        {
            await Book.PrepareAsync();
        }

        ShowBookFlow = true;
    }

    /// <summary>
    /// Locked book page: the unlock entry lives on the status row
    /// and expands an in-page password panel (never a dialog).
    /// </summary>
    [RelayCommand]
    private async Task ToggleUnlockPanel()
    {
        if (BookIsUnlocked)
        {
            ShowUnlockPanel = false;
            return;
        }

        if (!ShowUnlockPanel && Book is not null)
        {
            await Book.PrepareAsync();
        }

        ShowUnlockPanel = !ShowUnlockPanel;
    }

    [RelayCommand]
    private async Task ChangeBookPassword()
    {
        await OpenBookFlow();
        Book?.OpenChangePasswordCommand.Execute(null);
    }

    [RelayCommand]
    private void ToggleAboutDonate() => ShowAboutDonate = !ShowAboutDonate;

    [RelayCommand]
    private void ToggleAboutChangelog() =>
        ShowAboutChangelog = !ShowAboutChangelog;

    [RelayCommand]
    private void ToggleAboutFaq() => ShowAboutFaq = !ShowAboutFaq;

    [RelayCommand]
    private void ToggleAboutPrivacy() =>
        ShowAboutPrivacy = !ShowAboutPrivacy;

    [RelayCommand]
    private void ToggleAboutLicenses() =>
        ShowAboutLicenses = !ShowAboutLicenses;

    [RelayCommand]
    private void OpenDataFolder()
    {
        try
        {
            var path = Settings.DataDirectory;
            var start = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("explorer.exe", $"\"{path}\"")
                : OperatingSystem.IsMacOS()
                    ? new ProcessStartInfo("open", $"\"{path}\"")
                    : new ProcessStartInfo("xdg-open", $"\"{path}\"");
            start.UseShellExecute = false;
            Process.Start(start);
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLog.WriteCrash("DesktopSettings.OpenDataFolder", ex);
        }
    }


    public bool StartPageIsLast => !StartPageIsHome;
    public bool CloseToExit => !CloseToTray;
    public bool EditorWysiwygMode => !EditorSourceMode;

    public string WritingReminderHint => Localizer.GetFormatString(
        "PcSettings.WritingReminder.Hint", Reminders?.WritingTimeText ?? "21:00");

    public string OnThisDayHint => Localizer.GetFormatString(
        "PcSettings.OnThisDay.Hint", Reminders?.OnThisDayTimeText ?? "08:00");

    public string ShortcutHintText =>
        Localizer.GetString("PcSettings.ShortcutHint");

    public string BookStatusText => Localizer.GetString(
        Book?.IsUnlocked == true ? "PcSettings.Unlocked" : "PcSettings.Locked");

    public string VaultStatusText => Vault?.EntryCardStatusText
        ?? Localizer.GetString("PcSettings.NotSet");

    public string AiKeyText => Localizer.GetString(
        Ai?.HasSavedKey == true ? "PcSettings.Saved" : "PcSettings.NotSet");

    public string AiPrivacyHint => Localizer.GetString(
        $"PcSettings.AiPrivacy.L{Ai?.PrivacyLevelIndex ?? 0}");

    public string AboutVersionLine =>
        $"{About.VersionText} · {Localizer.GetString("PcSettings.Tagline")}";

    [RelayCommand]
    private void SetStartPage(bool home)
    {
        StartPageIsHome = home;
        OnPropertyChanged(nameof(StartPageIsLast));
    }

    [RelayCommand]
    private void SetCloseToTray(bool tray)
    {
        CloseToTray = tray && IsTraySupported;
        OnPropertyChanged(nameof(CloseToExit));
    }

    [RelayCommand]
    private void SetEditorMode(bool source)
    {
        EditorSourceMode = source;
        OnPropertyChanged(nameof(EditorWysiwygMode));
    }

    [RelayCommand]
    private void ToggleShortcuts() => ShowShortcuts = !ShowShortcuts;

    [RelayCommand]
    private void ToggleBudgetEditor() => ShowBudgetEditor = !ShowBudgetEditor;

    [RelayCommand]
    private void ToggleAiEditor() => ShowAiEditor = !ShowAiEditor;

    [RelayCommand]
    private void GoSync() => SelectCategory(DesktopSettingsCategory.Sync);

    [RelayCommand]
    private void SetAiPrivacy(string? level)
    {
        if (Ai is not null && int.TryParse(level, out var index))
        {
            Ai.PrivacyLevelIndex = Math.Clamp(index, 0, 2);
            OnPropertyChanged(nameof(AiPrivacyHint));
        }
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(NavGroups));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(VersionFooterText));
        base.OnLanguageChanged();
    }
}

/// <summary>
/// Closing exits by default. Windows users can opt into the tray.
/// </summary>
public static class DesktopWindowBehavior
{
    public static bool CloseToTray { get; set; }

    internal static async Task<bool> ReadCloseToTrayAsync(ISettingsService settings) =>
        OperatingSystem.IsWindows()
        && await settings.GetAsync(SettingKeys.DesktopCloseAction, "Exit") == "Tray";
}

/// <summary>
/// Windows start-at-login via the HKCU Run key, through reg.exe so
/// no extra package is needed. Other platforms report unsupported.
/// </summary>
public static class DesktopAutoStart
{
    private const string RunKey =
        @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Shiguang";

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(
                "reg.exe", $"query \"{RunKey}\" /v {ValueName}")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                return false;
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return process.ExitCode == 0 && output.Contains(ValueName);
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var exe = Environment.ProcessPath ?? string.Empty;
            var args = enabled
                ? $"add \"{RunKey}\" /v {ValueName} /t REG_SZ /d \"\\\"{exe}\\\"\" /f"
                : $"delete \"{RunKey}\" /v {ValueName} /f";
            using var process = Process.Start(new ProcessStartInfo("reg.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            process?.WaitForExit(3000);
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLog.WriteCrash("DesktopAutoStart.SetEnabled", ex);
        }
    }
}
