using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.About;
using Shiguang.Core.Platform;

namespace Shiguang.App.ViewModels;

/// <summary>Sections of the About page; <see cref="Home"/> is the identity + link list itself.</summary>
public enum AboutSection
{
    Home,
    Changelog,
    Faq,
    Privacy,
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
/// content, feedback composes a real email, and the 官网 / 微博 rows are
/// the user's ruled placeholders — honest "coming soon" taps until the
/// addresses land in <see cref="AboutLinks"/>.
/// </summary>
public sealed partial class AboutViewModel : ViewModelBase
{
    private readonly IAppVersionService _versionService;
    private readonly IExternalLinkService _linkService;
    private readonly ISecureClipboardService _clipboardService;

    [ObservableProperty]
    private AboutSection _currentSection = AboutSection.Home;

    [ObservableProperty]
    private LicenseEntry? _selectedLicense;

    [ObservableProperty]
    private bool _isFeedbackOpen;

    [ObservableProperty]
    private bool _isMessageOpen;

    [ObservableProperty]
    private string _messageTitle = string.Empty;

    [ObservableProperty]
    private string _messageText = string.Empty;

    /// <summary>True when the message dialog is the no-mail-app fallback and must offer the mailbox with a copy button.</summary>
    [ObservableProperty]
    private bool _messageShowsEmailFallback;

    public AboutViewModel(
        IAppVersionService versionService,
        IExternalLinkService linkService,
        ISecureClipboardService clipboardService)
    {
        _versionService = versionService;
        _linkService = linkService;
        _clipboardService = clipboardService;
        FaqItems = new ObservableCollection<FaqItemViewModel>(
            FaqContent.Entries.Select(entry => new FaqItemViewModel(entry)));
    }

    /// <summary>Raised for brief user feedback, surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    public string AppName => AboutLinks.AppDisplayName;

    /// <summary>Runtime-read version, formatted for the identity block ("v1.0.0").</summary>
    public string VersionText => $"v{_versionService.DisplayVersion}";

    public string CopyrightText => AboutLinks.CopyrightLine;

    public string SupportEmail => AboutLinks.SupportEmail;

    /// <summary>The feedback dialog's body copy, as finalized in the plan (§3 item 5).</summary>
    public string FeedbackBodyText =>
        "使用时光时遇到任何问题或疑问，或者有想对我们说的建议，都欢迎发邮件到我们的客服邮箱。我们会认真阅读，并尽快回复你。感谢你的支持！";

    public IReadOnlyList<ChangelogRelease> Changelog => ChangelogDocument.LoadEmbedded();

    public ObservableCollection<FaqItemViewModel> FaqItems { get; }

    public IReadOnlyList<string> PrivacyParagraphs => PrivacyContent.Paragraphs;

    public IReadOnlyList<LicenseEntry> Licenses => LicenseCatalog.LoadEmbedded();

    public bool IsHomeSection => CurrentSection == AboutSection.Home;

    public bool IsChangelogSection => CurrentSection == AboutSection.Changelog;

    public bool IsFaqSection => CurrentSection == AboutSection.Faq;

    public bool IsPrivacySection => CurrentSection == AboutSection.Privacy;

    public bool IsLicensesSection => CurrentSection == AboutSection.Licenses;

    public bool IsLicenseDetailSection => CurrentSection == AboutSection.LicenseDetail;

    /// <summary>Any inner page showing (the page header switches from 关于 to the section's own back row).</summary>
    public bool IsInnerSection => CurrentSection != AboutSection.Home;

    public string SectionTitle => CurrentSection switch
    {
        AboutSection.Changelog => "更新日志",
        AboutSection.Faq => "常见问题",
        AboutSection.Privacy => "隐私说明",
        AboutSection.Licenses => "开源许可与致谢",
        AboutSection.LicenseDetail => SelectedLicense?.Name ?? "许可详情",
        _ => "关于"
    };

    partial void OnCurrentSectionChanged(AboutSection value)
    {
        OnPropertyChanged(nameof(IsHomeSection));
        OnPropertyChanged(nameof(IsChangelogSection));
        OnPropertyChanged(nameof(IsFaqSection));
        OnPropertyChanged(nameof(IsPrivacySection));
        OnPropertyChanged(nameof(IsLicensesSection));
        OnPropertyChanged(nameof(IsLicenseDetailSection));
        OnPropertyChanged(nameof(IsInnerSection));
        OnPropertyChanged(nameof(SectionTitle));
    }

    partial void OnSelectedLicenseChanged(LicenseEntry? value)
    {
        OnPropertyChanged(nameof(SectionTitle));
    }

    // ---- Section navigation ----

    [RelayCommand]
    private void OpenChangelog() => CurrentSection = AboutSection.Changelog;

    [RelayCommand]
    private void OpenFaq() => CurrentSection = AboutSection.Faq;

    [RelayCommand]
    private void OpenPrivacy() => CurrentSection = AboutSection.Privacy;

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

        ShowMessage("软件官网", "官网即将上线，敬请期待");
    }

    [RelayCommand]
    private async Task OpenWeiboAsync()
    {
        if (AboutLinks.OfficialWeiboUrl is { Length: > 0 } url)
        {
            await _linkService.OpenUrlAsync(url);
            return;
        }

        ShowMessage("软件微博", "官方微博即将上线，敬请期待");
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
            AboutLinks.SupportEmail, AboutLinks.FeedbackEmailSubject);
        IsFeedbackOpen = false;
        if (!composed)
        {
            // No mail app on this device: never a dead tap — fall back to
            // showing the mailbox with a copy action (plan §3 item 5).
            MessageShowsEmailFallback = true;
            ShowMessage("问题反馈", "没有找到可用的邮件应用。你也可以手动发邮件到我们的客服邮箱：");
        }
    }

    [RelayCommand]
    private async Task CopySupportEmailAsync()
    {
        await _clipboardService.CopyTextAsync(AboutLinks.SupportEmail);
        ToastRequested?.Invoke("邮箱已复制");
    }

    // ---- Message dialog ----

    private void ShowMessage(string title, string text)
    {
        MessageTitle = title;
        MessageText = text;
        IsMessageOpen = true;
    }

    [RelayCommand]
    private void CloseMessage()
    {
        IsMessageOpen = false;
        MessageShowsEmailFallback = false;
    }
}

/// <summary>One expandable FAQ row.</summary>
public sealed partial class FaqItemViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _isExpanded;

    public FaqItemViewModel(FaqEntry entry)
    {
        Question = entry.Question;
        Answer = entry.Answer;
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
