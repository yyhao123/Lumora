using System.Xml.Linq;
using Shiguang.App.Services;

namespace Shiguang.Tests;

/// <summary>
/// Regression evidence for B2 fix round 3 (device reports on the
/// B2-fix2 package, S23 Ultra): the reading page could not be left at
/// all — the system back gesture did nothing, and neither did the
/// control at the reading page's top-left.
///
/// Two distinct root causes, one per symptom:
///
///  · The top-left control. ReaderView's top bar is a 44 / * / 44
///    grid: BackButton ("‹") in column 0, title in column 1, the
///    bookmark flag ("⚑") meant for column 2. The bookmark button
///    was missing its Grid.Column="2", so it defaulted into column 0
///    ON TOP of the back button (later in the XAML = higher z-order)
///    — the user's screenshots show exactly this: a flag at the
///    top-left and an empty top-right cell. Every tap there added a
///    bookmark; the fully wired back button underneath never
///    received a single press. The first test below pins the grid
///    placement in the shipped XAML.
///
///  · The close chain behind the gesture. CloseBookAsync →
///    SessionClosed → the shell's IsReadingOpen flip was, until this
///    round, verified only by compilation and review: the test
///    project had never constructed a MobileMainViewModel (21 sub
///    view-models). MobileShellFixture now builds the real graph,
///    and the tests below drive the exact user path (shelf overlay →
///    book → reading) and the exact dispatch the view registers
///    with ShellBackNavigation, asserting the chain end to end:
///    layers walk first, the final press closes the book, and
///    IsReadingOpen flips off while the shelf overlay stays open
///    underneath.
/// </summary>
public sealed class ReaderShellBackChainTests
{
    // ------------------------------------------------- the top bar

    [Fact]
    public void ReaderTopBar_BackAndBookmarkButtonsOccupyDifferentCells()
    {
        var root = FindSolutionRoot();
        var document = XDocument.Load(Path.Combine(root, "Shiguang.App", "Views", "ReaderView.axaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var buttons = document.Descendants()
            .Where(element => element.Name.LocalName == "Button")
            .ToDictionary(
                element => element.Attribute(x + "Name")?.Value ?? string.Empty,
                element => element.Attribute("Grid.Column")?.Value ?? "0");

        Assert.Equal("0", buttons["BackButton"]);
        Assert.Equal(
            "2",
            buttons["AddBookmarkButton"]);
    }

    // -------------------------------------------- the close chain

    [Fact]
    public async Task SystemBack_FromReadingPage_ClosesTheBookAndLandsOnTheShelf()
    {
        var fixture = MobileShellFixture.Create();
        var bookId = fixture.SeedBook(chapterCount: 3);
        await fixture.OpenBookThroughShelfAsync(bookId);
        Assert.True(fixture.Shell.IsReaderOpen);
        Assert.True(fixture.Session.IsBookOpen);

        // Exactly what MobileMainView registers with the bridge on
        // attach (MobileMainView.axaml.cs: _backDispatch).
        Func<bool> dispatch = () => fixture.Shell.HandleBackRequested();
        ShellBackNavigation.Register(dispatch);
        try
        {
            Assert.True(ShellBackNavigation.TryHandle());
            await MobileShellFixture.WaitUntilAsync(
                () => !fixture.Shell.IsReadingOpen, "IsReadingOpen to flip off");
        }
        finally
        {
            ShellBackNavigation.Unregister(dispatch);
        }

        Assert.False(fixture.Session.IsBookOpen);
        Assert.True(fixture.Shell.IsReaderOpen);
    }

    [Fact]
    public async Task SystemBack_WalksTheReadingLayersBeforeClosingTheBook()
    {
        var fixture = MobileShellFixture.Create();
        var bookId = fixture.SeedBook(chapterCount: 3);
        await fixture.OpenBookThroughShelfAsync(bookId);

        // Catalogue layer first.
        fixture.Session.OpenCatalogue();
        Assert.True(fixture.Shell.HandleBackRequested());
        Assert.False(fixture.Session.IsCatalogueOpen);
        Assert.True(fixture.Shell.IsReadingOpen);
        Assert.True(fixture.Session.IsBookOpen);

        // Menu layer next.
        fixture.Session.ToggleMenu();
        Assert.True(fixture.Session.IsMenuVisible);
        Assert.True(fixture.Shell.HandleBackRequested());
        Assert.False(fixture.Session.IsMenuVisible);
        Assert.True(fixture.Shell.IsReadingOpen);

        // Final press: the book closes, the shelf stays.
        Assert.True(fixture.Shell.HandleBackRequested());
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.IsReadingOpen, "IsReadingOpen to flip off");
        Assert.False(fixture.Session.IsBookOpen);
        Assert.True(fixture.Shell.IsReaderOpen);
    }

    [Fact]
    public async Task SystemBack_WithNothingOpen_DeclinesSoThePlatformDefaultApplies()
    {
        var fixture = MobileShellFixture.Create();
        var bookId = fixture.SeedBook(chapterCount: 3);
        await fixture.OpenBookThroughShelfAsync(bookId);

        // Close the book, then close the shelf: nothing remains for
        // the shell to consume, and the dispatch must decline so the
        // platform default (leaving the app) is untouched.
        Assert.True(fixture.Shell.HandleBackRequested());
        await MobileShellFixture.WaitUntilAsync(
            () => !fixture.Shell.IsReadingOpen, "IsReadingOpen to flip off");
        Assert.True(fixture.Shell.HandleBackRequested());
        Assert.False(fixture.Shell.IsReaderOpen);
        fixture.Shell.AgeLastHandledBackForTests(1000); // past the anti-double-exit window
        Assert.False(fixture.Shell.HandleBackRequested());
    }

    private static string FindSolutionRoot()
    {
        // Anchor on the test assembly's own location: under the xunit
        // console runner AppContext.BaseDirectory is the RUNNER's
        // directory, not the test assembly's (same helper as
        // ReaderLayoutReferenceSurfaceTests).
        var directory = new DirectoryInfo(
            Path.GetDirectoryName(typeof(ReaderShellBackChainTests).Assembly.Location)!);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Solution root not found above the test assembly.");
    }
}
