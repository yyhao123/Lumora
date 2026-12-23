using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.Core.About;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Updates;

namespace Shiguang.App.ViewModels;

/// <summary>Sections of the About page; <see cref="Home"/> is the identity + link list itself.</summary>
public enum AboutSection
{
    Home,
    Changelog,
    Faq,
    Privacy,
    Donate,
    Licenses,
    LicenseDetail
}

/// <summary>
/// The About page （关于时光）, structured after eDiary's about page per
/// the approved plan — identity block, three link groups, copyright
/// foot — in Shiguang's own dark + amber theme and with every row wired
/// to something real: the version is read at runtime through
/// <see cref="IAppVersionService"/> (never a written-down string), the
/// changelog / FAQ / privacy / license pages render embedded offline
/// content, feedback composes a real email, and the 官网 / 微博 rows open
/// the real addresses in <see cref="AboutLinks"/> in the browser.
/// </summary>
public sealed partial class AboutViewModel : LocalizedViewModelBase
{
    private readonly IAppVersionService _versionService;
    private readonly IExternalLinkService _linkService;
    private readonly ISecureClipboardService _clipboardService;
    private readonly ISettingsService? _settings;
    private readonly IExportFileService? _export;
    private readonly IUpdateCheckService? _updateCheck;
    private bool _updateCheckLoaded;
    private string _messageTitleKey = string.Empty;
    private string _messageTextKey = string.Empty;

    [ObservableProperty]
    private AboutSection _currentSection = AboutSection.Home;

    [ObservableProperty]
    private LicenseEntry? _selectedLicense;

    [ObservableProperty]
    private bool _isFeedbackOpen;

    [ObservableProperty]
    private bool _isMessageOpen;

    /// <summary>True when the message dialog is the no-mail-app fallback and must offer the mailbox with a copy button.</summary>
    [ObservableProperty]
    private bool _messageShowsEmailFallback;

    public AboutViewModel(
        IAppVersionService versionService,
        IExternalLinkService linkService,
        ISecureClipboardService clipboardService,
        IFuXLocalizer? localizer = null,
        ISettingsService? settings = null,
        IUpdateCheckService? updateCheck = null,
        IExportFileService? export = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _versionService = versionService;
        _linkService = linkService;
        _clipboardService = clipboardService;
        _settings = settings;
        _export = export;
        _updateCheck = updateCheck;
        FaqItems = new ObservableCollection<FaqItemViewModel>();
        _ = LoadUpdateCheckAsync();
        ReloadFaq();
    }

    /// <summary>Raised for brief user feedback, surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    public string AppName => AboutLinks.AppDisplayName;

    /// <summary>Runtime-read version, formatted for the identity block ("v1.0.0.0").</summary>
    public string VersionText => $"v{_versionService.DisplayVersion}";

    // ---- Daily update check (switch + quiet new-version row) ----
    // Lives on the About page next to the version it checks; the
    // mobile settings page is a one-screen approved layout and
    // gains no extra row. Off = zero requests, disclosed inline.

