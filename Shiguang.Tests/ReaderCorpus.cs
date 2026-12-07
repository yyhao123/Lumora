using System.IO.Compression;
using System.Text;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>What a corpus book must satisfy after a full pipeline run.</summary>
internal sealed record CorpusExpectation(
    int? ExactChapters = null,
    int? MinChapters = null,
    string[]? TitlesContain = null,
    string[]? TitlesMustNotContain = null,
    bool TilingExact = true,
    double? MinTocConsistency = null,
    string[]? AllTextContains = null,
    string[]? AllTextMustNotContain = null,
    int? ExactSubstantiveImageChapters = null);

/// <summary>One corpus book: a deterministic writer + its expectations.</summary>
internal sealed record CorpusBook(
    string Name,
    string FileName,
    Action<string> Write,
    ReaderImportOptions? Options = null,
    CorpusExpectation? Expect = null,
    bool ExpectImportFailure = false);

/// <summary>
/// The B1 regression corpus (review hard gate): ≥20 TXT + ≥10 EPUB,
/// generated deterministically in-repo from base texts — Gutenberg-style
/// shapes plus every edge form the review and the 《黎明之剑》 trial
/// named: hard line breaks, \r-only, damaged bytes, untitled books,
/// GBK/UTF-8/UTF-16/Big5, ○ numerals, the two pinned false-positive
/// sentences, br-truncated titles, OEBPS-prefixed TOC paths,
/// continuation sections, an encrypted EPUB, a domestic-form EPUB.
/// The user's commercial sample book is NOT part of this corpus; it
/// runs only in the local acceptance checklist.
/// </summary>
internal static class ReaderCorpus
{
    private static readonly string[] Numerals =
        ["一", "二", "三", "四", "五", "六", "七", "八", "九", "十", "十一", "十二"];

    private const string Sentence = "江水向东流去，两岸的灯火一盏一盏亮起来，照着行人匆匆的脚步。";
    private const string SentenceB = "他站在桥头望了很久，直到夜色把最后一丝余晖也收了去，才转身往回走。";

    static ReaderCorpus()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    // ---------- text helpers ----------

    /// <summary>A run of body paragraphs (each already sentence-terminated).</summary>
    private static string[] Body(int paragraphs, int repeats = 3)
    {
        var result = new string[paragraphs];
        for (var i = 0; i < paragraphs; i++)
        {
            result[i] = string.Concat(Enumerable.Repeat(i % 2 == 0 ? Sentence : SentenceB, repeats));
        }

        return result;
    }

    /// <summary>Chinese numerals for 1..999 (corpus titles only — form matters, not canonical style).</summary>
    private static string ChineseNumber(int n)
    {
        string[] d = ["", "一", "二", "三", "四", "五", "六", "七", "八", "九"];
        if (n < 10)
        {
            return d[n];
        }

        if (n < 100)
        {
            var tens = n / 10;
            return (tens == 1 ? "十" : d[tens] + "十") + d[n % 10];
        }

        var hundreds = d[n / 100] + "百";
        var rest = n % 100;
        if (rest == 0)
        {
            return hundreds;
        }

        return rest < 10 ? hundreds + "零" + d[rest] : hundreds + ChineseNumber(rest);
    }

    /// <summary>Standard Chinese webnovel TXT: title line + indented paragraphs.</summary>
    private static string ChineseBook(int chapters, string newline = "\n", bool indent = true)
    {
        var pad = indent ? "　　" : string.Empty;
        var builder = new StringBuilder();
        for (var c = 0; c < chapters; c++)
        {
            var numeral = ChineseNumber(c + 1);
            builder.Append($"第{numeral}章 第{numeral}节的故事").Append(newline);
            foreach (var paragraph in Body(3))
            {
                builder.Append(pad).Append(paragraph).Append(newline);
            }
        }

        return builder.ToString();
    }

    private static Action<string> TxtBytes(Func<byte[]> bytes) => path => File.WriteAllBytes(path, bytes());

