using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.PostgresSpike.Tests;

/// <summary>REOS-198 step 1: the two shipped raw-SQL spots that KnownGapTests used to pin as Postgres failures (unquoted identifiers, <c>sqlite_master</c>) now run on both providers, so the pins are
/// replaced by normal twins. The other two spots (AuditChainService, AiAllowanceService) are in <see cref="AppSeamTests"/>.</summary>
public sealed class KnownGapTests(PgFixture fx) : IClassFixture<PgFixture>
{
    /// <summary>ReleaseKeyAllocator now quotes its identifiers: a key is <c>KeyPrefix-number</c> from the workspace's counter, the counter only goes up, and a rolled-back allocation does not use a number.</summary>
    [PgFact]
    public async Task Release_key_allocation_runs_on_Postgres()
    {
        var e = await fx.NewEnvAsync();
        await using var db = e.Db.CreateDbContext();
        var prefix = (string)e.Scalar("SELECT \"KeyPrefix\" FROM \"Workspaces\" WHERE \"Id\" = 'default'")!;
        var first = await ReleaseKeyAllocator.AllocateAsync(db);
        var second = await ReleaseKeyAllocator.AllocateAsync(db);
        Assert.Matches($"^{prefix}-[0-9]+$", first);
        Assert.Equal(long.Parse(first[(prefix.Length + 1)..]) + 1, long.Parse(second[(prefix.Length + 1)..]));
        Assert.Equal(long.Parse(second[(prefix.Length + 1)..]) + 1, e.Count("SELECT \"NextKeyNumber\" FROM \"Workspaces\" WHERE \"Id\" = 'default'"));
    }

    /// <summary>The audit integrity check finds the append-only triggers by the schema's name (Postgres prefixes it t&lt;order&gt;_), so a database with both reports no missing trigger, and one without the
    /// UPDATE guard reports exactly that one.</summary>
    [PgFact]
    public async Task Audit_integrity_finds_the_append_only_triggers_on_Postgres()
    {
        var e = await fx.NewEnvAsync();
        var ok = await new AuditQueryService(e.Db).IntegrityAsync(e.Time);
        Assert.True(ok.AppendOnly);
        Assert.Empty(ok.MissingTriggers);

        e.Sql("DROP TRIGGER \"t999_trg_Audit_NoUpdate\" ON \"AuditEvents\"");
        var broken = await new AuditQueryService(e.Db).IntegrityAsync(e.Time);
        Assert.False(broken.AppendOnly);
        Assert.Equal(["trg_Audit_NoUpdate"], broken.MissingTriggers);
    }
}