    [ObservableProperty]
    private bool _updateCheckEnabled = SettingKeys.DefaultUpdateCheckEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate))]
    [NotifyPropertyChangedFor(nameof(UpdateAvailableText))]
    private string _updateAvailableVersion = string.Empty;

    private string _updateDownloadUrl = string.Empty;

    public bool HasUpdate => UpdateAvailableVersion.Length > 0;

    public string UpdateAvailableText => HasUpdate
        ? Localizer.GetFormatString("About.UpdateCheck.Available", UpdateAvailableVersion)
        : string.Empty;

    partial void OnUpdateCheckEnabledChanged(bool value)
    {
        if (!_updateCheckLoaded || _settings is null)
        {
            return;
        }

        _ = _settings.SetAsync(SettingKeys.UpdateCheckEnabled, value);
        if (!value)
        {
            UpdateAvailableVersion = string.Empty;
            _updateDownloadUrl = string.Empty;
        }
    }

    private async Task LoadUpdateCheckAsync()
    {
        try
        {
            if (_settings is not null)
            {
                UpdateCheckEnabled = await _settings.GetAsync(
                    SettingKeys.UpdateCheckEnabled, SettingKeys.DefaultUpdateCheckEnabled);
            }

            _updateCheckLoaded = true;
            if (_updateCheck is not null && UpdateCheckEnabled)
            {
                var update = await _updateCheck.GetCachedUpdateAsync();
                if (update is not null)
                {
                    _updateDownloadUrl = update.DownloadUrl;
                    UpdateAvailableVersion = update.Version;
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLog.WriteCrash("AboutViewModel.LoadUpdateCheck", ex);
            _updateCheckLoaded = true;
        }
    }

    [ObservableProperty]
    private bool _isCheckingUpdate;

    [ObservableProperty]
    private string _updateCheckStatus = string.Empty;

    /// <summary>立即检查: forced check (still sends only platform + version; off = no request).</summary>
    [RelayCommand]
    private async Task CheckUpdateNowAsync()
    {
        if (_updateCheck is null || IsCheckingUpdate)
        {
            return;
        }

        IsCheckingUpdate = true;
        try
        {
            var update = await _updateCheck.CheckAsync(force: true);
            if (update is not null)
            {
                _updateDownloadUrl = update.DownloadUrl;
                UpdateAvailableVersion = update.Version;
                UpdateCheckStatus = UpdateAvailableText;
            }
            else
            {
                UpdateAvailableVersion = string.Empty;
                UpdateCheckStatus = Localizer.GetString(
                    UpdateCheckEnabled ? "About.UpdateCheck.UpToDate" : "About.UpdateCheck.Off");
            }
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private async Task OpenUpdateDownloadAsync()
    {
        if (_updateDownloadUrl.Length > 0)
        {
            await _linkService.OpenUrlAsync(_updateDownloadUrl);
        }
    }

    public string CopyrightText => AboutLinks.CopyrightLine;

    public string SupportEmail => AboutLinks.SupportEmail;

    /// <summary>The feedback dialog's body copy, as finalized in the plan (§3 item 5).</summary>
    public string FeedbackBodyText => Localizer.GetString("About.Feedback.Body");

    public IReadOnlyList<ChangelogRelease> Changelog => ChangelogDocument.LoadEmbedded();

    public ObservableCollection<FaqItemViewModel> FaqItems { get; }

    public IReadOnlyList<string> PrivacyParagraphs =>
        PrivacyContent.Keys.Select(key => Localizer.GetString(key)).ToArray();

    public IReadOnlyList<LicenseEntry> Licenses => LicenseCatalog.LoadEmbedded();

    public string LicenseMetaText => SelectedLicense is null
        ? string.Empty
        : Localizer.GetFormatString("About.License.Meta", SelectedLicense.Version, SelectedLicense.License);

    /// <summary>
    /// The catalog's only translated note is the SQLite public-domain line.
    /// Other notes, and the license bodies, stay in the language they were published in.
    /// </summary>
    public string? SelectedLicenseNote
    {
        get
        {
            var note = SelectedLicense?.Note;
            if (string.IsNullOrEmpty(note))
            {
                return null;
            }

            return note.Contains("public domain", StringComparison.Ordinal)
                ? Localizer.GetString("About.License.SqliteNote")
                : note;
        }
    }

    public string MessageTitle =>
        _messageTitleKey.Length == 0 ? string.Empty : Localizer.GetString(_messageTitleKey);

    public string MessageText =>
        _messageTextKey.Length == 0 ? string.Empty : Localizer.GetString(_messageTextKey);

    public bool IsHomeSection => CurrentSection == AboutSection.Home;

    public bool IsChangelogSection => CurrentSection == AboutSection.Changelog;

    public bool IsFaqSection => CurrentSection == AboutSection.Faq;

    public bool IsPrivacySection => CurrentSection == AboutSection.Privacy;

    public bool IsDonateSection => CurrentSection == AboutSection.Donate;

    public bool IsLicensesSection => CurrentSection == AboutSection.Licenses;

    public bool IsLicenseDetailSection => CurrentSection == AboutSection.LicenseDetail;

    /// <summary>Any inner page showing (the page header switches from 关于 to the section's own back row).</summary>
    public bool IsInnerSection => CurrentSection != AboutSection.Home;

    public string SectionTitle => CurrentSection switch
    {
        AboutSection.Changelog => Localizer.GetString("About.Changelog"),
        AboutSection.Faq => Localizer.GetString("About.Faq"),
        AboutSection.Privacy => Localizer.GetString("About.Privacy"),
        AboutSection.Donate => Localizer.GetString("About.Donate"),
        AboutSection.Licenses => Localizer.GetString("About.Licenses"),
        AboutSection.LicenseDetail => SelectedLicense?.Name ?? Localizer.GetString("About.License.Detail"),
        _ => Localizer.GetString("About.Section.Home"),
    };

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(UpdateAvailableText));
        ReloadFaq();
        base.OnLanguageChanged();
    }

    partial void OnCurrentSectionChanged(AboutSection value)
    {
        OnPropertyChanged(nameof(IsHomeSection));
        OnPropertyChanged(nameof(IsChangelogSection));
        OnPropertyChanged(nameof(IsFaqSection));
        OnPropertyChanged(nameof(IsPrivacySection));
        OnPropertyChanged(nameof(IsDonateSection));
        OnPropertyChanged(nameof(IsLicensesSection));
        OnPropertyChanged(nameof(IsLicenseDetailSection));
        OnPropertyChanged(nameof(IsInnerSection));
        OnPropertyChanged(nameof(SectionTitle));
    }

    partial void OnSelectedLicenseChanged(LicenseEntry? value)
    {
        OnPropertyChanged(nameof(SectionTitle));
        OnPropertyChanged(nameof(LicenseMetaText));
        OnPropertyChanged(nameof(SelectedLicenseNote));
    }

    // ---- Section navigation ----

    [RelayCommand]
    private void OpenChangelog() => CurrentSection = AboutSection.Changelog;

    [RelayCommand]
    private void OpenFaq() => CurrentSection = AboutSection.Faq;

    [RelayCommand]
    private void OpenPrivacy() => CurrentSection = AboutSection.Privacy;

    [RelayCommand]
    private void OpenDonate() => CurrentSection = AboutSection.Donate;

    [RelayCommand]
    private async Task OpenAfdianAsync()
    {
        await _linkService.OpenUrlAsync(AboutLinks.AfdianUrl);
    }

    /// <summary>
    /// Saves the bundled WeChat appreciation QR where the album can
    /// see it (Android: Pictures/Shiguang), so the user can scan it
    /// from WeChat's album picker; desktop writes the exports folder
    /// and the screen code itself is scannable by phone.
    /// </summary>
    [RelayCommand]
    private async Task SaveWechatQrAsync()
    {
        string? saved = null;
        try
        {
            if (_export is not null)
            {
                using var stream = Avalonia.Platform.AssetLoader.Open(
                    new Uri("avares://Shiguang.App/Assets/wechat-zanshang.jpg"));
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory);
                saved = await _export.SaveBinaryFileAsync(
                    "shiguang-wechat-zanshang.jpg", memory.ToArray(), "image/jpeg");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.CrashLog.WriteCrash("AboutViewModel.SaveWechatQr", ex);
        }

        ToastRequested?.Invoke(saved is null
            ? Localizer.GetString("About.Donate.SaveFailed")
            : Localizer.GetFormatString("About.Donate.Saved", saved));
    }

    [RelayCommand]
    private void OpenLicenses() => CurrentSection = AboutSection.Licenses;

    [RelayCommand]
    private void OpenLicense(LicenseEntry entry)
    {
        SelectedLicense = entry;
        CurrentSection = AboutSection.LicenseDetail;
    }

    [RelayCommand]
    private void Back()
    {
        CurrentSection = CurrentSection == AboutSection.LicenseDetail
            ? AboutSection.Licenses
            : AboutSection.Home;
    }

    // ---- External rows ----

    [RelayCommand]
    private async Task OpenWebsiteAsync()
    {
        if (AboutLinks.OfficialWebsiteUrl is { Length: > 0 } url)
        {
            await _linkService.OpenUrlAsync(url);
            return;
        }

        ShowMessage("About.Website", "About.Website.Soon");
    }

    [RelayCommand]
    private async Task OpenWeiboAsync()
    {
        await _linkService.OpenUrlAsync(AboutLinks.OfficialWeiboUrl);
    }

    // ---- Feedback ----

    [RelayCommand]
    private void OpenFeedback() => IsFeedbackOpen = true;

    [RelayCommand]
    private void CloseFeedback() => IsFeedbackOpen = false;

    [RelayCommand]
    private async Task SendFeedbackEmailAsync()
    {
        var composed = await _linkService.ComposeEmailAsync(
            AboutLinks.SupportEmail, Localizer.GetString("About.Feedback.Subject"));
        IsFeedbackOpen = false;
        if (!composed)
        {
            // No mail app on this device: never a dead tap — fall back to
            // showing the mailbox with a copy action (plan §3 item 5).
            MessageShowsEmailFallback = true;
            ShowMessage("About.Feedback", "About.Feedback.NoMail");
        }
    }

    [RelayCommand]
    private async Task CopySupportEmailAsync()
    {
        await _clipboardService.CopyTextAsync(AboutLinks.SupportEmail);
        ToastRequested?.Invoke(Localizer.GetString("About.Feedback.EmailCopied"));
    }

    // ---- Message dialog ----

    private void ShowMessage(string titleKey, string textKey)
    {
        _messageTitleKey = titleKey;
        _messageTextKey = textKey;
        OnPropertyChanged(nameof(MessageTitle));
        OnPropertyChanged(nameof(MessageText));
        IsMessageOpen = true;
    }

    [RelayCommand]
    private void CloseMessage()
    {
        IsMessageOpen = false;
        MessageShowsEmailFallback = false;
    }

    private void ReloadFaq()
    {
        var expanded = FaqItems.Select(item => item.IsExpanded).ToArray();
        FaqItems.Clear();
        var index = 0;
        foreach (var (questionKey, answerKey) in FaqContent.Keys)
        {
            var item = new FaqItemViewModel(Localizer.GetString(questionKey), Localizer.GetString(answerKey));
            if (index < expanded.Length && expanded[index])
            {
                item.IsExpanded = true;
            }

            FaqItems.Add(item);
            index++;
        }
    }
}

/// <summary>One expandable FAQ row.</summary>
public sealed partial class FaqItemViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _isExpanded;

    public FaqItemViewModel(string question, string answer)
    {
        Question = question;
        Answer = answer;
    }

    public string Question { get; }

    public string Answer { get; }

    public string Indicator => IsExpanded ? "⌄" : "›";

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(Indicator));
    }

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;
}