    private static Action<string> TxtText(string text, Encoding encoding) =>
        TxtBytes(() => encoding.GetBytes(text));

    private static Encoding Gbk => Encoding.GetEncoding("GBK");
    private static Encoding Big5 => Encoding.GetEncoding("Big5");

    // ---------- TXT corpus ----------

    public static IReadOnlyList<CorpusBook> TxtBooks()
    {
        var books = new List<CorpusBook>();

        books.Add(new("txt-utf8-standard", "utf8.txt",
            TxtText(ChineseBook(4), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 4, TitlesContain: ["第一章 第一节的故事", "第四章 第四节的故事"])));

        books.Add(new("txt-utf8-bom", "utf8bom.txt",
            TxtText(ChineseBook(3), new UTF8Encoding(true)),
            Expect: new(ExactChapters: 3)));

        books.Add(new("txt-gbk-standard", "gbk.txt",
            TxtText(ChineseBook(4), Gbk),
            Expect: new(ExactChapters: 4, TitlesContain: ["第二章 第二节的故事"])));

        books.Add(new("txt-utf16le-bom", "u16le.txt",
            TxtBytes(() => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(ChineseBook(3))]),
            Expect: new(ExactChapters: 3)));

        books.Add(new("txt-utf16be-bom", "u16be.txt",
            TxtBytes(() => [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(ChineseBook(3))]),
            Expect: new(ExactChapters: 3)));

        // Big5 cannot be auto-detected by the BOM/UTF-8/GBK rule (its
        // bytes are invalid UTF-8, so detection lands on GBK) — the
        // import screen's encoding override is the designed path
        // (review condition 5), and the corpus exercises exactly that.
        books.Add(new("txt-big5-with-override", "big5.txt",
            TxtText(ChineseBook(3), Big5),
            Options: new ReaderImportOptions { EncodingOverride = "big5" },
            Expect: new(ExactChapters: 3)));

        // Hard line breaks: every visual line is its own physical line,
        // none of them sentence-terminated until the paragraph ends.
        var hardBroken = new StringBuilder();
        for (var c = 0; c < 3; c++)
        {
            hardBroken.Append($"第{Numerals[c]}章 断行测试\n");
            hardBroken.Append("他推开门\n走进屋里\n把灯打开\n屋里很暗。\n");
            hardBroken.Append("第二天一早\n他就出门了\n再也没有回来。\n");
        }

        books.Add(new("txt-hard-line-breaks-merge-on", "hardbreak.txt",
            TxtText(hardBroken.ToString(), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 3,
                AllTextContains: ["他推开门走进屋里把灯打开屋里很暗。", "第二天一早他就出门了再也没有回来。"])));
        books.Add(new("txt-hard-line-breaks-merge-off", "hardbreak-off.txt",
            TxtText(hardBroken.ToString(), new UTF8Encoding(false)),
            Options: new ReaderImportOptions { MergeHardLineBreaks = false },
            Expect: new(ExactChapters: 3, AllTextMustNotContain: ["他推开门走进屋里把灯打开屋里很暗。"])));

        books.Add(new("txt-cr-only", "cronly.txt",
            TxtText(ChineseBook(3, "\r"), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 3, TitlesContain: ["第一章 第一节的故事"])));

        books.Add(new("txt-crlf", "crlf.txt",
            TxtText(ChineseBook(3, "\r\n"), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 3)));

        // Damaged: a large UTF-8 book truncated mid-character at the
        // tail (past the detector's 256KB head sample, so detection
        // still lands on UTF-8). The dangling bytes decode to U+FFFD,
        // whose 3-byte re-encoding cannot reconcile with the 2 bytes
        // on disk — the tiling check must flag the file as damaged
        // instead of silently garbling past it.
        books.Add(new("txt-damaged-bytes", "damaged.txt",
            TxtBytes(() =>
            {
                var text = ChineseBook(300).TrimEnd('\n');
                var good = new UTF8Encoding(false).GetBytes(text);
                return good[..^1]; // drop the last byte of the final 。
            }),
            Expect: new(ExactChapters: 300, TilingExact: false)));

