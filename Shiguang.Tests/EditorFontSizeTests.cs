using Shiguang.App.ViewModels;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// Editor font-size selector (user report 2026-12-17: changing the
/// size in the desktop format row did nothing). The persist path
/// wrote family+size as a pair; the family write raised
/// SettingsChanged, the editor reloaded BOTH values, read the
/// not-yet-written old size back over the user's pick, and the
/// pair write then persisted the reverted value.
/// </summary>
public sealed class EditorFontSizeTests
{
    [Fact]
    public async Task ChangingFontSize_SticksAndPersists()
    {
        var settings = new FakeSettingsService();
        var editor = new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            settings,
            new FakeCategoryRepository());
        await Task.Delay(50);
        Assert.Equal(SettingKeys.DefaultEditorFontSize, editor.SelectedFontSize);

        editor.SelectedFontSize = 20;
        await Task.Delay(50);

        Assert.Equal(20, editor.SelectedFontSize);
        Assert.Equal(20, await settings.GetAsync(SettingKeys.EditorFontSize, 0));
    }

    [Fact]
    public async Task ChangingFontFamily_DoesNotRevertFontSize()
    {
        var settings = new FakeSettingsService();
        var editor = new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            settings,
            new FakeCategoryRepository());
        await Task.Delay(50);

        editor.SelectedFontSize = 18;
        await Task.Delay(50);
        editor.SelectedFontFamily = "Consolas";
        await Task.Delay(50);

        Assert.Equal(18, editor.SelectedFontSize);
        Assert.Equal("Consolas", editor.SelectedFontFamily);
        Assert.Equal(18, await settings.GetAsync(SettingKeys.EditorFontSize, 0));
        Assert.Equal("Consolas", await settings.GetAsync(SettingKeys.EditorFontFamily, ""));
    }
}
