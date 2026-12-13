using Shiguang.App.ViewModels;
using Shiguang.Core.About;
using Shiguang.Core.Platform;
using Shiguang.Infrastructure.Platform;

namespace Shiguang.Tests;

/// <summary>
/// About page tests (plan §2/§3): the version must come from the injected
/// platform service (never a written-down string), the 官网 / 微博
/// placeholder rows must show the honest "coming soon" message without
/// touching the link service, the feedback flow must compose a real
/// email and degrade to the copyable-mailbox fallback when no mail app
/// exists, and the embedded offline content (changelog / FAQ / licenses)
/// must actually be in the build with the real data.
/// </summary>
public sealed class AboutViewModelTests
{
    private sealed class FakeAppVersionService : IAppVersionService
    {
        public string DisplayVersion => "1.2.3";
    }

    private sealed class FakeExternalLinkService : IExternalLinkService
    {
        public List<string> OpenedUrls { get; } = [];

        public List<(string To, string Subject)> ComposedEmails { get; } = [];

        public bool EmailResult { get; set; } = true;

        public Task<bool> OpenUrlAsync(string url, CancellationToken cancellationToken = default)
        {
            OpenedUrls.Add(url);
            return Task.FromResult(true);
        }

        public Task<bool> ComposeEmailAsync(string to, string subject, CancellationToken cancellationToken = default)
        {
            ComposedEmails.Add((to, subject));
            return Task.FromResult(EmailResult);
        }
    }

    private sealed class FakeClipboardService : ISecureClipboardService
    {
        public List<string> CopiedTexts { get; } = [];

        public Task CopySensitiveTextAsync(string text, CancellationToken cancellationToken = default)
        {
            CopiedTexts.Add(text);
            return Task.CompletedTask;
        }

        public Task CopyTextAsync(string text, CancellationToken cancellationToken = default)
        {
            CopiedTexts.Add(text);
            return Task.CompletedTask;
        }
    }

    private static (AboutViewModel ViewModel, FakeExternalLinkService Links, FakeClipboardService Clipboard) Create()
    {
        var links = new FakeExternalLinkService();
        var clipboard = new FakeClipboardService();
        var viewModel = new AboutViewModel(new FakeAppVersionService(), links, clipboard);
        return (viewModel, links, clipboard);
    }

    [Fact]
    public void VersionText_ComesFromTheVersionService()
    {
        var (viewModel, _, _) = Create();

        Assert.Equal("v1.2.3", viewModel.VersionText);
    }

    [Fact]
    public async Task OpenWebsite_WhilePlaceholder_ShowsComingSoonAndNeverOpensLink()
    {
        var (viewModel, links, _) = Create();

        await viewModel.OpenWebsiteCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsMessageOpen);
        Assert.Equal("软件官网", viewModel.MessageTitle);
        Assert.Equal("官网即将上线，敬请期待", viewModel.MessageText);
        Assert.Empty(links.OpenedUrls);
    }

    [Fact]
    public async Task OpenWeibo_WhilePlaceholder_ShowsComingSoonAndNeverOpensLink()
    {
        var (viewModel, links, _) = Create();

        await viewModel.OpenWeiboCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsMessageOpen);
        Assert.Equal("官方微博即将上线，敬请期待", viewModel.MessageText);
        Assert.Empty(links.OpenedUrls);
    }

    [Fact]
    public async Task SendFeedbackEmail_WhenMailAppAvailable_ComposesPrefilledEmail()
    {
        var (viewModel, links, _) = Create();
        viewModel.OpenFeedbackCommand.Execute(null);
        Assert.True(viewModel.IsFeedbackOpen);

        await viewModel.SendFeedbackEmailCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsFeedbackOpen);
        Assert.False(viewModel.IsMessageOpen);
        var (to, subject) = Assert.Single(links.ComposedEmails);
        Assert.Equal("2582182034@qq.com", to);
        Assert.Equal("时光 Shiguang 问题反馈", subject);
    }

    [Fact]
    public async Task SendFeedbackEmail_WithoutMailApp_FallsBackToCopyableMailbox()
    {
        var (viewModel, links, clipboard) = Create();
        links.EmailResult = false;
        string? toast = null;
        viewModel.ToastRequested += message => toast = message;

        viewModel.OpenFeedbackCommand.Execute(null);
        await viewModel.SendFeedbackEmailCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsFeedbackOpen);
        Assert.True(viewModel.IsMessageOpen);
        Assert.True(viewModel.MessageShowsEmailFallback);

        await viewModel.CopySupportEmailCommand.ExecuteAsync(null);
        Assert.Equal(["2582182034@qq.com"], clipboard.CopiedTexts);
        Assert.Equal("邮箱已复制", toast);
    }

    [Fact]
    public void SectionNavigation_WalksHomeChangelogLicensesAndDetail()
    {
        var (viewModel, _, _) = Create();
        Assert.True(viewModel.IsHomeSection);

        viewModel.OpenChangelogCommand.Execute(null);
        Assert.True(viewModel.IsChangelogSection);
        viewModel.BackCommand.Execute(null);
        Assert.True(viewModel.IsHomeSection);

        viewModel.OpenLicensesCommand.Execute(null);
        Assert.True(viewModel.IsLicensesSection);
        var entry = viewModel.Licenses[0];
        viewModel.OpenLicenseCommand.Execute(entry);
        Assert.True(viewModel.IsLicenseDetailSection);
        Assert.Same(entry, viewModel.SelectedLicense);
        viewModel.BackCommand.Execute(null);
        Assert.True(viewModel.IsLicensesSection);
    }

    [Fact]
    public void FaqItem_Toggle_ExpandsAndCollapses()
    {
        var (viewModel, _, _) = Create();
        var item = viewModel.FaqItems[0];

        Assert.False(item.IsExpanded);
        Assert.Equal("›", item.Indicator);
        item.ToggleCommand.Execute(null);
        Assert.True(item.IsExpanded);
        Assert.Equal("⌄", item.Indicator);
        item.ToggleCommand.Execute(null);
        Assert.False(item.IsExpanded);
    }

    [Fact]
    public void Content_IsEmbeddedAndComplete()
    {
        var (viewModel, _, _) = Create();

        Assert.Equal(8, viewModel.FaqItems.Count);
        Assert.Equal(5, viewModel.PrivacyParagraphs.Count);
        Assert.True(viewModel.Changelog.Count >= 5);
        Assert.Contains("SSH", viewModel.Changelog[0].Title);
        Assert.All(viewModel.Changelog, release => Assert.NotEmpty(release.Items));
        Assert.True(viewModel.Licenses.Count >= 9);
        Assert.All(viewModel.Licenses, entry =>
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.FullText));
            Assert.False(string.IsNullOrWhiteSpace(entry.License));
        });
    }
}

