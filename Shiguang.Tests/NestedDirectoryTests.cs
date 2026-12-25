using System.Text.Json;
using Microsoft.Data.Sqlite;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Entities;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// v23 nested directories (max depth 3, life diary childless and
/// never a child, root owns the kind and the AI grant): schema
/// migration, create/move/delete rules, read-path normalization of
/// merged shapes (orphan / cycle / over-deep) as a pure function of
/// the directory set, entry-count rollup, the sync payload's
/// parentId, and AI permission inheritance from the root.
/// </summary>
public sealed class NestedDirectoryTests
{
    // ---------- migration v22 -> v23 ----------

    [Fact]
    public async Task Migration_FreshDatabase_IsV23WithParentIdColumn()
    {
        var env = Fixture.Create();

        var life = Assert.Single(await env.Directories.ListAsync());
        Assert.Null(life.ParentId);
        Assert.Equal(23L, await GetUserVersionAsync(env.DatabasePath));
        Assert.True(await HasColumnAsync(env.DatabasePath, "DiaryDirectories", "ParentId"));
    }

    [Fact]
    public async Task Migration_V22Database_GainsParentId_ExistingRowsTopLevel_Idempotent()
    {
        var env = Fixture.Create();
        var docs = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        await env.SeedEntryAsync(docs.Id, "旧条目", "v22 时代的正文");

        // Rewind to the v22 shape: no ParentId column, version 22.
        await ExecuteRawAsync(env.DatabasePath, """
            ALTER TABLE DiaryDirectories DROP COLUMN ParentId;
            PRAGMA user_version = 22;
            """);
        Assert.Equal(22L, await GetUserVersionAsync(env.DatabasePath));
        Assert.False(await HasColumnAsync(env.DatabasePath, "DiaryDirectories", "ParentId"));

        // A real upgrade is a new process opening the old file.
        DatabaseMigrator.InvalidateMigratedCache(env.DatabasePath);
        var reopened = new SqliteDirectoryRepository(new StorageOptions(env.DatabasePath));
        var directories = await reopened.ListAsync();

        Assert.Equal(23L, await GetUserVersionAsync(env.DatabasePath));
        Assert.True(await HasColumnAsync(env.DatabasePath, "DiaryDirectories", "ParentId"));
        var migrated = Assert.Single(directories, d => d.Id == docs.Id);
        Assert.Null(migrated.ParentId); // existing data defaults to top level
        Assert.Equal(1, migrated.EntryCount);
        Assert.Contains(directories, d => d.IsLifeDiary && d.ParentId is null);

        // Re-running changes nothing.
        DatabaseMigrator.InvalidateMigratedCache(env.DatabasePath);
        await DatabaseMigrator.EnsureMigratedAsync(env.DatabasePath);
        await DatabaseMigrator.EnsureMigratedAsync(env.DatabasePath);
        Assert.Equal(23L, await GetUserVersionAsync(env.DatabasePath));
        Assert.Equal(2, (await reopened.ListAsync()).Count);
    }

    // ---------- create / depth / life-diary rules ----------

    [Fact]
    public async Task Create_DepthThreeSucceeds_DepthFourRefused_KindForcedToRoot()
    {
        var env = Fixture.Create();
        var root = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        // Caller asks for Diary; a subdirectory counts as its root.
        var child = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Diary, parentId: root.Id);
        var grandchild = await env.Directories.CreateAsync(
            "笔记", DirectoryKind.Diary, parentId: child.Id);

        Assert.Equal(root.Id, child.ParentId);
        Assert.Equal(DirectoryKind.Knowledge, child.Kind);
        Assert.Equal(child.Id, grandchild.ParentId);
        Assert.Equal(DirectoryKind.Knowledge, grandchild.Kind);
        // Stored kind is the root kind too (statistics read it raw).
        Assert.Equal(1L, await ScalarRawAsync(env.DatabasePath,
            $"SELECT Kind FROM DiaryDirectories WHERE Id = '{grandchild.Id}';"));

