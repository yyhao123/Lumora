using Shiguang.Core.VaultSync;

namespace Shiguang.Tests;

/// <summary>
/// Merge semantics for vault sync (decision pack §2): sequential
/// fast-forward, concurrent conflict copies, delete-vs-edit keeps
/// the edit, permanent tombstones, wall-clock never adjudicates,
/// and the algebraic properties (commutative / idempotent /
/// union) the two-device convergence rests on.
/// </summary>
public sealed class VaultSyncMergeTests
{
    private static readonly Func<Guid, string, string, VaultConflictKind, string>
        ConflictId = (entryId, winner, loser, kind) =>
            $"{entryId:N}|{winner}|{loser}|{kind}";

    private static VaultEntryVersionDto Version(
        Guid entryId, string versionId, string deviceId, long logical,
        string? parent = null, string[]? ancestors = null,
        bool deleted = false, DateTimeOffset? updatedAt = null) => new()
    {
        EntryId = entryId,
        EntryType = "login",
        CipherBlob = deleted ? [] : [1, 2, 3],
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = updatedAt ?? DateTimeOffset.UnixEpoch,
        Deleted = deleted,
        VersionId = versionId,
        ParentVersionId = parent,
        Ancestors = ancestors?.ToList() ?? [],
        LogicalClock = logical,
        DeviceId = deviceId,
    };

    private static VaultSyncMergeResult Merge(
        IEnumerable<VaultEntryVersionDto> versions,
        IEnumerable<VaultConflictDto>? conflicts = null) =>
        VaultSyncMerge.Merge(
            versions, conflicts ?? [], [], ConflictId);

