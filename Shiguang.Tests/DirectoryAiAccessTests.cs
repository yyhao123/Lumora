using Microsoft.Data.Sqlite;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// v22 directories + AI access: schema migration to the fixed-id
/// life-diary directory, directory CRUD, diary-statistics isolation
/// (knowledge directories stay out), and the AiActionService
/// permission matrix (Off / Read / ReadWrite / WriteOnly) with its
/// gates (master switch, lock, revoked/expired tokens), audit rows,
/// idempotent create and payload validation.
/// </summary>
public sealed class DirectoryAiAccessTests
{
    // ---------- migration ----------

    [Fact]
    public async Task Migration_FreshDatabase_HasFixedLifeDiaryAtV23()
    {
        var env = Fixture.Create();

        var directories = await env.Directories.ListAsync();

        var life = Assert.Single(directories);
        Assert.Equal(DirectoryDefaults.LifeDiaryId, life.Id);
        Assert.Equal(DirectoryDefaults.LifeDiaryName, life.Name);
        Assert.Equal(DirectoryKind.Diary, life.Kind);
        Assert.True(life.IsDefault);
        Assert.Equal(0, life.EntryCount);
        Assert.Equal(23L, await GetUserVersionAsync(env.DatabasePath)); // v23 = nested directories

        // AI access exists but is off until the user enables it.
        Assert.False(await env.Store.GetMasterEnabledAsync());
    }

    [Fact]
    public async Task Migration_V21Database_BackfillsEntriesToLifeDiary_AndIsIdempotent()
    {
        var env = Fixture.Create();
        var first = await env.SeedUserEntryAsync(
            DirectoryDefaults.LifeDiaryId, "旧条目一", "v21 时代的正文");
        var second = await env.SeedUserEntryAsync(
            DirectoryDefaults.LifeDiaryId, "旧条目二", "另一篇旧正文");

        // Rewind to a v21-shaped database: no directory/AI tables,
        // no DirectoryId/Source columns, user_version stamped 21.
        await DowngradeToV21Async(env.DatabasePath);
        Assert.Equal(21L, await GetUserVersionAsync(env.DatabasePath));

        // A real upgrade is a new process opening the old file, so
        // use fresh repository instances (the seeding instance has
        // already cached "schema ready" for this path).
        var options = new StorageOptions(env.DatabasePath);
        var reopenedEntries = new SqliteDiaryRepository(options);
        var reopenedDirectories = new SqliteDirectoryRepository(options, reopenedEntries);

        // First repository use upgrades in place.
        var entries = await reopenedEntries.ListAsync();
        Assert.Equal(23L, await GetUserVersionAsync(env.DatabasePath)); // v23 = nested directories

        var life = Assert.Single(await reopenedDirectories.ListAsync());
        Assert.Equal(DirectoryDefaults.LifeDiaryId, life.Id);
        Assert.Equal(DirectoryKind.Diary, life.Kind);
        Assert.True(life.IsDefault);
        Assert.Equal(2, life.EntryCount);

        foreach (var seeded in new[] { first, second })
        {
            var migrated = Assert.Single(entries, e => e.Id == seeded.Id);
            Assert.Equal(DirectoryDefaults.LifeDiaryId, migrated.DirectoryId);
            Assert.Equal(EntrySources.User, migrated.Source);
        }

        // Re-running the migration (fresh process simulation via
        // cache invalidation, then again) changes nothing: still
        // exactly one life-diary row, entries untouched.
        DatabaseMigrator.InvalidateMigratedCache(env.DatabasePath);
        await DatabaseMigrator.EnsureMigratedAsync(env.DatabasePath);
        await DatabaseMigrator.EnsureMigratedAsync(env.DatabasePath);

        Assert.Equal(23L, await GetUserVersionAsync(env.DatabasePath));
        Assert.Single(await reopenedDirectories.ListAsync());
        var after = await reopenedEntries.ListAsync();
        Assert.Equal(2, after.Count);
        Assert.All(after, e =>
        {
            Assert.Equal(DirectoryDefaults.LifeDiaryId, e.DirectoryId);
            Assert.Equal(EntrySources.User, e.Source);
        });
    }

    [Fact]
    public async Task Migration_TwoIndependentDatabases_ConvergeOnSameLifeDiaryId()
    {
        // Device A: brand-new database.
        var fresh = Fixture.Create();
        var freshLife = Assert.Single(await fresh.Directories.ListAsync());

        // Device B: existing v21 database upgraded in place.
        var upgraded = Fixture.Create();
        await upgraded.SeedUserEntryAsync(
            DirectoryDefaults.LifeDiaryId, "另一台设备的旧条目", "正文");
        await DowngradeToV21Async(upgraded.DatabasePath);
        var reopened = new SqliteDirectoryRepository(
            new StorageOptions(upgraded.DatabasePath));
        var upgradedLife = Assert.Single(await reopened.ListAsync());

        Assert.Equal(DirectoryDefaults.LifeDiaryId, freshLife.Id);
        Assert.Equal(freshLife.Id, upgradedLife.Id);
    }

