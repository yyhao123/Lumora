using Shiguang.App.Reader;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// The progress writer's timing contract (design §5.1/§5.2 as
/// rewritten by review P1): the named constants are the acceptance
/// wording, the merge window coalesces bursts into the final
/// position, immediate triggers bypass it, and the scroll fallback
/// gate throttles continuous scrolling.
/// </summary>
public sealed class ReaderProgressTrackerTests
{
    private static ReaderProgressRecord Record(int offset) => new()
    {
        BookId = Guid.NewGuid(),
        ChapterIndex = 0,
        ChapterTitle = "章",
        CharOffset = offset,
        PipelineVersion = 1,
    };

    [Fact]
    public void NamedConstants_CarryTheDesignValues()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(500), ReaderProgressTracker.ProgressMergeWindow);
        Assert.Equal(TimeSpan.FromMilliseconds(600), ReaderProgressTracker.ScrollIdleThreshold);
        Assert.Equal(TimeSpan.FromSeconds(5), ReaderProgressTracker.ScrollSaveFallbackInterval);
    }

    [Fact]
    public async Task MergeWindow_CoalescesBurstsIntoTheFinalPosition()
    {
        var repo = new FakeReaderRepository();
        using var tracker = new ReaderProgressTracker(repo);
        tracker.Enqueue(Record(100));
        tracker.Enqueue(Record(200));
        tracker.Enqueue(Record(300));
        await Task.Delay(1200);
        var write = Assert.Single(repo.ProgressWrites);
        Assert.Equal(300, write.CharOffset);
    }

    [Fact]
    public async Task Flush_WritesImmediately_BypassingTheMergeWindow()
    {
        var repo = new FakeReaderRepository();
        using var tracker = new ReaderProgressTracker(repo);
        tracker.Enqueue(Record(42));
        await tracker.FlushAsync();
        var write = Assert.Single(repo.ProgressWrites);
        Assert.Equal(42, write.CharOffset);

        // And the armed timer must not write a second time.
        await Task.Delay(900);
        Assert.Single(repo.ProgressWrites);
    }

    [Fact]
    public async Task ScrollSamples_AreGatedByTheFallbackInterval()
    {
        var repo = new FakeReaderRepository();
        using var tracker = new ReaderProgressTracker(repo);
        tracker.EnqueueScrollSample(Record(10));
        tracker.EnqueueScrollSample(Record(20));
        tracker.EnqueueScrollSample(Record(30));
        await tracker.FlushAsync();
        // Only the first sample passed the 5 s gate.
        var write = Assert.Single(repo.ProgressWrites);
        Assert.Equal(10, write.CharOffset);
    }
}
