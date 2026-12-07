using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FuX.Core.Aot.Localization;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.ViewModels;

namespace Shiguang.Tests;

/// <summary>
/// Language switches mutate <see cref="LocalizationService.Instance"/> and
/// the process culture. This collection does not run beside other tests.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LocalizationCollection
{
    public const string Name = "Localization";
}

[Collection(LocalizationCollection.Name)]
public sealed class LocalizationTests : IDisposable
{
    private static readonly Regex LocMarkup = new(
        @"\{localize:Loc\s+([A-Za-z][A-Za-z0-9]*(?:\.[A-Za-z][A-Za-z0-9]*)+)\s*\}",
        RegexOptions.CultureInvariant);

    private static readonly Regex GetStringCall = new(
        @"GetString\(\s*""([^""]+)""",
        RegexOptions.CultureInvariant);

    private static readonly Regex GetFormatStringCall = new(
        @"GetFormatString\(\s*""([^""]+)""",
        RegexOptions.CultureInvariant);

    private static readonly Regex GetLanguageValueCall = new(
        @"""([^""]+)""\s*\.GetLanguageValue\(",
        RegexOptions.CultureInvariant);

    private static readonly Regex DottedKey = new(
        @"^[A-Z][A-Za-z0-9]*(?:\.[A-Z][A-Za-z0-9]*)+$",
        RegexOptions.CultureInvariant);

    private static readonly Regex BlobEntry = new(
        @"^([0-9a-f]{40}) +(\S+)$",
        RegexOptions.CultureInvariant);

    public LocalizationTests()
    {
        LocalizationTestHost.ReleaseUiObservers();
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    public void Dispose()
    {
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    [Fact]
    public void ResourceFiles_HaveTheSameKeysInZhAndEn()
    {
        var directory = Path.Combine(FindRepoRoot(), "Shiguang.App", "Localization", "Resources");
        var neutralPath = Path.Combine(directory, "AppTranslations.resx");
        var zhPath = Path.Combine(directory, "AppTranslations.zh-CN.resx");
        var enPath = Path.Combine(directory, "AppTranslations.en-US.resx");

        Assert.Equal(File.ReadAllBytes(neutralPath), File.ReadAllBytes(zhPath));

        var neutral = ReadResx(neutralPath);
        var zh = ReadResx(zhPath);
        var en = ReadResx(enPath);

        Assert.NotEmpty(neutral);
        Assert.Equal(neutral.Keys.OrderBy(key => key, StringComparer.Ordinal), zh.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Equal(neutral.Keys.OrderBy(key => key, StringComparer.Ordinal), en.Keys.OrderBy(key => key, StringComparer.Ordinal));

        foreach (var (key, value) in neutral)
        {
            Assert.Matches(DottedKey, key);
            Assert.False(string.IsNullOrWhiteSpace(value));
            Assert.False(string.IsNullOrWhiteSpace(zh[key]));
            Assert.False(string.IsNullOrWhiteSpace(en[key]));
            Assert.Equal(value, zh[key]);
        }
    }

    [Fact]
    public void UsedKeys_ExistInBothResourceFiles()
    {
        var directory = Path.Combine(FindRepoRoot(), "Shiguang.App", "Localization", "Resources");
        var zh = ReadResx(Path.Combine(directory, "AppTranslations.zh-CN.resx"));
        var en = ReadResx(Path.Combine(directory, "AppTranslations.en-US.resx"));
        var used = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var file in SourceFiles())
        {
            var text = File.ReadAllText(file);
            Collect(used, LocMarkup, text);
            Collect(used, GetStringCall, text);
            Collect(used, GetFormatStringCall, text);
            Collect(used, GetLanguageValueCall, text);
        }

        Assert.Contains("Settings.Language", used);
        Assert.Contains("Settings.Language.Hint", used);

        var missing = used.Where(key => !zh.ContainsKey(key) || !en.ContainsKey(key)).ToArray();
        Assert.True(missing.Length == 0, "Missing localization keys: " + string.Join(", ", missing));
    }

    [Fact]
    public void CopiedLocalizationSources_MatchRecordedFuxGen2Blobs()
    {
        var root = FindRepoRoot();
        var note = File.ReadAllLines(Path.Combine(root, "tools", "fux-localization-sync.txt"));
        var commit = note.Single(line => line.StartsWith("commit ", StringComparison.Ordinal))["commit ".Length..];
        Assert.Equal("6e06c68ff0015d806c94f8b11bb7a39da1134d7c", commit);

        var files = note
            .Select(line => BlobEntry.Match(line))
            .Where(match => match.Success)
            .Select(match => (Sha: match.Groups[1].Value, RelativePath: match.Groups[2].Value))
            .ToArray();
        Assert.Equal(8, files.Length);

        foreach (var (sha, relativePath) in files)
        {
            var path = Path.Combine(root, "Shiguang.Localization", relativePath.Replace('/', Path.DirectorySeparatorChar));
            var actual = GitBlobSha1(File.ReadAllBytes(path));
            Assert.Equal(sha, actual);
        }
    }

    [Fact]
    public void SetLanguage_SwitchesStrings_AndPersistsLanguageJson()
    {
        var directory = Directory.CreateTempSubdirectory("shiguang-language-");
        var preferencePath = Path.Combine(directory.FullName, "language.json");
        try
        {
            Register(preferencePath);
            var localizer = LocalizationService.Instance;

            Assert.Equal(LanguageType.zh, localizer.CurrentLanguage);
            Assert.Equal("zh-CN", localizer.CurrentCulture.Name);
            Assert.Equal("语言", localizer.GetString("Settings.Language"));
            Assert.Equal("切换后立即生效", localizer.GetString("Settings.Language.Hint"));
            Assert.Equal("zh", ReadLanguage(preferencePath));

            Assert.True(localizer.SetLanguage(LanguageType.en));
            Assert.Equal(LanguageType.en, localizer.CurrentLanguage);
            Assert.Equal("en-US", localizer.CurrentCulture.Name);
            Assert.Equal("Language", localizer.GetString("Settings.Language"));
            Assert.Equal("Applies immediately", localizer.GetString("Settings.Language.Hint"));
            Assert.Equal("en", ReadLanguage(preferencePath));

            var missing = "No.Such" + ".Key";
            Assert.Equal(missing, localizer.GetString(missing));

            Register(preferencePath);
            Assert.Equal(LanguageType.en, LocalizationService.Instance.CurrentLanguage);
            Assert.Equal("Language", LocalizationService.Instance.GetString("Settings.Language"));
        }
        finally
        {
            LocalizationService.Instance.SetLanguage(LanguageType.zh);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SettingsViewModel_LanguageChange_AppliesImmediatelyWithoutSavingSettings()
    {
        var settings = new FakeSettingsService();
        var savedKeys = new List<string>();
        settings.SettingsChanged += (_, key) => savedKeys.Add(key);
        var viewModel = new SettingsViewModel(settings, LocalizationService.Instance);
        try
        {
            Assert.Equal(
                [LanguageType.zh, LanguageType.en],
                viewModel.LanguageOptions.Select(option => option.Language));
            Assert.Equal("中文", viewModel.LanguageOptions[0].DisplayName);
            Assert.Equal("English", viewModel.LanguageOptions[1].DisplayName);
            Assert.Equal(LanguageType.zh, viewModel.SelectedLanguageOption.Language);

            viewModel.SelectedLanguageOption = viewModel.LanguageOptions[1];

            Assert.Equal(LanguageType.en, LocalizationService.Instance.CurrentLanguage);
            Assert.Equal("Language", LocalizationService.Instance.GetString("Settings.Language"));
            Assert.Equal(LanguageType.en, viewModel.SelectedLanguageOption.Language);
            Assert.Empty(savedKeys);
        }
        finally
        {
            viewModel.Dispose();
            LocalizationService.Instance.SetLanguage(LanguageType.zh);
        }
    }

    private static void Register(string preferencePath)
    {
        var services = new ServiceCollection();
        services.AddFuXLocalization<global::Shiguang.App.App>(options =>
        {
            options.Source = "Shiguang.App.Localization.Resources";
            options.Dictionary = "AppTranslations";
            options.DefaultLanguage = LanguageType.zh;
            options.NeutralCultureName = "zh-CN";
            options.PreferencePath = preferencePath;
        });
    }

    private static string ReadLanguage(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("LanguageType").GetString()
            ?? throw new InvalidOperationException("LanguageType was null.");
    }

    private static Dictionary<string, string> ReadResx(string path)
    {
        var document = XDocument.Load(path);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in document.Descendants().Where(element => element.Name.LocalName == "data"))
        {
            var name = data.Attribute("name")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(name));
            var value = data.Elements().Single(element => element.Name.LocalName == "value").Value;
            Assert.False(values.ContainsKey(name));
            values.Add(name, value);
        }

        return values;
    }

    private static void Collect(ISet<string> keys, Regex pattern, string text)
    {
        foreach (Match match in pattern.Matches(text))
        {
            keys.Add(match.Groups[1].Value);
        }
    }

    private static IEnumerable<string> SourceFiles()
    {
        var root = FindRepoRoot();
        string[] projects =
        [
            "Shiguang.App",
            "Shiguang.Core",
            "Shiguang.Infrastructure",
            "Shiguang.Desktop",
            "Shiguang.Android",
            "Shiguang.iOS",
            "Shiguang.Tests",
            "Shiguang.Localization",
        ];
        foreach (var project in projects)
        {
            var directory = Path.Combine(root, project);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                if (file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".axaml", StringComparison.Ordinal))
                {
                    yield return file;
                }
            }
        }
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
    }

    private static string GitBlobSha1(byte[] content)
    {
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        var hash = SHA1.HashData([.. header, .. content]);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
