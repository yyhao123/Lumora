using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// Desktop strings follow the process language. This collection does not
/// run beside other tests, because switching language is process-wide.
/// </summary>
[Collection(LocalizationCollection.Name)]
public sealed class DesktopLocalizationTests : IDisposable
{
    public DesktopLocalizationTests()
    {
        LocalizationTestHost.ReleaseUiObservers();
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    public void Dispose()
    {
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    [Fact]
    public async Task EditorHeader_UsesChineseByDefault_AndEnglishAfterSwitch()
    {
        var editor = CreateEditor();
        try
        {
            var entry = new DiaryEntry
            {
                Title = UiFormat.UntitledSentinel,
                Content = string.Empty,
                DiaryDate = new DateOnly(2026, 12, 7),
                CreatedAt = new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2026, 12, 7, 2, 30, 0, TimeSpan.Zero),
                Mood = "开心",
                Weather = "晴",
            };

            editor.LoadEntry(entry);

            Assert.Equal(string.Empty, editor.Title);
            Assert.Contains("2026年12月7日", editor.HeaderDateText, StringComparison.Ordinal);
            Assert.Contains("星期一", editor.HeaderDateText, StringComparison.Ordinal);
            Assert.Contains("已保存", editor.HeaderMetaText, StringComparison.Ordinal);
            Assert.Equal("（点击添加标签）", editor.TagHintText);
            Assert.Equal("开心", editor.SelectedMoodOption?.Value);
            Assert.Equal("开心", editor.SelectedMoodOption?.Display);
            Assert.Equal("晴", editor.SelectedWeatherOption?.Display);

            LocalizationService.Instance.SetLanguage(LanguageType.en);

            Assert.Contains("December 7, 2026", editor.HeaderDateText, StringComparison.Ordinal);
            Assert.Contains("Monday", editor.HeaderDateText, StringComparison.Ordinal);
            Assert.Contains("Saved", editor.HeaderMetaText, StringComparison.Ordinal);
            Assert.Equal("(click to add tags)", editor.TagHintText);
            Assert.Equal("开心", editor.SelectedMoodOption?.Value);
            Assert.Equal("Happy", editor.SelectedMoodOption?.Display);
            Assert.Equal("Sunny", editor.SelectedWeatherOption?.Display);
            Assert.StartsWith("Saved ", editor.GetStatus().SaveState, StringComparison.Ordinal);
        }
        finally
        {
            editor.Dispose();
        }
    }

    [Fact]
    public async Task CalendarMonth_AndListTitle_FollowTheLanguage()
    {
        var calendar = new CalendarPanelViewModel(new StubCalendarService());
        var list = new DiaryListViewModel(new FakeDiaryRepository());
        try
        {
            await calendar.LoadAsync(new DateOnly(2026, 12, 7));
            Assert.Equal("2026年12月", calendar.MonthTitle);
            Assert.Equal("周日", calendar.WeekdayHeaders[0]);

            var created = await list.CreateNewEntryAsync();
            Assert.Equal(UiFormat.UntitledSentinel, created.Title);
            Assert.Equal("未命名", UiFormat.Title(LocalizationService.Instance, created.Title));

            LocalizationService.Instance.SetLanguage(LanguageType.en);

            Assert.Equal("December 2026", calendar.MonthTitle);
            Assert.Equal("Su", calendar.WeekdayHeaders[0]);
            Assert.Equal("Untitled", UiFormat.Title(LocalizationService.Instance, created.Title));
        }
        finally
        {
            calendar.Dispose();
            list.Dispose();
        }
    }

    private static DiaryEditorViewModel CreateEditor()
    {
        return new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
    }
}
