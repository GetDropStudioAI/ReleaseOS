using Microsoft.EntityFrameworkCore;
using Npgsql;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.PostgresSpike.Tests;

/// <summary>REOS-198 slice 2: the seven <c>ServiceTests</c> scenarios that <see cref="SliceServiceTests"/> (REOS-196) did not carry over (baseline, business-day DueOn, expired condition,
/// the three readiness scenarios, and the trigger-abort probe), same seed and same assertions, run through the real services on Npgsql. With these, every [Fact] of
/// <c>Infrastructure.Tests/ServiceTests.cs</c> that touches the database has a twin here (the two pure business-day tests need no database and run in ServiceTests only).
/// One scenario is a CHARACTERISATION, not a port: <see cref="A_trigger_abort_is_not_yet_a_DbRule_guard_failure_on_Postgres"/> pins today's gap (spike findings 2.5), see its comment.</summary>
public sealed class ServiceRemainderTests(PgFixture fx) : IClassFixture<PgFixture>
{
    private static readonly Actor Rte = new("rte"), Rm = new("rm"), Gov1 = new("gov1"), Gov2 = new("gov2");
    private static string[] Guards(ServiceResult<ReleaseTrains> r) => [.. r.Failures.Select(f => f.Guard)];
    private static string[] Names(IEnumerable<GuardFailure> f) => [.. f.Select(x => x.Guard).Order()];

    private static async Task Certify(PgEnv e, string gate, string task = "k1")
    {
        Assert.True((await e.Tasks.CompleteAsync(task, Rte)).IsOk);
        Assert.True((await e.Gates.StartAsync(gate, Rte)).IsOk);
        Assert.True((await e.Gates.CertifyAsync(gate, Rte)).IsOk);
    }

    private const string Go = "INSERT INTO \"GoNoGoDecisions\"(\"Id\",\"ReleaseTrainId\",\"Decision\",\"DecidedByUserId\",\"DecidedAt\",\"GateSnapshotJson\") VALUES('{0}','t1','{1}','rm','2026-10-20T13:00:00Z','{{}}')";

    [PgFact]
    public async Task Expired_open_condition_blocks_Executing_using_the_service_clock()
    {
        var e = await fx.NewEnvAsync();
        e.Sql("UPDATE \"ReleaseTrains\" SET \"RiskTier\"='Low' WHERE \"Id\"='t1'");
        await Certify(e, "g1");
        await e.Trains.AdvanceAsync("t1", "Gated", Rte);
        Assert.True((await e.Tasks.CompleteAsync("k2", Gov1)).IsOk);
        Assert.True((await e.Gates.CertifyAsync("g2", Gov2)).IsOk);
        e.Sql(string.Format(Go, "d9", "GoWithConditions"));
        e.Sql("INSERT INTO \"GoNoGoConditions\"(\"Id\",\"DecisionId\",\"Text\",\"OwnerUserId\",\"ExpiresAt\") VALUES('c9','d9','CISO sign-off','gov1','2026-10-20T15:00:00Z')");
        e.Time.Advance(TimeSpan.FromHours(2));   // 16:00 > 15:00: the service clock, compared as text against the stored ISO value
        var r = await e.Trains.AdvanceAsync("t1", "Executing", Rte);
        var f = Assert.Single(r.Failures);
        Assert.Equal(Domain.Services.Guards.ConditionExpired, f.Guard);
        Assert.Equal(["CISO sign-off"], f.Items);
    }

