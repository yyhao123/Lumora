using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;
using Shiguang.Core.Text;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed partial class EditorDocumentService : IEditorDocumentService
{
    private readonly string _dataDirectory;
    private readonly string _attachmentsRootUriPrefix;

    public EditorDocumentService(StorageOptions options)
    {
        _dataDirectory = Path.GetDirectoryName(options.DatabasePath)!;
        var attachmentsRoot = Path.Combine(_dataDirectory, "attachments");
        var attachmentsUri = new Uri(attachmentsRoot.EndsWith(Path.DirectorySeparatorChar)
            ? attachmentsRoot
            : attachmentsRoot + Path.DirectorySeparatorChar);
        _attachmentsRootUriPrefix = attachmentsUri.AbsoluteUri;
    }

    public EditorDocumentStatus GetStatus(string content, bool isDirty)
    {
        var normalized = string.IsNullOrWhiteSpace(content) ? string.Empty : content;
        // Attachment cards count like images (zero words): drop the
        // whole card before measuring, same rule as TextStatistics.
        // Tables (phase 1): same rule as TextStatistics — a row end
        // is a line break, a cell end is a tab — so the live status
        // bar counts the same as the stored WordCount column.
        normalized = AttachmentCardRegex().Replace(normalized, " ");
        normalized = HtmlTableCellEndRegex().Replace(normalized, "\t");
        var withLineBreaks = HtmlLineBreakRegex().Replace(normalized, "\n");
        var plainText = HtmlTagRegex().Replace(withLineBreaks, " ");
        plainText = WebUtility.HtmlDecode(plainText).Replace("\r", string.Empty, StringComparison.Ordinal);
        return BuildStatus(plainText, isDirty);
    }

    public EditorDocumentStatus GetMarkdownStatus(string markdownSource, bool isDirty)
    {
        return BuildStatus(MarkdownPlainText.Strip(markdownSource), isDirty);
    }

    private static EditorDocumentStatus BuildStatus(string plainText, bool isDirty)
    {
        var lines = string.IsNullOrWhiteSpace(plainText)
            ? 1
            : plainText.Split('\n', StringSplitOptions.None)
                .Count(line => !string.IsNullOrWhiteSpace(line));

        var compactText = WhitespaceRegex().Replace(plainText, " ").Trim();
        var words = WordCounter.Count(plainText);

        return new EditorDocumentStatus(
            compactText.Length,
            words,
            lines,
            isDirty,
            isDirty ? "Unsaved" : "Saved");
    }

    public string ToEditableHtml(string storedContent)
    {
        if (string.IsNullOrWhiteSpace(storedContent))
        {
            return "<p><br></p>";
        }

        var trimmed = storedContent.Trim();
        if (trimmed.StartsWith('<'))
        {
            return RewriteRelativeImageSources(trimmed);
        }

        return ConvertLegacyTextToHtml(storedContent);
    }

    public string NormalizeStoredHtml(string editorHtml)
    {
        if (string.IsNullOrWhiteSpace(editorHtml))
        {
            return "<p><br></p>";
        }

        var normalized = DataImageRegex().Replace(editorHtml, match =>
        {
            var storedSource = match.Groups["stored"].Value;
            var altAttribute = match.Groups["alt"].Success
                ? $" {match.Groups["alt"].Value}"
                : string.Empty;
            return $"<img src=\"{storedSource}\"{altAttribute} />";
        });

        return SrcRegex().Replace(normalized, match =>
        {
            var source = match.Groups["src"].Value;
            if (!source.StartsWith(_attachmentsRootUriPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            var relativePath = source[_attachmentsRootUriPrefix.Length..].TrimStart('/');
            return $"src=\"attachments/{relativePath.Replace('\\', '/')}\"";
        });
    }

    private string RewriteRelativeImageSources(string html)
    {
        var normalized = DataImageRegex().Replace(html, match =>
        {
            var displaySource = match.Groups["src"].Value;
            var storedSource = match.Groups["stored"].Value;
            var altAttribute = match.Groups["alt"].Success
                ? $" {match.Groups["alt"].Value}"
                : string.Empty;
            return $"<img src=\"{displaySource}\" data-shiguang-src=\"{storedSource}\"{altAttribute} />";
        });

        return SrcRegex().Replace(normalized, match =>
        {
            var source = match.Groups["src"].Value;
            if (!source.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            return $"src=\"{ToEditableSource(source)}\" data-shiguang-src=\"{source}\"";
        });
    }

    private string ConvertLegacyTextToHtml(string text)
    {
        var builder = new StringBuilder();
        var lastIndex = 0;

        foreach (Match match in MarkdownImageRegex().Matches(text))
        {
            AppendEncodedSegment(builder, text[lastIndex..match.Index]);

            var alt = WebUtility.HtmlEncode(match.Groups["alt"].Value);
            var storedSource = match.Groups["src"].Value;
            var src = ToEditableSource(storedSource);

            builder.Append("<p><img src=\"")
                .Append(WebUtility.HtmlEncode(src))
                .Append("\" data-shiguang-src=\"")
                .Append(WebUtility.HtmlEncode(storedSource))
                .Append("\" alt=\"")
                .Append(alt)
                .Append("\" /></p>");

            lastIndex = match.Index + match.Length;
        }

        AppendEncodedSegment(builder, text[lastIndex..]);
        return builder.Length == 0 ? "<p><br></p>" : builder.ToString();
    }

    private static void AppendEncodedSegment(StringBuilder builder, string segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return;
        }

        var normalized = segment.Replace("\r\n", "\n", StringComparison.Ordinal);
        var paragraphs = normalized.Split("\n\n", StringSplitOptions.None);
        foreach (var paragraph in paragraphs)
        {
            if (paragraph.Length == 0)
            {
                builder.Append("<p><br></p>");
                continue;
            }

            builder.Append("<p>")
                .Append(WebUtility.HtmlEncode(paragraph).Replace("\n", "<br />", StringComparison.Ordinal))
                .Append("</p>");
        }
    }

    private string ToEditableSource(string source)
    {
        if (!source.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase))
        {
            return source;
        }

        var absolutePath = Path.Combine(_dataDirectory, source.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(absolutePath))
        {
            return source;
        }

        var extension = Path.GetExtension(absolutePath).ToLowerInvariant();
        var mimeType = extension switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".svg" => "image/svg+xml",
            _ => "image/png"
        };

        var bytes = File.ReadAllBytes(absolutePath);
        return $"data:{mimeType};base64,{Convert.ToBase64String(bytes)}";
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("<a\\b[^>]*class=\"shiguang-attachment\"[^>]*>.*?</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AttachmentCardRegex();

    [GeneratedRegex(@"<(br|/p|/div|/li|/h1|/h2|/h3|/blockquote|/pre|/tr|hr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlLineBreakRegex();

    [GeneratedRegex("</t[dh]>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTableCellEndRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex("!\\[(?<alt>[^\\]]*)\\]\\((?<src>[^)]+)\\)")]
    private static partial Regex MarkdownImageRegex();

    [GeneratedRegex("src=\"(?<src>[^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SrcRegex();

    [GeneratedRegex("<img\\s+[^>]*src=\"(?<src>data:[^\"]+)\"[^>]*data-shiguang-src=\"(?<stored>[^\"]+)\"[^>]*(?<alt>alt=\"[^\"]*\")?[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DataImageRegex();
}