    // ---------- directory CRUD ----------

    [Fact]
    public async Task DirectoryCrud_CreateRenameAndRekind()
    {
        var env = Fixture.Create();

        var created = await env.Directories.CreateAsync(
            "  技术笔记  ", DirectoryKind.Knowledge, "记技术方案");
        Assert.Equal("技术笔记", created.Name);
        Assert.Equal(DirectoryKind.Knowledge, created.Kind);
        Assert.False(created.IsDefault);
        Assert.Equal("记技术方案", created.Purpose);

        var fetched = await env.Directories.GetAsync(created.Id);
        Assert.NotNull(fetched);
        Assert.Equal(created.Id, fetched!.Id);
        Assert.Equal(0, fetched.EntryCount);

        fetched.Name = "工作日记";
        fetched.Kind = DirectoryKind.Diary;
        fetched.Purpose = "改成日记类";
        await env.Directories.UpdateAsync(fetched);

        var renamed = await env.Directories.GetAsync(created.Id);
        Assert.NotNull(renamed);
        Assert.Equal("工作日记", renamed!.Name);
        Assert.Equal(DirectoryKind.Diary, renamed.Kind);
        Assert.Equal("改成日记类", renamed.Purpose);

        // Life diary is still there alongside, untouched.
        var all = await env.Directories.ListAsync();
        Assert.Equal(2, all.Count);
        Assert.Contains(all, d => d.Id == DirectoryDefaults.LifeDiaryId);
    }

    [Fact]
    public async Task DirectoryCrud_SetDefault_ClearsOtherDefaults()
    {
        var env = Fixture.Create();
        Assert.Equal(
            DirectoryDefaults.LifeDiaryId,
            (await env.Directories.GetDefaultAsync()).Id);

        var first = await env.Directories.CreateAsync("知识库", DirectoryKind.Knowledge);
        first.IsDefault = true;
        await env.Directories.UpdateAsync(first);

        Assert.Equal(first.Id, (await env.Directories.GetDefaultAsync()).Id);
        var life = await env.Directories.GetAsync(DirectoryDefaults.LifeDiaryId);
        Assert.NotNull(life);
        Assert.False(life!.IsDefault);

        var second = await env.Directories.CreateAsync("摘抄", DirectoryKind.Knowledge);
        second.IsDefault = true;
        await env.Directories.UpdateAsync(second);

        Assert.Equal(second.Id, (await env.Directories.GetDefaultAsync()).Id);
        var all = await env.Directories.ListAsync();
        Assert.Single(all, d => d.IsDefault);
        Assert.False((await env.Directories.GetAsync(first.Id))!.IsDefault);
    }

    [Fact]
    public async Task DirectoryCrud_Delete_MovesEntriesBackToLifeDiary_LifeDiaryRefused()
    {
        var env = Fixture.Create();
        var knowledge = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var one = await env.SeedUserEntryAsync(knowledge.Id, "笔记一", "正文一");
        var two = await env.SeedUserEntryAsync(knowledge.Id, "笔记二", "正文二");
        var staying = await env.SeedUserEntryAsync(
            DirectoryDefaults.LifeDiaryId, "生活条目", "正文");

        var moved = await env.Directories.DeleteAsync(knowledge.Id);

        Assert.Equal(
            new[] { one.Id, two.Id }.OrderBy(id => id),
            moved.OrderBy(id => id));
        Assert.Null(await env.Directories.GetAsync(knowledge.Id));
        Assert.DoesNotContain(
            await env.Directories.ListAsync(), d => d.Id == knowledge.Id);

        // Entries survive in the life diary; the life entry is untouched.
        foreach (var seeded in new[] { one, two, staying })
        {
            var entry = await env.Entries.GetByIdAsync(seeded.Id);
            Assert.NotNull(entry);
            Assert.Equal(DirectoryDefaults.LifeDiaryId, entry!.DirectoryId);
        }

        // Deleting again (or a missing directory) moves nothing.
        Assert.Empty(await env.Directories.DeleteAsync(knowledge.Id));
        Assert.Empty(await env.Directories.DeleteAsync(Guid.NewGuid()));

        // The life diary itself can never be deleted.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => env.Directories.DeleteAsync(DirectoryDefaults.LifeDiaryId));
        Assert.NotNull(await env.Directories.GetAsync(DirectoryDefaults.LifeDiaryId));
    }

