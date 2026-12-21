using Avalonia.Threading;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// Desktop tag surfaces (2026-12-21 user report): the bottom status
/// bar's 附件/标签 counts were never assigned (permanently 0/0), and
/// the left-rail tag cloud was static text that could not filter.
/// </summary>
public sealed class DesktopTagCountFilterTests
{
    [Fact]
    public async Task StatusBarCounts_ReflectOpenEntryTagsAndAttachments_AndRefreshOnSwitch()
    {
        var fixture = DesktopShellFixture.Create();
        var shell = fixture.Shell;
        PumpUntil(
            () => shell.SearchTagOptions.Count >= 1,
            "the shell initialization to finish");

        var today = DateOnly.FromDateTime(DateTime.Today);
        var tagged = fixture.SeedEntry(today, "有标签的一篇");
        var plain = fixture.SeedEntry(today, "无标签的一篇");
        var work = new DiaryTag { Name = "工作", EntryCount = 1 };
        var life = new DiaryTag { Name = "日常", EntryCount = 1 };
        fixture.TagRepository.Tags.AddRange([work, life]);
        fixture.TagRepository.Assignments.Add((tagged.Id, work.Id));
        fixture.TagRepository.Assignments.Add((tagged.Id, life.Id));
        var attachment = new DiaryAttachment
        {
            DiaryEntryId = tagged.Id,
            FileName = "photo.png",
        };
        fixture.AttachmentRepository.ById[attachment.Id] = attachment;

        shell.DiaryEditor.LoadEntry(tagged);
        await shell.DiaryEditor.RefreshStatusCountsAsync();
        shell.EditorStatus.Update(shell.DiaryEditor.GetStatus());
        Assert.Equal(2, shell.EditorStatus.TagCount);
        Assert.Equal(1, shell.EditorStatus.AttachmentCount);
        Assert.Contains("2", shell.EditorStatus.TagCountText);
        Assert.Contains("1", shell.EditorStatus.AttachmentCountText);

        // Switching entries must not keep the previous entry's counts.
        shell.DiaryEditor.LoadEntry(plain);
        await shell.DiaryEditor.RefreshStatusCountsAsync();
        shell.EditorStatus.Update(shell.DiaryEditor.GetStatus());
        Assert.Equal(0, shell.EditorStatus.TagCount);
        Assert.Equal(0, shell.EditorStatus.AttachmentCount);
    }

    [Fact]
    public async Task TagCloud_ClickFiltersByTag_ClickAgainClears()
    {
        var fixture = DesktopShellFixture.Create();
        var shell = fixture.Shell;
        PumpUntil(
            () => shell.SearchTagOptions.Count >= 1,
            "the shell initialization to finish");

        var work = new DiaryTag { Name = "工作", EntryCount = 3 };
        fixture.TagRepository.Tags.Add(work);
        await shell.Tags.LoadAsync();
        var cloudTag = Assert.Single(shell.Tags.CloudTags);
        Assert.False(cloudTag.IsSelected);

        await shell.ToggleCloudTagCommand.ExecuteAsync(cloudTag);
        Assert.True(cloudTag.IsSelected);
        Assert.True(shell.HasTagFilter);
        Assert.True(shell.IsSearchActive);
        Assert.NotNull(fixture.SearchService.LastQuery);
        Assert.Equal([work.Id], fixture.SearchService.LastQuery!.TagIds);

        await shell.ToggleCloudTagCommand.ExecuteAsync(cloudTag);
        Assert.False(cloudTag.IsSelected);
        Assert.False(shell.HasTagFilter);
        Assert.False(shell.IsSearchActive);
    }

    private static void PumpUntil(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.RunJobs();
            }

            Thread.Sleep(5);
        }
    }
}
