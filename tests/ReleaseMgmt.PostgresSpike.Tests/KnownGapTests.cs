using Npgsql;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.PostgresSpike.Tests;

/// <summary>REOS-198 slice 2: shipped code that CANNOT run on Postgres today, pinned as characterisations so the list is executable, not prose. Each test calls the shipped code unchanged
/// and asserts the exact Postgres refusal. When the app-layer seam story fixes one, its test fails here and is replaced by a normal twin of the SQLite test; none of these is a defect in the
/// schema or the triggers. Why each one fails is in docs/reviews/REOS-198.md.</summary>
public sealed class KnownGapTests(PgFixture fx) : IClassFixture<PgFixture>
{
    private static PostgresException Pg(Exception ex) => ex as PostgresException ?? (PostgresException)ex.InnerException!;

    /// <summary>ReleaseKeyAllocator writes <c>UPDATE Workspaces …</c> with unquoted identifiers: Postgres folds them to lower case, and the generated schema keeps the schema.sql case.</summary>
    [PgFact]
    public async Task Release_key_allocation_uses_unquoted_identifiers_and_fails_on_Postgres()
    {
        var e = await fx.NewEnvAsync();
        await using var db = e.Db.CreateDbContext();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ReleaseKeyAllocator.AllocateAsync(db));
        var pg = Pg(ex);
        Assert.Equal("42P01", pg.SqlState);                       // undefined_table
        Assert.Contains("workspaces", pg.MessageText);
    }

    /// <summary>The audit integrity check reads <c>sqlite_master</c> to see that the append-only triggers exist.</summary>
    [PgFact]
    public async Task Audit_integrity_reads_sqlite_master_and_fails_on_Postgres()
    {
        var e = await fx.NewEnvAsync();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new AuditQueryService(e.Db).IntegrityAsync(e.Time));
        var pg = Pg(ex);
        Assert.Equal("42P01", pg.SqlState);
        Assert.Contains("sqlite_master", pg.MessageText);
    }
}
