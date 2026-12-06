using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

public sealed class SettingsServiceTests
{
    [Fact]
    public async Task SetAndGet_RoundTripsAcrossServiceInstances()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
        var options = new StorageOptions(databasePath);

        var first = new SqliteSettingsService(options);
        await first.SetAsync(SettingKeys.EditorFontFamily, "Consolas");
        await first.SetAsync(SettingKeys.EditorFontSize, 18);
        await first.SetAsync(SettingKeys.AutoSaveEnabled, false);
        await first.SetAsync(SettingKeys.AutoSaveIntervalSeconds, 30);

        // A brand-new instance over the same file must see the persisted values.
        var second = new SqliteSettingsService(options);
        Assert.Equal("Consolas", await second.GetAsync(SettingKeys.EditorFontFamily, SettingKeys.DefaultEditorFontFamily));
        Assert.Equal(18, await second.GetAsync(SettingKeys.EditorFontSize, SettingKeys.DefaultEditorFontSize));
        Assert.False(await second.GetAsync(SettingKeys.AutoSaveEnabled, SettingKeys.DefaultAutoSaveEnabled));
        Assert.Equal(30, await second.GetAsync(SettingKeys.AutoSaveIntervalSeconds, SettingKeys.DefaultAutoSaveIntervalSeconds));
    }

    [Fact]
    public async Task Get_MissingKey_ReturnsDefault()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
        var service = new SqliteSettingsService(new StorageOptions(databasePath));

        Assert.Equal(SettingKeys.DefaultAutoSaveIntervalSeconds,
            await service.GetAsync(SettingKeys.AutoSaveIntervalSeconds, SettingKeys.DefaultAutoSaveIntervalSeconds));
        Assert.True(await service.GetAsync(SettingKeys.AutoSaveEnabled, SettingKeys.DefaultAutoSaveEnabled));
    }
}