        books.Add(new("txt-untitled-small", "untitled.txt",
            TxtText(string.Join("\n", Body(4).Select(p => "　　" + p)) + "\n", new UTF8Encoding(false)),
            Expect: new(ExactChapters: 1, TitlesContain: ["卷首"])));

        // Untitled long book: pseudo-chapter splitting at paragraph
        // boundaries once the (test-lowered) threshold passes.
        var longUntitled = string.Join("\n", Body(40, 6).Select(p => "　　" + p)) + "\n";
        books.Add(new("txt-untitled-long-pseudo-split", "longuntitled.txt",
            TxtText(longUntitled, new UTF8Encoding(false)),
            Options: new ReaderImportOptions { PseudoChapterThreshold = 800 },
            Expect: new(MinChapters: 3, TitlesContain: ["卷首", "第 2 节"])));

        // ○/〇 and full-width numerals in headings.
        var circle = new StringBuilder();
        circle.Append("第〇章 零的故事\n");
        foreach (var p in Body(2)) circle.Append("　　").Append(p).Append('\n');
        circle.Append("第二五章 全角数字\n");
        foreach (var p in Body(2)) circle.Append("　　").Append(p).Append('\n');
        circle.Append("第壹章 大写数字\n");
        foreach (var p in Body(2)) circle.Append("　　").Append(p).Append('\n');
        books.Add(new("txt-circle-and-fullwidth-numerals", "circle.txt",
            TxtText(circle.ToString(), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 3, TitlesContain: ["第〇章 零的故事", "第二五章 全角数字", "第壹章 大写数字"])));

        // The two pinned false positives from the 《黎明之剑》 trial:
        // prose sentences that must NOT split chapters.
        var falsePositives = new StringBuilder();
        falsePositives.Append("第一章 真正的开始\n");
        foreach (var p in Body(2)) falsePositives.Append("　　").Append(p).Append('\n');
        falsePositives.Append("　　他忽然想起一件事，问道：“第一部魔影剧，是要面向大众的吗？”\n");
        falsePositives.Append("　　先生摇头，说：“第七章第十七条是什么？早已不作数了。”\n");
        foreach (var p in Body(2)) falsePositives.Append("　　").Append(p).Append('\n');
        falsePositives.Append("第二章 继续前行\n");
        foreach (var p in Body(2)) falsePositives.Append("　　").Append(p).Append('\n');
        books.Add(new("txt-false-positive-sentences", "falsepos.txt",
            TxtText(falsePositives.ToString(), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 2,
                AllTextContains: ["第一部魔影剧，是要面向大众的吗？", "第七章第十七条是什么？"])));

        // English Gutenberg shape (digits and roman numerals).
        var english = new StringBuilder();
        english.Append("Chapter 1\n");
        english.Append("It was a bright cold day in April, and the clocks were striking thirteen.\n");
        english.Append("The hallway smelt of boiled cabbage and old rag mats.\n");
        english.Append("Chapter 2\n");
        english.Append("It was a bright cold day in April, and the clocks were striking thirteen.\n");
        english.Append("The hallway smelt of boiled cabbage and old rag mats.\n");
        english.Append("Chapter III\n");
        english.Append("It was a bright cold day in April, and the clocks were striking thirteen.\n");
        english.Append("The hallway smelt of boiled cabbage and old rag mats.\n");

        books.Add(new("txt-english-chapters", "english.txt",
            TxtText(english.ToString(), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 3, TitlesContain: ["Chapter 1", "Chapter III"])));

