namespace Shiguang.Core.VaultSync;

/// <summary>Output of one merge: the converged view every device computes identically.</summary>
public sealed record VaultSyncMergeResult(
    IReadOnlyDictionary<Guid, VaultEntryVersionDto> Entries,
    IReadOnlyList<VaultConflictDto> Conflicts,
    IReadOnlyDictionary<string, long> Ack,
    long LogicalClock,
    int NewConflictCount,
    int DeleteVsEditCount);

/// <summary>
/// Entry-level merge for vault snapshots (decision pack §2 —
/// deliberately different from diary last-sync-wins: a lost
/// password is unrecoverable, so concurrent losers are retained
/// as conflict copies, delete-vs-edit keeps the edit, tombstones
/// are permanent).
///
/// The merge is a pure function of the SET of versions and
/// conflicts presented: order-independent (commutative),
/// idempotent, and union-preserving. Per entry:
///  - versions that are ancestors of another presented version
///    are sequential history — fast-forward, no conflict;
///  - among the maximal (non-ancestor) versions, a live version
///    beats a tombstone (edit wins over concurrent delete);
///  - remaining ties break deterministically by
///    (logical clock, device id, version id), highest wins;
///  - every other maximal version becomes a retained conflict
///    copy for user adjudication.
/// Wall-clock timestamps never adjudicate, so clock drift between
/// devices cannot change the outcome.
/// </summary>
public static class VaultSyncMerge
{
    public static VaultSyncMergeResult Merge(
        IEnumerable<VaultEntryVersionDto> versions,
        IEnumerable<VaultConflictDto> conflicts,
        IEnumerable<IReadOnlyDictionary<string, long>> ackVectors,
        Func<Guid, string, string, VaultConflictKind, string> conflictIdFactory)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(conflicts);
        ArgumentNullException.ThrowIfNull(ackVectors);
        ArgumentNullException.ThrowIfNull(conflictIdFactory);

        var conflictList = conflicts.Select(c => c.Clone()).ToList();

        // Candidates: entry versions plus conflict losers (a loser
        // re-presented must reproduce the same winner/conflict,
        // which is what makes re-merge idempotent).
        var byEntry = new Dictionary<Guid, Dictionary<string, VaultEntryVersionDto>>();
        void AddCandidate(VaultEntryVersionDto version)
        {
            if (!byEntry.TryGetValue(version.EntryId, out var map))
            {
                map = new Dictionary<string, VaultEntryVersionDto>(StringComparer.Ordinal);
                byEntry[version.EntryId] = map;
            }

            map.TryAdd(version.VersionId, version.Clone());
        }

        foreach (var version in versions)
        {
            AddCandidate(version);
        }

        foreach (var conflict in conflictList)
        {
            AddCandidate(conflict.Loser);
        }

        var entries = new Dictionary<Guid, VaultEntryVersionDto>();
        var generated = new List<VaultConflictDto>();
        long logicalClock = 0;

        foreach (var (entryId, map) in byEntry)
        {
            var candidates = map.Values.ToList();
            foreach (var candidate in candidates)
            {
                logicalClock = Math.Max(logicalClock, candidate.LogicalClock);
            }

            // Maximal = not a strict ancestor of any other candidate.
            var maximal = candidates
                .Where(v => !candidates.Any(other =>
                    other.VersionId != v.VersionId && other.Ancestors.Contains(v.VersionId)))
                .ToList();

            var winner = maximal
                .OrderByDescending(v => v.Deleted ? 0 : 1)
                .ThenByDescending(v => v.LogicalClock)
                .ThenByDescending(v => v.DeviceId, StringComparer.Ordinal)
                .ThenByDescending(v => v.VersionId, StringComparer.Ordinal)
                .First();
            entries[entryId] = winner;

            foreach (var loser in maximal)
            {
                if (loser.VersionId == winner.VersionId)
                {
                    continue;
                }

                var kind = loser.Deleted && !winner.Deleted
                    ? VaultConflictKind.DeleteVsEdit
                    : VaultConflictKind.ConcurrentEdit;
                generated.Add(new VaultConflictDto
                {
                    ConflictId = conflictIdFactory(entryId, winner.VersionId, loser.VersionId, kind),
                    EntryId = entryId,
                    Kind = kind,
                    WinnerVersionId = winner.VersionId,
                    Loser = loser.Clone(),
                    DetectedLogicalClock = Math.Max(winner.LogicalClock, loser.LogicalClock),
                    State = VaultConflictState.Unresolved,
                });
            }
        }

