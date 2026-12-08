using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;

namespace Shiguang.Tests;

/// <summary>
/// The first ViewModel-layer tests, covering the sub-view-models split
/// out of MobileMainViewModel by architecture review item #1. They run
/// entirely against in-memory fakes (see MobileViewModelFakes).
/// </summary>
public sealed class MobileViewModelTests
{
    // ---- MobileDiaryViewModel ----

    [Fact]
    public void GroupDaysIntoMonths_GroupsByMonth_NewestFirst_WithCounts()
    {
        var days = new List<MobileTimelineDayViewModel>
        {
            Day(2026, 4, 13, entries: 1),
            Day(2026, 7, 12, entries: 2),
            Day(2025, 12, 31, entries: 1),
            Day(2026, 7, 1, entries: 1),
        };

        var months = MobileDiaryViewModel.GroupDaysIntoMonths(days);

        Assert.Equal(3, months.Count);
        Assert.Equal((2026, 7), (months[0].Year, months[0].Month));
        Assert.Equal(3, months[0].EntryCount);
        Assert.Equal(2, months[0].Days.Count);
        Assert.Equal((2026, 4), (months[1].Year, months[1].Month));
        Assert.Equal((2025, 12), (months[2].Year, months[2].Month));
    }

    [Fact]
    public async Task Diary_Refresh_BuildsMonthGroupsFromTimeline()
    {
        var timeline = new FakeTimelineService();
        timeline.Days.Add(new DiaryTimelineDay(
            new DateOnly(2026, 7, 12),
            [TimelineEntry("July entry")]));
        timeline.Days.Add(new DiaryTimelineDay(
            new DateOnly(2026, 4, 13),
            [TimelineEntry("April entry")]));
        var viewModel = CreateDiaryViewModel(timelineService: timeline);

        await viewModel.RefreshDiaryAsync();

        Assert.False(viewModel.HasNoDiaryMonths);
        Assert.Equal(2, viewModel.DiaryMonths.Count);
        Assert.Equal(7, viewModel.DiaryMonths[0].Month);
        Assert.Equal("July entry", viewModel.DiaryMonths[0].Days[0].Entries[0].Title);
    }

