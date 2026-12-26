using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// Phase 2 package F (theme system + reading mode): the persisted
/// choice and its palette mapping, the editor script factory's theme
/// invocation, the derived-palette correspondence, and the reading
/// view-model's document building for both entry modes.
/// </summary>
public sealed class Phase2PackageFTests
{
    [Fact]
    public async Task ThemeService_DefaultsToDark_AndPersistsChoice()
    {
        var settings = new FakeSettingsService();
        var service = new AppThemeService(settings);

        await service.InitializeAsync();
        Assert.Equal(AppThemeChoice.Dark, service.Choice);
        Assert.Equal(EditorPalette.Dark, service.GetEditorPalette());

        await service.SetChoiceAsync(AppThemeChoice.Light);
        Assert.Equal(AppThemeChoice.Light, service.Choice);
        Assert.Equal(EditorPalette.Light, service.GetEditorPalette());
        Assert.Equal("Light", await settings.GetAsync(SettingKeys.AppTheme, ""));

        // A fresh service over the same store restores the choice.
        var restored = new AppThemeService(settings);
        await restored.InitializeAsync();
        Assert.Equal(AppThemeChoice.Light, restored.Choice);
    }

    [Fact]
    public async Task ThemeService_EyeCarePalette_AndFollowSystemFallback()
    {
        var service = new AppThemeService(new FakeSettingsService());
        await service.InitializeAsync();

        await service.SetChoiceAsync(AppThemeChoice.EyeCare);
        Assert.Equal(EditorPalette.EyeCare, service.GetEditorPalette());

        await service.SetChoiceAsync(AppThemeChoice.System);
        Assert.Equal(AppThemeChoice.System, service.Choice);
        // The follow-system palette resolves through the ambient
        // application's ActualThemeVariant, which other test classes
        // may have created with any variant — so here we only assert
        // it resolves to one of the three known palettes (the pinned
        // mappings are covered by the assertions above and by
        // ThemeService_DefaultsToDark_AndPersistsChoice).
        Assert.Contains(service.GetEditorPalette(),
            new[] { EditorPalette.Dark, EditorPalette.Light, EditorPalette.EyeCare, EditorPalette.Navy });
    }

    [Fact]
    public async Task ThemeService_NotifiesBeforePersisting_AndOnSameChoiceReselect()
    {
        // Editor-theme incident (2026-12-21): the native shell
        // flipped to light immediately but ThemeChanged waited for
        // the settings write, so the editor WebView stayed dark;
        // re-selecting the same choice never notified at all.
        var settings = new BlockingSettingsService();
        var service = new AppThemeService(settings);
        await service.InitializeAsync();

        var notifications = 0;
        service.ThemeChanged += (_, _) => notifications++;

        var pending = service.SetChoiceAsync(AppThemeChoice.Light);
        Assert.Equal(1, notifications);
        Assert.False(pending.IsCompleted);
        settings.ReleaseWrites();
        await pending;

        await service.SetChoiceAsync(AppThemeChoice.Light);
        Assert.Equal(2, notifications);
    }

    private sealed class BlockingSettingsService : ISettingsService
    {
        private readonly TaskCompletionSource _writeGate = new();
        private bool _released;

        public event EventHandler<string>? SettingsChanged;

        public void ReleaseWrites()
        {
            _released = true;
            _writeGate.TrySetResult();
        }

        public Task<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default)
            => Task.FromResult(defaultValue);

        public async Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            if (!_released)
            {
                await _writeGate.Task;
            }

            SettingsChanged?.Invoke(this, key);
        }
    }

    [Fact]
    public void EditorScript_SetTheme_SerializesPaletteAsJsonObject()
    {
        var script = EditorScript.SetTheme(EditorPalette.Dark);

        Assert.StartsWith("window.shiguang.setTheme({", script);
        Assert.Contains("\"background\":\"#2F3335\"", script);
        Assert.Contains("\"accent\":\"#F59E0B\"", script);
        Assert.Contains("\"codeBackground\":\"#202325\"", script);
        Assert.EndsWith("});", script);
    }

    [Fact]
    public void Palettes_KeepTheRoleCorrespondence()
    {
        // Dark is the shipped定版, value for value.
        Assert.Equal("#2F3335", EditorPalette.Dark.Background);
        Assert.Equal("#F59E0B", EditorPalette.Dark.Accent);

        // Light: same roles, paper-white surface, amber deepened one
        // step for contrast on white.
        Assert.Equal("#FFFFFF", EditorPalette.Light.Background);
        Assert.Equal("#26282B", EditorPalette.Light.Foreground);
        Assert.Equal("#D97706", EditorPalette.Light.Accent);

        // Eye-care: the beige paper axis, brown ink, amber deepened
        // further for contrast on beige.
        Assert.Equal("#F3EAD0", EditorPalette.EyeCare.Background);
        Assert.Equal("#38301F", EditorPalette.EyeCare.Foreground);
        Assert.Equal("#B45309", EditorPalette.EyeCare.Accent);

        // Navy （藏青）: navy editor stage, amber unchanged.
        Assert.Equal("#1C2433", EditorPalette.Navy.Background);
        Assert.Equal("#E8EDF5", EditorPalette.Navy.Foreground);
        Assert.Equal("#F59E0B", EditorPalette.Navy.Accent);
    }

    [Fact]
    public async Task ThemeService_NavyChoice_PersistsAndMapsPalette()
    {
        var settings = new FakeSettingsService();
        var service = new AppThemeService(settings);
        await service.InitializeAsync();
        Assert.Equal(AppThemeChoice.Dark, service.Choice);

        await service.SetChoiceAsync(AppThemeChoice.Navy);
        Assert.Equal(EditorPalette.Navy, service.GetEditorPalette());
        Assert.Equal("Navy", await settings.GetAsync(SettingKeys.AppTheme, ""));

        var restored = new AppThemeService(settings);
        await restored.InitializeAsync();
        Assert.Equal(AppThemeChoice.Navy, restored.Choice);
    }

    [Fact]
    public void ReadingViewModel_RichEntry_BuildsThemedDocument()
    {
        var entry = new DiaryEntry
        {
            Title = "晨记",
            DiaryDate = new DateOnly(2026, 4, 13),
            Content = "<p>正文 <strong>粗体</strong></p>",
        };

        var viewModel = ReadingViewModel.Create(
            entry,
            new FakeDocumentService(),
            new Shiguang.Infrastructure.Data.MarkdownRenderService(),
            EditorPalette.Light,
            "Default",
            16);

        Assert.Equal("晨记", viewModel.Title);
        Assert.Contains("<strong>粗体</strong>", viewModel.DocumentHtml);
        Assert.Contains(EditorPalette.Light.Background, viewModel.DocumentHtml);
        Assert.Contains(EditorPalette.Light.Accent, viewModel.DocumentHtml);
    }

    [Fact]
    public void ReadingViewModel_MarkdownEntry_RendersSource()
    {
        var entry = new DiaryEntry
        {
            Title = "MD",
            DiaryDate = new DateOnly(2026, 4, 13),
            Content = "正文 **粗体**",
            EditorMode = EntryEditorMode.Markdown,
        };

        var viewModel = ReadingViewModel.Create(
            entry,
            new FakeDocumentService(),
            new Shiguang.Infrastructure.Data.MarkdownRenderService(),
            EditorPalette.Dark,
            "Default",
            16);

        Assert.Contains("<strong>粗体</strong>", viewModel.DocumentHtml);
        Assert.DoesNotContain("**粗体**", viewModel.DocumentHtml);
        Assert.Contains(EditorPalette.Dark.Background, viewModel.DocumentHtml);
    }
}
