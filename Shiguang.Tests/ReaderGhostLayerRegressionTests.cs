using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// Regression evidence for the reader close-out batch (2026-12-07):
/// the device report on the B2-fix4 package was that the native
/// side-swipe back closed the reading menu on the first press but
/// the second press — the one that should leave the book for the
/// shelf — visibly did nothing, while the top-bar ‹ (which calls
/// CloseBookAsync directly, bypassing the layer walk) worked.
///
/// The audit behind these tests covered every set/clear path of the
/// four layer flags the walk consults (IsCatalogueOpen,
/// IsSettingsOpen, IsBookmarksOpen, IsMenuVisible), the view's
/// Refresh sync and panel animations (which never touch VM flags),
/// the shell dispatch and the ShellBackNavigation bridge. The plain
/// menu walk was already sound (pinned by
/// ReaderShellBackChainTests and the first test below). What the
/// audit DID find were layer-state asymmetries of exactly the
/// "flag true, UI not actually presented" shape:
///
///  · OpenCatalogue replaced the whole menu unit (it clears
///    IsMenuVisible) but left IsSettingsOpen / IsBookmarksOpen
///    dangling: while the full-screen catalogue covers the screen
///    those flags claim a sheet is open that is nowhere visible,
///    and after the catalogue closes the walk spends a press on
///    the phantom sheet before it can reach the book.
///
///  · The two menu sheets were not mutually exclusive: opening the
///    bookmarks drawer left the settings flag set (and vice
///    versa), although the sheets are alternatives on the same
///    menu row and only the last-opened one is ever presented
///    (z-order in ReaderView.axaml). The walk's order (settings
///    before bookmarks) could then spend a press closing the
///    covered, invisible sheet — a press with no visible effect.
///
///  · OpenBookAsync never reset the layer flags: a book must
///    always start layer-free, whatever state a previous abnormal
///    path left behind.
///
/// Each fix is pinned by a test that fails on the pre-fix code.
/// </summary>
public sealed class ReaderGhostLayerRegressionTests
{
    static ReaderGhostLayerRegressionTests() => ReaderAvaloniaTestHost.EnsureInitialized();

    // ------------------------------------------------------------ fixture

    private sealed class Fixture
    {
        public required ReaderSessionViewModel Vm { get; init; }
        public required Guid BookId { get; init; }
    }

    private static Fixture CreateFixture()
    {
        var repo = new FakeReaderRepository();
        var library = new FakeReaderLibrary();
        var bookId = Guid.NewGuid();
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < 3; i++)
        {
            var text = string.Join("\n", Enumerable.Range(1, 30).Select(
                p => $"第{i + 1}章第{p}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰。"));
            chapters.Add(new ReaderChapterRecord
            {
                BookId = bookId,
                Ordinal = i,
                Title = $"第{i + 1}章 风暴",
                TitleSource = ReaderTitleSources.Toc,
                CharLength = text.Length,
                TextFileName = $"{i}.txt",
            });
            library.Texts[(bookId, i)] = text;
        }

