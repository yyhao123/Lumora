namespace Shiguang.Core.About;

/// <summary>One question/answer pair of the About page's FAQ.</summary>
public sealed record FaqEntry(string Question, string Answer);

/// <summary>
/// The FAQ shipped with the About page. The Chinese and English wording
/// lives in AppTranslations and is chosen from the current language.
/// These keys stay in the order the page shows them. The answers state
/// the current truth, including where a capability does not exist yet
/// (vault reset, WebDAV sync).
/// </summary>
public static class FaqContent
{
    public static IReadOnlyList<(string QuestionKey, string AnswerKey)> Keys { get; } =
    [
        ("About.Faq.MasterPassword.Question", "About.Faq.MasterPassword.Answer"),
        ("About.Faq.HostFingerprint.Question", "About.Faq.HostFingerprint.Answer"),
        ("About.Faq.FingerprintChanged.Question", "About.Faq.FingerprintChanged.Answer"),
        ("About.Faq.Storage.Question", "About.Faq.Storage.Answer"),
        ("About.Faq.Migration.Question", "About.Faq.Migration.Answer"),
        ("About.Faq.Restore.Question", "About.Faq.Restore.Answer"),
        ("About.Faq.SshSecrets.Question", "About.Faq.SshSecrets.Answer"),
        ("About.Faq.AuthRejected.Question", "About.Faq.AuthRejected.Answer"),
        ("About.Faq.UpdateCheck.Question", "About.Faq.UpdateCheck.Answer"),
    ];
}
