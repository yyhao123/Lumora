namespace Shiguang.Core.About;

/// <summary>
/// The About page's single-point constants (plan §3): everything a future
/// edit needs to touch — the official-site / Weibo addresses once they
/// exist, the support mailbox, the copyright line — lives here and
/// nowhere else, so filling one in later is a one-line change.
/// </summary>
public static class AboutLinks
{
    /// <summary>App name as shown on the About page identity block.</summary>
    public const string AppDisplayName = "时光 Shiguang";

    /// <summary>
    /// Official website URL. The user ruled （用户修订 2026-12-06) that the
    /// row ships ahead of the site itself: while this is null the row is
    /// an honest placeholder whose tap only says the site is coming, and
    /// filling the address in here is the ONLY change needed to make it a
    /// real link. (A property, not a const, so the placeholder check in
    /// the view-model is real runtime logic — a null const would be
    /// folded away by the compiler and warn as a never-matching pattern.)
    /// </summary>
    public static string? OfficialWebsiteUrl => null;

    /// <summary>Official Weibo URL; same placeholder rule as <see cref="OfficialWebsiteUrl"/>.</summary>
    public static string? OfficialWeiboUrl => null;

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
