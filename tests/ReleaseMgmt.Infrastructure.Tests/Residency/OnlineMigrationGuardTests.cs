using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Tests.Residency;

/// <summary>
/// REOS-204, docs/BLUE_GREEN.md. An expand step re-chains the two EF migration ids in __EFMigrationsHistory, so the OLD build no longer recognises them.
/// <see cref="UpgradeGuard"/> refuses to start on such a database (and words it as "created by an older build", which is the wrong way round here). Tasks that
/// are already running are not affected, but any old-colour task that has to restart after the expand step (a crash, a health-check replacement, a rollback
/// that needs a fresh task) cannot come up. This pins that fact so the procedure's rule "keep the old colour's tasks running until the contract step, and roll
/// back by switching the listener only" cannot be forgotten, and so a future fix (a guard that tolerates NEWER migrations) shows up as a deliberate test change.
/// </summary>
public sealed class OnlineMigrationGuardTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reos-bluegreen-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static ReleaseDbContext Open(string path) => new(new DbContextOptionsBuilder<ReleaseDbContext>()
        .UseSqlite($"Data Source={path};Pooling=False").AddInterceptors(new SqliteConnectionInterceptor()).Options);

    [Fact]
    public async Task A_build_refuses_to_start_on_a_database_an_expand_step_from_a_newer_build_has_advanced()
    {
        var path = Path.Combine(_dir, "releasemgmt.db");
        await using (var db = Open(path))
        {
            await UpgradeGuard.EnsureNoManualUpgradePendingAsync(db);   // a fresh database: nothing foreign
            await db.Database.MigrateAsync();
            await UpgradeGuard.EnsureNoManualUpgradePendingAsync(db);   // migrated by this build: still fine
        }
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29990101000000_Schema', '10.0.99')";   // what a newer build's expand step records
            cmd.ExecuteNonQuery();
        }
        await using var after = Open(path);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => UpgradeGuard.EnsureNoManualUpgradePendingAsync(after));
        Assert.Contains("29990101000000_Schema", e.Message);
    }
}