    [Fact]
    public async Task Diary_ShowArchiveSegment_GroupsEntriesByYearAndMonth()
    {
        var repository = new FakeDiaryRepository();
        repository.Entries.Add(Entry("a", 2026, 7, 12));
        repository.Entries.Add(Entry("b", 2026, 7, 2));
        repository.Entries.Add(Entry("c", 2026, 4, 13));
        repository.Entries.Add(Entry("d", 2025, 12, 31));
        var viewModel = CreateDiaryViewModel(repository: repository);

        await viewModel.ShowArchiveSegmentCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsArchiveSegment);
        Assert.Equal(2, viewModel.ArchiveYears.Count);
        var year2026 = viewModel.ArchiveYears[0];
        Assert.Equal(2026, year2026.Year);
        Assert.Equal(2, year2026.Months.Count);
        Assert.Equal((7, 2), (year2026.Months[0].Month, year2026.Months[0].Count));
        Assert.Equal((4, 1), (year2026.Months[1].Month, year2026.Months[1].Count));
        Assert.Equal(2025, viewModel.ArchiveYears[1].Year);
    }

    [Fact]
    public async Task Diary_LoadReview_BuildsCardsFromOnThisDayEntries()
    {
        var repository = new FakeDiaryRepository();
        var memory = Entry("memory", 2025, 12, 6);
        repository.Entries.Add(memory);
        var statistics = new FakeStatisticsService();
        statistics.OnThisDay.Add(memory);
        var viewModel = CreateDiaryViewModel(repository: repository, statisticsService: statistics);

        await viewModel.LoadReviewAsync();

        Assert.False(viewModel.HasNoReviewCards);
        var card = Assert.Single(viewModel.ReviewCards);
        Assert.Equal(memory.Id, card.EntryId);
    }

    // ---- MobileFavoritesViewModel ----

    [Fact]
    public async Task Favorites_Refresh_KeepsOnlyFavoriteEntries()
    {
        var repository = new FakeDiaryRepository();
        repository.Entries.Add(Entry("plain", 2026, 7, 1));
        var favorite = Entry("starred", 2026, 7, 2);
        favorite.IsFavorite = true;
        repository.Entries.Add(favorite);
        var viewModel = new MobileFavoritesViewModel(new DiaryListViewModel(repository));

        await viewModel.RefreshFavoritesAsync();

        var card = Assert.Single(viewModel.FavoriteCards);
        Assert.Equal("starred", card.Title);
        Assert.False(viewModel.HasNoFavorites);
    }

    // ---- MobileSearchViewModel ----

    [Fact]
    public async Task Search_WithResults_PopulatesAndReportsCount()
    {
        var search = new FakeSearchService();
        search.Results.Add(new DiarySearchResult(Guid.NewGuid(), "Hit one", "preview", new DateOnly(2026, 7, 1), null, DateTimeOffset.UtcNow));
        search.Results.Add(new DiarySearchResult(Guid.NewGuid(), "Hit two", "preview", new DateOnly(2026, 7, 2), null, DateTimeOffset.UtcNow));
        var viewModel = new MobileSearchViewModel(search) { SearchKeyword = "hit" };

        await viewModel.SearchCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasSearched);
        Assert.Equal(2, viewModel.SearchResults.Count);
        Assert.Equal("共 2 条结果", viewModel.SearchStatusText);
        Assert.Equal("hit", search.LastKeyword);
    }

    [Fact]
    public async Task Search_WithNoResults_ReportsEmptyMessage()
    {
        var viewModel = new MobileSearchViewModel(new FakeSearchService()) { SearchKeyword = "nothing" };

        await viewModel.SearchCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasSearched);
        Assert.Empty(viewModel.SearchResults);
        Assert.Equal("没有找到匹配的日记", viewModel.SearchStatusText);
    }

    [Fact]
    public async Task Search_WithBlankKeyword_ResetsState()
    {
        var viewModel = new MobileSearchViewModel(new FakeSearchService()) { SearchKeyword = "   " };

        await viewModel.SearchCommand.ExecuteAsync(null);

        Assert.False(viewModel.HasSearched);
        Assert.Equal(string.Empty, viewModel.SearchStatusText);
        Assert.Empty(viewModel.SearchResults);
    }

    // ---- MobileCardActionsViewModel ----

    [Fact]
    public void CardActions_OpenSheet_SetsTitleAndToggleTexts()
    {
        var viewModel = CreateCardActions(new FakeDiaryRepository());
        var entry = Entry("Pinned diary", 2026, 7, 12);
        entry.IsPinned = true;
        var card = new MobileEntryCardViewModel(entry);

        viewModel.OpenCardActionsCommand.Execute(card);

        Assert.True(viewModel.IsCardSheetOpen);
        Assert.Equal("Pinned diary", viewModel.CardSheetTitle);
        Assert.Equal("取消置顶", viewModel.CardSheetPinText);
        Assert.Equal("收藏", viewModel.CardSheetFavoriteText);
        Assert.Same(card, viewModel.CurrentCard);
    }

    [Fact]
    public async Task CardActions_TogglePin_FlipsEntry_RaisesMutatedThenToast()
    {
        var repository = new FakeDiaryRepository();
        var entry = Entry("Diary", 2026, 7, 12);
        repository.Entries.Add(entry);
        var viewModel = CreateCardActions(repository);
        var order = new List<string>();
        viewModel.Mutated += args =>
        {
            order.Add($"mutated:{args.EntryDeleted}");
            return Task.CompletedTask;
        };
        viewModel.ToastRequested += message => order.Add($"toast:{message}");
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));

        await viewModel.ToggleCardPinCommand.ExecuteAsync(null);

        Assert.True(entry.IsPinned);
        Assert.False(viewModel.IsCardSheetOpen);
        Assert.Equal(["mutated:False", "toast:已置顶"], order);
    }

    [Fact]
    public async Task CardActions_Delete_SoftDeletes_RaisesMutatedDeleted()
    {
        var repository = new FakeDiaryRepository();
        var entry = Entry("Diary", 2026, 7, 12);
        repository.Entries.Add(entry);
        var viewModel = CreateCardActions(repository);
        CardMutatedEventArgs? mutated = null;
        string? toast = null;
        viewModel.Mutated += args =>
        {
            mutated = args;
            return Task.CompletedTask;
        };
        viewModel.ToastRequested += message => toast = message;
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));

        await viewModel.DeleteCardCommand.ExecuteAsync(null);

        Assert.NotNull(entry.DeletedAt);
        Assert.NotNull(mutated);
        Assert.True(mutated.EntryDeleted);
        Assert.Equal("已移入回收站，可在回收站恢复", toast);
    }

    [Fact]
    public async Task CardActions_CopyContent_CopiesTitleAndFullPlainTextBody()
    {
        var repository = new FakeDiaryRepository();
        var entry = Entry("海边日记", 2026, 7, 12);
        entry.Content = "<p>第一行 &amp; 序</p><p>第二行</p><p>第三行很长很长，超出卡片摘要的九十个字也必须完整复制进来才行，这里继续把正文写长一点确保不是摘要。</p>";
        repository.Entries.Add(entry);
        var clipboard = new RecordingClipboardService();
        var viewModel = CreateCardActions(repository, clipboardService: clipboard);
        string? toast = null;
        viewModel.ToastRequested += message => toast = message;
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));

        await viewModel.CopyCardContentCommand.ExecuteAsync(null);

        var copied = Assert.Single(clipboard.PlainCopies);
        Assert.Equal("海边日记\n\n第一行 & 序\n第二行\n第三行很长很长，超出卡片摘要的九十个字也必须完整复制进来才行，这里继续把正文写长一点确保不是摘要。", copied);
        Assert.Empty(clipboard.SensitiveCopies);
        Assert.Equal("已复制内容", toast);
        Assert.False(viewModel.IsCardSheetOpen);
    }

    [Fact]
    public async Task CardActions_CopyContent_BlankTitle_CopiesBodyOnly()
    {
        var repository = new FakeDiaryRepository();
        var entry = Entry(string.Empty, 2026, 7, 12);
        entry.Content = "纯文本正文，没有标题。";
        repository.Entries.Add(entry);
        var clipboard = new RecordingClipboardService();
        var viewModel = CreateCardActions(repository, clipboardService: clipboard);
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));

        await viewModel.CopyCardContentCommand.ExecuteAsync(null);

        Assert.Equal("纯文本正文，没有标题。", Assert.Single(clipboard.PlainCopies));
    }

    [Fact]
    public async Task CardActions_TagPanel_OpensWithAssignedStates_SaveAppliesDiff()
    {
        var repository = new FakeDiaryRepository();
        var entry = Entry("Diary", 2026, 7, 12);
        repository.Entries.Add(entry);
        var tags = new FakeTagRepository();
        var assigned = new DiaryTag { Name = "旅行" };
        var unassigned = new DiaryTag { Name = "工作" };
        tags.Tags.Add(assigned);
        tags.Tags.Add(unassigned);
        tags.Assignments.Add((entry.Id, assigned.Id));
        var viewModel = CreateCardActions(repository, tagRepository: tags);
        string? toast = null;
        viewModel.ToastRequested += message => toast = message;
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));

        await viewModel.OpenCardTagsCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsCardSheetOpen);
        Assert.True(viewModel.IsCardTagPanelOpen);
        Assert.Equal(2, viewModel.TagOptions.Count);
        Assert.True(viewModel.TagOptions[0].IsSelected);
        Assert.False(viewModel.TagOptions[1].IsSelected);

        // Untick the assigned tag, tick the other one, and add a brand-new tag.
        viewModel.ToggleCardTagOptionCommand.Execute(viewModel.TagOptions[0]);
        viewModel.ToggleCardTagOptionCommand.Execute(viewModel.TagOptions[1]);
        viewModel.NewTagName = "新标签";
        viewModel.AddCardTagCommand.Execute(null);
        Assert.Equal(3, viewModel.TagOptions.Count);
        Assert.True(viewModel.TagOptions[2].IsSelected);

        await viewModel.SaveCardTagsCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsCardTagPanelOpen);
        Assert.DoesNotContain((entry.Id, assigned.Id), tags.Assignments);
        Assert.Contains((entry.Id, unassigned.Id), tags.Assignments);
        var created = Assert.Single(tags.Tags, tag => tag.Name == "新标签");
        Assert.Contains((entry.Id, created.Id), tags.Assignments);
        Assert.Equal("标签已保存", toast);
    }

    [Fact]
    public async Task CardActions_Share_InvokesShareServiceWithExportedMarkdown()
    {
        var repository = new FakeDiaryRepository();
        var entry = Entry("分享日记", 2026, 7, 12);
        entry.Content = "<p>正文内容</p>";
        repository.Entries.Add(entry);
        var share = new RecordingShareService();
        var viewModel = CreateCardActions(repository, shareService: share);
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));

        await viewModel.ShareCardCommand.ExecuteAsync(null);

        var (title, text) = Assert.Single(share.Shared);
        Assert.Equal("分享日记", title);
        Assert.Contains("# 分享日记", text);
        Assert.Contains("正文内容", text);
        Assert.False(viewModel.IsCardSheetOpen);
    }

    [Fact]
    public async Task CardActions_Share_Unavailable_Toasts()
    {
        var repository = new FakeDiaryRepository();
        var entry = Entry("Diary", 2026, 7, 12);
        repository.Entries.Add(entry);
        var share = new RecordingShareService { Result = false };
        var viewModel = CreateCardActions(repository, shareService: share);
        string? toast = null;
        viewModel.ToastRequested += message => toast = message;
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));

        await viewModel.ShareCardCommand.ExecuteAsync(null);

        Assert.Equal("当前设备不支持分享", toast);
    }

    [Fact]
    public void CardActions_Suppression_IsConsumedExactlyOnce()
    {
        var viewModel = CreateCardActions(new FakeDiaryRepository());
        var entryId = Guid.NewGuid();

        Assert.False(viewModel.TryConsumeSuppression(entryId));

        viewModel.SuppressNextCardOpen(entryId);

        Assert.True(viewModel.TryConsumeSuppression(entryId));
        Assert.False(viewModel.TryConsumeSuppression(entryId));
        Assert.False(viewModel.TryConsumeSuppression(Guid.NewGuid()));
    }

    [Fact]
    public void CardActions_Suppression_LivesForTheMenuSession_AndDiesWhenTheSheetCloses()
    {
        var repository = new FakeDiaryRepository();
        var entry = Entry("Diary", 2026, 7, 12);
        repository.Entries.Add(entry);
        var viewModel = CreateCardActions(repository);

        // The tick's order: arm the suppression, then open the sheet.
        // Opening must not clear what was just armed (the false→true
        // transition), and the suppression must still be there for
        // the release click no matter how long the press is held —
        // there is no clock in this contract anymore.
        viewModel.SuppressNextCardOpen(entry.Id);
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));
        Assert.True(viewModel.IsCardSheetOpen);
        Assert.True(viewModel.TryConsumeSuppression(entry.Id));

        // If the release click never arrived (capture lost after
        // the menu opened), the suppression dies with the sheet
        // instead of eating the next genuine tap on the card.
        viewModel.SuppressNextCardOpen(entry.Id);
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(entry));
        viewModel.CloseCardSheetCommand.Execute(null);
        Assert.False(viewModel.IsCardSheetOpen);
        Assert.False(viewModel.TryConsumeSuppression(entry.Id));
    }

    // ---- MobileEditorSessionViewModel ----

    [Fact]
    public void EditorSession_InsertCommands_RaiseBridgeEventsWithContractNames()
    {
        var editor = CreateEditorViewModel();
        var session = CreateEditorSession(editor);
        string? command = null;
        string? insertedText = null;
        editor.EditorCommandRequested += (_, value) => command = value;
        editor.TextInsertRequested += (_, value) => insertedText = value;

        session.InsertDividerCommand.Execute(null);
        Assert.Equal(EditorCommands.Divider, command);

        session.InsertCodeBlockCommand.Execute(null);
        Assert.Equal(EditorCommands.Code, command);

        session.InsertDateCommand.Execute(null);
        Assert.Equal(DateTime.Now.ToString("yyyy年M月d日"), insertedText);

        session.InsertTimeCommand.Execute(null);
        Assert.Equal(DateTime.Now.ToString("HH:mm"), insertedText);
    }

    [Fact]
    public async Task EditorSession_InsertImage_PickerRequest_KeepsTheImagesLabel()
    {
        // B4 review M2's other half: FilePickerRequest grew a label
        // so the SSH key import can name its own filter — the image
        // path must keep presenting as "Images" exactly as before.
        // The dialog title follows the current language. A cancelled
        // pick is enough: the request is what is pinned.
        var editor = CreateEditorViewModel();
        editor.LoadEntry(Entry("t", 2026, 7, 12));
        var picker = new FakeFilePickerService(); // PickedContent null = cancelled
        var repository = new FakeDiaryRepository();
        var session = new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(repository),
            repository,
            picker,
            CreateCardActions(repository));

        await session.InsertImageCommand.ExecuteAsync(null);

        Assert.NotNull(picker.LastContentRequest);
        Assert.Equal("Images", picker.LastContentRequest.FileTypeLabel);
        Assert.Equal("插入图片", picker.LastContentRequest.Title);
    }

    [Fact]
    public void EditorSession_ChipTexts_DefaultToUnset()
    {
        var session = CreateEditorSession(CreateEditorViewModel());

        Assert.Equal("分类：未分类 ▾", session.CategoryChipText);
        Assert.Equal("心情：未设置 ▾", session.MoodChipText);
        Assert.Equal("天气：未设置 ▾", session.WeatherChipText);
    }

    [Fact]
    public void EditorSession_MoodSheet_SelectionAppliesToEditor()
    {
        var editor = CreateEditorViewModel();
        var session = CreateEditorSession(editor);

        session.OpenMoodSheetCommand.Execute(null);

        Assert.True(session.IsMetaSheetOpen);
        Assert.Equal("选择心情", session.MetaSheetTitle);
        Assert.Equal(editor.MoodOptions.Count, session.MetaSheetOptions.Count);

        var option = session.MetaSheetOptions.First(candidate => candidate.Value is EntryMetaOption { Value: not null });
        session.SelectMetaOptionCommand.Execute(option);

        Assert.False(session.IsMetaSheetOpen);
        var selected = Assert.IsType<EntryMetaOption>(option.Value);
        Assert.Equal(selected.Value, editor.SelectedMoodOption?.Value);
        Assert.Equal($"心情：{selected.Value} ▾", session.MoodChipText);
    }

    // ---- Factories / helpers ----

    private static MobileCardActionsViewModel CreateCardActions(
        FakeDiaryRepository repository,
        FakeTagRepository? tagRepository = null,
        RecordingShareService? shareService = null,
        RecordingClipboardService? clipboardService = null)
    {
        return new MobileCardActionsViewModel(
            repository,
            tagRepository ?? new FakeTagRepository(),
            shareService ?? new RecordingShareService(),
            clipboardService ?? new RecordingClipboardService());
    }

    private static MobileDiaryViewModel CreateDiaryViewModel(
        FakeDiaryRepository? repository = null,
        FakeTimelineService? timelineService = null,
        FakeStatisticsService? statisticsService = null)
    {
        repository ??= new FakeDiaryRepository();
        return new MobileDiaryViewModel(
            new DiaryListViewModel(repository),
            new TimelinePanelViewModel(timelineService ?? new FakeTimelineService()),
            new StatisticsPanelViewModel(statisticsService ?? new FakeStatisticsService()),
            repository,
            new FakeAttachmentRepository(),
            new FakeTagRepository(),
            new FakeReaderRepository(),
            new RecordingClipboardService());
    }

    private static DiaryEditorViewModel CreateEditorViewModel()
    {
        return new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
    }

    private static MobileEditorSessionViewModel CreateEditorSession(DiaryEditorViewModel editor)
    {
        var repository = new FakeDiaryRepository();
        return new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(repository),
            repository,
            new FakeFilePickerService(),
            CreateCardActions(repository));
    }

    private static MobileTimelineDayViewModel Day(int year, int month, int day, int entries)
    {
        var cards = Enumerable.Range(0, entries)
            .Select(_ => new MobileEntryCardViewModel(Entry("t", year, month, day)))
            .ToList();
        return new MobileTimelineDayViewModel(new DateOnly(year, month, day), cards);
    }

    private static DiaryTimelineEntry TimelineEntry(string title)
    {
        return new DiaryTimelineEntry(
            Guid.NewGuid(), title, "snippet", null, null, [], false, false, DateTimeOffset.UtcNow);
    }

    private static DiaryEntry Entry(string title, int year, int month, int day)
    {
        return new DiaryEntry
        {
            Title = title,
            Content = $"{title} content",
            DiaryDate = new DateOnly(year, month, day),
            CreatedAt = new DateTimeOffset(year, month, day, 9, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(year, month, day, 10, 0, 0, TimeSpan.Zero)
        };
    }
}
