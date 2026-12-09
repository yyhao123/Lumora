using Shiguang.Core.Entities;

namespace Shiguang.Core.Reader;

/// <summary>
/// Shared chapter assembly for both pipelines: lines flow in, finished
/// chapters come out through the sink. Owns the three behaviours both
/// formats must share —
/// 1. heading lines open a new chapter (the heading line is the
///    chapter's first line);
/// 2. pseudo-chapter splitting: a chapter growing past the size
///    threshold is cut at the next paragraph boundary (review R10), so
///    an untitled whole-book file can never become one giant chapter;
/// 3. title resolution with the review's fallback discipline: a real
///    title (TOC / heading) wins; continuations of a titled chapter
///    carry its title + （续）; untitled runs get 「第 N 节」; the very
///    first chunk falls back to its first short line or 「卷首」.
///    A file name is NEVER used as a title (review condition 3).
///
/// EPUB section handling rides on <see cref="BeginSection"/>: a
/// section with a TOC (or heading-element) title closes the open
/// chapter and lends its title to the next one; a section with neither
/// simply flows into the open chapter — that IS the continuation-merge
/// rule (review condition 3), implemented as the absence of a flush.
/// </summary>
public sealed class ChapterAssembler
{
    private static readonly IReadOnlyDictionary<string, int> NoImages =
        new Dictionary<string, int>();

    private readonly ReaderImportOptions _options;
    private readonly ChapterHeadingRules _rules;
    private readonly Action<ReaderChapterDraft> _sink;

    private readonly List<string> _lines = [];
    private readonly Dictionary<string, int> _imageRefs = [];
    private int _chars;
    private string? _pendingTitle;
    private string _pendingTitleSource = ReaderTitleSources.Heading;
    private bool _pendingFromSection;
    private int _linesAtSectionStart;
    private bool _suppressNextHeadingSplit;
    private string? _lastLine;
    private string? _lastRealTitle;

    public ChapterAssembler(ReaderImportOptions options, ChapterHeadingRules rules, Action<ReaderChapterDraft> sink)
    {
        _options = options;
        _rules = rules;
        _sink = sink;
    }

    public int EmittedCount { get; private set; }

    public int TotalChars { get; private set; }

    /// <summary>
    /// Marks the start of an EPUB section. With a title: the open
    /// chapter closes and the title is lent to the chapter this section
    /// starts; the section's own first heading line (the same title in
    /// another form) will not split again. Without a title: nothing
    /// happens — the section's lines merge into the open chapter.
    /// </summary>
    public void BeginSection(string? title, string titleSource)
    {
        if (title is null)
        {
            _pendingFromSection = false;
            return;
        }

        FlushChapter();
        _pendingTitle = title;
        _pendingTitleSource = titleSource;
        _pendingFromSection = true;
        _linesAtSectionStart = _lines.Count;
        _suppressNextHeadingSplit = true;
    }

    /// <summary>
    /// Ends an EPUB section: if the section contributed no lines, a
    /// title lent by <see cref="BeginSection"/> is withdrawn again (an
    /// empty cover section must not lend its TOC title to the next
    /// section's first chapter).
    /// </summary>
    public void EndSection()
    {
        if (_pendingFromSection && _lines.Count == _linesAtSectionStart)
        {
            _pendingTitle = null;
            _suppressNextHeadingSplit = false;
        }

        _pendingFromSection = false;
    }

    /// <summary>Attributes image references to the chapter currently being assembled.</summary>
    public void AddImageRefs(IReadOnlyDictionary<string, int> refs)
    {
        foreach (var (path, count) in refs)
        {
            _imageRefs[path] = _imageRefs.GetValueOrDefault(path) + count;
        }
    }

    public void AddLine(string line)
    {
        var isBlank = string.IsNullOrWhiteSpace(line);
        if (!isBlank && _suppressNextHeadingSplit)
        {
            // First content line of a titled section: it IS the title
            // in text form; it must not open a second chapter.
            _suppressNextHeadingSplit = false;
        }
        else if (!isBlank && _rules.IsChapterHeading(line, out var heading))
        {
            FlushChapter();
            _pendingTitle = heading;
            _pendingTitleSource = ReaderTitleSources.Heading;
        }

        _lines.Add(line);
        _chars += line.Length + 1;

        if (_chars > _options.PseudoChapterThreshold &&
            (IsParagraphBoundary(_lastLine, line) || _chars > _options.PseudoChapterThreshold * 3))
        {
            FlushChapter();
        }

        _lastLine = line;
    }

    public void Finish()
    {
        FlushChapter();
        if (EmittedCount == 0)
        {
            // A content-free book (whitespace-only TXT, all-empty
            // EPUB) still gets its single front chapter: the library
            // invariant is that every imported book has a catalogue
            // with at least one entry.
            EmittedCount++;
            // 「卷首」 is stored on the book (and copied onto bookmarks and excerpts).
            // It is not a UI label, so it is not translated.
            _sink(new ReaderChapterDraft("卷首", ReaderTitleSources.Front, string.Empty, NoImages));
        }
    }

    public void FlushChapter()
    {
        var text = ReaderTextNormalizer.BuildChapterText(_lines, _options.MergeHardLineBreaks);
        _lines.Clear();
        _chars = 0;
        _lastLine = null;
        if (text.Length == 0)
        {
            // No text: nothing is emitted, and any image refs stay
            // pending for the next real chapter (an image-only cover
            // section's picture belongs to whatever follows, counted
            // once — the sample archive's per-section attribution rule).
            return;
        }

        string title;
        string source;
        if (_pendingTitle is not null)
        {
            title = _pendingTitle;
            source = _pendingTitleSource;
        }
        else if (EmittedCount == 0)
        {
            var firstLine = text.Split('\n')[0];
            if (firstLine.Length is > 0 and <= 40)
            {
                title = firstLine;
                source = ReaderTitleSources.FirstLine;
            }
            else
            {
                title = "卷首"; // stored with the book, not a UI label
                source = ReaderTitleSources.Front;
            }
        }
        else if (_lastRealTitle is not null)
        {
            // Continuation and numbered section titles are stored with the book.
            title = _lastRealTitle + "（续）";
            source = ReaderTitleSources.Pseudo;
        }
        else
        {
            title = $"第 {EmittedCount + 1} 节";
            source = ReaderTitleSources.Pseudo;
        }

        if (source is ReaderTitleSources.Heading or ReaderTitleSources.Toc)
        {
            _lastRealTitle = title;
        }

        _pendingTitle = null;
        _pendingFromSection = false;
        _suppressNextHeadingSplit = false;

        var refs = _imageRefs.Count == 0
            ? NoImages
            : new Dictionary<string, int>(_imageRefs);
        _imageRefs.Clear();

        EmittedCount++;
        TotalChars += text.Length;
        _sink(new ReaderChapterDraft(title, source, text, refs));
    }

    /// <summary>
    /// A paragraph boundary for pseudo-splitting: a blank line, an
    /// indented line (a new paragraph in hard-wrapped text), or a line
    /// following one that ended with sentence-final punctuation (every
    /// line in modern one-line-per-paragraph text).
    /// </summary>
    private static bool IsParagraphBoundary(string? previousLine, string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return true;
        }

        if (line[0] is ' ' or '\t' or '　')
        {
            return true;
        }

        return previousLine is not null &&
               previousLine.TrimEnd() is { Length: > 0 } trimmed &&
               trimmed[^1] is '。' or '！' or '？' or '…' or '」' or '』' or '”' or '.' or '!' or '?';
    }
}
