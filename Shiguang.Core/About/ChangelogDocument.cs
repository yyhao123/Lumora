using System.Reflection;

namespace Shiguang.Core.About;

/// <summary>One release section of the changelog: a heading plus its user-facing bullets.</summary>
public sealed record ChangelogRelease(string Title, string Date, IReadOnlyList<string> Items);

/// <summary>
/// Parser + embedded loader for the in-app 更新日志. The master copy is
/// the repo-root CHANGELOG.md (plan §3 item 3), embedded into this
/// assembly at build time (see Shiguang.Core.csproj) so the page renders
/// fully offline. Format contract, deliberately minimal: a section
/// starts at a "## " heading of the form "## 标题 · yyyy-MM-dd", its
/// entries are "- " lines; anything else (the file's own preamble,
/// blank lines) is ignored so the master file can keep human-facing
/// notes at the top without leaking into the app.
/// </summary>
public static class ChangelogDocument
{
    /// <summary>Logical name of the embedded CHANGELOG resource.</summary>
    public const string ResourceName = "Shiguang.Core.About.CHANGELOG.md";

    public static IReadOnlyList<ChangelogRelease> LoadEmbedded()
    {
        var assembly = typeof(ChangelogDocument).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded changelog resource '{ResourceName}' is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static IReadOnlyList<ChangelogRelease> Parse(string markdown)
    {
        var releases = new List<ChangelogRelease>();
        string? title = null;
        var date = string.Empty;
        var items = new List<string>();

        void Flush()
        {
            if (title is not null)
            {
                releases.Add(new ChangelogRelease(title, date, items.ToList()));
            }

            items = [];
        }

        foreach (var rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                var heading = line[3..].Trim();
                var separator = heading.LastIndexOf('·');
                if (separator > 0)
                {
                    title = heading[..separator].Trim();
                    date = heading[(separator + 1)..].Trim();
                }
                else
                {
                    title = heading;
                    date = string.Empty;
                }
            }
            else if (title is not null && line.StartsWith("- ", StringComparison.Ordinal))
            {
                var item = line[2..].Trim();
                if (item.Length > 0)
                {
                    items.Add(item);
                }
            }
        }

        Flush();
        return releases;
    }
}
