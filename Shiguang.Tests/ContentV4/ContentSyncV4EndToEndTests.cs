using Shiguang.Core.Entities;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Xunit;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// End-to-end multi-device synchronization tests for ContentSyncEngineV4
/// using real isolated SQLite databases and real encryption sessions.
/// </summary>
public sealed class ContentSyncV4EndToEndTests
{
    [Fact]
    public async Task PhoneWritesThree_PcRestoresAndEdits_PhoneGetsAllEdits_AndThirdDeviceColdRestores()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        using var pc = await V4TestDevice.CreateAsync(server, joinFrom: phone);
        using var tablet = await V4TestDevice.CreateAsync(server, joinFrom: phone);

        var phoneEngine = phone.CreateEngine();
        var init = await phoneEngine.InitializeLibraryAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, init.Outcome);

        // Phone writes 3 entries + 1 category (inline object).
        var cat = await phone.SaveCategoryAsync("Journal");
        var e1 = await phone.SaveEntryAsync("Entry 1", "Phone content 1", categoryId: cat.Id);
        var e2 = await phone.SaveEntryAsync("Entry 2", "Phone content 2");
        var e3 = await phone.SaveEntryAsync("Entry 3", "Phone content 3");

        var push1 = await phoneEngine.SyncRoundAsync();
        Assert.True(push1.Outcome == ContentSyncV4Outcome.Completed, $"push1={push1.Outcome} diag={push1.Diagnostic}");
        Assert.True(push1.Metrics.PushedCount >= 4);

        // PC joins and restores all 3 entries + category.
        var pcEngine = pc.CreateEngine();
        var pcPull = await pcEngine.SyncRoundAsync();
        Assert.True(pcPull.Outcome == ContentSyncV4Outcome.Completed, $"pcPull={pcPull.Outcome} diag={pcPull.Diagnostic}");
        var pcEntries = await pc.GetAllEntriesAsync();
        Assert.Equal(3, pcEntries.Count);
        Assert.Equal("Phone content 1", (await pc.DiaryRepo.GetByIdAsync(e1.Id))!.Content);
        Assert.Equal("Phone content 2", (await pc.DiaryRepo.GetByIdAsync(e2.Id))!.Content);
        Assert.Equal("Phone content 3", (await pc.DiaryRepo.GetByIdAsync(e3.Id))!.Content);

        // PC edits all 3 entries.
        await pc.SaveEntryAsync("Entry 1 (PC)", "PC edited 1", id: e1.Id, categoryId: cat.Id);
        await pc.SaveEntryAsync("Entry 2 (PC)", "PC edited 2", id: e2.Id);
        await pc.SaveEntryAsync("Entry 3 (PC)", "PC edited 3", id: e3.Id);

        var pcPush = await pcEngine.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, pcPush.Outcome);

        // Phone syncs and receives all 3 edits.
        var phonePull = await phoneEngine.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, phonePull.Outcome);
        Assert.Equal("PC edited 1", (await phone.DiaryRepo.GetByIdAsync(e1.Id))!.Content);
        Assert.Equal("PC edited 2", (await phone.DiaryRepo.GetByIdAsync(e2.Id))!.Content);
        Assert.Equal("PC edited 3", (await phone.DiaryRepo.GetByIdAsync(e3.Id))!.Content);

        // Third empty device cold restores everything.
        var tabletEngine = tablet.CreateEngine();
        var tabletPull = await tabletEngine.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, tabletPull.Outcome);
        Assert.Equal("PC edited 1", (await tablet.DiaryRepo.GetByIdAsync(e1.Id))!.Content);
        Assert.Equal("PC edited 2", (await tablet.DiaryRepo.GetByIdAsync(e2.Id))!.Content);
        Assert.Equal("PC edited 3", (await tablet.DiaryRepo.GetByIdAsync(e3.Id))!.Content);

        // Consecutive idle rounds must return NoChange with zero re-uploads.
        var putBefore = server.PutCount;
        var idle1 = await tabletEngine.SyncRoundAsync();
        var idle2 = await tabletEngine.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.NoChange, idle1.Outcome);
        Assert.Equal(ContentSyncV4Outcome.NoChange, idle2.Outcome);
        Assert.Equal(0, idle1.Metrics.DescriptorsDeserialized);
        Assert.Equal(0, idle2.Metrics.DescriptorsDeserialized);
        Assert.Equal(putBefore, server.PutCount);
    }

    [Fact]
    public async Task OfflineConcurrentAdds_BothPreservedRegardlessOfOrder()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        using var pc = await V4TestDevice.CreateAsync(server, joinFrom: phone);

        var phoneEngine = phone.CreateEngine();
        var pcEngine = pc.CreateEngine();
        await phoneEngine.InitializeLibraryAsync();

        var eSeed = await phone.SaveEntryAsync("Seed", "Initial seed");
        await phoneEngine.SyncRoundAsync();
        await pcEngine.SyncRoundAsync();

        // Offline concurrent adds.
        var ePhone = await phone.SaveEntryAsync("Phone New", "Added by phone offline");
        var ePc = await pc.SaveEntryAsync("PC New", "Added by pc offline");

        // PC pushes first, then phone pushes, then both pull.
        await pcEngine.SyncRoundAsync();
        await phoneEngine.SyncRoundAsync();
        await pcEngine.SyncRoundAsync();

        Assert.NotNull(await phone.DiaryRepo.GetByIdAsync(eSeed.Id));
        Assert.NotNull(await phone.DiaryRepo.GetByIdAsync(ePhone.Id));
        Assert.NotNull(await phone.DiaryRepo.GetByIdAsync(ePc.Id));

        Assert.NotNull(await pc.DiaryRepo.GetByIdAsync(eSeed.Id));
        Assert.NotNull(await pc.DiaryRepo.GetByIdAsync(ePhone.Id));
        Assert.NotNull(await pc.DiaryRepo.GetByIdAsync(ePc.Id));
    }

    [Fact]
    public async Task ConcurrentEditSameId_ConvergesDeterministicallyAcrossThreeDevices()
    {
        var server = new FakeV4WebDavClient();
        using var devA = await V4TestDevice.CreateAsync(server);
        using var devB = await V4TestDevice.CreateAsync(server, joinFrom: devA);
        using var devC = await V4TestDevice.CreateAsync(server, joinFrom: devA);

        var engA = devA.CreateEngine();
        var engB = devB.CreateEngine();
        var engC = devC.CreateEngine();
        await engA.InitializeLibraryAsync();

        var entry = await devA.SaveEntryAsync("Shared", "Version 1");
        await engA.SyncRoundAsync();
        await engB.SyncRoundAsync();

        // Concurrent edits without seeing each other.
        await devA.SaveEntryAsync("Shared", "Edit from A", id: entry.Id);
        await devB.SaveEntryAsync("Shared", "Edit from B", id: entry.Id);

        var rA1 = await engA.SyncRoundAsync();
        var rB1 = await engB.SyncRoundAsync();
        var rA2 = await engA.SyncRoundAsync();
        var rB2 = await engB.SyncRoundAsync();
        var rC1 = await engC.SyncRoundAsync();

        var contentA = (await devA.DiaryRepo.GetByIdAsync(entry.Id))!.Content;
        var contentB = (await devB.DiaryRepo.GetByIdAsync(entry.Id))!.Content;
        var contentC = (await devC.DiaryRepo.GetByIdAsync(entry.Id))!.Content;

        Assert.True(contentA == contentB && contentB == contentC,
            $"A='{contentA}' B='{contentB}' C='{contentC}' | rA1={rA1.Outcome}/{rA1.Metrics.PushedCount} rB1={rB1.Outcome}/{rB1.Metrics.PushedCount} rA2={rA2.Outcome}/{rA2.Metrics.PulledCount} rB2={rB2.Outcome}/{rB2.Metrics.PulledCount} rC1={rC1.Outcome}/{rC1.Metrics.PulledCount}");
        Assert.True(contentA is "Edit from A" or "Edit from B");
    }

    [Fact]
    public async Task SoftDeleteAndPermanentTombstone_TombstoneWinsOverOfflineEdit()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        using var pc = await V4TestDevice.CreateAsync(server, joinFrom: phone);

        var phoneEng = phone.CreateEngine();
        var pcEng = pc.CreateEngine();
        await phoneEng.InitializeLibraryAsync();

        var softEntry = await phone.SaveEntryAsync("Soft", "Will be soft-deleted");
        var hardEntry = await phone.SaveEntryAsync("Hard", "Will be permanently deleted");
        await phoneEng.SyncRoundAsync();
        await pcEng.SyncRoundAsync();

        // Phone soft-deletes softEntry and pushes.
        await phone.DiaryRepo.DeleteAsync(softEntry.Id);
        await phoneEng.SyncRoundAsync();
        await pcEng.SyncRoundAsync();
        var pcSoftDeleted = await pc.DiaryRepo.ListDeletedAsync();
        Assert.Contains(pcSoftDeleted, e => e.Id == softEntry.Id);

        // PC permanently deletes hardEntry (must recycle first per production guard);
        // phone edits hardEntry offline.
        await pc.DiaryRepo.DeleteAsync(hardEntry.Id);
        await pc.DiaryRepo.DeletePermanentlyAsync(hardEntry.Id);
        await pcEng.SyncRoundAsync();

        await phone.SaveEntryAsync("Hard", "Offline edit trying to resurrect", id: hardEntry.Id);
        await phoneEng.SyncRoundAsync();
        await pcEng.SyncRoundAsync();

        // Terminal tombstone wins on both devices.
        Assert.Null(await phone.DiaryRepo.GetByIdAsync(hardEntry.Id));
        Assert.Null(await pc.DiaryRepo.GetByIdAsync(hardEntry.Id));
    }

    [Fact]
    public async Task LongBodyEntry_ExceedsPackLimit_UsesStandaloneEntryPath()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        using var pc = await V4TestDevice.CreateAsync(server, joinFrom: phone);

        var phoneEng = phone.CreateEngine();
        var pcEng = pc.CreateEngine();
        await phoneEng.InitializeLibraryAsync();

        // > 8 MiB payload so framed size exceeds SGPACK01 8 MiB hard limit.
        var bigContent = new string('L', 8 * 1024 * 1024 + 4096);
        var entry = await phone.SaveEntryAsync("Long Entry", bigContent);

        var push = await phoneEng.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, push.Outcome);

        // Verify a standalone body/entries/e-*.bin file was uploaded.
        Assert.Contains(
            server.PutCountsByPath.Keys,
            p => p.StartsWith(ContentPackV4Paths.BodyEntriesDirectory + "/e-", StringComparison.Ordinal));

        var pull = await pcEng.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, pull.Outcome);
        var restored = await pc.DiaryRepo.GetByIdAsync(entry.Id);
        Assert.NotNull(restored);
        Assert.Equal(bigContent.Length, restored!.Content.Length);
    }
}