    [PgFact]
    public async Task Manual_baseline_capture_is_once_only_and_immutable()
    {
        var e = await fx.NewEnvAsync();
        var b = await e.Baselines.CaptureAsync("t1", Rte);
        Assert.True(b.IsOk);
        Assert.Equal(new DateOnly(2026, 10, 30), b.Value!.PlannedReleaseDate);
        using var doc = System.Text.Json.JsonDocument.Parse(b.Value.SnapshotJson);
        Assert.Equal(2, doc.RootElement.GetProperty("products").GetArrayLength());
        Assert.Equal(2, doc.RootElement.GetProperty("gates").GetArrayLength());
        Assert.Equal(2, doc.RootElement.GetProperty("steps").GetArrayLength());
        Assert.Equal([Domain.Services.Guards.BaselineExists], (await e.Baselines.CaptureAsync("t1", Rte)).Failures.Select(f => f.Guard));
        Assert.Equal(1, e.Count("SELECT count(*) FROM \"AuditEvents\" WHERE \"Action\"='Capture' AND \"EntityType\"='Baseline'"));
    }

    [PgFact]
    public async Task Changing_the_target_date_moves_every_DueOn_across_weekends_and_a_holiday()
    {
        var e = await fx.NewEnvAsync();
        e.Sql("INSERT INTO \"Holidays\"(\"Day\",\"Name\") VALUES('2026-11-02','Company holiday')");
        var r = await e.Schedule.ChangeTargetDateAsync("t1", new DateOnly(2026, 11, 6), Rm);
        Assert.True(r.IsOk);
        Assert.Equal("2026-10-29", e.Query("SELECT \"DueOn\" FROM \"StageGates\" WHERE \"Id\"='g1'").Single()[0]);
        Assert.Equal("2026-11-04", e.Query("SELECT \"DueOn\" FROM \"StageGates\" WHERE \"Id\"='g2'").Single()[0]);
        var audit = e.Query("SELECT \"ActorUserId\", \"BeforeJson\", \"AfterJson\" FROM \"AuditEvents\" WHERE \"Action\"='ChangeTargetDate'").Single();
        Assert.Equal("rm", audit[0]);
        Assert.Contains("2026-10-23", (string)audit[1]!);
        Assert.Contains("2026-10-29", (string)audit[2]!);
        Assert.Equal(2, r.Value!.Version);
    }

    // ---- readiness: the "To reach Executing" line must agree with :advance on every guard (REOS-23) ------------------------------
    private static async Task AssertAgrees(PgEnv e, string hop)
    {
        var ready = new ReadinessService(e.Db, e.Trains);
        var r = (await ready.GetAsync("t1", hop)).Value!;
        var advance = await e.Trains.AdvanceAsync("t1", hop, Rte);
        if (advance.IsOk) { Assert.True(r.Ready, "advance succeeded but readiness said not ready"); Assert.Empty(r.Blockers); }
        else
        {
            Assert.False(r.Ready);
            Assert.Equal(Names(advance.Failures), Names(r.Blockers.Where(b => b.Hop == hop).Select(b => b.Failure)));
        }
    }

    private static string Status(PgEnv e) => (string)e.Scalar("SELECT \"CurrentStatus\" FROM \"ReleaseTrains\" WHERE \"Id\"='t1'")!;

    [PgFact]
    public async Task Readiness_and_advance_agree_at_every_step_from_a_fresh_train_to_Executing()
    {
        var e = await fx.NewEnvAsync();
        await AssertAgrees(e, "Gated");
        await Certify(e, "g1");
        Assert.True((await new ReadinessService(e.Db, e.Trains).GetAsync("t1", "Gated")).Value!.Ready);
        await AssertAgrees(e, "Gated");
        Assert.Equal("Gated", Status(e));

        await AssertAgrees(e, "Executing");
        Assert.True((await e.Tasks.CompleteAsync("k2", Gov1)).IsOk);
        Assert.True((await e.Gates.CertifyAsync("g2", Gov2)).IsOk);
        await AssertAgrees(e, "Executing");
        e.Sql(string.Format(Go, "d1", "Go"));
        await AssertAgrees(e, "Executing");
        Assert.True((await e.Trains.RecordRollbackRehearsedAsync("t1", Rte)).IsOk);
        await AssertAgrees(e, "Executing");
        Assert.Equal("Executing", Status(e));
    }

