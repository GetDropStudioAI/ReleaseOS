using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Tests.Residency;

/// <summary>
/// REOS-204 F2, docs/BLUE_GREEN.md. An expand step re-chains the two EF migration ids in __EFMigrationsHistory, so the OLD build no longer recognises them. Before this
/// fix <see cref="UpgradeGuard"/> refused to start on such a database ("created by an older build", the wrong way round), so an old-colour task that had to restart after
/// the expand step (a crash, a replaced task, a rollback that needs a fresh task) could not come up. Now a database that is AHEAD of the build (every unknown migration sorts
/// after the newest known one) starts without migrating, and a database an OLDER build created is still refused.
/// </summary>
public sealed class OnlineMigrationGuardTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reos-bluegreen-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static ReleaseDbContext Open(string path) => TestDb.Context(path);

    [SqliteOnlyFact("the online-migration guard reads the SQLite migration history")]
    public async Task A_build_starts_without_migrating_on_a_database_a_newer_builds_expand_step_has_advanced()
    {
        var path = Path.Combine(_dir, "releasemgmt.db");
        await using (var db = Open(path))
        {
            Assert.Equal(UpgradeState.Current, await UpgradeGuard.EnsureNoManualUpgradePendingAsync(db));   // a fresh database: nothing foreign
            await db.Database.MigrateAsync();
            Assert.Equal(UpgradeState.Current, await UpgradeGuard.EnsureNoManualUpgradePendingAsync(db));   // migrated by this build: still fine
        }
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29990101000000_Schema', '10.0.99')";   // what a newer build's expand step records
            cmd.ExecuteNonQuery();
        }
        await using var after = Open(path);
        Assert.Equal(UpgradeState.AheadOfThisBuild, await UpgradeGuard.EnsureNoManualUpgradePendingAsync(after));
    }

    [SqliteOnlyTheory("the online-migration guard reads the SQLite migration history")]
    [InlineData("A,B", "A,B", UpgradeState.Current)]                       // up to date
    [InlineData("A,B", "A", UpgradeState.Current)]                         // something pending: the normal migration applies it
    [InlineData("A,B", "C,D", UpgradeState.AheadOfThisBuild)]              // an expand step replaced both ids with newer ones
    [InlineData("A,B", "A,B,C", UpgradeState.AheadOfThisBuild)]            // a newer migration appended
    [InlineData("C,D", "A,B", null)]                                       // created by an OLDER build: its script is due
    [InlineData("A,C", "A,B", null)]                                       // an unknown id older than the newest known one: not a newer build's
    [InlineData("A,C", "B,D", null)]                                       // interleaved: refused rather than guessed
    public void Classify_decides_by_where_the_unknown_migrations_sort(string known, string applied, UpgradeState? expected)
    {
        var k = known.Split(','); var a = applied.Split(',');
        if (expected is null)
        {
            var e = Assert.Throws<InvalidOperationException>(() => UpgradeGuard.Classify(k, a));
            Assert.Contains("older build", e.Message);
            Assert.Contains("db/upgrades/", e.Message);
        }
        else Assert.Equal(expected, UpgradeGuard.Classify(k, a));
    }
}
