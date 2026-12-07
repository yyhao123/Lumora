using Shiguang.App.Reader;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// B3 evidence: the auto-play clock's pure state machine (tiers,
/// dwell accumulation, mode rhythms, stop semantics), the session
/// VM's availability decisions on top of it (turn / cross chapter /
/// stop at book end / wait while paginating / layer gate / stop on
/// backgrounding and close), and the page-turn gesture polish rules
/// (distance-or-fling commit, distance-scaled settle duration).
/// Device feel (three tiers usable, tap stops instantly) is the
/// user's acceptance round; everything decidable without a surface
/// is pinned here.
/// </summary>
public sealed class ReaderB3AutoPlayTests
{
    static ReaderB3AutoPlayTests() => ReaderAvaloniaTestHost.EnsureInitialized();

    // ------------------------------------------------------------ the pure clock

    [Fact]
    public void StoppedMachine_NeverSignals()
    {
        var machine = new ReaderAutoPlay();
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(60)).Kind);

        machine.Start();
        machine.Stop();
        Assert.False(machine.IsRunning);
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(60)).Kind);
    }

    [Theory]
    [InlineData(ReaderAutoPlayTier.Slow, 15)]
    [InlineData(ReaderAutoPlayTier.Medium, 9)]
    [InlineData(ReaderAutoPlayTier.Fast, 5)]
    public void PagedDwell_PerTier(ReaderAutoPlayTier tier, double dwellSeconds)
    {
        var machine = new ReaderAutoPlay();
        machine.SetTier(tier);
        machine.Start();

        var dwell = TimeSpan.FromSeconds(dwellSeconds);
        Assert.Equal(dwell, ReaderAutoPlay.PageDwell(tier));
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(dwell - TimeSpan.FromMilliseconds(100)).Kind);
        Assert.Equal(ReaderAutoPlaySignalKind.PageDue, machine.Tick(TimeSpan.FromMilliseconds(100)).Kind);
    }

    [Fact]
    public void PagedDwell_RemainderCarriesAcrossTicks()
    {
        var machine = new ReaderAutoPlay();
        machine.SetTier(ReaderAutoPlayTier.Fast); // 5 s dwell
        machine.Start();

        // 7.5 s in one tick: one turn due, 2.5 s carried.
        Assert.Equal(ReaderAutoPlaySignalKind.PageDue, machine.Tick(TimeSpan.FromSeconds(7.5)).Kind);
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(2.4)).Kind);
        Assert.Equal(ReaderAutoPlaySignalKind.PageDue, machine.Tick(TimeSpan.FromSeconds(0.1)).Kind);
    }

    [Fact]
    public void CoarseTick_TurnsOnceAndDropsTheSurplus()
    {
        var machine = new ReaderAutoPlay();
        machine.SetTier(ReaderAutoPlayTier.Fast);
        machine.Start();

        // A 25 s stall (5 dwells) must produce ONE due turn, not a
        // catch-up burst, and the surplus beyond one carried
        // remainder is dropped.
        Assert.Equal(ReaderAutoPlaySignalKind.PageDue, machine.Tick(TimeSpan.FromSeconds(25)).Kind);
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(2)).Kind);
    }

    [Fact]
    public void TierChange_ResetsTheAccumulator()
    {
        var machine = new ReaderAutoPlay();
        machine.SetTier(ReaderAutoPlayTier.Medium); // 9 s
        machine.Start();
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(8)).Kind);

        machine.SetTier(ReaderAutoPlayTier.Fast); // 5 s — the 8 s banked must not carry over
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(4.9)).Kind);
        Assert.Equal(ReaderAutoPlaySignalKind.PageDue, machine.Tick(TimeSpan.FromSeconds(0.1)).Kind);
    }

    [Theory]
    [InlineData(ReaderAutoPlayTier.Slow, 12)]
    [InlineData(ReaderAutoPlayTier.Medium, 24)]
    [InlineData(ReaderAutoPlayTier.Fast, 45)]
    public void ScrollDelta_IsVelocityTimesElapsed_PerTier(ReaderAutoPlayTier tier, double velocity)
    {
        var machine = new ReaderAutoPlay();
        machine.SetTier(tier);
        machine.SetMode(ReaderPageMode.Scroll);
        machine.Start();

        Assert.Equal(velocity, ReaderAutoPlay.ScrollVelocity(tier));
        var signal = machine.Tick(TimeSpan.FromMilliseconds(100));
        Assert.Equal(ReaderAutoPlaySignalKind.ScrollBy, signal.Kind);
        Assert.Equal(velocity * 0.1, signal.ScrollDeltaY, precision: 10);
    }

    [Fact]
    public void ModeChange_ResetsTheAccumulator()
    {
        var machine = new ReaderAutoPlay();
        machine.SetTier(ReaderAutoPlayTier.Fast);
        machine.Start();
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(4)).Kind);

        machine.SetMode(ReaderPageMode.Scroll);
        var signal = machine.Tick(TimeSpan.FromMilliseconds(50));
        Assert.Equal(ReaderAutoPlaySignalKind.ScrollBy, signal.Kind);

        // Back to paged: the scroll steps banked nothing toward a turn.
        machine.SetMode(ReaderPageMode.Slide);
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(4.9)).Kind);
        Assert.Equal(ReaderAutoPlaySignalKind.PageDue, machine.Tick(TimeSpan.FromSeconds(0.1)).Kind);
    }

    [Fact]
    public void StartStop_AreIdempotent_AndStartResetsTheClock()
    {
        var machine = new ReaderAutoPlay();
        machine.SetTier(ReaderAutoPlayTier.Fast);
        machine.Start();
        machine.Start();
        Assert.True(machine.IsRunning);
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(4)).Kind);

        machine.Stop();
        machine.Stop();
        machine.Start();
        Assert.Equal(ReaderAutoPlaySignalKind.None, machine.Tick(TimeSpan.FromSeconds(4.9)).Kind);
    }

    // ------------------------------------------------------------ turn gesture polish

    [Fact]
    public void TurnCommit_DistanceAlone()
    {
        Assert.True(ReaderTurnGesture.ShouldCommit(-110, 390, 0));   // 28% across
        Assert.True(ReaderTurnGesture.ShouldCommit(110, 390, 0));
        Assert.False(ReaderTurnGesture.ShouldCommit(-90, 390, 0));   // 23% across, no speed
        Assert.False(ReaderTurnGesture.ShouldCommit(0, 390, -900));  // no travel at all
    }

    [Fact]
    public void TurnCommit_FlingCounts_ButOnlyWithItsDrag()
    {
        // 10% across but released at 600 DIP/s in the drag's direction: a flick.
        Assert.True(ReaderTurnGesture.ShouldCommit(-39, 390, -600));
        // Same travel, fast release AGAINST the drag (mind changed): no commit.
        Assert.False(ReaderTurnGesture.ShouldCommit(-39, 390, 600));
        // Fast, but barely any travel (a jittery tap): no commit.
        Assert.False(ReaderTurnGesture.ShouldCommit(-10, 390, -900));
        // Travel fine, speed under the fling line, distance under the line: rebound.
        Assert.False(ReaderTurnGesture.ShouldCommit(-39, 390, -499));
    }

    [Fact]
    public void TurnDuration_ScalesWithRemainingDistance()
    {
        Assert.Equal(220, ReaderTurnGesture.DurationMs(0, -390, 390));   // full width: B2's familiar 220 ms
        Assert.Equal(80, ReaderTurnGesture.DurationMs(-390, -390, 390)); // nothing left to travel
        Assert.Equal(150, ReaderTurnGesture.DurationMs(-195, -390, 390));
        Assert.True(ReaderTurnGesture.DurationMs(-350, -390, 390) < ReaderTurnGesture.DurationMs(-100, -390, 390));
        Assert.Equal(0.0, ReaderTurnGesture.EaseOutCubic(0));
        Assert.Equal(1.0, ReaderTurnGesture.EaseOutCubic(1));
    }

    // ------------------------------------------------------------ session VM

    private sealed class Fixture
    {
        public required FakeReaderRepository Repo { get; init; }
        public required FakeReaderLibrary Library { get; init; }
        public required FakeSettingsService Settings { get; init; }
        public required ReaderSessionViewModel Vm { get; init; }
        public required Guid BookId { get; init; }
    }

    private static string ChapterText(string marker, int paragraphs = 60)
    {
        var parts = new List<string>();
        for (var i = 0; i < paragraphs; i++)
        {
            parts.Add($"{marker}第{i + 1}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰，凡人需要贸易和公平，所以产生了商业的信仰。");
        }

        return string.Join("\n", parts);
    }

    private static Fixture CreateFixture(int chapterCount = 3, FakeSettingsService? settings = null)
    {
        var repo = new FakeReaderRepository();
        var library = new FakeReaderLibrary();
        settings ??= new FakeSettingsService();
        var bookId = Guid.NewGuid();
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < chapterCount; i++)
        {
            var text = ChapterText($"第{i + 1}章");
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
            repo, library, settings, new FakeBrightnessService(), new FakeKeepScreenOnService(), new FakeImmersiveService());
        return new Fixture { Repo = repo, Library = library, Settings = settings, Vm = vm, BookId = bookId };
    }

    private static async Task<Fixture> OpenAndPaginateAsync(Fixture fixture)
    {
        fixture.Vm.SetViewport(390, 844);
        await fixture.Vm.OpenBookAsync(fixture.BookId);
        PumpToCompletion(fixture.Vm);
        return fixture;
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

    /// <summary>Executes a TurnPage action the way the view does: animate to the adjacent page, commit the landing.</summary>
    private static void CommitAdjacent(ReaderSessionViewModel vm)
    {
        var adjacent = vm.GetAdjacentPage(1);
        Assert.NotNull(adjacent);
        vm.OnTurnCommitted(adjacent.Value.Layout, adjacent.Value.PageIndex);
    }

    [Fact]
    public async Task AutoPlay_RequiresAnOpenBook()
    {
        var fixture = CreateFixture();
        fixture.Vm.StartAutoPlay();
        Assert.False(fixture.Vm.IsAutoPlayRunning);

        await OpenAndPaginateAsync(fixture);
        fixture.Vm.StartAutoPlay();
        Assert.True(fixture.Vm.IsAutoPlayRunning);
    }

    [Fact]
    public async Task AutoPlay_TurnsPages_ThenCrossesTheChapter()
    {
        var fixture = await OpenAndPaginateAsync(CreateFixture(chapterCount: 3));
        var vm = fixture.Vm;
        await vm.SetAutoPlayTierAsync(ReaderAutoPlayTier.Fast);
        vm.StartAutoPlay();

        // Two legitimate crossings, both the view's to execute: with
        // the neighbour's layout complete, the edge turn is a plain
        // TurnPage whose commit lands in the next chapter; only when
        // the neighbour is not laid out does the VM rule NextChapter.
        // Everything here is pumped, so expect the TurnPage path.
        var crossed = false;
        for (var i = 0; i < 500 && !crossed; i++)
        {
            var action = vm.AutoPlayTick(TimeSpan.FromSeconds(5));
            switch (action.Kind)
            {
                case ReaderAutoPlayActionKind.TurnPage:
                    CommitAdjacent(vm);
                    crossed = vm.CurrentChapterIndex == 1;
                    break;
                case ReaderAutoPlayActionKind.NextChapter:
                    await vm.GoToChapterAsync(1);
                    crossed = true;
                    break;
                default:
                    Assert.Fail($"unexpected auto-play action {action.Kind} at step {i}");
                    break;
            }
        }

        Assert.True(crossed, "auto-play never crossed into chapter 2");
        Assert.Equal(1, vm.CurrentChapterIndex);
        Assert.True(vm.IsAutoPlayRunning);
    }

    [Fact]
    public async Task AutoPlay_StopsItselfAtTheEndOfTheBook()
    {
        var fixture = await OpenAndPaginateAsync(CreateFixture(chapterCount: 1));
        var vm = fixture.Vm;

        // Walk to the last page by hand.
        while (vm.GetAdjacentPage(1) is not null)
        {
            CommitAdjacent(vm);
        }

        await vm.SetAutoPlayTierAsync(ReaderAutoPlayTier.Fast);
        vm.StartAutoPlay();
        var action = vm.AutoPlayTick(TimeSpan.FromSeconds(5));
        Assert.Equal(ReaderAutoPlayActionKind.Stopped, action.Kind);
        Assert.False(vm.IsAutoPlayRunning);
    }

    [Fact]
    public async Task AutoPlay_WaitsWhileTheNextPageIsStillPaginating()
    {
        var fixture = CreateFixture();
        var vm = fixture.Vm;
        vm.SetViewport(390, 844);
        await vm.OpenBookAsync(fixture.BookId);
        // No pumping: sessions exist but no page has been produced.
        await vm.SetAutoPlayTierAsync(ReaderAutoPlayTier.Fast);
        vm.StartAutoPlay();
        Assert.Equal(ReaderAutoPlayActionKind.None, vm.AutoPlayTick(TimeSpan.FromSeconds(5)).Kind);
        Assert.True(vm.IsAutoPlayRunning);

        PumpToCompletion(vm);
        Assert.Equal(ReaderAutoPlayActionKind.TurnPage, vm.AutoPlayTick(TimeSpan.FromSeconds(5)).Kind);
    }

    [Fact]
    public async Task AutoPlay_AnOpenLayerGatesTheClock()
    {
        var fixture = await OpenAndPaginateAsync(CreateFixture());
        var vm = fixture.Vm;
        await vm.SetAutoPlayTierAsync(ReaderAutoPlayTier.Fast);
        vm.StartAutoPlay();

        vm.ToggleMenu();
        Assert.Equal(ReaderAutoPlayActionKind.None, vm.AutoPlayTick(TimeSpan.FromSeconds(30)).Kind);
        vm.HideMenu();
        Assert.Equal(ReaderAutoPlayActionKind.TurnPage, vm.AutoPlayTick(TimeSpan.FromSeconds(5)).Kind);
    }

    [Fact]
    public async Task AutoPlay_BackgroundingAndCloseStopIt()
    {
        var fixture = await OpenAndPaginateAsync(CreateFixture());
        var vm = fixture.Vm;

        vm.StartAutoPlay();
        await vm.NotifyBackgroundedAsync();
        Assert.False(vm.IsAutoPlayRunning);

        vm.StartAutoPlay();
        Assert.True(vm.IsAutoPlayRunning);
        await vm.CloseBookAsync();
        Assert.False(vm.IsAutoPlayRunning);
    }

    [Fact]
    public async Task AutoPlay_ModeSwitchKeepsRunningAndScrolls()
    {
        var fixture = await OpenAndPaginateAsync(CreateFixture());
        var vm = fixture.Vm;
        vm.StartAutoPlay();

        await vm.SetPageModeAsync(ReaderPageMode.Scroll);
        Assert.True(vm.IsAutoPlayRunning);
        var action = vm.AutoPlayTick(TimeSpan.FromMilliseconds(100));
        Assert.Equal(ReaderAutoPlayActionKind.ScrollBy, action.Kind);
        Assert.Equal(ReaderAutoPlay.ScrollVelocity(ReaderAutoPlayTier.Medium) * 0.1, action.ScrollDeltaY, precision: 10);
    }

    [Fact]
    public async Task AutoPlay_TierPersistsAcrossSessions()
    {
        var settings = new FakeSettingsService();
        var first = await OpenAndPaginateAsync(CreateFixture(settings: settings));
        await first.Vm.SetAutoPlayTierAsync(ReaderAutoPlayTier.Slow);
        await first.Vm.CloseBookAsync();

        var second = await OpenAndPaginateAsync(CreateFixture(settings: settings));
        Assert.Equal(ReaderAutoPlayTier.Slow, second.Vm.AutoPlayTier);
    }

    [Fact]
    public async Task TilingRepairCount_StaysZeroOnRepresentativeTexts()
    {
        var fixture = await OpenAndPaginateAsync(CreateFixture());
        Assert.Equal(0, fixture.Vm.TilingRepairCount);
    }
}
