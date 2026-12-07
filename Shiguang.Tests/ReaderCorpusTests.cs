using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// The B1 corpus hard gate: every generated book runs the full
/// production pipeline and must meet its expectations. Also pins the
/// acceptance metric the plan adds — title↔TOC consistency: for
/// corpus books that carry a TOC, the gate is ≥ 0.95 (the corpus
/// books are well-formed, so the measured value should be 1.0; the
/// threshold leaves room for real-world TOC quirks without letting
/// the 《黎明之剑》 failure mode — 0% — ever pass again).
/// </summary>
public sealed class ReaderCorpusTests
{
    public static IEnumerable<object[]> TxtCorpus() =>
        ReaderCorpus.TxtBooks().Select(book => new object[] { book.Name });

    public static IEnumerable<object[]> EpubCorpus() =>
        ReaderCorpus.EpubBooks().Select(book => new object[] { book.Name });

    [Fact]
    public void Corpus_MeetsTheHardGateSizes()
    {
        Assert.True(ReaderCorpus.TxtBooks().Count >= 20, $"TXT corpus has {ReaderCorpus.TxtBooks().Count} books, gate is 20");
        Assert.True(ReaderCorpus.EpubBooks().Count >= 10, $"EPUB corpus has {ReaderCorpus.EpubBooks().Count} books, gate is 10");
    }

    [Theory]
    [MemberData(nameof(TxtCorpus))]
    public async Task TxtBook_PassesPipeline(string name)
    {
        var book = ReaderCorpus.TxtBooks().Single(candidate => candidate.Name == name);
        await RunAndAssertAsync(book);
    }

    [Theory]
    [MemberData(nameof(EpubCorpus))]
    public async Task EpubBook_PassesPipeline(string name)
    {
        var book = ReaderCorpus.EpubBooks().Single(candidate => candidate.Name == name);
        await RunAndAssertAsync(book);
    }

    private static async Task RunAndAssertAsync(CorpusBook book)
    {
        var directory = Directory.CreateTempSubdirectory("shiguang-corpus-");
        try
        {
            var path = Path.Combine(directory.FullName, book.FileName);
            book.Write(path);
            var options = book.Options ?? new ReaderImportOptions();
            var drafts = new List<ReaderChapterDraft>();

            if (book.ExpectImportFailure)
            {
                var exception = await Assert.ThrowsAsync<ReaderImportException>(() =>
                    ReaderBookPipeline.RunAsync(path, options, drafts.Add));
                Assert.False(string.IsNullOrWhiteSpace(exception.Message), $"{book.Name}: failure must carry a user-facing message");
                return;
            }

            var result = await ReaderBookPipeline.RunAsync(path, options, drafts.Add);
            var expect = book.Expect ?? new CorpusExpectation();

            // Global invariants for every book, whatever its shape.
            Assert.True(drafts.Count >= 1, $"{book.Name}: no chapters produced");
            Assert.Equal(drafts.Count, result.ChapterCount);
            Assert.All(drafts, draft =>
            {
                Assert.False(draft.Title.Contains(".xhtml", StringComparison.OrdinalIgnoreCase),
                    $"{book.Name}: file name leaked into the catalogue as a title: {draft.Title}");
                Assert.False(draft.Title.Contains(".html", StringComparison.OrdinalIgnoreCase),
                    $"{book.Name}: file name leaked into the catalogue as a title: {draft.Title}");
                Assert.False(string.IsNullOrWhiteSpace(draft.Title), $"{book.Name}: empty chapter title");
            });

            if (expect.ExactChapters is { } exact)
            {
                Assert.True(drafts.Count == exact, $"{book.Name}: expected {exact} chapters, got {drafts.Count}");
            }

            if (expect.MinChapters is { } min)
            {
                Assert.True(drafts.Count >= min, $"{book.Name}: expected at least {min} chapters, got {drafts.Count}");
            }

            foreach (var fragment in expect.TitlesContain ?? [])
            {
                Assert.True(drafts.Any(draft => draft.Title.Contains(fragment, StringComparison.Ordinal)),
                    $"{book.Name}: no chapter title contains 「{fragment}」 (titles: {string.Join(" | ", drafts.Select(d => d.Title))})");
            }

            foreach (var fragment in expect.TitlesMustNotContain ?? [])
            {
                Assert.All(drafts, draft => Assert.False(
                    draft.Title.Contains(fragment, StringComparison.Ordinal),
                    $"{book.Name}: title 「{draft.Title}」 must not contain 「{fragment}」"));
            }

            var allText = string.Concat(drafts.Select(draft => draft.Text));
            foreach (var fragment in expect.AllTextContains ?? [])
            {
                Assert.True(allText.Contains(fragment, StringComparison.Ordinal),
                    $"{book.Name}: chapter texts do not contain 「{fragment}」");
            }

            foreach (var fragment in expect.AllTextMustNotContain ?? [])
            {
                Assert.False(allText.Contains(fragment, StringComparison.Ordinal),
                    $"{book.Name}: chapter texts must not contain 「{fragment}」");
            }

            Assert.True(result.TilingExact == expect.TilingExact,
                $"{book.Name}: tiling exact = {result.TilingExact}, expected {expect.TilingExact}");

            if (expect.MinTocConsistency is { } minRate)
            {
                var rate = result.TocEntryCount is > 0
                    ? (double)(result.TocMatchedCount ?? 0) / result.TocEntryCount.Value
                    : (double?)null;
                Assert.True(rate is not null, $"{book.Name}: expected a TOC but the pipeline found none");
                Assert.True(rate!.Value >= minRate,
                    $"{book.Name}: TOC consistency {rate.Value:P0} below gate {minRate:P0} (matched {result.TocMatchedCount}/{result.TocEntryCount})");
            }

            if (expect.ExactSubstantiveImageChapters is { } substantiveChapters)
            {
                var bookWide = ReaderImageClassifier.AggregateBookWideRefs(drafts);
                var actual = drafts.Count(draft => ReaderImageClassifier.SubstantiveCount(draft, bookWide) > 0);
                Assert.True(actual == substantiveChapters,
                    $"{book.Name}: {actual} chapters carry substantive images, expected {substantiveChapters}");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
