using Microsoft.EntityFrameworkCore;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>What <see cref="UpgradeGuard"/> found in <c>__EFMigrationsHistory</c>.</summary>
public enum UpgradeState
{
    /// <summary>Every recorded migration is one this build knows. Normal start-up: apply what is pending.</summary>
    Current,

    /// <summary>
    /// Every recorded migration this build does not know sorts AFTER the newest one it does: a newer build's expand step ran (docs/BLUE_GREEN.md). The schema is
    /// a superset of this build's, so it can start, but it must NOT run <c>Database.MigrateAsync</c>: its own migrations were replaced in the history, so EF would
    /// find them "pending" and try to create tables that already exist.
    /// </summary>
    AheadOfThisBuild,
}

/// <summary>
/// Q-SEC-B8m: the two migrations execute db/schema.sql verbatim (Q-001), so a schema change re-scaffolds them under new ids and an existing database is
/// brought forward by a manual script in <c>db/upgrades/</c>. Without this check such a database fails start-up deep inside EF ("table Users already
/// exists"); with it, the app stops before migrating and names the script to run.
/// REOS-204 (F2, blue/green): a database that is AHEAD of the build (a newer build's expand step, <see cref="ExpandOnlyMigrator"/>) is not an error. The old
/// colour must be able to restart after the expand step (a crash, a replaced task, a rollback that needs a fresh task); it starts without migrating. Anything
/// the build does not know that is NOT strictly newer than everything it does know is still refused.
/// </summary>
public static class UpgradeGuard
{
    /// <summary>The decision, pure so it can be tested with any ids. Throws for a database an older build created (a manual script is due).</summary>
    public static UpgradeState Classify(IReadOnlyCollection<string> known, IReadOnlyCollection<string> applied)
    {
        var knownSet = known.ToHashSet(StringComparer.Ordinal);
        var foreign = applied.Where(m => !knownSet.Contains(m)).Order(StringComparer.Ordinal).ToList();
        if (foreign.Count == 0) return UpgradeState.Current;
        var newestKnown = known.Count == 0 ? "" : known.Max(StringComparer.Ordinal)!;
        if (string.CompareOrdinal(foreign[0], newestKnown) > 0) return UpgradeState.AheadOfThisBuild;
        throw new InvalidOperationException(
            $"The database was created by an older build (migrations {string.Join(", ", foreign)}). Stop here: back it up, run the scripts in db/upgrades/ " +
            "that follow that version, in order, then start the app again (docs/RUNBOOK_OPERATIONS.md §8).");
    }

    public static async Task<UpgradeState> EnsureNoManualUpgradePendingAsync(DbContext db, CancellationToken ct = default)
    {
        var known = db.Database.GetMigrations().ToList();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
        return Classify(known, applied);
    }
}
