using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using System.Text.RegularExpressions;
using SkiaSharp;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;
using Shiguang.Core.Text;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed partial class EditorDocumentService : IEditorDocumentService
{
    private readonly string _dataDirectory;
    private readonly string _attachmentsRootUriPrefix;

    /// <summary>
    /// Best-effort diagnostic lines for attachment display
    /// resolution (shapes/counts/sizes only, never body text or
    /// file names). Wired to the app log at bootstrap; null in
    /// tests unless a test captures it.
    /// </summary>
    public Action<string>? DiagnosticSink { get; set; }

    private void LogDiagnostic(string line)
    {
        try
        {
            DiagnosticSink?.Invoke(line);
        }
        catch
        {
            // Diagnostics never break display.
        }
    }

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

    public string ToDisplayMarkdown(string storedMarkdown)
    {
        if (string.IsNullOrEmpty(storedMarkdown)
            || !storedMarkdown.Contains("attachments/", StringComparison.OrdinalIgnoreCase))
        {
            return storedMarkdown;
        }

        var converted = MarkdownImageRegex().Replace(storedMarkdown, match =>
        {
            var storedSource = NormalizeReference(match.Groups["src"].Value);
            var display = ToEditableSource(storedSource);
            return display == storedSource
                ? match.Value
                : $"![{match.Groups["alt"].Value}]({display})";
        });

        // A body that carries the image as an HTML <img> (rich-text
        // era or a surface normalisation) needs the same rewrite;
        // the Markdown-image pass above never sees it and the page
        // renders a broken relative src.
        return HtmlImageSrcRegex().Replace(converted, match =>
        {
            var storedSource = NormalizeReference(match.Groups["src"].Value);
            if (!storedSource.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            var display = ToEditableSource(storedSource);
            return display == storedSource
                ? match.Value
                : match.Value.Replace(match.Groups["src"].Value, display, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// A stored reference as written by whichever surface saved it:
    /// angle-bracket destination, an optional title after the path,
    /// or percent-encoding all denote the same file.
    /// </summary>
    private static string NormalizeReference(string source)
    {
        var trimmed = source.Trim();
        if (trimmed.StartsWith('<') && trimmed.Contains('>'))
        {
            trimmed = trimmed[1..trimmed.IndexOf('>')];
        }
        else
        {
            var space = trimmed.IndexOf(' ');
            if (space > 0)
            {
                trimmed = trimmed[..space];
            }
        }

        try
        {
            return Uri.UnescapeDataString(trimmed);
        }
        catch (UriFormatException)
        {
            return trimmed;
        }
    }

    private readonly Dictionary<string, string> _displayToStoredCache = new(StringComparer.Ordinal);

    private const long DataUriCacheByteCap = 32L * 1024 * 1024;
    private readonly Dictionary<string, string> _dataUriCache = new(StringComparer.Ordinal);
    private long _dataUriCacheBytes;

    public string FromDisplayMarkdown(string displayMarkdown, Guid? entryId = null)
    {
        if (string.IsNullOrEmpty(displayMarkdown)
            || !displayMarkdown.Contains("](data:", StringComparison.OrdinalIgnoreCase))
        {
            return displayMarkdown;
        }

        return MarkdownImageRegex().Replace(displayMarkdown, match =>
        {
            var source = match.Groups["src"].Value;
            if (!source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            var stored = ResolveStoredReference(source, entryId);
            return stored is null
                ? match.Value
                : $"![{match.Groups["alt"].Value}]({stored})";
        });
    }

    /// <summary>
    /// Maps a display data URI back to the stored relative
    /// reference by byte identity against the attachment files on
    /// disk. Cached by content hash: the wysiwyg surface reports
    /// the full source on every keystroke.
    /// </summary>
    private string? ResolveStoredReference(string dataUri, Guid? entryId)
    {
        var comma = dataUri.IndexOf(',', StringComparison.Ordinal);
        if (comma < 0)
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(dataUri[(comma + 1)..]);
        }
        catch (FormatException)
        {
            return null;
        }

        var hash = Convert.ToHexString(SHA256.HashData(bytes));

        // Display thumbnails are NOT byte-identical to the stored
        // original, so identity matching below can never resolve
        // them — and must never write the thumbnail back as the
        // body image. The registry recorded at generation time
        // (memory + sidecar files, so it survives a restart
        // between display and save) maps thumbnail bytes back to
        // the stored reference they were derived from.
        if (ResolveThumbnailReference(hash, entryId) is { } thumbnailSource)
        {
            return thumbnailSource;
        }

        // Identical bytes in two notes must map to each note's own file.
        var cacheKey = $"{entryId:N}:{hash}";
        if (_displayToStoredCache.TryGetValue(cacheKey, out var cached)
            && File.Exists(Path.Combine(_dataDirectory, cached)))
        {
            return cached;
        }

        var attachmentsRoot = Path.Combine(_dataDirectory, "attachments");
        if (entryId is { } id)
        {
            attachmentsRoot = Path.Combine(attachmentsRoot, id.ToString("N"));
        }

        if (!Directory.Exists(attachmentsRoot))
        {
            return null;
        }

        foreach (var file in Directory.EnumerateFiles(
                     attachmentsRoot, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(file);
            if (info.Length != bytes.Length)
            {
                continue;
            }

            if (!string.Equals(
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))),
                    hash, StringComparison.Ordinal))
            {
                continue;
            }

            var relative = Path.GetRelativePath(_dataDirectory, file)
                .Replace('\\', '/');
            _displayToStoredCache[cacheKey] = relative;
            return relative;
        }

        return null;
    }

    /// <summary>
    /// Resolves a stored attachment reference to the file on disk.
    /// Exact path first; then a single-candidate pattern fallback:
    /// entries synced before the landing-name alignment (2026-12-19)
    /// hold the file under a fresh random stored name
    /// (<c>{base}_{guid}{ext}</c>) while the body references the
    /// source device's name, so an exact lookup misses and the
    /// image renders broken although the bytes are present.
    /// Ambiguous (several same-base files) stays unresolved rather
    /// than showing the wrong image.
    /// </summary>
    private string? ResolveAttachmentFile(string storedSource)
    {
        var parts = storedSource.Split('/');
        if (parts.Length != 3 || parts.Any(part => part is "" or "." or ".."
            || part.IndexOfAny(['\\', ':', '\0']) >= 0))
        {
            return null;
        }

        var absolutePath = Path.Combine(_dataDirectory, parts[0], parts[1], parts[2]);
        if (File.Exists(absolutePath))
        {
            LogDiagnostic(
                $"attach-display: exact=1 bytes={new FileInfo(absolutePath).Length}");
            return absolutePath;
        }

        var directory = Path.GetDirectoryName(absolutePath);
        var fileName = Path.GetFileName(absolutePath);
        var extension = Path.GetExtension(fileName);
        var stem = extension.Length > 0 ? fileName[..^extension.Length] : fileName;
        var underscore = stem.LastIndexOf('_');
        var dirExists = directory is not null && Directory.Exists(directory);
        if (directory is null || underscore <= 0)
        {
            LogDiagnostic(
                $"attach-display: exact=0 dirExists={(dirExists ? 1 : 0)} shape=unusable ext={extension}");
            return null;
        }

        // The pre-alignment landing renamed the blob to
        // {referenced-stem}_{fresh-guid}{ext}: a stem-prefix match
        // is that exact shape, and several such files are copies of
        // the same blob landed repeatedly — the newest is safe.
        // The wider {base}_… shape (base = stem before its last
        // underscore) can also match a different image saved in the
        // same second, so it still requires a single candidate.
        // If the entry folder itself is absent (folder-name shape
        // drift), search the whole attachments root the same way.
        var searchDirectories = dirExists
            ? new[] { directory }
            : Directory.Exists(Path.Combine(_dataDirectory, "attachments"))
                ? Directory.EnumerateDirectories(
                    Path.Combine(_dataDirectory, "attachments")).ToArray()
                : [];
        var files = searchDirectories
            .SelectMany(dir => Directory.EnumerateFiles(dir))
            .Where(file => Path.GetFileName(file)
                .EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var stemCandidates = files
            .Where(file => Path.GetFileName(file)
                .StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var baseName = stem[..underscore];
        var baseCandidates = files
            .Where(file => Path.GetFileName(file)
                .StartsWith(baseName + "_", StringComparison.OrdinalIgnoreCase))
            .ToList();

        string? resolved = stemCandidates.Count > 0
            ? stemCandidates.OrderByDescending(File.GetLastWriteTimeUtc).First()
            : baseCandidates.Count == 1
                ? baseCandidates[0]
                : null;
        LogDiagnostic(
            $"attach-display: exact=0 dirExists={(dirExists ? 1 : 0)} " +
            $"filesInScope={files.Count} stemCandidates={stemCandidates.Count} " +
            $"baseCandidates={baseCandidates.Count} resolved={(resolved is null ? 0 : 1)} " +
            $"bytes={(resolved is null ? 0 : new FileInfo(resolved).Length)} ext={extension}");
        return resolved;
    }

    /// <summary>
    /// Display data URI for one stored attachment reference, or
    /// null when the reference does not resolve to a file. Used by
    /// the insert path so a freshly picked photo enters the page
    /// as a thumbnail instead of megabytes of base64; the pull
    /// path maps it back to <paramref name="storedSource"/>.
    /// </summary>
    public string? ToDisplayImageDataUri(string storedSource)
    {
        if (!storedSource.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var display = ToEditableSource(storedSource);
        return display == storedSource ? null : display;
    }

    // A phone photo is 1-2 MB / ~4000px: inlining it whole made
    // the display source megabytes of base64, pushed through the
    // JS bridge in 128 KB chunks and decoded full-size by the
    // WebView — 6-7 s to open on device even after the duplicate
    // conversions were removed (2026-12-20). The page only ever
    // shows the image at column width, so display uses a
    // downscaled thumbnail (width <= 1080, JPEG q82); the stored
    // reference, the original file and sync are untouched.
    private const long ThumbnailByteThreshold = 300 * 1024;
    private const int ThumbnailMaxWidth = 1080;
    private const int ThumbnailMaxHeight = 2160;

    private string ToEditableSource(string source)
    {
        if (!source.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase))
        {
            return source;
        }

        var absolutePath = ResolveAttachmentFile(source);
        if (absolutePath is null)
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

        // Cache by path + length + write time: opening an
        // image-bearing entry converts the same files on every
        // apply, and re-reading + re-encoding megabytes each
        // time was a visible slice of the slow open
        // (2026-12-20). A changed file (length or mtime) misses
        // and re-encodes; the cache is size-capped so a long
        // session cannot pin unbounded image data.
        var info = new FileInfo(absolutePath);
        var cacheKey = $"{absolutePath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        lock (_dataUriCache)
        {
            if (_dataUriCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }
        }

        var watch = Stopwatch.StartNew();
        var dataUri = TryBuildThumbnailDataUri(source, absolutePath, extension, info)
            ?? $"data:{mimeType};base64,{Convert.ToBase64String(File.ReadAllBytes(absolutePath))}";
        LogDiagnostic(
            $"attach-display: origBytes={info.Length} displayChars={dataUri.Length} " +
            $"convertMs={watch.ElapsedMilliseconds} ext={extension}");
        lock (_dataUriCache)
        {
            if (_dataUriCacheBytes + dataUri.Length > DataUriCacheByteCap)
            {
                _dataUriCache.Clear();
                _dataUriCacheBytes = 0;
            }

            _dataUriCache[cacheKey] = dataUri;
            _dataUriCacheBytes += dataUri.Length;
        }

        return dataUri;
    }

    /// <summary>
    /// Downscaled display copy of a large raster attachment, or
    /// null to fall back to the original bytes (small file,
    /// GIF/SVG, undecodable, thumbnail not smaller, any failure —
    /// display must never break over an optimisation). The
    /// thumbnail is cached on disk keyed by path+length+mtime and
    /// registered (memory + sidecar) so the save pull maps its
    /// bytes back to <paramref name="storedSource"/> instead of
    /// persisting the thumbnail into the body.
    /// </summary>
    private string? TryBuildThumbnailDataUri(
        string storedSource, string absolutePath, string extension, FileInfo info)
    {
        if (info.Length <= ThumbnailByteThreshold
            || extension is ".gif" or ".svg")
        {
            return null;
        }

        try
        {
            var thumbDirectory = Path.Combine(_dataDirectory, "display-thumbs");
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{absolutePath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")));
            foreach (var (suffix, mime) in new[] { (".jpg", "image/jpeg"), (".png", "image/png") })
            {
                var cachedPath = Path.Combine(thumbDirectory, key + suffix);
                if (File.Exists(cachedPath))
                {
                    var cachedBytes = File.ReadAllBytes(cachedPath);
                    RegisterThumbnail(cachedBytes, storedSource, thumbDirectory, key);
                    LogDiagnostic(
                        $"attach-thumb: cacheHit=1 origBytes={info.Length} thumbBytes={cachedBytes.Length}");
                    return $"data:{mime};base64,{Convert.ToBase64String(cachedBytes)}";
                }
            }

            var watch = Stopwatch.StartNew();
            using var stream = File.OpenRead(absolutePath);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
            {
                return null;
            }

            var origin = codec.EncodedOrigin;
            var swapsAxes = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            var displayWidth = swapsAxes ? codec.Info.Height : codec.Info.Width;
            var displayHeight = swapsAxes ? codec.Info.Width : codec.Info.Height;
            if (displayWidth <= 0 || displayHeight <= 0)
            {
                return null;
            }

            var scale = Math.Min(1f, Math.Min(
                (float)ThumbnailMaxWidth / displayWidth,
                (float)ThumbnailMaxHeight / displayHeight));
            var targetWidth = Math.Max(1, (int)Math.Round(displayWidth * scale));
            var targetHeight = Math.Max(1, (int)Math.Round(displayHeight * scale));

            // Decode near target size (JPEG DCT scaling) instead of
            // materialising the full 12 MP bitmap.
            var scaled = codec.GetScaledDimensions(scale);
            var decodeInfo = new SKImageInfo(
                Math.Max(1, scaled.Width), Math.Max(1, scaled.Height),
                SKColorType.Rgba8888, SKAlphaType.Premul);
            using var decoded = SKBitmap.Decode(codec, decodeInfo);
            if (decoded is null)
            {
                return null;
            }

            var hasAlpha = decoded.AlphaType != SKAlphaType.Opaque
                && extension is ".png" or ".webp";
            using var surface = SKSurface.Create(new SKImageInfo(
                targetWidth, targetHeight, SKColorType.Rgba8888,
                hasAlpha ? SKAlphaType.Premul : SKAlphaType.Opaque));
            if (surface is null)
            {
                return null;
            }

            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            // The WebView applied EXIF orientation to the original;
            // Skia decode does not, so bake it in or portrait phone
            // photos would show sideways as thumbnails.
            canvas.SetMatrix(OriginMatrix(origin, decoded.Width, decoded.Height,
                targetWidth, targetHeight));
            using var decodedImage = SKImage.FromBitmap(decoded);
            canvas.DrawImage(decodedImage, 0, 0,
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            canvas.Flush();

            using var image = surface.Snapshot();
            using var encoded = image.Encode(
                hasAlpha ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, 82);
            if (encoded is null)
            {
                return null;
            }

            var thumbBytes = encoded.ToArray();
            if (thumbBytes.Length >= info.Length)
            {
                return null;
            }

            Directory.CreateDirectory(thumbDirectory);
            var thumbPath = Path.Combine(thumbDirectory, key + (hasAlpha ? ".png" : ".jpg"));
            File.WriteAllBytes(thumbPath, thumbBytes);
            RegisterThumbnail(thumbBytes, storedSource, thumbDirectory, key);
            LogDiagnostic(
                $"attach-thumb: cacheHit=0 origBytes={info.Length} thumbBytes={thumbBytes.Length} " +
                $"orig={displayWidth}x{displayHeight} thumb={targetWidth}x{targetHeight} " +
                $"genMs={watch.ElapsedMilliseconds}");
            var thumbMime = hasAlpha ? "image/png" : "image/jpeg";
            return $"data:{thumbMime};base64,{Convert.ToBase64String(thumbBytes)}";
        }
        catch (Exception ex)
        {
            LogDiagnostic($"attach-thumb: failed={ex.GetType().Name} origBytes={info.Length}");
            return null;
        }
    }

    /// <summary>
    /// Matrix mapping decoded pixels (w×h) onto the oriented
    /// target (tw×th) for each EXIF origin.
    /// </summary>
    private static SKMatrix OriginMatrix(
        SKEncodedOrigin origin, int w, int h, int tw, int th)
    {
        // Unit-square transforms per origin, then scale to target.
        var (a, b, c, d, e, f) = origin switch
        {
            SKEncodedOrigin.TopRight => (-1f, 0f, 1f, 0f, 1f, 0f),
            SKEncodedOrigin.BottomRight => (-1f, 0f, 1f, 0f, -1f, 1f),
            SKEncodedOrigin.BottomLeft => (1f, 0f, 0f, 0f, -1f, 1f),
            SKEncodedOrigin.LeftTop => (0f, 1f, 0f, 1f, 0f, 0f),
            SKEncodedOrigin.RightTop => (0f, 1f, 0f, -1f, 0f, 1f),
            SKEncodedOrigin.RightBottom => (0f, -1f, 1f, -1f, 0f, 1f),
            SKEncodedOrigin.LeftBottom => (0f, -1f, 1f, 1f, 0f, 0f),
            _ => (1f, 0f, 0f, 0f, 1f, 0f),
        };
        // x' = tw * (a*x/w + b*y/h + c); y' = th * (d*x/w + e*y/h + f)
        return new SKMatrix(
            tw * a / w, tw * b / h, tw * c,
            th * d / w, th * e / h, th * f,
            0, 0, 1);
    }

    // Thumbnail content hash -> stored references it was derived
    // from (the same photo in two notes yields identical thumbs).
    private readonly Dictionary<string, List<string>> _thumbnailRegistry =
        new(StringComparer.Ordinal);
    private bool _thumbnailRegistryLoaded;

    private void RegisterThumbnail(
        byte[] thumbBytes, string storedSource, string thumbDirectory, string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(thumbBytes));
        lock (_thumbnailRegistry)
        {
            if (!_thumbnailRegistry.TryGetValue(hash, out var sources))
            {
                _thumbnailRegistry[hash] = sources = [];
            }

            if (!sources.Contains(storedSource))
            {
                sources.Add(storedSource);
            }
        }

        try
        {
            // Sidecar survives a restart between display and the
            // save pull; without it a fresh process would see
            // unknown data-URI bytes and persist the thumbnail.
            var sidecar = Path.Combine(thumbDirectory, key + ".ref");
            var line = $"{hash}\t{storedSource}";
            if (!File.Exists(sidecar)
                || !File.ReadAllLines(sidecar).Contains(line))
            {
                File.AppendAllLines(sidecar, [line]);
            }
        }
        catch
        {
            // Memory registry still covers this session.
        }
    }

    private string? ResolveThumbnailReference(string thumbHash, Guid? entryId)
    {
        lock (_thumbnailRegistry)
        {
            if (!_thumbnailRegistryLoaded)
            {
                _thumbnailRegistryLoaded = true;
                LoadThumbnailRegistry();
            }

            if (!_thumbnailRegistry.TryGetValue(thumbHash, out var sources))
            {
                return null;
            }

            var ordered = entryId is { } id
                ? sources.OrderByDescending(source => source.StartsWith(
                    $"attachments/{id:N}/", StringComparison.OrdinalIgnoreCase))
                : sources.AsEnumerable();
            foreach (var source in ordered)
            {
                // Only map back while the original still exists;
                // a deleted original must not resurrect a dangling
                // reference (fall through to identity matching).
                if (ResolveAttachmentFile(source) is not null)
                {
                    LogDiagnostic("attach-thumb: save-pull mapped to stored reference");
                    return source;
                }
            }

            return null;
        }
    }

    private void LoadThumbnailRegistry()
    {
        try
        {
            var thumbDirectory = Path.Combine(_dataDirectory, "display-thumbs");
            if (!Directory.Exists(thumbDirectory))
            {
                return;
            }

            foreach (var sidecar in Directory.EnumerateFiles(thumbDirectory, "*.ref"))
            {
                foreach (var line in File.ReadAllLines(sidecar))
                {
                    var tab = line.IndexOf('\t');
                    if (tab <= 0)
                    {
                        continue;
                    }

                    var hash = line[..tab];
                    var source = line[(tab + 1)..];
                    if (!_thumbnailRegistry.TryGetValue(hash, out var sources))
                    {
                        _thumbnailRegistry[hash] = sources = [];
                    }

                    if (!sources.Contains(source))
                    {
                        sources.Add(source);
                    }
                }
            }
        }
        catch
        {
            // Registry load is best-effort; identity matching remains.
        }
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

    [GeneratedRegex("<img\\b[^>]*\\bsrc=\"(?<src>[^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlImageSrcRegex();

    [GeneratedRegex("src=\"(?<src>[^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SrcRegex();

    [GeneratedRegex("<img\\s+[^>]*src=\"(?<src>data:[^\"]+)\"[^>]*data-shiguang-src=\"(?<stored>[^\"]+)\"[^>]*(?<alt>alt=\"[^\"]*\")?[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DataImageRegex();
}