        var tooDeep = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Directories.CreateAsync("第四层", DirectoryKind.Knowledge, parentId: grandchild.Id));
        Assert.Contains("三层", tooDeep.Message);
    }

    [Fact]
    public async Task Create_UnderLifeDiaryOrMissingParent_Refused()
    {
        var env = Fixture.Create();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Directories.CreateAsync(
                "子目录", DirectoryKind.Diary, parentId: DirectoryDefaults.LifeDiaryId));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Directories.CreateAsync(
                "子目录", DirectoryKind.Knowledge, parentId: Guid.NewGuid()));
    }

    // ---------- move rules ----------

    [Fact]
    public async Task Move_IntoOwnSubtreeSelfOrLifeDiary_Refused_LifeDiaryCannotBecomeChild()
    {
        var env = Fixture.Create();
        var root = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        var child = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Knowledge, parentId: root.Id);
        var grandchild = await env.Directories.CreateAsync(
            "笔记", DirectoryKind.Knowledge, parentId: child.Id);

        var fetchedRoot = await env.Directories.GetAsync(root.Id);
        fetchedRoot!.ParentId = grandchild.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Directories.UpdateAsync(fetchedRoot));

        fetchedRoot.ParentId = root.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Directories.UpdateAsync(fetchedRoot));

        fetchedRoot.ParentId = DirectoryDefaults.LifeDiaryId;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Directories.UpdateAsync(fetchedRoot));

        var life = await env.Directories.GetAsync(DirectoryDefaults.LifeDiaryId);
        life!.ParentId = root.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Directories.UpdateAsync(life));

        // Nothing moved.
        Assert.Null((await env.Directories.GetAsync(root.Id))!.ParentId);
        Assert.Null((await env.Directories.GetAsync(DirectoryDefaults.LifeDiaryId))!.ParentId);
    }

    [Fact]
    public async Task Move_SubtreeHeightCountsTowardDepthLimit()
    {
        var env = Fixture.Create();
        var rootA = await env.Directories.CreateAsync("甲", DirectoryKind.Knowledge);
        await env.Directories.CreateAsync("甲子", DirectoryKind.Knowledge, parentId: rootA.Id);
        var rootB = await env.Directories.CreateAsync("乙", DirectoryKind.Knowledge);
        var childB = await env.Directories.CreateAsync(
            "乙子", DirectoryKind.Knowledge, parentId: rootB.Id);

        // 甲 has height 2; under 乙子 (depth 2) its child would sit
        // at depth 4.
        var fetched = await env.Directories.GetAsync(rootA.Id);
        fetched!.ParentId = childB.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Directories.UpdateAsync(fetched));

        // Under 乙 (depth 1) the same subtree fits exactly.
        fetched.ParentId = rootB.Id;
        await env.Directories.UpdateAsync(fetched);
        var all = await env.Directories.ListAsync();
        Assert.Equal(rootB.Id, all.Single(d => d.Id == rootA.Id).ParentId);
        var tree = DirectoryTree.Normalize(all);
        Assert.Equal(2, tree[rootA.Id].Depth);
        Assert.Equal(3, tree[all.Single(d => d.Name == "甲子").Id].Depth);
    }

    // ---------- kind ownership ----------

    [Fact]
    public async Task Kind_RootChangeCascadesToSubtreeStoredRows_ChildAloneForcedBack()
    {
        var env = Fixture.Create();
        var root = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        var child = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Knowledge, parentId: root.Id);
        var grandchild = await env.Directories.CreateAsync(
            "笔记", DirectoryKind.Knowledge, parentId: child.Id);

        // A subdirectory's own kind change is invalid.
        var fetchedChild = await env.Directories.GetAsync(child.Id);
        fetchedChild!.Kind = DirectoryKind.Diary;
        await env.Directories.UpdateAsync(fetchedChild);
        Assert.Equal(DirectoryKind.Knowledge, fetchedChild.Kind);
        Assert.Equal(1L, await ScalarRawAsync(env.DatabasePath,
            $"SELECT Kind FROM DiaryDirectories WHERE Id = '{child.Id}';"));

        // The root's change cascades through the whole subtree,
        // stored rows included.
        var fetchedRoot = await env.Directories.GetAsync(root.Id);
        fetchedRoot!.Kind = DirectoryKind.Diary;
        await env.Directories.UpdateAsync(fetchedRoot);

        var all = await env.Directories.ListAsync();
        Assert.All(
            all.Where(d => d.Id != DirectoryDefaults.LifeDiaryId),
            d => Assert.Equal(DirectoryKind.Diary, d.Kind));
        Assert.Equal(0L, await ScalarRawAsync(env.DatabasePath,
            $"SELECT Kind FROM DiaryDirectories WHERE Id = '{grandchild.Id}';"));
    }

    [Fact]
    public async Task Kind_MoveUnderNewRoot_CascadesNewRootKind()
    {
        var env = Fixture.Create();
        var diaryRoot = await env.Directories.CreateAsync("工作日记", DirectoryKind.Diary);
        var knowledgeRoot = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        var child = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Knowledge, parentId: knowledgeRoot.Id);

        var fetched = await env.Directories.GetAsync(knowledgeRoot.Id);
        fetched!.ParentId = diaryRoot.Id;
        await env.Directories.UpdateAsync(fetched);

        Assert.Equal(DirectoryKind.Diary, fetched.Kind);
        var all = await env.Directories.ListAsync();
        Assert.Equal(DirectoryKind.Diary, all.Single(d => d.Id == child.Id).Kind);
        Assert.Equal(0L, await ScalarRawAsync(env.DatabasePath,
            $"SELECT Kind FROM DiaryDirectories WHERE Id = '{child.Id}';"));
        Assert.Equal(diaryRoot.Id, DirectoryTree.Normalize(all)[child.Id].RootId);
    }

    // ---------- delete: one level up ----------

    [Fact]
    public async Task Delete_MiddleLayer_EntriesAndChildrenMoveUpToParent()
    {
        var env = Fixture.Create();
        var root = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        var middle = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Knowledge, parentId: root.Id);
        var leaf = await env.Directories.CreateAsync(
            "笔记", DirectoryKind.Knowledge, parentId: middle.Id);
        var middleEntry = await env.SeedEntryAsync(middle.Id, "中间条目", "正文");
        var leafEntry = await env.SeedEntryAsync(leaf.Id, "叶子条目", "正文");
        var rootEntry = await env.SeedEntryAsync(root.Id, "根条目", "正文");

        var moved = await env.Directories.DeleteAsync(middle.Id);

        Assert.Equal(new[] { middleEntry.Id }, moved);
        Assert.Null(await env.Directories.GetAsync(middle.Id));
        Assert.Equal(root.Id, (await env.Entries.GetByIdAsync(middleEntry.Id))!.DirectoryId);
        Assert.Equal(leaf.Id, (await env.Entries.GetByIdAsync(leafEntry.Id))!.DirectoryId);
        Assert.Equal(root.Id, (await env.Entries.GetByIdAsync(rootEntry.Id))!.DirectoryId);
        Assert.Equal(root.Id, (await env.Directories.GetAsync(leaf.Id))!.ParentId);
    }

    [Fact]
    public async Task Delete_TopLevel_ChildrenBecomeTopLevel_EntriesBackToLifeDiary()
    {
        var env = Fixture.Create();
        var root = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        var child = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Knowledge, parentId: root.Id);
        var grandchild = await env.Directories.CreateAsync(
            "笔记", DirectoryKind.Knowledge, parentId: child.Id);
        var rootEntry = await env.SeedEntryAsync(root.Id, "根条目", "正文");
        var childEntry = await env.SeedEntryAsync(child.Id, "子条目", "正文");

        var moved = await env.Directories.DeleteAsync(root.Id);

        Assert.Equal(new[] { rootEntry.Id }, moved);
        Assert.Equal(
            DirectoryDefaults.LifeDiaryId,
            (await env.Entries.GetByIdAsync(rootEntry.Id))!.DirectoryId);
        Assert.Equal(child.Id, (await env.Entries.GetByIdAsync(childEntry.Id))!.DirectoryId);
        Assert.Null((await env.Directories.GetAsync(child.Id))!.ParentId);
        Assert.Equal(child.Id, (await env.Directories.GetAsync(grandchild.Id))!.ParentId);
        // The promoted child keeps the old root's kind as its own.
        Assert.Equal(DirectoryKind.Knowledge, (await env.Directories.GetAsync(child.Id))!.Kind);
    }

    // ---------- counts rollup ----------

    [Fact]
    public async Task EntryCount_RollsUpOverSubtree()
    {
        var env = Fixture.Create();
        var root = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        var child = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Knowledge, parentId: root.Id);
        var grandchild = await env.Directories.CreateAsync(
            "笔记", DirectoryKind.Knowledge, parentId: child.Id);
        await env.SeedEntryAsync(root.Id, "根一", "正文");
        await env.SeedEntryAsync(child.Id, "子一", "正文");
        await env.SeedEntryAsync(child.Id, "子二", "正文");
        await env.SeedEntryAsync(grandchild.Id, "孙一", "正文");
        await env.SeedEntryAsync(grandchild.Id, "孙二", "正文");
        await env.SeedEntryAsync(grandchild.Id, "孙三", "正文");

        var all = await env.Directories.ListAsync();
        Assert.Equal(6, all.Single(d => d.Id == root.Id).EntryCount);
        Assert.Equal(5, all.Single(d => d.Id == child.Id).EntryCount);
        Assert.Equal(3, all.Single(d => d.Id == grandchild.Id).EntryCount);
        Assert.Equal(6, (await env.Directories.GetAsync(root.Id))!.EntryCount);
    }

    // ---------- normalization of merged shapes ----------

    [Fact]
    public async Task Normalize_OrphanParent_ReadsAsTopLevel()
    {
        var env = Fixture.Create();
        var root = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        var child = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Knowledge, parentId: root.Id);

        // Parent pointer merged in from another device, pointing at
        // a directory this device does not have (yet / any more).
        await ExecuteRawAsync(env.DatabasePath,
            $"UPDATE DiaryDirectories SET ParentId = '{Guid.NewGuid()}' WHERE Id = '{child.Id}';");

        Assert.Null((await env.Directories.GetAsync(child.Id))!.ParentId);

        // Pointing at a deleted directory is the same orphan.
        var gone = await env.Directories.CreateAsync("已删", DirectoryKind.Knowledge);
        await env.Directories.DeleteAsync(gone.Id);
        await ExecuteRawAsync(env.DatabasePath,
            $"UPDATE DiaryDirectories SET ParentId = '{gone.Id}' WHERE Id = '{child.Id}';");
        Assert.Null((await env.Directories.GetAsync(child.Id))!.ParentId);
    }

    [Fact]
    public void Normalize_Cycle_BreaksAtSmallestGuid_RegardlessOfInputOrder()
    {
        var a = new DiaryDirectory
        {
            Id = Guid.Parse("11111111-1111-4111-8111-111111111111"),
            Name = "甲",
            Kind = DirectoryKind.Knowledge,
        };
        var b = new DiaryDirectory
        {
            Id = Guid.Parse("22222222-2222-4222-8222-222222222222"),
            Name = "乙",
            Kind = DirectoryKind.Diary,
        };
        // Concurrent moves merged: A under B on one device, B under
        // A on the other. Both application orders are the same set.
        a.ParentId = b.Id;
        b.ParentId = a.Id;

        foreach (var input in new[] { new[] { a, b }, new[] { b, a } })
        {
            var tree = DirectoryTree.Normalize(input);
            Assert.Null(tree[a.Id].ParentId); // smallest GUID breaks to top
            Assert.Equal(a.Id, tree[b.Id].ParentId);
            Assert.Equal(a.Id, tree[b.Id].RootId);
            Assert.Equal(1, tree[a.Id].Depth);
            Assert.Equal(2, tree[b.Id].Depth);
            Assert.Equal(DirectoryKind.Knowledge, tree[b.Id].Kind); // root kind
            Assert.Equal("甲/乙", tree[b.Id].Path);
        }
    }

    [Fact]
    public void Normalize_OverDeepAndLifeDiaryPointers_PromoteToTopLevel()
    {
        DiaryDirectory Node(string name, Guid? parentId = null) => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Kind = DirectoryKind.Knowledge,
            ParentId = parentId,
        };

        var root = Node("一");
        var second = Node("二", root.Id);
        var third = Node("三", second.Id);
        var fourth = Node("四", third.Id);
        var fifth = Node("五", fourth.Id);
        var underLife = Node("生活子", DirectoryDefaults.LifeDiaryId);
        var selfParent = Node("自指");
        selfParent.ParentId = selfParent.Id;
        var life = DirectoryDefaults.CreateLifeDiary();
        life.ParentId = root.Id; // stray pointer: life is never a child

        var tree = DirectoryTree.Normalize(
            [root, second, third, fourth, fifth, underLife, selfParent, life]);

        Assert.Equal(3, tree[third.Id].Depth);
        Assert.Null(tree[fourth.Id].ParentId);
        Assert.Null(tree[fifth.Id].ParentId);
        Assert.Null(tree[underLife.Id].ParentId);
        Assert.Null(tree[selfParent.Id].ParentId);
        Assert.Null(tree[life.Id].ParentId);
        Assert.Equal(DirectoryKind.Diary, tree[life.Id].Kind);
        Assert.Equal("一/二/三", tree[third.Id].Path);
    }

    // ---------- sync payload ----------

    [Fact]
    public void SyncPayload_ParentIdRoundTrips_OldPayloadReadsTopLevel_HashCoversParent()
    {
        var parentId = Guid.NewGuid();
        var payload = new SyncDirectoryPayload
        {
            Id = Guid.NewGuid().ToString("D"),
            ParentId = parentId.ToString("D"),
            Name = "STM32",
            Kind = "knowledge",
            CreatedAt = "2026-12-26T00:00:00.0000000Z",
        };

        var json = JsonSerializer.Serialize(
            payload, SyncJsonContext.Default.SyncDirectoryPayload);
        Assert.Contains("\"parentId\"", json);
        var roundTripped = JsonSerializer.Deserialize(
            json, SyncJsonContext.Default.SyncDirectoryPayload);
        Assert.Equal(payload.ParentId, roundTripped!.ParentId);

        // A pre-nesting payload has no parentId field at all.
        var old = JsonSerializer.Deserialize(
            """{"id":"11111111-1111-4111-8111-111111111111","name":"文档","kind":"knowledge","sortOrder":1,"isDefault":false,"purpose":null,"icon":null,"color":null,"createdAt":"2026-12-26T00:00:00.0000000Z","deletedAt":null}""",
            SyncJsonContext.Default.SyncDirectoryPayload);
        Assert.Null(old!.ParentId);

        // The canonical hash input changes with the parent pointer:
        // a pure move is a new directory version.
        var id = Guid.NewGuid();
        var created = DateTimeOffset.Parse("2026-12-26T00:00:00Z");
        var topLevel = SyncCanonicalPayloads.Directory(
            id, "STM32", "knowledge", 1, false, null, null, null, created, null);
        var nested = SyncCanonicalPayloads.Directory(
            id, "STM32", "knowledge", 1, false, null, null, null, created, null, parentId);
        var nestedAgain = SyncCanonicalPayloads.Directory(
            id, "STM32", "knowledge", 1, false, null, null, null, created, null, parentId);
        Assert.NotEqual(topLevel, nested);
        Assert.Equal(nested, nestedAgain);
    }

    // ---------- AI inheritance ----------

    [Fact]
    public async Task Ai_RootReadWrite_ListSearchReadCreateAppendInheritIntoSubtree()
    {
        var env = Fixture.Create();
        var (root, child, grandchild, childEntry, grandchildEntry) =
            await SeedTreeAsync(env);
        var secret = await env.Directories.CreateAsync("秘密根xyz", DirectoryKind.Knowledge);
        var secretChild = await env.Directories.CreateAsync(
            "秘密子xyz", DirectoryKind.Knowledge, parentId: secret.Id);
        await env.SeedEntryAsync(secretChild.Id, "秘密条目", "正文 NESTMARKER");
        var client = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(root.Id, client.Id, AiPermissionLevel.ReadWrite);

        // list: the authorized root with its whole subtree, tree
        // fields filled; the unauthorized tree is absent whole.
        var listed = Ok(await env.Service.ListDirectoriesAsync(client));
        Assert.Equal(3, listed.Count);
        Assert.DoesNotContain(listed, d => d.Name.Contains("秘密"));
        var rootInfo = listed.Single(d => d.Id == root.Id);
        Assert.Null(rootInfo.ParentId);
        Assert.Equal("文档", rootInfo.Path);
        Assert.Equal(1, rootInfo.Depth);
        Assert.Equal("read_write", rootInfo.Permission);
        Assert.Equal(2, rootInfo.EntryCount); // rollup over the subtree
        var childInfo = listed.Single(d => d.Id == child.Id);
        Assert.Equal(root.Id, childInfo.ParentId);
        Assert.Equal("文档/STM32", childInfo.Path);
        Assert.Equal(2, childInfo.Depth);
        Assert.Equal("read_write", childInfo.Permission);
        var grandchildInfo = listed.Single(d => d.Id == grandchild.Id);
        Assert.Equal("文档/STM32/笔记", grandchildInfo.Path);
        Assert.Equal(3, grandchildInfo.Depth);
        Assert.Equal(1, grandchildInfo.EntryCount);

        // search: global covers the subtree (not the secret tree);
        // scoping to the child includes the grandchild.
        var global = Ok(await env.Service.SearchEntriesAsync(client, "NESTMARKER"));
        Assert.Equal(2, global.Total);
        Assert.Contains(global.Hits, h => h.EntryId == childEntry.Id);
        Assert.Contains(global.Hits, h => h.EntryId == grandchildEntry.Id);
        var scoped = Ok(await env.Service.SearchEntriesAsync(
            client, "NESTMARKER", directoryId: child.Id));
        Assert.Equal(2, scoped.Total);

        // read + append judge by the entry directory's root.
        var read = Ok(await env.Service.ReadEntryAsync(client, grandchildEntry.Id));
        Assert.Equal(grandchild.Id, read.DirectoryId);
        Assert.Contains("NESTMARKER", read.ContentMarkdown);
        Ok(await env.Service.AppendEntryAsync(client, grandchildEntry.Id, "追加一段"));

        // create may write into a subdirectory.
        var created = Ok(await env.Service.CreateEntryAsync(
            client, child.Id, "AI 写的子目录条目", "正文"));
        Assert.Equal(child.Id, (await env.Entries.GetByIdAsync(created.EntryId))!.DirectoryId);
    }

    [Fact]
    public async Task Ai_RootWriteOnly_CanDropIntoSubdirectory_NeverReadsBack()
    {
        var env = Fixture.Create();
        var (root, child, _, childEntry, _) = await SeedTreeAsync(env);
        var client = await env.AddClientAsync();
        await env.Store.SetPermissionAsync(root.Id, client.Id, AiPermissionLevel.WriteOnly);

        var listed = Ok(await env.Service.ListDirectoriesAsync(client));
        Assert.Equal(3, listed.Count);
        Assert.All(listed, d =>
        {
            Assert.Equal("write_only", d.Permission);
            Assert.Null(d.EntryCount); // counts stay hidden, subtree included
        });

        var created = Ok(await env.Service.CreateEntryAsync(
            client, child.Id, "投递到子目录", "投递正文"));
        Assert.Equal(child.Id, (await env.Entries.GetByIdAsync(created.EntryId))!.DirectoryId);

        AssertFail(
            await env.Service.ReadEntryAsync(client, created.EntryId),
            AiErrorCodes.NotFound);
        AssertFail(
            await env.Service.ReadEntryAsync(client, childEntry.Id),
            AiErrorCodes.NotFound);
        Assert.Empty(Ok(await env.Service.SearchEntriesAsync(client, "NESTMARKER")).Hits);
    }

    [Fact]
    public async Task Ai_RootOff_WholeTreeInvisibleAndUnreachable()
    {
        var env = Fixture.Create();
        var (_, child, _, childEntry, _) = await SeedTreeAsync(env);
        var client = await env.AddClientAsync();
        // No grant on the root at all.

        var listed = Ok(await env.Service.ListDirectoriesAsync(client));
        Assert.Empty(listed);
        AssertFail(
            await env.Service.ReadEntryAsync(client, childEntry.Id),
            AiErrorCodes.NotFound);
        AssertFail(
            await env.Service.CreateEntryAsync(client, child.Id, "标题", "正文"),
            AiErrorCodes.NotFound);
        AssertFail(
            await env.Service.SearchEntriesAsync(client, "NESTMARKER", directoryId: child.Id),
            AiErrorCodes.NotFound);
        Assert.Empty(Ok(await env.Service.SearchEntriesAsync(client, "NESTMARKER")).Hits);
    }

    [Fact]
    public async Task Ai_SetPermissionOnSubdirectory_RefusedAtStore_RootAndClearingAllowed()
    {
        var env = Fixture.Create();
        var (root, child, grandchild, _, _) = await SeedTreeAsync(env);
        var client = await env.AddClientAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Store.SetPermissionAsync(child.Id, client.Id, AiPermissionLevel.ReadWrite));
        Assert.Contains("顶层目录", refused.Message);
        Assert.Contains("文档", refused.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Store.SetPermissionAsync(grandchild.Id, client.Id, AiPermissionLevel.Read));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Store.SetPermissionAsync(Guid.NewGuid(), client.Id, AiPermissionLevel.Read));

        // The root takes the grant; clearing a subdirectory (Off)
        // is allowed so a stale grant can always be removed.
        await env.Store.SetPermissionAsync(root.Id, client.Id, AiPermissionLevel.Read);
        await env.Store.SetPermissionAsync(child.Id, client.Id, AiPermissionLevel.Off);
        var grants = await env.Store.ListPermissionsAsync(client.Id);
        var grant = Assert.Single(grants);
        Assert.Equal(root.Id, grant.DirectoryId);
        Assert.Equal(AiPermissionLevel.Read, grant.Level);
    }

    [Fact]
    public void AiDirectoryInfo_IpcSerialization_CarriesParentIdPathDepth()
    {
        var parentId = Guid.NewGuid();
        IReadOnlyList<AiDirectoryInfo> infos =
        [
            new(Guid.NewGuid(), "STM32", "knowledge", "read_write", 5,
                parentId, "文档/STM32", 2),
            // Old five-argument construction stays source-compatible.
            new(Guid.NewGuid(), "文档", "knowledge", "read", 5),
        ];

        var json = JsonSerializer.Serialize(
            infos, AiIpcJsonContext.Default.IReadOnlyListAiDirectoryInfo);

        using var document = JsonDocument.Parse(json);
        var first = document.RootElement[0];
        Assert.Equal(parentId.ToString(), first.GetProperty("parentId").GetString());
        Assert.Equal("文档/STM32", first.GetProperty("path").GetString());
        Assert.Equal(2, first.GetProperty("depth").GetInt32());
    }

    // ---------- fixture & helpers ----------

    private static async Task<(
        DiaryDirectory Root, DiaryDirectory Child, DiaryDirectory Grandchild,
        DiaryEntry ChildEntry, DiaryEntry GrandchildEntry)> SeedTreeAsync(Fixture env)
    {
        var root = await env.Directories.CreateAsync("文档", DirectoryKind.Knowledge);
        var child = await env.Directories.CreateAsync(
            "STM32", DirectoryKind.Knowledge, parentId: root.Id);
        var grandchild = await env.Directories.CreateAsync(
            "笔记", DirectoryKind.Knowledge, parentId: child.Id);
        var childEntry = await env.SeedEntryAsync(child.Id, "子目录条目", "正文 NESTMARKER 子");
        var grandchildEntry = await env.SeedEntryAsync(
            grandchild.Id, "孙目录条目", "正文 NESTMARKER 孙");
        return (root, child, grandchild, childEntry, grandchildEntry);
    }

    private sealed class Fixture
    {
        public required string DatabasePath { get; init; }
        public required SqliteDiaryRepository Entries { get; init; }
        public required SqliteDirectoryRepository Directories { get; init; }
        public required SqliteAiAccessStore Store { get; init; }
        public required AiActionService Service { get; init; }

        public static Fixture Create()
        {
            var databasePath = Path.Combine(
                Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
            var options = new StorageOptions(databasePath);
            var entries = new SqliteDiaryRepository(options);
            var directories = new SqliteDirectoryRepository(options, entries);
            var store = new SqliteAiAccessStore(options);
            return new Fixture
            {
                DatabasePath = databasePath,
                Entries = entries,
                Directories = directories,
                Store = store,
                Service = new AiActionService(directories, entries, store, () => true),
            };
        }

        public async Task<DiaryEntry> SeedEntryAsync(Guid directoryId, string title, string content)
        {
            var entry = new DiaryEntry
            {
                Title = title,
                Content = content,
                EditorMode = EntryEditorMode.Markdown,
                DiaryDate = DateOnly.FromDateTime(DateTime.Now),
                DirectoryId = directoryId,
                Source = EntrySources.User,
            };
            await Entries.SaveAsync(entry);
            return entry;
        }

        public async Task<AiClientRecord> AddClientAsync()
        {
            var token = AiToken.Mint();
            var client = new AiClientRecord
            {
                DisplayName = "测试客户端",
                ProviderName = "Test",
                TokenHash = AiToken.Hash(token),
                TokenPrefix = AiToken.DisplayPrefix(token),
            };
            await Store.SaveClientAsync(client);
            await Store.SetMasterEnabledAsync(true);
            return client;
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

    private static async Task ExecuteRawAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarRawAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> GetUserVersionAsync(string databasePath) =>
        await ScalarRawAsync(databasePath, "PRAGMA user_version;");

    private static async Task<bool> HasColumnAsync(
        string databasePath, string table, string column)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (reader.GetString(1) == column)
            {
                return true;
            }
        }

        return false;
    }
}
