using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// Regression evidence for B2 fix round 4 (device report on the
/// B2-fix3 package, S23 Ultra): the reading page's top-left "‹" and
/// the system back gesture STILL could not leave the book.
///
/// The "‹" half is a structural trap in fix3's own design, verified
/// against the code before this round changed anything:
///
///  · ReaderView's top bar (which hosts "‹") starts IsVisible=False
///    and is shown only while the menu is shown (AnimateBar driven
///    by _menuShown, itself driven by IsMenuVisible). The button
///    therefore exists ONLY inside the menu layer.
///  · Fix3 wired its Click to the system-back layer rule:
///    CloseTopmostLayer() first (catalogue → settings → bookmarks →
///    menu), CloseBookAsync only when that returns false.
///  · With the menu open — the only state in which "‹" can be
///    pressed at all — CloseTopmostLayer ALWAYS finds the menu layer
///    and closes it (returning true), which hides the top bar and
///    the button with it. Reopening the menu and pressing "‹" again
///    repeats the exact same step. The book-close layer is
///    UNREACHABLE through this button by construction.
///
/// Fix: "‹" is a direct exit (CloseBookAsync, progress flushed
/// first — the same semantics as closing the book from anywhere
/// else); the layer walk remains the system-back / Esc rule only.
///
/// The second half of the round is defensive: CloseBookAsync ran
/// `await _progressTracker.FlushAsync()` UNGUARDED as its first
/// step, so any failure (or hang) in the progress write blocked
/// everything after it — DisposeSessions, the state reset and,
/// fatally, SessionClosed, the event the shell's IsReadingOpen flip
/// hangs on. The tests below inject a throwing progress save (a
/// pending record is enqueued by a same-chapter page turn, the
/// repository is then armed to throw) and assert the close chain
/// still completes end to end: at session level (SessionClosed
/// raised, book gone) and at shell level (the real
/// HandleBackRequested dispatch flips IsReadingOpen off and lands
/// back on the shelf).
/// </summary>
public sealed class ReaderExitChainHardeningTests
{
    static ReaderExitChainHardeningTests()
    {
        ReaderAvaloniaTestHost.EnsureInitialized();
    }

    // --------------------------------------- session-level chain

    [Fact]
    public async Task CloseBook_WithThrowingProgressFlush_StillClosesAndRaisesSessionClosed()
    {
        var repo = new FakeReaderRepository();
        var library = new FakeReaderLibrary();
        var bookId = Guid.NewGuid();
        var text = LongChapterText();
        repo.Books[bookId] = new ReaderBookRecord
        {
            Id = bookId,
            Title = "测试之书",
            Author = "测试作者",
            Format = ReaderFormats.Epub,
            TextPipelineVersion = TextPipeline.CurrentVersion,
        };
        repo.Chapters[bookId] =
        [
            new ReaderChapterRecord
            {
                BookId = bookId,
                Ordinal = 0,
                Title = "第一章 风暴",
                TitleSource = ReaderTitleSources.Toc,
                CharLength = text.Length,
                TextFileName = "0.txt",
            },
        ];
        library.Texts[(bookId, 0)] = text;

        var vm = new ReaderSessionViewModel(
            repo, library, new FakeSettingsService(), new FakeBrightnessService(),
            new FakeKeepScreenOnService(), new FakeImmersiveService());
        var sessionClosedRaised = false;
        vm.SessionClosed += () => sessionClosedRaised = true;

        vm.SetViewport(390, 844);
        await vm.OpenBookAsync(bookId);
        PumpToCompletion(vm);
        var layout = vm.CurrentLayout!;
        Assert.True(layout.Pages.Count > 1, "the test chapter must span multiple pages");

        // A same-chapter page turn enqueues a pending progress record
        // without flushing (paged mode merges turns inside the 500 ms
        // window) — the record CloseBookAsync's flush will meet.
        vm.OnTurnCommitted(layout, 1);

        // Arm the failure AFTER the enqueue, immediately before the
        // close, so the pending record is still in the tracker.
        repo.ThrowOnSaveProgress = true;

        // Old code: this await throws out of CloseBookAsync and
        // SessionClosed is never raised — the reader is trapped.
        await vm.CloseBookAsync();

        Assert.True(sessionClosedRaised, "SessionClosed must be raised even when the progress flush fails");
        Assert.False(vm.IsBookOpen);
    }

    // ------------------------------------------- shell-level chain

    [Fact]
    public async Task SystemBack_WithThrowingProgressFlush_StillFlipsTheShellBackToTheShelf()
    {
        var fixture = MobileShellFixture.Create();
        var bookId = fixture.SeedBook(chapterCount: 1);

        // Replace the seeded chapter's short text with a multi-page
        // one (the shell fixture's 600-char chapter may fit a single
        // page; a page turn is how a pending record gets enqueued).
        var text = LongChapterText();
        fixture.ReaderLibrary.Texts[(bookId, 0)] = text;
        fixture.ReaderRepository.Chapters[bookId][0].CharLength = text.Length;

        await fixture.OpenBookThroughShelfAsync(bookId);
        fixture.Session.SetViewport(390, 844);
        PumpToCompletion(fixture.Session);
        var layout = fixture.Session.CurrentLayout!;
        Assert.True(layout.Pages.Count > 1, "the test chapter must span multiple pages");
        fixture.Session.OnTurnCommitted(layout, 1);

        fixture.ReaderRepository.ThrowOnSaveProgress = true;

        // No reading layers are open, so the dispatch goes straight
        // to CloseBookAsync (fire-and-forget inside the shell). Old
        // code: the flush exception escapes into the unobserved task
        // and IsReadingOpen never flips — this wait times out.
        Assert.True(fixture.Shell.HandleBackRequested());
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.IsReadingOpen, "IsReadingOpen to flip off despite the failing flush");

        Assert.False(fixture.Session.IsBookOpen);
        Assert.True(fixture.Shell.IsReaderOpen);
    }

    // ------------------------------------------------------ helpers

    private static string LongChapterText()
    {
        var parts = new List<string>();
        for (var i = 0; i < 60; i++)
        {
            parts.Add($"第{i + 1}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰，凡人需要贸易和公平，所以产生了商业的信仰。");
        }

        return string.Join("\n", parts);
    }

    private static void PumpToCompletion(ReaderSessionViewModel vm)
    {
        var guard = 0;
        while (vm.NeedsPaginationPump && guard++ < 100_000)
        {
            vm.PumpPagination();
        }

        Assert.False(vm.NeedsPaginationPump, "pagination did not complete");
    }
}
