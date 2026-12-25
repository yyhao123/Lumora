namespace Shiguang.Core.Sync;

/// <summary>The three sync lines governed by the single master switch.</summary>
public enum SyncLine
{
    Diary,
    Accounting,
    Vault,
}

/// <summary>
/// Resolved state of the unified (single-entry) sync switch.
///
/// User ruling (2026-12-19): diary, accounting and vault sync have
/// ONE entry and ONE master switch — no per-line opt-in switches.
/// The one-time disclosure covers all three lines and cannot be
/// skipped: a line only runs when the master switch is on AND the
/// unified disclosure has been acknowledged, OR that line was
/// already enabled before the upgrade (migration keeps previously
/// enabled lines running — no data or credential loss — while
/// lines that were off stay held until the one-time disclosure is
/// confirmed in the sync center, then they turn on automatically).
/// Vault additionally requires its own joined state, which is only
/// ever established by master-password identity verification
/// (enable/join), never by the master switch alone; a foreign
/// vault on the server is still hard-refused.
/// </summary>
public sealed record UnifiedSyncState(
    bool MasterEnabled,
    bool DisclosureAcknowledged,
    IReadOnlySet<SyncLine> LegacyEnabledLines,
    bool NeedsMigrationPersist)
{
    /// <summary>Disclosure still owed before held lines may start.</summary>
    public bool DisclosurePending => MasterEnabled && !DisclosureAcknowledged;

    /// <summary>
    /// Whether a line may run under the master switch. Vault also
    /// needs its joined flag (identity verification) — checked by
    /// the caller, this only decides the switch/disclosure gate.
    /// </summary>
    public bool IsLineAllowed(SyncLine line) =>
        MasterEnabled
        && (DisclosureAcknowledged || LegacyEnabledLines.Contains(line));

    public static UnifiedSyncState Resolve(
        string? unifiedEnabled,
        string? disclosureAcknowledged,
        string? legacyLines,
        bool diaryEnabled,
        bool accountingEnabled,
        bool vaultEnabled)
    {
        var legacy = ParseLegacyLines(legacyLines);
        if (unifiedEnabled is "1" or "0")
        {
            var master = unifiedEnabled == "1";
            // All three lines were on before the upgrade: the user
            // has seen every line's disclosure, so the unified one
            // is not owed again.
            var ack = disclosureAcknowledged == "1"
                || (legacy.Count == 3 && disclosureAcknowledged is null);
            return new UnifiedSyncState(master, ack, legacy,
                NeedsMigrationPersist: ack && disclosureAcknowledged != "1");
        }

        // First run after the upgrade: derive the master switch
        // from the legacy per-line switches. Any line on => master
        // on, those lines keep running; none on => master off.
        var derived = new HashSet<SyncLine>();
        if (diaryEnabled)
        {
            derived.Add(SyncLine.Diary);
        }

        if (accountingEnabled)
        {
            derived.Add(SyncLine.Accounting);
        }

        if (vaultEnabled)
        {
            derived.Add(SyncLine.Vault);
        }

        return new UnifiedSyncState(
            MasterEnabled: derived.Count > 0,
            DisclosureAcknowledged: derived.Count == 3,
            LegacyEnabledLines: derived,
            NeedsMigrationPersist: true);
    }

    public static string FormatLegacyLines(IReadOnlySet<SyncLine> lines) =>
        string.Join(",", lines.OrderBy(line => (int)line)
            .Select(line => line.ToString().ToLowerInvariant()));

    public static IReadOnlySet<SyncLine> ParseLegacyLines(string? value)
    {
        var result = new HashSet<SyncLine>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return result;
        }

        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Enum.TryParse<SyncLine>(part.Trim(), ignoreCase: true, out var line))
            {
                result.Add(line);
            }
        }

        return result;
    }
}
