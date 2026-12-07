using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using VersOne.Epub;

namespace Shiguang.Core.Reader;

/// <summary>Outcome of an EPUB extraction, beyond the chapters handed to the sink.</summary>
public sealed record EpubExtractResult(
    string Title,
    string Author,
    int TotalChars,
    int ChapterCount,
    int TocEntryCount,
    int TocMatchedCount,
    IReadOnlyList<string> Warnings);

/// <summary>
/// EPUB → normalized chapters, per the approved plan (D2/D4) and the
/// spike review's conditions 3/4:
/// - VersOne.Epub's REF api (<see cref="EpubReader.OpenBookAsync"/>)
///   loads each spine section's content on demand, one section at a
///   time; chapters are handed to the sink as they are finished and
///   written to disk by the caller — the spike's whole-book-resident
///   Extract shape is NOT carried into production.
/// - The TOC joins to sections through the navigation item's own
///   content-file reference (its Key), with a normalized-path fallback.
///   The spike joined on raw paths and missed 100% of lookups on a
///   full-TOC book (the navigation paths carry the OPF directory
///   prefix, the reading-order keys do not) — both sides are
///   normalized to the reading-order key form here.
/// - Section titles come from the TOC first, then the section's own
///   heading element — whose text is captured whole, with &lt;br/&gt;
///   folded to a space (the spike's line splitter truncated
///   「第X章 &lt;br/&gt; 章名」 to just 「第X章」, losing 1,599 of
///   1,612 chapter names on the sample book).
/// - Sections without a title flow into the open chapter (the
///   continuation-merge rule); images are counted per chapter, never
///   rendered (D4).
/// - A book with META-INF/encryption.xml is rejected up front with a
///   DRM-specific message, before VersOne ever sees it.
/// </summary>
public static class EpubBookExtractor
{
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "h1", "h2", "h3", "h4", "h5", "h6", "li", "ul", "ol",
        "blockquote", "section", "article", "tr", "pre", "hr",
    };

    private static readonly HashSet<string> HeadingTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "h1", "h2", "h3", "h4", "h5", "h6",
    };

    public static async Task<EpubExtractResult> ExtractAsync(
        string path,
        ReaderImportOptions options,
        ChapterHeadingRules rules,
        Action<ReaderChapterDraft> sink,
        CancellationToken cancellationToken = default)
    {
        ThrowIfEncrypted(path);

        // VersOne refuses books whose package declares no TOC at all
        // ("Incorrect EPUB spine: TOC is missing") — but heading-only
        // and bare-section books are legitimate corpus shapes. When
        // the package has neither an NCX nor a nav document, the
        // extractor works on a patched TEMP copy with an empty NCX
        // injected; the user's file (and the stored source) is never
        // modified.
        var readablePath = PrepareReadableCopy(path);
        try
        {
            return await ExtractCoreAsync(readablePath, options, rules, sink, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!string.Equals(readablePath, path, StringComparison.Ordinal))
            {
                try
                {
                    File.Delete(readablePath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static async Task<EpubExtractResult> ExtractCoreAsync(
        string path,
        ReaderImportOptions options,
        ChapterHeadingRules rules,
        Action<ReaderChapterDraft> sink,
        CancellationToken cancellationToken)
    {
        EpubBookRef book;
        try
        {
            book = await EpubReader.OpenBookAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is EpubReaderException or InvalidDataException or IOException)
        {
            throw new ReaderImportException("这本 EPUB 已损坏或格式不受支持，无法导入。", ex);
        }

        using (book)
        {
            var (tocByKey, tocByPath, tocEntryCount) = await BuildTocMapsAsync(book).ConfigureAwait(false);

            var assembler = new ChapterAssembler(options, rules, sink);
            var parser = new HtmlParser();
            var tocMatched = 0;
            var warnings = new List<string>();

            var readingOrder = await book.GetReadingOrderAsync().ConfigureAwait(false);
            foreach (var file in readingOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string xhtml;
                try
                {
                    xhtml = await file.ReadContentAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is EpubReaderException or IOException)
                {
                    throw new ReaderImportException("这本 EPUB 已损坏或格式不受支持，无法导入。", ex);
                }

                if (string.IsNullOrWhiteSpace(xhtml))
                {
                    continue;
                }

                var doc = parser.ParseDocument(xhtml);
                var body = doc.Body ?? doc.DocumentElement;
                if (body is null)
                {
                    continue;
                }

                var section = SectionText.Extract(body, file.Key);
                var tocTitle = LookupTocTitle(tocByKey, tocByPath, file.Key);
                if (tocTitle is not null)
                {
                    assembler.BeginSection(tocTitle, Entities.ReaderTitleSources.Toc);
                }
                else if (section.HeadingTitle is not null)
                {
                    assembler.BeginSection(section.HeadingTitle, Entities.ReaderTitleSources.Heading);
                }

                assembler.AddImageRefs(section.ImageRefs);
                var hasContent = false;
                foreach (var line in section.Lines)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        hasContent = true;
                    }

                    assembler.AddLine(line);
                }

                assembler.EndSection();
                if (tocTitle is not null && hasContent)
                {
                    // BeginSection guarantees the section's first
                    // emitted chapter carries the TOC title.
                    tocMatched++;
                }
            }

            assembler.Finish();

            if (tocEntryCount > 0 && tocMatched == 0)
            {
                warnings.Add("未能把目录标题对应到任何章节，目录可能不完整。");
            }

            return new EpubExtractResult(
                book.Title ?? string.Empty,
                book.Author ?? string.Empty,
                assembler.TotalChars,
                assembler.EmittedCount,
                tocEntryCount,
                tocMatched,
                warnings);
        }
    }

    /// <summary>
    /// DRM check first: a standard encrypted EPUB carries
    /// META-INF/encryption.xml. VersOne would fail later with a
    /// low-level error; the user gets the actionable sentence instead.
    /// </summary>
    private static void ThrowIfEncrypted(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.Equals("META-INF/encryption.xml", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ReaderImportException(
                        "这本 EPUB 带有 DRM 加密，时光无法读取加密书籍；请导入无加密的版本。");
                }
            }
        }
        catch (ReaderImportException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new ReaderImportException("这本 EPUB 已损坏或格式不受支持，无法导入。", ex);
        }
    }

    private const string EmptyNcx = """
        <?xml version="1.0" encoding="utf-8"?>
        <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
          <head><meta name="dtb:uid" content="urn:shiguang:patched-toc"/></head>
          <docTitle><text></text></docTitle>
          <navMap/>
        </ncx>
        """;

    /// <summary>
    /// Returns the path VersOne should open: the file itself when its
    /// package declares a TOC (NCX item, nav item, or spine toc), or
    /// a patched temp copy with an empty NCX injected when it declares
    /// none. Best effort: any inspection failure returns the original
    /// path and lets VersOne's own error surface as the friendly one.
    /// </summary>
    private static string PrepareReadableCopy(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var container = archive.GetEntry("META-INF/container.xml");
            if (container is null)
            {
                return path;
            }

            string? rootfile;
            using (var containerStream = container.Open())
            {
                var containerDoc = XDocument.Load(containerStream);
                rootfile = containerDoc.Descendants()
                    .FirstOrDefault(element => element.Name.LocalName == "rootfile")
                    ?.Attribute("full-path")?.Value;
            }

            if (rootfile is null)
            {
                return path;
            }

            var opfEntry = archive.GetEntry(rootfile);
            if (opfEntry is null)
            {
                return path;
            }

            XDocument opfDoc;
            using (var opfStream = opfEntry.Open())
            {
                opfDoc = XDocument.Load(opfStream);
            }

            var hasToc = opfDoc.Descendants().Any(element =>
                (element.Name.LocalName == "item" &&
                 (element.Attribute("media-type")?.Value == "application/x-dtbncx+xml" ||
                  (element.Attribute("properties")?.Value ?? string.Empty).Contains("nav"))) ||
                (element.Name.LocalName == "spine" && element.Attribute("toc") is not null));
            if (hasToc)
            {
                return path;
            }

            var opfDirectory = rootfile.Contains('/') ? rootfile[..(rootfile.LastIndexOf('/') + 1)] : string.Empty;
            var tempPath = Path.Combine(Path.GetTempPath(), $"shiguang-epub-{Guid.NewGuid():N}.epub");
            using (var output = new ZipArchive(new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write), ZipArchiveMode.Create))
            {
                foreach (var entry in archive.Entries)
                {
                    var copy = output.CreateEntry(entry.FullName);
                    using var copyStream = copy.Open();
                    if (entry.FullName == rootfile)
                    {
                        var bytes = Encoding.UTF8.GetBytes(PatchOpf(opfDoc));
                        copyStream.Write(bytes, 0, bytes.Length);
                    }
                    else
                    {
                        using var entryStream = entry.Open();
                        entryStream.CopyTo(copyStream);
                    }
                }

                var ncxEntry = output.CreateEntry(opfDirectory + "shiguang-toc.ncx");
                using var ncxStream = ncxEntry.Open();
                var ncxBytes = Encoding.UTF8.GetBytes(EmptyNcx);
                ncxStream.Write(ncxBytes, 0, ncxBytes.Length);
            }

            return tempPath;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or XmlException or InvalidOperationException)
        {
            return path;
        }
    }

    private static string PatchOpf(XDocument opfDoc)
    {
        XNamespace opf = "http://www.idpf.org/2007/opf";
        var manifest = opfDoc.Descendants(opf + "manifest").FirstOrDefault();
        manifest?.Add(new XElement(opf + "item",
            new XAttribute("id", "shiguang-ncx"),
            new XAttribute("href", "shiguang-toc.ncx"),
            new XAttribute("media-type", "application/x-dtbncx+xml")));
        var spine = opfDoc.Descendants(opf + "spine").FirstOrDefault();
        spine?.SetAttributeValue("toc", "shiguang-ncx");
        return opfDoc.ToString();
    }

    /// <summary>
    /// Builds the two TOC lookup maps. Primary key: the navigation
    /// item's own content-file reference Key — the same key space the
    /// reading order uses, no path arithmetic at all. Fallback: the
    /// link's file path, registered under several normalized variants
    /// (as-is, first segment stripped, both fragment-free), because
    /// navigation paths carry the OPF directory prefix while
    /// reading-order keys do not (the 《黎明之剑》 failure).
    /// </summary>
    private static async Task<(Dictionary<string, string> ByKey, Dictionary<string, string> ByPath, int EntryCount)>
        BuildTocMapsAsync(EpubBookRef book)
    {
        var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var entryCount = 0;

        var navigation = await book.GetNavigationAsync().ConfigureAwait(false);
        if (navigation is null)
        {
            return (byKey, byPath, 0);
        }

        void Walk(IEnumerable<EpubNavigationItemRef> items)
        {
            foreach (var item in items)
            {
                var title = item.Title?.Trim();
                if (!string.IsNullOrEmpty(title))
                {
                    var key = item.HtmlContentFileRef?.Key;
                    var linkPath = item.Link?.ContentFilePath;
                    if (key is not null || linkPath is not null)
                    {
                        entryCount++;
                        if (key is not null)
                        {
                            byKey.TryAdd(key, title);
                        }

                        if (linkPath is not null)
                        {
                            foreach (var variant in PathVariants(linkPath))
                            {
                                byPath.TryAdd(variant, title);
                            }
                        }
                    }
                }

                if (item.NestedItems is { Count: > 0 })
                {
                    Walk(item.NestedItems);
                }
            }
        }

        Walk(navigation);
        return (byKey, byPath, entryCount);
    }

    private static string? LookupTocTitle(
        Dictionary<string, string> byKey, Dictionary<string, string> byPath, string fileKey)
    {
        if (byKey.TryGetValue(fileKey, out var title))
        {
            return title;
        }

        foreach (var variant in PathVariants(fileKey))
        {
            if (byPath.TryGetValue(variant, out title))
            {
                return title;
            }
        }

        return null;
    }

    /// <summary>
    /// Path forms under which a content path may appear on either side
    /// of the TOC join: as-is, fragment stripped, and with the first
    /// segment (the OPF directory) stripped.
    /// </summary>
    private static IEnumerable<string> PathVariants(string path)
    {
        var normalized = path.Replace('\\', '/');
        yield return normalized;
        var noFragment = normalized.Split('#')[0];
        if (noFragment != normalized)
        {
            yield return noFragment;
        }

        var slash = noFragment.IndexOf('/');
        if (slash > 0)
        {
            yield return noFragment[(slash + 1)..];
        }
    }

    /// <summary>One spine section reduced to lines + image refs + its heading-element title.</summary>
    private sealed class SectionText
    {
        public required List<string> Lines { get; init; }

        public required Dictionary<string, int> ImageRefs { get; init; }

        public string? HeadingTitle { get; init; }

        public static SectionText Extract(IElement body, string sectionKey)
        {
            var walker = new Walker(sectionKey);
            walker.Walk(body);
            return new SectionText
            {
                Lines = walker.Lines,
                ImageRefs = walker.ImageRefs,
                HeadingTitle = walker.HeadingTitle,
            };
        }

        private sealed class Walker
        {
            private readonly string _sectionDirectory;
            private readonly System.Text.StringBuilder _line = new();
            private string? _headingTitle;
            private bool _headingCaptured;
            private int _linesBeforeHeading;

            public Walker(string sectionKey)
            {
                var slash = sectionKey.LastIndexOf('/');
                _sectionDirectory = slash >= 0 ? sectionKey[..(slash + 1)] : string.Empty;
            }

            public List<string> Lines { get; } = [];

            public Dictionary<string, int> ImageRefs { get; } = new(StringComparer.OrdinalIgnoreCase);

            /// <summary>
            /// The section's first heading element's full text — but
            /// only when that heading is the section's first content
            /// (the 《黎明之剑》 shape: a decorative div, then the h2):
            /// every line emitted before it must be blank. A heading
            /// buried mid-section is left to the line rules.
            /// </summary>
            public string? HeadingTitle
            {
                get
                {
                    if (!_headingCaptured || _headingTitle is null)
                    {
                        return null;
                    }

                    for (var i = 0; i < _linesBeforeHeading && i < Lines.Count; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(Lines[i]))
                        {
                            return null;
                        }
                    }

                    return _headingTitle;
                }
            }

            public void Walk(INode node)
            {
                AppendNode(node, inHeading: false);
                FlushLine();
            }

            private void AppendNode(INode node, bool inHeading)
            {
                if (node is IText text)
                {
                    _line.Append(text.Text.Replace('\u00A0', ' '));
                    return;
                }

                if (node is not IElement element)
                {
                    foreach (var child in node.ChildNodes)
                    {
                        AppendNode(child, inHeading);
                    }

                    return;
                }

                var tag = element.TagName;
                if (tag.Equals("script", StringComparison.OrdinalIgnoreCase) ||
                    tag.Equals("style", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (tag.Equals("br", StringComparison.OrdinalIgnoreCase))
                {
                    // Inside a heading, <br/> is a visual fold of ONE
                    // title: fold it to a space so the title survives
                    // whole. In body text it is a line break.
                    if (inHeading)
                    {
                        _line.Append(' ');
                    }
                    else
                    {
                        FlushLine();
                    }

                    return;
                }

                if (tag.Equals("img", StringComparison.OrdinalIgnoreCase))
                {
                    AddImageRef(element.GetAttribute("src"));
                    return;
                }

                if (tag.Equals("image", StringComparison.OrdinalIgnoreCase))
                {
                    AddImageRef(element.GetAttribute("href") ?? element.GetAttribute("xlink:href"));
                    return;
                }

                var isHeading = HeadingTags.Contains(tag);
                if (isHeading && !_headingCaptured)
                {
                    // Capture the heading's whole text (all descendant
                    // text nodes, <br/> folded) as the title candidate,
                    // and emit it as one line so the line rules see the
                    // same complete title.
                    _headingCaptured = true;
                    var headingText = CaptureHeadingText(element);
                    _headingTitle = headingText;
                    FlushLine();
                    _linesBeforeHeading = Lines.Count;
                    if (headingText.Length > 0)
                    {
                        Lines.Add(headingText);
                    }

                    return;
                }

                var block = BlockTags.Contains(tag);
                if (block)
                {
                    FlushLine();
                }

                foreach (var child in element.ChildNodes)
                {
                    AppendNode(child, inHeading || isHeading);
                }

                if (block)
                {
                    FlushLine();
                }
            }

            private static string CaptureHeadingText(IElement heading)
            {
                var builder = new System.Text.StringBuilder();
                AppendHeadingText(heading, builder);
                // Collapse the folds: "第X章  章名" → "第X章 章名".
                return string.Join(' ', builder.ToString().Split(
                    [' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            }

            private static void AppendHeadingText(INode node, System.Text.StringBuilder builder)
            {
                if (node is IText text)
                {
                    builder.Append(text.Text.Replace('\u00A0', ' '));
                    return;
                }

                if (node is IElement element &&
                    element.TagName.Equals("br", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Append(' ');
                    return;
                }

                foreach (var child in node.ChildNodes)
                {
                    AppendHeadingText(child, builder);
                }
            }

            private void AddImageRef(string? source)
            {
                if (string.IsNullOrWhiteSpace(source))
                {
                    return;
                }

                var resolved = ResolvePath(_sectionDirectory, source.Trim());
                if (resolved.Length == 0)
                {
                    return;
                }

                ImageRefs[resolved] = ImageRefs.GetValueOrDefault(resolved) + 1;
            }

            private static string ResolvePath(string directory, string source)
            {
                var path = Uri.UnescapeDataString(source.Split('#')[0]);
                if (path.StartsWith('/'))
                {
                    return path[1..];
                }

                var parts = new List<string>();
                foreach (var segment in (directory + path).Split('/'))
                {
                    if (segment is "" or ".")
                    {
                        continue;
                    }

                    if (segment == "..")
                    {
                        if (parts.Count > 0)
                        {
                            parts.RemoveAt(parts.Count - 1);
                        }

                        continue;
                    }

                    parts.Add(segment);
                }

                return string.Join('/', parts);
            }

            private void FlushLine()
            {
                Lines.Add(_line.ToString().Trim());
                _line.Clear();
            }
        }
    }
}