    [Fact]
    public void SequentialEdit_FastForwardsWithoutConflict()
    {
        var id = Guid.NewGuid();
        var v1 = Version(id, "v1", "a", 1);
        var v2 = Version(id, "v2", "b", 2, parent: "v1", ancestors: ["v1"]);

        var result = Merge([v1, v2]);

        Assert.Equal("v2", result.Entries[id].VersionId);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public void ConcurrentEdits_DeterministicWinner_LoserRetained()
    {
        var id = Guid.NewGuid();
        var v1 = Version(id, "v1", "a", 1);
        var va = Version(id, "va", "a", 5, parent: "v1", ancestors: ["v1"]);
        var vb = Version(id, "vb", "b", 3, parent: "v1", ancestors: ["v1"]);

        var result = Merge([va, vb]);
        var reversed = Merge([vb, va]);

        Assert.Equal("va", result.Entries[id].VersionId);
        Assert.Equal("va", reversed.Entries[id].VersionId);
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("vb", conflict.Loser.VersionId);
        Assert.Equal(VaultConflictKind.ConcurrentEdit, conflict.Kind);
        Assert.Equal(VaultConflictState.Unresolved, conflict.State);
    }

    [Fact]
    public void DeleteVsConcurrentEdit_EditWinsWithNotice()
    {
        var id = Guid.NewGuid();
        var edit = Version(id, "ve", "a", 2, parent: "v1", ancestors: ["v1"]);
        var delete = Version(id, "vd", "b", 99, parent: "v1", ancestors: ["v1"], deleted: true);

        var result = Merge([edit, delete]);

        Assert.Equal("ve", result.Entries[id].VersionId);
        Assert.False(result.Entries[id].Deleted);
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(VaultConflictKind.DeleteVsEdit, conflict.Kind);
        Assert.Equal(1, result.DeleteVsEditCount);
    }

    [Fact]
    public void SequentialDelete_PropagatesAsTombstone()
    {
        var id = Guid.NewGuid();
        var v1 = Version(id, "v1", "a", 1);
        var tombstone = Version(id, "vd", "a", 2, parent: "v1", ancestors: ["v1"], deleted: true);

        var result = Merge([v1, tombstone]);

        Assert.True(result.Entries[id].Deleted);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public void WallClockDrift_NeverAdjudicates()
    {
        var id = Guid.NewGuid();
        // Device b's clock is a year ahead; its version must not win on time.
        var va = Version(id, "va", "a", 5, parent: "v1", ancestors: ["v1"],
            updatedAt: DateTimeOffset.UnixEpoch);
        var vb = Version(id, "vb", "b", 3, parent: "v1", ancestors: ["v1"],
            updatedAt: DateTimeOffset.UnixEpoch.AddYears(1));

        Assert.Equal("va", Merge([va, vb]).Entries[id].VersionId);
        Assert.Equal("va", Merge([vb, va]).Entries[id].VersionId);
    }

    [Fact]
    public void ResolvedConflict_DoesNotResurrectOnRemerge()
    {
        var id = Guid.NewGuid();
        var va = Version(id, "va", "a", 5, parent: "v1", ancestors: ["v1"]);
        var vb = Version(id, "vb", "b", 3, parent: "v1", ancestors: ["v1"]);
        var first = Merge([va, vb]);
        var resolved = first.Conflicts[0].Clone();
        resolved.State = VaultConflictState.ResolvedKeepWinner;
        resolved.ResolutionDeviceId = "a";
        resolved.ResolvedLogicalClock = 6;

        var second = Merge([va], [resolved]);

        Assert.Equal("va", second.Entries[id].VersionId);
        var conflict = Assert.Single(second.Conflicts);
        Assert.Equal(VaultConflictState.ResolvedKeepWinner, conflict.State);
    }

    [Fact]
    public void KeepLoserDescendant_FastForwardsAndSupersedes()
    {
        var id = Guid.NewGuid();
        var va = Version(id, "va", "a", 5, parent: "v1", ancestors: ["v1"]);
        var vb = Version(id, "vb", "b", 3, parent: "v1", ancestors: ["v1"]);
        var first = Merge([va, vb]);
        // Resolution mints a descendant of both carrying loser's content.
        var resolution = Version(id, "vr", "a", 6, parent: "va",
            ancestors: ["v1", "va", "vb"]);

        var second = Merge([resolution], first.Conflicts);

        Assert.Equal("vr", second.Entries[id].VersionId);
        Assert.All(second.Conflicts,
            c => Assert.NotEqual(VaultConflictState.Unresolved, c.State));
    }

    [Fact]
    public void Merge_IsCommutativeIdempotentAndUnionPreserving()
    {
        var random = new Random(20261217);
        for (var trial = 0; trial < 200; trial++)
        {
            var entryIds = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
            var all = new List<VaultEntryVersionDto>();
            foreach (var entryId in entryIds)
            {
                // Random version DAG per entry: genesis + branches.
                var genesis = Version(entryId, $"g-{entryId:N}", "a", 1);
                all.Add(genesis);
                var heads = new List<VaultEntryVersionDto> { genesis };
                var count = random.Next(0, 5);
                for (var i = 0; i < count; i++)
                {
                    var parent = heads[random.Next(heads.Count)];
                    var device = random.Next(2) == 0 ? "a" : "b";
                    var version = Version(
                        entryId, $"v-{entryId:N}-{i}", device,
                        random.Next(2, 50),
                        parent: parent.VersionId,
                        ancestors: [.. parent.Ancestors, parent.VersionId],
                        deleted: random.Next(4) == 0);
                    all.Add(version);
                    heads.Add(version);
                }
            }

            var shuffled = all.OrderBy(_ => random.Next()).ToList();
            var half = shuffled.Count / 2;
            var left = shuffled.Take(half).ToList();
            var right = shuffled.Skip(half).ToList();

            var whole = Merge(all);
            var wholeReversed = Merge(all.AsEnumerable().Reverse());
            var staged = Merge(
                Merge(left).Entries.Values.Concat(Merge(right).Entries.Values),
                Merge(left).Conflicts.Concat(Merge(right).Conflicts));
            var idempotent = Merge(whole.Entries.Values, whole.Conflicts);

            // Union: every entry id survives (tombstones included).
            Assert.Equal(entryIds.Count, whole.Entries.Count);

            // Commutative: input order cannot change winners.
            foreach (var entryId in entryIds)
            {
                Assert.Equal(
                    whole.Entries[entryId].VersionId,
                    wholeReversed.Entries[entryId].VersionId);
                Assert.Equal(
                    whole.Entries[entryId].VersionId,
                    staged.Entries[entryId].VersionId);
                Assert.Equal(
                    whole.Entries[entryId].VersionId,
                    idempotent.Entries[entryId].VersionId);
            }

            // Idempotent: re-merging the result changes nothing.
            Assert.Equal(
                whole.Conflicts.Count(c => c.State == VaultConflictState.Unresolved),
                idempotent.Conflicts.Count(c => c.State == VaultConflictState.Unresolved));
        }
    }

    [Fact]
    public void AckVectors_MergeByMaximum()
    {
        var result = VaultSyncMerge.Merge(
            [], [],
            [
                new Dictionary<string, long> { ["a"] = 3, ["b"] = 1 },
                new Dictionary<string, long> { ["a"] = 2, ["c"] = 7 },
            ],
            ConflictId);

        Assert.Equal(3, result.Ack["a"]);
        Assert.Equal(1, result.Ack["b"]);
        Assert.Equal(7, result.Ack["c"]);
    }
}