    [Fact]
    public async Task DirectoryCrud_MoveEntry()
    {
        var env = Fixture.Create();
        var knowledge = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var entry = await env.SeedUserEntryAsync(
            DirectoryDefaults.LifeDiaryId, "待移动", "正文");

        Assert.True(await env.Directories.MoveEntryAsync(entry.Id, knowledge.Id));
        Assert.Equal(
            knowledge.Id,
            (await env.Entries.GetByIdAsync(entry.Id))!.DirectoryId);
        Assert.Contains(
            await env.Directories.ListEntriesAsync(knowledge.Id),
            e => e.Id == entry.Id);
        Assert.DoesNotContain(
            await env.Directories.ListEntriesAsync(DirectoryDefaults.LifeDiaryId),
            e => e.Id == entry.Id);

        // Missing target directory / missing entry: refused, no change.
        Assert.False(await env.Directories.MoveEntryAsync(entry.Id, Guid.NewGuid()));
        Assert.False(await env.Directories.MoveEntryAsync(Guid.NewGuid(), knowledge.Id));
        Assert.Equal(
            knowledge.Id,
            (await env.Entries.GetByIdAsync(entry.Id))!.DirectoryId);

        // And back to the life diary.
        Assert.True(await env.Directories.MoveEntryAsync(
            entry.Id, DirectoryDefaults.LifeDiaryId));
        Assert.Equal(
            DirectoryDefaults.LifeDiaryId,
            (await env.Entries.GetByIdAsync(entry.Id))!.DirectoryId);
    }

    // ---------- statistics isolation ----------

    [Fact]
    public async Task Statistics_KnowledgeEntriesStayOutOfDiaryLists_SecondDiaryDirectoryCounts()
    {
        var env = Fixture.Create();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var knowledge = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var workDiary = await env.Directories.CreateAsync("工作日记", DirectoryKind.Diary);

        var lifeEntry = await env.SeedUserEntryAsync(
            DirectoryDefaults.LifeDiaryId, "今日生活", "正文", today);
        var knowledgeEntry = await env.SeedUserEntryAsync(
            knowledge.Id, "今日笔记", "正文", today);
        var workEntry = await env.SeedUserEntryAsync(
            workDiary.Id, "今日工作", "正文", today);

        // The unfiltered list still sees everything.
        var all = await env.Entries.ListAsync();
        Assert.Equal(3, all.Count);

        // Diary口径: life + second diary-kind directory merge,
        // today's knowledge entry does not count as diary writing.
        var diaryEntries = await env.Entries.ListDiaryEntriesAsync();
        Assert.Contains(diaryEntries, e => e.Id == lifeEntry.Id);
        Assert.Contains(diaryEntries, e => e.Id == workEntry.Id);
        Assert.DoesNotContain(diaryEntries, e => e.Id == knowledgeEntry.Id);

        IDiaryRepository repository = env.Entries;
        var todayDiary = await repository.ListDiaryEntriesByDateAsync(today);
        Assert.Contains(todayDiary, e => e.Id == lifeEntry.Id);
        Assert.Contains(todayDiary, e => e.Id == workEntry.Id);
        Assert.DoesNotContain(todayDiary, e => e.Id == knowledgeEntry.Id);
    }

    [Fact]
    public async Task Statistics_EntryWithUnknownDirectory_StaysVisibleInDiaryList()
    {
        // Sync race: the entry arrived before its directory row.
        // It must not silently vanish from the diary timeline.
        var env = Fixture.Create();
        var orphan = await env.SeedUserEntryAsync(
            Guid.NewGuid(), "目录还没同步到的条目", "正文");

        var diaryEntries = await env.Entries.ListDiaryEntriesAsync();
        Assert.Contains(diaryEntries, e => e.Id == orphan.Id);
    }

    // ---------- permission matrix ----------