        // Volume dividers + prologue/epilogue forms.
        var volumes = new StringBuilder();
        volumes.Append("楔子\n");
        foreach (var p in Body(2)) volumes.Append("　　").Append(p).Append('\n');
        volumes.Append("第一卷 风起\n");
        volumes.Append("第一章 出发\n");
        foreach (var p in Body(2)) volumes.Append("　　").Append(p).Append('\n');
        volumes.Append("第二章 到达\n");
        foreach (var p in Body(2)) volumes.Append("　　").Append(p).Append('\n');
        volumes.Append("第二卷 云涌\n");
        volumes.Append("第三章 转折\n");
        foreach (var p in Body(2)) volumes.Append("　　").Append(p).Append('\n');
        volumes.Append("后记\n");
        foreach (var p in Body(1)) volumes.Append("　　").Append(p).Append('\n');
        books.Add(new("txt-volumes-prologue-epilogue", "volumes.txt",
            TxtText(volumes.ToString(), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 7, TitlesContain: ["楔子", "第一卷 风起", "后记"])));

        // BOM-less UTF-16LE: auto-detection cannot read it (NUL bytes
        // are valid UTF-8), the import-time override can (ruling 4.2).
        books.Add(new("txt-utf16le-nobom-with-override", "u16nobom.txt",
            TxtBytes(() => new UnicodeEncoding(false, false).GetBytes(ChineseBook(3))),
            Options: new ReaderImportOptions { EncodingOverride = "utf-16" },
            Expect: new(ExactChapters: 3, TitlesContain: ["第一章 第一节的故事"])));

        // One giant line (well past the 256K safety valve): must not
        // hang or corrupt the tiling; headings around it still split.
        var giant = new StringBuilder();
        giant.Append("第一章 巨行之前\n");
        giant.Append("　　").Append(Sentence).Append('\n');
        giant.Append(new string('长', 300_000)).Append('。').Append('\n');
        giant.Append("第二章 巨行之后\n");
        giant.Append("　　").Append(Sentence).Append('\n');
        // The giant paragraph also trips the pseudo-chapter threshold:
        // chapter 1 is cut at the safety valve, its continuation
        // carries the （续） marker, then chapter 2 splits normally.
        books.Add(new("txt-giant-single-line", "giant.txt",
            TxtText(giant.ToString(), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 3, TitlesContain: ["第一章 巨行之前（续）", "第二章 巨行之后"])));

        // Whitespace-only file: one empty front chapter, no crash.
        books.Add(new("txt-near-empty", "empty.txt",
            TxtText("　\n\n　　\n", new UTF8Encoding(false)),
            Expect: new(ExactChapters: 1)));

        // ASCII-space indentation also counts as indentation (no merge
        // across paragraph starts).
        var spaceIndent = new StringBuilder();
        spaceIndent.Append("第一章 空格缩进\n");
        spaceIndent.Append("    他走了过去\n    坐了下来。\n");
        spaceIndent.Append("    天已经黑了\n    灯亮了起来。\n");
        books.Add(new("txt-space-indent", "spaceindent.txt",
            TxtText(spaceIndent.ToString(), new UTF8Encoding(false)),
            Expect: new(ExactChapters: 1, AllTextMustNotContain: ["他走了过去坐了下来"])));