public sealed class AboutContentTests
{
    [Fact]
    public void ChangelogParser_SplitsSectionsAndBullets_IgnoringPreamble()
    {
        const string markdown = """
            # 更新日志

            这段说明不会进入应用。

            ## 功能甲 · 2026-12-06

            - 新增了甲
            - 修复了乙

            ## 功能丙

            - 新增了丙
            """;

        var releases = ChangelogDocument.Parse(markdown);

        Assert.Equal(2, releases.Count);
        Assert.Equal("功能甲", releases[0].Title);
        Assert.Equal("2026-12-06", releases[0].Date);
        Assert.Equal(["新增了甲", "修复了乙"], releases[0].Items);
        Assert.Equal("功能丙", releases[1].Title);
        Assert.Equal(string.Empty, releases[1].Date);
    }

    [Fact]
    public void EmbeddedChangelog_CoversTheShippedMilestones()
    {
        var releases = ChangelogDocument.LoadEmbedded();

        Assert.True(releases.Count >= 5);
        var allText = string.Join("\n", releases.Select(release => release.Title));
        Assert.Contains("SSH", allText);
        Assert.Contains("保险库", allText);
    }

    [Fact]
    public void LicenseCatalog_MatchesTheRealDependencyVersions()
    {
        var entries = LicenseCatalog.LoadEmbedded();
        LicenseEntry ByName(string name) => entries.Single(entry => entry.Name == name);

        // Versions as pinned in Directory.Packages.props — if a bump
        // lands without regenerating licenses.json, this fails on purpose.
        Assert.Equal("12.2.1", ByName("Avalonia").Version);
        Assert.Equal("MIT", ByName("Avalonia").License);
        Assert.Equal("8.4.2", ByName("CommunityToolkit.Mvvm").Version);
        Assert.Equal("10.0.15", ByName("Microsoft.Data.Sqlite").Version);
        Assert.Equal("2.1.11", ByName("SQLitePCLRaw").Version);
        Assert.Equal("Apache-2.0", ByName("SQLitePCLRaw").License);
        Assert.Contains("END OF TERMS AND CONDITIONS", ByName("SQLitePCLRaw").FullText);
        Assert.Equal("2.2.0", ByName("TopSecret.Cryptography.Argon2").Version);
        Assert.Equal("2026.0.1", ByName("SSH.NET").Version);
        Assert.Equal("0.4.7", ByName("Terminal.Avalonia").Version);
        Assert.Equal("10.0.0", ByName("System.Security.Cryptography.ProtectedData").Version);
        Assert.Equal("MIT", ByName("System.Security.Cryptography.ProtectedData").License);
        Assert.All(entries, entry => Assert.True(entry.FullText.Length > 500));
    }

    [Fact]
    public void AboutLinks_CarryTheRuledConstants()
    {
        Assert.Equal("2582182034@qq.com", AboutLinks.SupportEmail);
        Assert.Equal("时光 Shiguang 问题反馈", AboutLinks.FeedbackEmailSubject);
        Assert.Equal("© 2026 Shiguang", AboutLinks.CopyrightLine);
        Assert.Null(AboutLinks.OfficialWebsiteUrl);
        Assert.Null(AboutLinks.OfficialWeiboUrl);
    }

    [Fact]
    public void AssemblyVersionService_ReadsTheSingleSourceVersion()
    {
        // The app assembly's informational version is stamped from the
        // <Version> in Directory.Build.props — the About page's desktop
        // source. If someone reintroduces a per-project version, this
        // stops matching and the drift is caught here.
        var service = new AssemblyAppVersionService(typeof(AboutViewModel).Assembly);

        Assert.Equal("1.0.0", service.DisplayVersion);
    }
}
