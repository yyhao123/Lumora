using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// The template library service (Phase 2 package B): built-in seeding,
/// CRUD rules, and the single-default invariant, against real SQLite.
/// </summary>
public sealed class TemplateServiceTests
{
    [Fact]
    public async Task FirstList_SeedsTenBuiltIns()
    {
        var service = NewService();
        var templates = await service.ListAsync();

        Assert.Equal(10, templates.Count);
        Assert.All(templates, template => Assert.True(template.IsBuiltIn));
        Assert.Equal(
            ["morning", "evening", "weekly", "monthly", "travel", "reading", "gratitude", "three-things", "daily-review", "heart-questions"],
            templates.Select(template => template.Key).ToArray());
        Assert.All(templates, template => Assert.Contains("##", template.Content));
    }

    [Fact]
    public async Task Seeding_IsIdempotentAcrossInstances()
    {
        var databasePath = NewDatabasePath();
        var first = new SqliteTemplateService(new StorageOptions(databasePath));
        var second = new SqliteTemplateService(new StorageOptions(databasePath));

        await first.ListAsync();
        var templates = await second.ListAsync();

        Assert.Equal(10, templates.Count(template => template.IsBuiltIn));
    }

    [Fact]
    public async Task Default_StartsUnset_AndMovesWithSetDefault()
    {
        var service = NewService();
        Assert.Null(await service.GetDefaultAsync());

        var templates = await service.ListAsync();
        await service.SetDefaultAsync(templates[0].Id);
        Assert.Equal(templates[0].Id, (await service.GetDefaultAsync())?.Id);

        await service.SetDefaultAsync(templates[1].Id);
        var current = await service.GetDefaultAsync();
        Assert.Equal(templates[1].Id, current?.Id);
        Assert.Equal(1, (await service.ListAsync()).Count(template => template.IsDefault));

        await service.SetDefaultAsync(null);
        Assert.Null(await service.GetDefaultAsync());
    }

    [Fact]
    public async Task Create_AppendsUserTemplateAfterBuiltIns()
    {
        var service = NewService();
        var created = await service.CreateAsync("我的模板", "<h2>标题</h2><p>正文</p>");

        var templates = await service.ListAsync();
        Assert.Equal(11, templates.Count);
        Assert.False(created.IsBuiltIn);
        Assert.Null(created.Key);
        Assert.Equal(created.Id, templates[^1].Id);
        Assert.Equal("<h2>标题</h2><p>正文</p>", (await service.GetAsync(created.Id))?.Content);
    }

    [Fact]
    public async Task Update_RenamesUserTemplate_ButRejectsBuiltIns()
    {
        var service = NewService();
        var created = await service.CreateAsync("旧名", "<p>x</p>");
        await service.UpdateAsync(created with { Name = "新名" });
        Assert.Equal("新名", (await service.GetAsync(created.Id))?.Name);

        var builtIn = (await service.ListAsync())[0];
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateAsync(builtIn with { Name = "改名" }));
    }

    [Fact]
    public async Task Delete_RemovesUserTemplate_ClearsDefault_ButRejectsBuiltIns()
    {
        var service = NewService();
        var created = await service.CreateAsync("临时", "<p>x</p>");
        await service.SetDefaultAsync(created.Id);
        await service.DeleteAsync(created.Id);

        Assert.Null(await service.GetAsync(created.Id));
        Assert.Null(await service.GetDefaultAsync());

        var builtIn = (await service.ListAsync())[0];
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync(builtIn.Id));
    }

    private static SqliteTemplateService NewService() => new(new StorageOptions(NewDatabasePath()));

    private static string NewDatabasePath()
    {
        var directory = Path.Combine(Path.GetTempPath(), "shiguang-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "diary.db");
    }
}