        return books;
    }

    // ---------- EPUB helpers ----------

    private sealed record EpubSection(string Href, string BodyHtml);

    private static void AddEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void AddEntryBytes(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Builds an EPUB with the OPF under OEBPS/ (the domestic/sample
    /// shape: navigation content paths come back carrying the OEBPS/
    /// prefix while reading-order keys do not).
    /// </summary>
    private static Action<string> Epub(
        IReadOnlyList<EpubSection> sections,
        IReadOnlyList<(string Href, string Title)>? ncx = null,
        bool epub3Nav = false,
        string bookTitle = "语料测试书",
        string author = "佚名",
        Action<ZipArchive>? extra = null)
    {
        return path =>
        {
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
            AddEntryBytes(zip, "mimetype", "application/epub+zip"u8.ToArray());
            AddEntry(zip, "META-INF/container.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                  <rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
                </container>
                """);

            var manifest = new StringBuilder();
            var spine = new StringBuilder();
            for (var i = 0; i < sections.Count; i++)
            {
                manifest.Append($"<item id=\"s{i}\" href=\"{sections[i].Href}\" media-type=\"application/xhtml+xml\"/>");
                spine.Append($"<itemref idref=\"s{i}\"/>");
            }

            if (ncx is not null)
            {
                manifest.Append("<item id=\"ncx\" href=\"toc.ncx\" media-type=\"application/x-dtbncx+xml\"/>");
            }

            if (epub3Nav)
            {
                manifest.Append("<item id=\"nav\" href=\"nav.xhtml\" media-type=\"application/xhtml+xml\" properties=\"nav\"/>");
            }

            AddEntry(zip, "OEBPS/content.opf", $"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://www.idpf.org/2007/opf" unique-identifier="bookid" version="{(epub3Nav ? "3.0" : "2.0")}">
                  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                    <dc:identifier id="bookid">urn:uuid:corpus</dc:identifier>
                    <dc:title>{bookTitle}</dc:title>
                    <dc:creator>{author}</dc:creator>
                    <dc:language>zh-CN</dc:language>
                  </metadata>
                  <manifest>{manifest}</manifest>
                  <spine{(ncx is not null ? " toc=\"ncx\"" : string.Empty)}>{spine}</spine>
                </package>
                """);

            if (ncx is not null)
            {
                var navPoints = new StringBuilder();
                for (var i = 0; i < ncx.Count; i++)
                {
                    navPoints.Append($"""
                        <navPoint id="n{i}" playOrder="{i + 1}"><navLabel><text>{ncx[i].Title}</text></navLabel><content src="{ncx[i].Href}"/></navPoint>
                        """);
                }

                AddEntry(zip, "OEBPS/toc.ncx", $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
                      <head><meta name="dtb:uid" content="urn:uuid:corpus"/></head>
                      <docTitle><text>{bookTitle}</text></docTitle>
                      <navMap>{navPoints}</navMap>
                    </ncx>
                    """);
            }

            if (epub3Nav)
            {
                var items = new StringBuilder();
                foreach (var section in sections)
                {
                    // The nav book reuses the section heading text as its labels.
                    var label = section.BodyHtml.Contains("<h2>")
                        ? section.BodyHtml.Split("<h2>")[1].Split("</h2>")[0].Replace("<br/>", " ")
                        : section.Href;
                    items.Append($"<li><a href=\"{section.Href}\">{label}</a></li>");
                }

                AddEntry(zip, "OEBPS/nav.xhtml", $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops">
                      <head><title>目录</title></head>
                      <body><nav epub:type="toc"><ol>{items}</ol></nav></body>
                    </html>
                    """);
            }

            foreach (var section in sections)
            {
                AddEntry(zip, "OEBPS/" + section.Href, $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <html xmlns="http://www.w3.org/1999/xhtml">
                      <head><title>节</title></head>
                      <body>{section.BodyHtml}</body>
                    </html>
                    """);
            }

            extra?.Invoke(zip);
        };
    }

    private static string SectionBody(string heading, int paragraphs = 2, string extraHtml = "")
    {
        var builder = new StringBuilder();
        if (heading.Length > 0)
        {
            builder.Append($"<h2>{heading}</h2>");
        }

        foreach (var p in Body(paragraphs))
        {
            builder.Append($"<p>{p}</p>");
        }

        builder.Append(extraHtml);
        return builder.ToString();
    }

    // ---------- EPUB corpus ----------

    public static IReadOnlyList<CorpusBook> EpubBooks()
    {
        var books = new List<CorpusBook>();

        // Full-TOC book, OEBPS prefix shape: TOC titles must land 100%.
        var tocSections = new List<EpubSection>();
        var tocEntries = new List<(string, string)>();
        for (var c = 0; c < 4; c++)
        {
            var title = $"第{Numerals[c]}章 第{Numerals[c]}节的故事";
            tocSections.Add(new($"Text/c{c}.xhtml", SectionBody(title)));
            tocEntries.Add(($"Text/c{c}.xhtml", title));
        }

        books.Add(new("epub-full-toc-oebps-prefix", "fulltoc.epub",
            Epub(tocSections, tocEntries, bookTitle: "全目录之书", author: "测试作者"),
            Expect: new(ExactChapters: 4, MinTocConsistency: 1.0,
                TitlesContain: ["第一章 第一节的故事", "第四章 第四节的故事"])));

        // <br/> inside the heading: the chapter name must survive whole.
        var brSections = new List<EpubSection>();
        var brToc = new List<(string, string)>();
        for (var c = 0; c < 3; c++)
        {
            var title = $"第{Numerals[c]}章 第{Numerals[c]}节的故事";
            brSections.Add(new($"Text/b{c}.xhtml", SectionBody($"第{Numerals[c]}章<br/>第{Numerals[c]}节的故事")));
            brToc.Add(($"Text/b{c}.xhtml", title));
        }

        books.Add(new("epub-br-titles", "brtitles.epub",
            Epub(brSections, brToc),
            Expect: new(ExactChapters: 3, MinTocConsistency: 1.0,
                TitlesContain: ["第一章 第一节的故事", "第三章 第三节的故事"])));

        // Continuation: the middle section has no heading and no TOC
        // entry — it flows into chapter 1; chapter count == TOC count.
        var contSections = new List<EpubSection>
        {
            new("Text/k0.xhtml", SectionBody("第一章 开端")),
            new("Text/k1.xhtml", SectionBody("", 3)),
            new("Text/k2.xhtml", SectionBody("第二章 发展")),
        };
        books.Add(new("epub-continuation-merge", "continuation.epub",
            Epub(contSections, [("Text/k0.xhtml", "第一章 开端"), ("Text/k2.xhtml", "第二章 发展")]),
            Expect: new(ExactChapters: 2, MinTocConsistency: 1.0)));

        // Book-first section without TOC/heading: first-line fallback.
        var firstLineSections = new List<EpubSection>
        {
            new("Text/f0.xhtml", "<p>很久很久以前</p><p>" + Sentence + "</p>"),
            new("Text/f1.xhtml", SectionBody("第一章 正式开始")),
        };
        books.Add(new("epub-firstline-fallback", "firstline.epub",
            Epub(firstLineSections, [("Text/f1.xhtml", "第一章 正式开始")]),
            Expect: new(ExactChapters: 2, TitlesContain: ["很久很久以前", "第一章 正式开始"])));

        // Book-first section, first line is a full sentence: 「卷首」.
        var frontSections = new List<EpubSection>
        {
            new("Text/g0.xhtml", "<p>" + Sentence + SentenceB + "</p>"),
            new("Text/g1.xhtml", SectionBody("第一章 正式开始")),
        };
        books.Add(new("epub-front-fallback", "front.epub",
            Epub(frontSections, [("Text/g1.xhtml", "第一章 正式开始")]),
            Expect: new(ExactChapters: 2, TitlesContain: ["卷首"])));

        // Encrypted EPUB: encryption.xml present → explicit rejection.
        books.Add(new("epub-encrypted-rejected", "encrypted.epub",
            Epub([new EpubSection("Text/e0.xhtml", SectionBody("第一章 密文"))],
                extra: zip => AddEntry(zip, "META-INF/encryption.xml", """
                    <?xml version="1.0" encoding="utf-8"?>
                    <encryption xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                      <EncryptedData xmlns="http://www.w3.org/2001/04/xmlenc#">
                        <EncryptionMethod Algorithm="http://www.w3.org/2001/04/xmlenc#aes128-cbc"/>
                        <CipherData><CipherReference URI="OEBPS/Text/e0.xhtml"/></CipherData>
                      </EncryptedData>
                    </encryption>
                    """)),
            ExpectImportFailure: true));

        // EPUB 3 navigation document instead of an NCX.
        var navSections = new List<EpubSection>();
        for (var c = 0; c < 3; c++)
        {
            navSections.Add(new($"Text/n{c}.xhtml", SectionBody($"第{Numerals[c]}章 导航之书")));
        }

        books.Add(new("epub3-nav", "epub3nav.epub",
            Epub(navSections, epub3Nav: true),
            Expect: new(ExactChapters: 3, MinTocConsistency: 1.0,
                TitlesContain: ["第一章 导航之书"])));

        // Decorative vs substantive images: a header image referenced
        // by all 12 chapters is furniture; the single illustration is
        // content. Exactly one chapter may report a substantive image.
        var imageSections = new List<EpubSection>();
        var imageToc = new List<(string, string)>();
        for (var c = 0; c < 12; c++)
        {
            var title = $"第{Numerals[c]}章 配图测试";
            var extra = "<p><img src=\"../Images/deco.png\"/></p>";
            if (c == 5)
            {
                extra += "<p><img src=\"../Images/illo.png\"/></p>";
            }

            imageSections.Add(new($"Text/i{c}.xhtml", SectionBody(title, 2, extra)));
            imageToc.Add(($"Text/i{c}.xhtml", title));
        }

        books.Add(new("epub-decorative-vs-substantive", "images.epub",
            Epub(imageSections, imageToc, extra: zip =>
            {
                AddEntryBytes(zip, "OEBPS/Images/deco.png", [0x89, 0x50, 0x4E, 0x47]);
                AddEntryBytes(zip, "OEBPS/Images/illo.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A]);
            }),
            Expect: new(ExactChapters: 12, ExactSubstantiveImageChapters: 1)));

        // Domestic form: numbered file names, mid-chapter section
        // splits (continuation), NCX titles complete with names.
        var domesticSections = new List<EpubSection>();
        var domesticToc = new List<(string, string)>();
        for (var c = 0; c < 3; c++)
        {
            var title = $"第{Numerals[c]}章 国内形态第{Numerals[c]}节";
            domesticSections.Add(new($"chapter_{c * 2 + 1:D4}.xhtml", SectionBody(title)));
            domesticSections.Add(new($"chapter_{c * 2 + 2:D4}.xhtml", SectionBody("", 3)));
            domesticToc.Add(($"chapter_{c * 2 + 1:D4}.xhtml", title));
        }

        books.Add(new("epub-domestic-form", "domestic.epub",
            Epub(domesticSections, domesticToc),
            Expect: new(ExactChapters: 3, MinTocConsistency: 1.0,
                TitlesContain: ["第二章 国内形态第二节"],
                TitlesMustNotContain: [".xhtml"])));

        // Headings only, no TOC at all.
        var headingSections = new List<EpubSection>();
        for (var c = 0; c < 3; c++)
        {
            headingSections.Add(new($"Text/h{c}.xhtml", SectionBody($"第{Numerals[c]}章 无目录之书")));
        }

        books.Add(new("epub-headings-no-toc", "notoc.epub",
            Epub(headingSections),
            Expect: new(ExactChapters: 3, TitlesContain: ["第二章 无目录之书"])));

        // No headings, no TOC, long first lines: pseudo/section titles,
        // and never a file name in the catalogue.
        var bareSections = new List<EpubSection>
        {
            new("Text/z0.xhtml", "<p>" + Sentence + "</p><p>" + SentenceB + "</p>"),
            new("Text/z1.xhtml", "<p>" + SentenceB + "</p><p>" + Sentence + "</p>"),
        };
        // Both sections are untitled and TOC-less, so the
        // continuation rule (review condition 3) merges them into a
        // single chapter — section boundaries without any title
        // signal are invisible by design. The catalogue must still
        // never show a file name as a title.
        books.Add(new("epub-bare-sections", "bare.epub",
            Epub(bareSections),
            Expect: new(ExactChapters: 1, TitlesMustNotContain: [".xhtml", "z0", "z1"])));

        // Corrupt container: not a zip at all → friendly failure.
        books.Add(new("epub-corrupt", "corrupt.epub",
            path => File.WriteAllBytes(path, "this is not an epub"u8.ToArray()),
            ExpectImportFailure: true));

        return books;
    }
}