    [PgFact]
    public async Task Readiness_lists_each_hop_separately_for_a_Planning_train_heading_to_Executing()
    {
        var e = await fx.NewEnvAsync();
        var r = (await new ReadinessService(e.Db, e.Trains).GetAsync("t1", "Executing")).Value!;
        Assert.False(r.Ready);
        Assert.Equal("Planning", r.Status);
        var byHop = r.Blockers.GroupBy(b => b.Hop).ToDictionary(g => g.Key, g => Names(g.Select(b => b.Failure)));
        Assert.Equal([Domain.Services.Guards.GateLockout], byHop["Gated"]);
        Assert.Contains(Domain.Services.Guards.ExecutingRequiresGo, byHop["Executing"]);
        Assert.Contains(Domain.Services.Guards.RollbackNotRehearsed, byHop["Executing"]);
    }

    [PgFact]
    public async Task Readiness_handles_finished_trains_and_bad_targets()
    {
        var e = await fx.NewEnvAsync();
        var svc = new ReadinessService(e.Db, e.Trains);
        Assert.Equal(ResultKind.NotFound, (await svc.GetAsync("nope")).Kind);
        Assert.Equal(ResultKind.GuardFailed, (await svc.GetAsync("t1", "Aborted")).Kind);
        Assert.Equal(ResultKind.GuardFailed, (await svc.GetAsync("t1", "Planning")).Kind);
        e.Sql("UPDATE \"ReleaseTrains\" SET \"CurrentStatus\"='Aborted' WHERE \"Id\"='t1'");
        var r = (await svc.GetAsync("t1", "Executing")).Value!;
        Assert.False(r.Ready);
        Assert.Equal([Domain.Services.Guards.IllegalTransition], Names(r.Blockers.Select(b => b.Failure)));
    }

    // ---- trigger failures map to DbRule: NOT YET on Postgres -------------------------------------------------------------------------
    private sealed class Probe(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider t) : ServiceBase(dbf, t)
    {
        public Task<ServiceResult<int>> IllegalGateUpdate() => RunAsync(async db =>
        {
            var g = await db.Set<StageGates>().SingleAsync(x => x.Id == "g1");
            g.Status = "Failed"; g.LastChangedByUserId = "rte";
            await db.SaveChangesAsync();
            return ServiceResult<int>.Ok(1);
        }, default);
    }

    /// <summary>The SQLite twin asserts a <c>GuardFailed</c> result with guard <c>DbRule</c> and the rule text. On Postgres the shipped <c>DbRules</c> only knows <c>SqliteException</c>, so the
    /// <c>PostgresException</c> (SQLSTATE RE001, the rule text) escapes <c>ServiceBase.RunAsync</c> as a <c>DbUpdateException</c>: on the API a 500 where CLAUDE.md rule 1 requires 422 <c>{guard:"DbRule"}</c>.
    /// This test PINS that gap so it is recorded as a passing fact rather than a red test; when the provider seam lands (spike condition 4) it must fail, and then be replaced by the
    /// real twin (<c>ResultKind.GuardFailed</c>, <c>DbRule</c>, "Illegal gate status transition"). The row is rolled back either way.</summary>
    [PgFact]
    public async Task A_trigger_abort_is_not_yet_a_DbRule_guard_failure_on_Postgres()
    {
        var e = await fx.NewEnvAsync();
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => new Probe(e.Db, e.Time).IllegalGateUpdate());
        var pg = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal("RE001", pg.SqlState);
        Assert.Equal("Illegal gate status transition", pg.MessageText);
        Assert.True(PgDbRules.TryGetMessage(ex, out var message));   // the spike's Postgres-aware mapper does recognise it: the seam is the missing piece, not the information
        Assert.Equal("Illegal gate status transition", message);
        Assert.Equal("Pending", e.Query("SELECT \"Status\" FROM \"StageGates\" WHERE \"Id\"='g1'").Single()[0]);
    }
}