    [Theory]
    [InlineData(AiPermissionLevel.Off)]
    [InlineData(AiPermissionLevel.Read)]
    [InlineData(AiPermissionLevel.ReadWrite)]
    [InlineData(AiPermissionLevel.WriteOnly)]
    public async Task PermissionMatrix_ListSearchReadCreateAppend(AiPermissionLevel level)
    {
        var env = Fixture.Create();
        const string directoryName = "秘密知识目录xyz";
        const string marker = "MATRIXMARKER";
        var directory = await env.Directories.CreateAsync(directoryName, DirectoryKind.Knowledge);
        var userEntry = await env.SeedUserEntryAsync(
            directory.Id, "用户条目", $"用户正文 {marker} 结尾");
        var (client, _) = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(directory.Id, client.Id, level);

        var canRead = level is AiPermissionLevel.Read or AiPermissionLevel.ReadWrite;
        var canWrite = level is AiPermissionLevel.ReadWrite or AiPermissionLevel.WriteOnly;

        // list: an Off directory is not listed at all (name included);
        // write-only reports no entry count.
        var listed = Ok(await env.Service.ListDirectoriesAsync(client));
        if (level == AiPermissionLevel.Off)
        {
            Assert.Empty(listed);
            Assert.DoesNotContain(listed, d => d.Name.Contains(directoryName));
        }
        else
        {
            var info = Assert.Single(listed);
            Assert.Equal(directory.Id, info.Id);
            Assert.Equal(directoryName, info.Name);
            Assert.Equal("knowledge", info.Kind);
            Assert.Equal(level.ToWire(), info.Permission);
            if (canRead)
            {
                Assert.Equal(1, info.EntryCount);
            }
            else
            {
                Assert.Null(info.EntryCount);
            }
        }

        // search (global): only readable directories contribute hits.
        var globalSearch = Ok(await env.Service.SearchEntriesAsync(client, marker));
        if (canRead)
        {
            var hit = Assert.Single(globalSearch.Hits);
            Assert.Equal(userEntry.Id, hit.EntryId);
            Assert.Equal(directory.Id, hit.DirectoryId);
            Assert.Equal(1, globalSearch.Total);
        }
        else
        {
            Assert.Empty(globalSearch.Hits);
            Assert.Equal(0, globalSearch.Total);
        }

        // search (scoped): no-read and missing directory are the
        // same NOT_FOUND, so existence cannot be probed.
        var scopedSearch = await env.Service.SearchEntriesAsync(
            client, marker, directoryId: directory.Id);
        if (canRead)
        {
            Assert.Single(Ok(scopedSearch).Hits);
        }
        else
        {
            AssertFail(scopedSearch, AiErrorCodes.NotFound);
        }

        AssertFail(
            await env.Service.SearchEntriesAsync(client, marker, directoryId: Guid.NewGuid()),
            AiErrorCodes.NotFound);

        // read: same NOT_FOUND for no-permission and missing entry.
        var read = await env.Service.ReadEntryAsync(client, userEntry.Id);
        if (canRead)
        {
            var content = Ok(read);
            Assert.Equal(userEntry.Id, content.EntryId);
            Assert.Equal(directoryName, content.DirectoryName);
            Assert.Contains(marker, content.ContentMarkdown);
            Assert.Equal(EntrySources.User, content.Source);
        }
        else
        {
            AssertFail(read, AiErrorCodes.NotFound);
        }

        AssertFail(
            await env.Service.ReadEntryAsync(client, Guid.NewGuid()),
            AiErrorCodes.NotFound);

        // create: read-only is an honest PERMISSION_DENIED (the
        // directory is visible to the client); Off and missing are
        // indistinguishable NOT_FOUND.
        var create = await env.Service.CreateEntryAsync(
            client, directory.Id, "AI 写入的条目", "AI 正文内容");
        Guid? createdId = null;
        if (canWrite)
        {
            var created = Ok(create);
            Assert.False(created.AlreadyExisted);
            createdId = created.EntryId;

            var stored = await env.Entries.GetByIdAsync(created.EntryId);
            Assert.NotNull(stored);
            Assert.Equal(directory.Id, stored!.DirectoryId);
            Assert.Equal(EntrySources.ForAiClient(client.Id), stored.Source);
            Assert.Equal("AI 正文内容", stored.Content);
        }
        else if (level == AiPermissionLevel.Read)
        {
            AssertFail(create, AiErrorCodes.PermissionDenied);
        }
        else
        {
            AssertFail(create, AiErrorCodes.NotFound);
        }

        AssertFail(
            await env.Service.CreateEntryAsync(client, Guid.NewGuid(), "标题", "正文"),
            AiErrorCodes.NotFound);

        // append to the user's own entry: only ReadWrite may.
        // Write-only is a drop box and must not touch user writing.
        var appendUser = await env.Service.AppendEntryAsync(
            client, userEntry.Id, "追加的一段");
        if (level == AiPermissionLevel.ReadWrite)
        {
            Assert.Equal(userEntry.Id, Ok(appendUser).EntryId);
            var stored = await env.Entries.GetByIdAsync(userEntry.Id);
            Assert.Contains("追加的一段", stored!.Content);
            Assert.Contains(marker, stored.Content);
        }
        else if (level == AiPermissionLevel.Off)
        {
            AssertFail(appendUser, AiErrorCodes.NotFound);
        }
        else
        {
            AssertFail(appendUser, AiErrorCodes.PermissionDenied);
        }

        AssertFail(
            await env.Service.AppendEntryAsync(client, Guid.NewGuid(), "追加"),
            AiErrorCodes.NotFound);

        // append to its own creation: allowed for both write tiers.
        // Write-only still cannot read or search it back.
        if (createdId is { } ownId)
        {
            var appendOwn = await env.Service.AppendEntryAsync(
                client, ownId, "自己条目的追加");
            Assert.Equal(ownId, Ok(appendOwn).EntryId);
            var stored = await env.Entries.GetByIdAsync(ownId);
            Assert.Contains("AI 正文内容", stored!.Content);
            Assert.Contains("自己条目的追加", stored.Content);

            if (level == AiPermissionLevel.WriteOnly)
            {
                AssertFail(
                    await env.Service.ReadEntryAsync(client, ownId),
                    AiErrorCodes.NotFound);
                var searchOwn = Ok(await env.Service.SearchEntriesAsync(client, "AI 正文内容"));
                Assert.Empty(searchOwn.Hits);
            }
        }
    }

    // ---------- gates: lock / master switch / token ----------

    [Fact]
    public async Task Gate_Locked_RefusesEveryTool_UnlockRestores()
    {
        var env = Fixture.Create();
        var directory = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var userEntry = await env.SeedUserEntryAsync(directory.Id, "条目", "正文 LOCKMARKER");
        var (client, _) = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.ReadWrite);

