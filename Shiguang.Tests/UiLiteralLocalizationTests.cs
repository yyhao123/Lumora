using System.Text.RegularExpressions;

namespace Shiguang.Tests;

/// <summary>
/// New hard-coded Chinese in UI and view-model code fails this test.
/// The allow-list is only the cases that are not translatable copy.
/// Each entry has a comment saying why it stays.
/// </summary>
public sealed class UiLiteralLocalizationTests
{
    private static readonly Regex Cjk = new(@"\p{IsCJKUnifiedIdeographs}", RegexOptions.Compiled);

    [Fact]
    public void UiAndViewModelSources_HaveNoUnlistedChineseLiterals()
    {
        var root = FindRepoRoot();
        var hits = FindChineseLiterals(root).ToList();
        var allowed = Allowed(root);
        var allowedKeys = allowed.Select(item => (item.Path, item.Literal)).ToHashSet();
        var unexpected = hits.Where(hit => !allowedKeys.Contains((hit.Path, hit.Literal))).ToList();
        var present = hits.Select(hit => (hit.Path, hit.Literal)).ToHashSet();
        var stale = allowed.Where(item => !present.Contains((item.Path, item.Literal))).ToList();

        Assert.True(
            unexpected.Count == 0,
            "Hard-coded Chinese in UI or view-model code:" + Environment.NewLine
            + string.Join(Environment.NewLine, unexpected.Select(hit => $"{hit.Path}:{hit.Line}: {hit.Literal}")));
        Assert.True(
            stale.Count == 0,
            "Allow-list entries that no longer appear:" + Environment.NewLine
            + string.Join(Environment.NewLine, stale.Select(item => item.Path + ": " + item.Literal)));
    }

    /// <summary>
    /// Justified exceptions. A new Chinese string literal is not added here
    /// unless it is a brand mark or some other non-sentence that must stay.
    /// </summary>
    private static (string Path, string Literal)[] Allowed(string root) =>
    [
        // Sidebar monogram. The character 时 is the brand mark beside the
        // translated app title, not a sentence.
        (Rel(root, "Shiguang.App/Views/MainView.axaml"), "时"),
    ];

    private static string Rel(string root, string relative) =>
        Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static IEnumerable<(string Path, int Line, string Literal)> FindChineseLiterals(string root)
    {
        string[] folders = ["Shiguang.App/ViewModels", "Shiguang.App/Views", "Shiguang.Android", "Shiguang.iOS"];
        foreach (var folder in folders)
        {
            var directory = Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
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

                if (file.EndsWith(".cs", StringComparison.Ordinal))
                {
                    foreach (var hit in ScanCSharp(file))
                    {
                        yield return hit;
                    }
                }
                else if (file.EndsWith(".axaml", StringComparison.Ordinal))
                {
                    foreach (var hit in ScanXaml(file))
                    {
                        yield return hit;
                    }
                }
            }
        }
    }

    private static IEnumerable<(string Path, int Line, string Literal)> ScanCSharp(string path)
    {
        var text = StripCSharpComments(File.ReadAllText(path));
        foreach (var (literal, index) in CSharpStringLiterals(text))
        {
            if (Cjk.IsMatch(literal))
            {
                yield return (path, LineNumber(text, index), literal);
            }
        }
    }

    private static IEnumerable<(string Path, int Line, string Literal)> ScanXaml(string path)
    {
        var text = Regex.Replace(File.ReadAllText(path), @"<!--.*?-->", "", RegexOptions.Singleline);
        foreach (Match match in Regex.Matches(text, @"[=]""([^""]*)"""))
        {
            var literal = match.Groups[1].Value;
            if (literal.Contains("{localize:", StringComparison.Ordinal) || !Cjk.IsMatch(literal))
            {
                continue;
            }

            yield return (path, LineNumber(text, match.Index), literal);
        }
    }

    private static string StripCSharpComments(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '"' || (text[i] == '@' && i + 1 < text.Length && text[i + 1] == '"')
                || (text[i] == '$' && i + 1 < text.Length && (text[i + 1] == '"' || text[i + 1] == '@')))
            {
                var (literal, next) = ReadString(text, i);
                builder.Append(literal);
                i = next;
                continue;
            }

            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
                {
                    if (text[i] == '\n')
                    {
                        builder.Append('\n');
                    }

                    i++;
                }

                i = Math.Min(text.Length, i + 2);
                continue;
            }

            builder.Append(text[i]);
            i++;
        }

        return builder.ToString();
    }

    private static IEnumerable<(string Literal, int Index)> CSharpStringLiterals(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (IsStringStart(text, i))
            {
                var start = i;
                var (raw, next) = ReadString(text, i);
                yield return (Unquote(raw), start);
                i = next;
                continue;
            }

            i++;
        }
    }

    private static bool IsStringStart(string text, int i)
    {
        if (text[i] == '"')
        {
            return true;
        }

        if (text[i] == '@' && i + 1 < text.Length && text[i + 1] == '"')
        {
            return true;
        }

        if (text[i] == '$' && i + 1 < text.Length && (text[i + 1] == '"' || (text[i + 1] == '@' && i + 2 < text.Length && text[i + 2] == '"')))
        {
            return true;
        }

        return false;
    }

    private static (string Raw, int Next) ReadString(string text, int i)
    {
        var start = i;
        if (text[i] == '@' && i + 1 < text.Length && text[i + 1] == '"')
        {
            i += 2;
            while (i < text.Length)
            {
                if (text[i] == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }

                    return (text[start..(i + 1)], i + 1);
                }

                i++;
            }

            return (text[start..], text.Length);
        }

        var interpolated = false;
        if (text[i] == '$')
        {
            interpolated = true;
            i++;
            if (text[i] == '@')
            {
                return ReadString(text, i); // verbatim interpolated: treat from @
            }
        }

        if (text[i] != '"')
        {
            return (text[start..Math.Min(text.Length, i + 1)], Math.Min(text.Length, i + 1));
        }

        i++;
        while (i < text.Length)
        {
            if (text[i] == '\\' && !interpolated)
            {
                i = Math.Min(text.Length, i + 2);
                continue;
            }

            if (interpolated && text[i] == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                i++;
                var depth = 1;
                while (i < text.Length && depth > 0)
                {
                    if (IsStringStart(text, i))
                    {
                        var (_, next) = ReadString(text, i);
                        i = next;
                        continue;
                    }

                    if (text[i] == '{')
                    {
                        depth++;
                    }
                    else if (text[i] == '}')
                    {
                        depth--;
                    }

                    i++;
                }

                continue;
            }

            if (text[i] == '"')
            {
                return (text[start..(i + 1)], i + 1);
            }

            i++;
        }

        return (text[start..], text.Length);
    }

    private static string Unquote(string raw)
    {
        var body = raw;
        if (body.StartsWith("$@\"", StringComparison.Ordinal) || body.StartsWith("@$\"", StringComparison.Ordinal))
        {
            body = body[3..];
        }
        else if (body.StartsWith("$\"", StringComparison.Ordinal) || body.StartsWith("@\"", StringComparison.Ordinal))
        {
            body = body[2..];
        }
        else if (body.StartsWith('"'))
        {
            body = body[1..];
        }

        if (body.EndsWith('"'))
        {
            body = body[..^1];
        }

        return body;
    }

    private static int LineNumber(string text, int index) =>
        text[..Math.Min(index, text.Length)].Count(character => character == '\n') + 1;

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
}
