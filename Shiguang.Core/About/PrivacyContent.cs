namespace Shiguang.Core.About;

/// <summary>
/// The privacy statement shown on the About page. The paragraphs live in
/// AppTranslations (Chinese and English) and follow the current language.
/// Only statements the current build can keep: local-first storage, no
/// account system, no usage statistics, the vault's real cryptography.
/// When WebDAV sync ships, this text must be revised in the same release.
/// </summary>
public static class PrivacyContent
{
    public static IReadOnlyList<string> Keys { get; } =
    [
        "About.Privacy.Local",
        "About.Privacy.NoAccount",
        "About.Privacy.Vault",
        "About.Privacy.Ssh",
        "About.Privacy.Sync",
    ];
}