        // Conflict union by identity; resolved beats unresolved,
        // deterministic tie-break between differing resolutions.
        var byId = new Dictionary<string, VaultConflictDto>(StringComparer.Ordinal);
        foreach (var conflict in conflictList.Concat(generated))
        {
            logicalClock = Math.Max(logicalClock, conflict.DetectedLogicalClock);
            logicalClock = Math.Max(logicalClock, conflict.ResolvedLogicalClock);
            if (!byId.TryGetValue(conflict.ConflictId, out var existing)
                || CompareConflictPrecedence(conflict, existing) > 0)
            {
                byId[conflict.ConflictId] = conflict;
            }
        }

        var knownConflictIds = conflictList.Select(c => c.ConflictId).ToHashSet(StringComparer.Ordinal);
        var resultConflicts = new List<VaultConflictDto>();
        var newConflicts = 0;
        var deleteVsEdit = 0;
        foreach (var conflict in byId.Values.OrderBy(c => c.ConflictId, StringComparer.Ordinal))
        {
            if (!entries.TryGetValue(conflict.EntryId, out var current))
            {
                continue;
            }

            if (conflict.State == VaultConflictState.Unresolved)
            {
                // Loser absorbed into the winner's ancestry (e.g. the
                // other device resolved keep-loser, producing a
                // descendant of both): auto-clear.
                if (current.DescendsFrom(conflict.Loser)
                    && current.VersionId != conflict.WinnerVersionId)
                {
                    conflict.State = VaultConflictState.Superseded;
                }
                // Winner moved on (edited again) while the loser is
                // still maximal: the regenerated conflict against
                // the new winner replaces this one — drop the stale
                // duplicate so the inbox shows one row per loser.
                else if (current.VersionId != conflict.WinnerVersionId
                         && current.Ancestors.Contains(conflict.WinnerVersionId))
                {
                    continue;
                }
            }

            if (conflict.State == VaultConflictState.Unresolved)
            {
                if (!knownConflictIds.Contains(conflict.ConflictId))
                {
                    newConflicts++;
                }

                if (conflict.Kind == VaultConflictKind.DeleteVsEdit)
                {
                    deleteVsEdit++;
                }
            }

            resultConflicts.Add(conflict);
        }

        var ack = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var vector in ackVectors)
        {
            foreach (var (deviceId, generation) in vector)
            {
                ack[deviceId] = ack.TryGetValue(deviceId, out var existing)
                    ? Math.Max(existing, generation)
                    : generation;
            }
        }

        return new VaultSyncMergeResult(
            entries, resultConflicts, ack, logicalClock, newConflicts, deleteVsEdit);
    }

    private static int CompareConflictPrecedence(VaultConflictDto a, VaultConflictDto b)
    {
        var aResolved = a.State != VaultConflictState.Unresolved;
        var bResolved = b.State != VaultConflictState.Unresolved;
        if (aResolved != bResolved)
        {
            return aResolved ? 1 : -1;
        }

        var byClock = a.ResolvedLogicalClock.CompareTo(b.ResolvedLogicalClock);
        if (byClock != 0)
        {
            return byClock;
        }

        var byDevice = string.CompareOrdinal(a.ResolutionDeviceId, b.ResolutionDeviceId);
        if (byDevice != 0)
        {
            return byDevice;
        }

        return ((int)a.State).CompareTo((int)b.State);
    }
}