        env.Unlocked = false;
        AssertFail(await env.Service.ListDirectoriesAsync(client), AiErrorCodes.Locked);
        AssertFail(await env.Service.SearchEntriesAsync(client, "LOCKMARKER"), AiErrorCodes.Locked);
        AssertFail(await env.Service.ReadEntryAsync(client, userEntry.Id), AiErrorCodes.Locked);
        AssertFail(
            await env.Service.CreateEntryAsync(client, directory.Id, "标题", "正文"),
            AiErrorCodes.Locked);
        AssertFail(
            await env.Service.AppendEntryAsync(client, userEntry.Id, "追加"),
            AiErrorCodes.Locked);

        // Nothing was written while locked.
        Assert.Single(await env.Directories.ListEntriesAsync(directory.Id));

        env.Unlocked = true;
        Assert.Single(Ok(await env.Service.ListDirectoriesAsync(client)));
    }

    [Fact]
    public async Task Gate_MasterSwitch_DefaultOff_DisabledRefuses()
    {
        var env = Fixture.Create();
        var directory = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var (client, _) = await env.AddClientAsync(enableMaster: false);
        await env.Store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.ReadWrite);

        Assert.False(await env.Store.GetMasterEnabledAsync());
        AssertFail(
            await env.Service.ListDirectoriesAsync(client), AiErrorCodes.Disabled);
        AssertFail(
            await env.Service.CreateEntryAsync(client, directory.Id, "标题", "正文"),
            AiErrorCodes.Disabled);

        await env.Store.SetMasterEnabledAsync(true);
        Assert.Single(Ok(await env.Service.ListDirectoriesAsync(client)));

        await env.Store.SetMasterEnabledAsync(false);
        AssertFail(
            await env.Service.ListDirectoriesAsync(client), AiErrorCodes.Disabled);
    }

    [Fact]
    public async Task Gate_TokenAuthentication_RevokedAndExpiredRefused()
    {
        var env = Fixture.Create();
        var directory = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var (client, token) = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.ReadWrite);

        // Only the hash is stored; the token itself never lands in the DB row.
        Assert.StartsWith(AiToken.Prefix, token);
        var stored = await env.Store.GetClientAsync(client.Id);
        Assert.NotNull(stored);
        Assert.Equal(AiToken.Hash(token), stored!.TokenHash);
        Assert.NotEqual(token, stored.TokenHash);

        Assert.Null(await env.Service.AuthenticateAsync(null));
        Assert.Null(await env.Service.AuthenticateAsync("sgmcp_wrong-token"));
        var authenticated = await env.Service.AuthenticateAsync(token);
        Assert.NotNull(authenticated);
        Assert.Equal(client.Id, authenticated!.Id);
        Assert.NotNull((await env.Store.GetClientAsync(client.Id))!.LastUsedAt);

        // Revoked: authentication fails and direct calls are refused.
        client.RevokedAt = DateTimeOffset.UtcNow;
        await env.Store.SaveClientAsync(client);
        Assert.Null(await env.Service.AuthenticateAsync(token));
        AssertFail(
            await env.Service.ListDirectoriesAsync(client), AiErrorCodes.Unauthorized);
        AssertFail(
            await env.Service.CreateEntryAsync(client, directory.Id, "标题", "正文"),
            AiErrorCodes.Unauthorized);

        // Expired: same refusal.
        var (expired, expiredToken) = await env.AddClientAsync(
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        await env.Store.SetPermissionAsync(
            directory.Id, expired.Id, AiPermissionLevel.ReadWrite);
        Assert.Null(await env.Service.AuthenticateAsync(expiredToken));
        AssertFail(
            await env.Service.ListDirectoriesAsync(expired), AiErrorCodes.Unauthorized);
    }

    // ---------- audit / idempotency / validation ----------

    [Fact]
    public async Task Audit_SuccessAndDeniedRowsWritten_DetailNeverContainsBody()
    {
        var env = Fixture.Create();
        const string bodySecret = "AUDITBODYSECRET正文机密";
        var granted = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var secret = await env.Directories.CreateAsync("私人目录", DirectoryKind.Knowledge);
        var secretEntry = await env.SeedUserEntryAsync(secret.Id, "私人条目", bodySecret);
        var (client, _) = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(
            granted.Id, client.Id, AiPermissionLevel.ReadWrite);
        // No grant on the secret directory (Off).

        var created = Ok(await env.Service.CreateEntryAsync(
            client, granted.Id, "AI 条目", bodySecret));
        Ok(await env.Service.ReadEntryAsync(client, created.EntryId));
        AssertFail(
            await env.Service.ReadEntryAsync(client, secretEntry.Id),
            AiErrorCodes.NotFound);
        AssertFail(
            await env.Service.CreateEntryAsync(client, secret.Id, "标题", bodySecret),
            AiErrorCodes.NotFound);

        var audit = await env.Store.ListAuditAsync();
        Assert.Contains(audit, row =>
            row.ClientId == client.Id && row.Action == "create" && row.Result == "ok"
            && row.EntryId == created.EntryId && row.DirectoryId == granted.Id);
        Assert.Contains(audit, row =>
            row.Action == "read" && row.Result == "ok" && row.EntryId == created.EntryId);
        Assert.Contains(audit, row =>
            row.Action == "denied" && row.Result == AiErrorCodes.NotFound
            && row.EntryId == secretEntry.Id);
        Assert.Contains(audit, row =>
            row.Action == "denied" && row.Result == AiErrorCodes.NotFound
            && row.DirectoryId == secret.Id);

        // The audit log must not become a second plaintext diary.
        Assert.All(audit, row =>
            Assert.True(
                row.Detail is null || !row.Detail.Contains(bodySecret),
                $"audit detail leaked body text: {row.Detail}"));
    }

    [Fact]
    public async Task Audit_AllDenialCategoriesRecorded_Batch3()
    {
        var env = Fixture.Create();
        var granted = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var secret = await env.Directories.CreateAsync("私人目录", DirectoryKind.Knowledge);
        var (client, token) = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(
            granted.Id, client.Id, AiPermissionLevel.Read);

        // 1 未授权目录 / 2 校验失败 / 3 总开关关 / 4 锁定期间
        AssertFail(
            await env.Service.CreateEntryAsync(client, secret.Id, "标题", "正文"),
            AiErrorCodes.NotFound);
        AssertFail(
            await env.Service.CreateEntryAsync(client, granted.Id, "", "正文"),
            AiErrorCodes.ValidationError);
        await env.Store.SetMasterEnabledAsync(false);
        AssertFail(
            await env.Service.ListDirectoriesAsync(client), AiErrorCodes.Disabled);
        await env.Store.SetMasterEnabledAsync(true);
        env.Unlocked = false;
        AssertFail(
            await env.Service.ListDirectoriesAsync(client), AiErrorCodes.Locked);
        env.Unlocked = true;

        // 5 未知令牌 / 6 撤销令牌 / 7 过期令牌
        Assert.Null(await env.Service.AuthenticateAsync(
            "sgmcp_unknown", default, "read_entry"));
        client.RevokedAt = DateTimeOffset.UtcNow;
        await env.Store.SaveClientAsync(client);
        Assert.Null(await env.Service.AuthenticateAsync(token, default, "read_entry"));
        var (expired, expiredToken) = await env.AddClientAsync(
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Null(await env.Service.AuthenticateAsync(
            expiredToken, default, "search_entries"));

        var audit = await env.Store.ListAuditAsync(200);
        bool Has(string result, string reason) => audit.Any(row =>
            row.Action == "denied" && row.Result == result
            && row.Detail is not null && row.Detail.Contains(reason));
        Assert.True(Has(AiErrorCodes.NotFound, "directory_not_authorized"));
        Assert.True(Has(AiErrorCodes.ValidationError, "invalid_title"));
        Assert.True(Has(AiErrorCodes.Disabled, "master_disabled"));
        Assert.True(Has(AiErrorCodes.Locked, "locked"));
        Assert.True(Has(AiErrorCodes.Unauthorized, "unknown_token"));
        Assert.True(Has(AiErrorCodes.Unauthorized, "revoked_token"));
        Assert.True(Has(AiErrorCodes.Unauthorized, "expired_token"));

        // Unknown token: no client, no directory recorded.
        var unknown = Assert.Single(audit, row =>
            row.Detail is not null && row.Detail.Contains("unknown_token"));
        Assert.Equal(Guid.Empty, unknown.ClientId);
        Assert.Null(unknown.DirectoryId);
        Assert.Equal("read_entry", unknown.Tool);

        // Summary + paging (batch 3 store surface).
        var summary = await env.Store.AuditSummaryAsync(
            DateTimeOffset.UtcNow.AddDays(-30));
        Assert.True(summary.Denied >= 7);
        var page1 = await env.Store.ListAuditAsync(3);
        var page2 = await env.Store.ListAuditAsync(3, default, 3);
        Assert.Equal(3, page1.Count);
        Assert.Empty(page1.Select(r => r.Id).Intersect(page2.Select(r => r.Id)));
    }

    [Fact]
    public async Task Create_IdempotencyKey_RetryReturnsSameEntry()
    {
        var env = Fixture.Create();
        var directory = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var (client, _) = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.WriteOnly);

        var first = Ok(await env.Service.CreateEntryAsync(
            client, directory.Id, "幂等条目", "第一版正文", idempotencyKey: "retry-key-1"));
        Assert.False(first.AlreadyExisted);

        // A retry (even with different payload) returns the original.
        var retry = Ok(await env.Service.CreateEntryAsync(
            client, directory.Id, "改过的标题", "改过的正文", idempotencyKey: "retry-key-1"));
        Assert.True(retry.AlreadyExisted);
        Assert.Equal(first.EntryId, retry.EntryId);

        var stored = Assert.Single(await env.Directories.ListEntriesAsync(directory.Id));
        Assert.Equal(first.EntryId, stored.Id);
        Assert.Equal("幂等条目", stored.Title);
        Assert.Equal("第一版正文", stored.Content);

        // A different key is a different entry.
        var other = Ok(await env.Service.CreateEntryAsync(
            client, directory.Id, "另一条", "正文", idempotencyKey: "retry-key-2"));
        Assert.False(other.AlreadyExisted);
        Assert.NotEqual(first.EntryId, other.EntryId);
        Assert.Equal(2, (await env.Directories.ListEntriesAsync(directory.Id)).Count);
    }

    [Fact]
    public async Task Validation_TitleAndContentLimits()
    {
        var env = Fixture.Create();
        var directory = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var userEntry = await env.SeedUserEntryAsync(directory.Id, "用户条目", "正文");
        var (client, _) = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.ReadWrite);

        AssertFail(
            await env.Service.CreateEntryAsync(client, directory.Id, "  ", "正文"),
            AiErrorCodes.ValidationError);
        AssertFail(
            await env.Service.CreateEntryAsync(
                client, directory.Id,
                new string('题', AiActionService.MaxTitleChars + 1), "正文"),
            AiErrorCodes.ValidationError);
        AssertFail(
            await env.Service.CreateEntryAsync(
                client, directory.Id, "标题",
                new string('x', AiActionService.MaxContentBytes + 1)),
            AiErrorCodes.PayloadTooLarge);
        AssertFail(
            await env.Service.AppendEntryAsync(
                client, userEntry.Id,
                new string('x', AiActionService.MaxContentBytes + 1)),
            AiErrorCodes.PayloadTooLarge);
        AssertFail(
            await env.Service.AppendEntryAsync(client, userEntry.Id, "   "),
            AiErrorCodes.ValidationError);

        // Boundary values pass: exactly MaxTitleChars / MaxContentBytes.
        var boundary = Ok(await env.Service.CreateEntryAsync(
            client, directory.Id,
            new string('题', AiActionService.MaxTitleChars),
            new string('x', AiActionService.MaxContentBytes)));
        Assert.False(boundary.AlreadyExisted);

        // Only the boundary entry was added; refusals wrote nothing.
        Assert.Equal(2, (await env.Directories.ListEntriesAsync(directory.Id)).Count);
    }


    // ---------- phase-3 slim: update / delete ----------

    [Fact]
    public async Task UpdateDelete_PermissionMatrix_RecycleAndRestore()
    {
        var env = Fixture.Create();
        var directory = await env.Directories.CreateAsync("技术笔记", DirectoryKind.Knowledge);
        var entry = await env.SeedUserEntryAsync(directory.Id, "旧标题", "旧正文内容");
        var (client, _) = await env.AddClientAsync();

        // Off: uniform NOT_FOUND, nothing changes.
        AssertFail(await env.Service.UpdateEntryAsync(
            client, entry.Id, "新标题", "新正文"), AiErrorCodes.NotFound);
        AssertFail(await env.Service.DeleteEntryAsync(client, entry.Id),
            AiErrorCodes.NotFound);

        // Read: PERMISSION_DENIED.
        await env.Store.SetPermissionAsync(directory.Id, client.Id, AiPermissionLevel.Read);
        AssertFail(await env.Service.UpdateEntryAsync(
            client, entry.Id, "新标题", "新正文"), AiErrorCodes.PermissionDenied);
        AssertFail(await env.Service.DeleteEntryAsync(client, entry.Id),
            AiErrorCodes.PermissionDenied);

        // WriteOnly drop box: cannot modify/delete existing entries,
        // not even its own creations.
        await env.Store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.WriteOnly);
        var own = Ok(await env.Service.CreateEntryAsync(
            client, directory.Id, "投递", "投递正文"));
        AssertFail(await env.Service.UpdateEntryAsync(
            client, own.EntryId, "改", "改"), AiErrorCodes.PermissionDenied);
        AssertFail(await env.Service.DeleteEntryAsync(client, entry.Id),
            AiErrorCodes.PermissionDenied);
        Assert.Equal("旧正文内容",
            (await env.Entries.GetByIdAsync(entry.Id))!.Content);

        // ReadWrite: update replaces whole entry, badge follows AI.
        await env.Store.SetPermissionAsync(
            directory.Id, client.Id, AiPermissionLevel.ReadWrite);
        var read = Ok(await env.Service.ReadEntryAsync(client, entry.Id));
        var updated = Ok(await env.Service.UpdateEntryAsync(
            client, entry.Id, "新标题", "新正文更长一些", read.Version));
        Assert.Equal(5, updated.OldChars);
        Assert.Equal(7, updated.NewChars);
        var stored = await env.Entries.GetByIdAsync(entry.Id);
        Assert.Equal("新标题", stored!.Title);
        Assert.Equal("新正文更长一些", stored.Content);
        Assert.Equal(EntrySources.ForAiClient(client.Id), stored.Source);

        // Stale version: conflict, no overwrite (update and delete).
        AssertFail(await env.Service.UpdateEntryAsync(
            client, entry.Id, "覆盖", "覆盖正文", read.Version),
            AiErrorCodes.VersionConflict);
        AssertFail(await env.Service.DeleteEntryAsync(client, entry.Id, read.Version),
            AiErrorCodes.VersionConflict);
        Assert.Equal("新正文更长一些",
            (await env.Entries.GetByIdAsync(entry.Id))!.Content);

        // Delete with current version: recycle bin, restorable.
        var current = Ok(await env.Service.ReadEntryAsync(client, entry.Id));
        var deleted = Ok(await env.Service.DeleteEntryAsync(
            client, entry.Id, current.Version));
        Assert.Equal("新标题", deleted.Title);
        Assert.Contains(await env.Entries.ListDeletedAsync(),
            e => e.Id == entry.Id);
        AssertFail(await env.Service.ReadEntryAsync(client, entry.Id),
            AiErrorCodes.NotFound);
        // Deleting again is NOT_FOUND, never permanent.
        AssertFail(await env.Service.DeleteEntryAsync(client, entry.Id),
            AiErrorCodes.NotFound);
        await env.Entries.RestoreAsync(entry.Id);
        Assert.Equal("新正文更长一些",
            (await env.Entries.GetByIdAsync(entry.Id))!.Content);

        // Audit: update/delete recorded with char counts; summary
        // counts them as writes.
        var audit = await env.Store.ListAuditAsync(100);
        Assert.Contains(audit, a => a.Tool == "update_entry"
            && a.Action == "update" && a.Result == "ok"
            && a.Detail!.Contains("\"oldChars\":5"));
        Assert.Contains(audit, a => a.Tool == "delete_entry"
            && a.Action == "delete" && a.Result == "ok");
        Assert.Contains(audit, a => a.Tool == "update_entry"
            && a.Result == AiErrorCodes.VersionConflict);
        var summary = await env.Store.AuditSummaryAsync(
            DateTimeOffset.UtcNow.AddDays(-30));
        Assert.True(summary.Writes >= 3); // create + update + delete
    }

    // ---------- fixture & helpers ----------

    private sealed class Fixture
    {
        public required string DatabasePath { get; init; }
        public required SqliteDiaryRepository Entries { get; init; }
        public required SqliteDirectoryRepository Directories { get; init; }
        public required SqliteAiAccessStore Store { get; init; }
        public required AiActionService Service { get; init; }

        public bool Unlocked { get; set; } = true;

        public static Fixture Create()
        {
            var databasePath = Path.Combine(
                Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
            var options = new StorageOptions(databasePath);
            var entries = new SqliteDiaryRepository(options);
            var directories = new SqliteDirectoryRepository(options, entries);
            var store = new SqliteAiAccessStore(options);

            // The unlock probe closes over the fixture so a test can
            // flip Unlocked after the service is constructed.
            Fixture? fixture = null;
            var service = new AiActionService(
                directories, entries, store, () => fixture!.Unlocked);
            fixture = new Fixture
            {
                DatabasePath = databasePath,
                Entries = entries,
                Directories = directories,
                Store = store,
                Service = service,
            };
            return fixture;
        }

        public async Task<DiaryEntry> SeedUserEntryAsync(
            Guid directoryId, string title, string content, DateOnly? date = null)
        {
            var entry = new DiaryEntry
            {
                Title = title,
                Content = content,
                EditorMode = EntryEditorMode.Markdown,
                DiaryDate = date ?? DateOnly.FromDateTime(DateTime.Now),
                DirectoryId = directoryId,
                Source = EntrySources.User,
            };
            await Entries.SaveAsync(entry);
            return entry;
        }

        public async Task<(AiClientRecord Client, string Token)> AddClientAsync(
            bool enableMaster = true, DateTimeOffset? expiresAt = null)
        {
            var token = AiToken.Mint();
            var client = new AiClientRecord
            {
                DisplayName = "测试客户端",
                ProviderName = "Test",
                TokenHash = AiToken.Hash(token),
                TokenPrefix = AiToken.DisplayPrefix(token),
                ExpiresAt = expiresAt,
            };
            await Store.SaveClientAsync(client);
            if (enableMaster)
            {
                await Store.SetMasterEnabledAsync(true);
            }

            return (client, token);
        }
    }

    private static T Ok<T>(AiActionResult<T> result)
    {
        Assert.True(result.Ok, $"expected success, got {result.ErrorCode}: {result.Message}");
        return result.Data!;
    }

    private static void AssertFail<T>(AiActionResult<T> result, string errorCode)
    {
        Assert.False(result.Ok, "expected failure, got success");
        Assert.Equal(errorCode, result.ErrorCode);
    }

    /// <summary>
    /// Rewinds a current database to the v21 shape: drop the v22
    /// directory/AI tables and the DirectoryId/Source columns, then
    /// stamp user_version back to 21.
    /// </summary>
    private static async Task DowngradeToV21Async(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DROP INDEX IF EXISTS IX_DiaryEntries_DirectoryId;
            ALTER TABLE DiaryEntries DROP COLUMN DirectoryId;
            ALTER TABLE DiaryEntries DROP COLUMN Source;
            DROP TABLE IF EXISTS DiaryDirectories;
            DROP TABLE IF EXISTS AiClients;
            DROP TABLE IF EXISTS AiDirectoryPermissions;
            DROP TABLE IF EXISTS AiAuditLog;
            DROP TABLE IF EXISTS AiIdempotency;
            DROP TABLE IF EXISTS AiAccessMeta;
            PRAGMA user_version = 21;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> GetUserVersionAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
