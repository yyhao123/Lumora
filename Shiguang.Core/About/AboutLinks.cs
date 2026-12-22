namespace Shiguang.Core.About;

/// <summary>
/// The About page's single-point constants (plan §3): everything a future
/// edit needs to touch — the official-site / Weibo addresses, the support
/// mailbox, the copyright line — lives here and nowhere else, so updating
/// one later is a one-line change.
/// </summary>
public static class AboutLinks
{
    /// <summary>App name as shown on the About page identity block.</summary>
    public const string AppDisplayName = "时光 Shiguang";

    /// <summary>
    /// Official website URL. The user ruled （用户修订 2026-12-06) that the
    /// row ships ahead of the site itself; the site was approved
    /// 2026-12-14 and lives at the subdomain below first (independent
    /// domain later — update this one line then). The site went live
    /// 2026-12-16, so the row now points at a real address. (A property, not a const, so the placeholder
    /// check in the view-model stays real runtime logic.)
    /// </summary>
    public static string? OfficialWebsiteUrl => "https://shiguang.20250128.top";

    /// <summary>
    /// Official Weibo URL. The account 「时光Shiguang-软件」 (verified, 蓝V)
    /// opened 2026-12-18, replacing the former "coming soon" placeholder.
    /// </summary>
    public static string OfficialWeiboUrl => "https://weibo.com/u/7341924127";

    /// <summary>Afdian page (secondary donation channel; pure support, unlocks nothing).</summary>
    public static string AfdianUrl => "https://ifdian.net/a/shiguangapp";

    /// <summary>Support mailbox for the feedback dialog (provided by the user 2026-12-06).</summary>
    public const string SupportEmail = "2582182034@qq.com";

    /// <summary>Pre-filled subject of the feedback email.</summary>
    public const string FeedbackEmailSubject = "时光 Shiguang 问题反馈";

    /// <summary>
    /// Copyright line at the foot of the About page. The attribution form
    /// was still awaiting the user's ruling when this shipped; the
    /// director's recommendation (D-关于1 option A — year + app name, no
    /// invented studio) is the default until the user rules otherwise.
    /// </summary>
    public const string CopyrightLine = "© 2026 Shiguang";
}