        repo.Books[bookId] = new ReaderBookRecord
        {
            Id = bookId,
            Title = "测试之书",
            Author = "测试作者",
            Format = ReaderFormats.Epub,
            TextPipelineVersion = TextPipeline.CurrentVersion,
        };
        repo.Chapters[bookId] = chapters;
        var vm = new ReaderSessionViewModel(
            repo, library, new FakeSettingsService(),
            new FakeBrightnessService(), new FakeKeepScreenOnService(), new FakeImmersiveService());
        return new Fixture { Vm = vm, BookId = bookId };
    }

    // -------------------------------------------- the reported sequence

    /// <summary>
    /// The user's exact sequence, end to end through the shell's
    /// one back dispatch: menu open → first press closes ONLY the
    /// menu (still reading) → second press closes the book and
    /// lands on the shelf.
    /// </summary>
    [Fact]
    public async Task BackTwice_FromMenu_FirstPressClosesMenu_SecondPressLeavesTheBook()
    {
        var fixture = MobileShellFixture.Create();
        var bookId = fixture.SeedBook(chapterCount: 3);
        await fixture.OpenBookThroughShelfAsync(bookId);
        Assert.True(fixture.Shell.IsReadingOpen);
        Assert.True(fixture.Session.IsBookOpen);

        fixture.Session.ToggleMenu();
        Assert.True(fixture.Session.IsMenuVisible);

        Assert.True(fixture.Shell.HandleBackRequested());
        Assert.False(fixture.Session.IsMenuVisible);
        Assert.True(fixture.Shell.IsReadingOpen);
        Assert.True(fixture.Session.IsBookOpen);

        Assert.True(fixture.Shell.HandleBackRequested());
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.IsReadingOpen, "IsReadingOpen to flip off");
        Assert.False(fixture.Session.IsBookOpen);
        Assert.True(fixture.Shell.IsReaderOpen);
    }

    // -------------------------------------------- the phantom layers

    /// <summary>
    /// Opening the catalogue replaces the whole menu unit: the
    /// sheets that belonged to that unit must not survive as flags
    /// claiming an open sheet while the full-screen catalogue
    /// covers them — and after the catalogue closes, the walk must
    /// be at the end (the next press reaches the book), not spend a
    /// press on a sheet that was never visible.
    /// </summary>
    [Fact]
    public async Task OpenCatalogue_ClearsTheMenuSheets_NoPhantomLayerEatsTheNextPress()
    {
        var f = CreateFixture();
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);

        f.Vm.ToggleMenu();
        f.Vm.OpenSettings();
        Assert.True(f.Vm.IsSettingsOpen);

        f.Vm.OpenCatalogue();
        Assert.True(f.Vm.IsCatalogueOpen);
        Assert.False(f.Vm.IsMenuVisible);
        Assert.False(f.Vm.IsSettingsOpen);
        Assert.False(f.Vm.IsBookmarksOpen);

        Assert.True(f.Vm.CloseTopmostLayer());
        Assert.False(f.Vm.IsCatalogueOpen);
        Assert.False(f.Vm.CloseTopmostLayer());
    }

    /// <summary>
    /// The settings and bookmarks sheets are alternatives on the
    /// same menu row (only the last-opened is presented — the
    /// bookmarks panel sits above the settings panel in the view's
    /// z-order). Opening one must close the other, so the walk can
    /// never spend a press on a covered sheet.
    /// </summary>
    [Fact]
    public async Task MenuSheets_AreMutuallyExclusive_OpeningOneClosesTheOther()
    {
        var f = CreateFixture();
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);

        f.Vm.ToggleMenu();
        f.Vm.OpenSettings();
        f.Vm.OpenBookmarks();
        Assert.True(f.Vm.IsBookmarksOpen);
        Assert.False(f.Vm.IsSettingsOpen);

        f.Vm.OpenSettings();
        Assert.True(f.Vm.IsSettingsOpen);
        Assert.False(f.Vm.IsBookmarksOpen);

        // And the walk from here is exactly: settings, menu, end.
        Assert.True(f.Vm.CloseTopmostLayer());
        Assert.False(f.Vm.IsSettingsOpen);
        Assert.True(f.Vm.IsMenuVisible);
        Assert.True(f.Vm.CloseTopmostLayer());
        Assert.False(f.Vm.IsMenuVisible);
        Assert.False(f.Vm.CloseTopmostLayer());
    }

    /// <summary>
    /// A book always starts layer-free: opening one resets every
    /// layer flag, whatever a previous abnormal path left set.
    /// </summary>
    [Fact]
    public async Task OpenBook_ResetsEveryLayerFlag()
    {
        var f = CreateFixture();
        f.Vm.SetViewport(390, 844);

        // Layer state can be driven before any book is open (the
        // flags are independent of the book); a stale combination
        // like this must not leak into the new book's back walk.
        f.Vm.ToggleMenu();
        f.Vm.OpenSettings();
        Assert.True(f.Vm.IsMenuVisible && f.Vm.IsSettingsOpen);

        await f.Vm.OpenBookAsync(f.BookId);
        Assert.True(f.Vm.IsBookOpen);
        Assert.False(f.Vm.IsMenuVisible);
        Assert.False(f.Vm.IsSettingsOpen);
        Assert.False(f.Vm.IsBookmarksOpen);
        Assert.False(f.Vm.IsCatalogueOpen);
        Assert.False(f.Vm.CloseTopmostLayer());
    }
}
