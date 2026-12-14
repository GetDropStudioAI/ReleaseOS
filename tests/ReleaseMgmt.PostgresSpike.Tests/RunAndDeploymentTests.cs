using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.PostgresSpike.Tests;

/// <summary>REOS-198 slice 2, a second service family: the runbook run (RunService, StepExecutions, ForecastService, Notifier escalations) and the deployment state machine, on Npgsql.
/// The scenario is <c>Infrastructure.Tests/RunScenarioAcceptanceTests.cs</c> (the M3 acceptance, fixture <c>tests/reference/fixtures/r26-24-scenario.json</c>) with the same expected block;
/// the state-machine test is <c>DeploymentStateTests</c>. Only the raw-SQL helpers differ (quoted identifiers, numbered Npgsql parameters, the trigger error read from
/// <see cref="PostgresException"/>); both start from a schema-only database, as the SQLite twin starts from a freshly migrated one.</summary>
public sealed class RunAndDeploymentTests(PgFixture fx) : IClassFixture<PgFixture>
{
    private static DateTime U(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    private static string Fixtures() => Path.Combine(PgFixture.RepoRoot(), "tests", "reference", "fixtures");

    private sealed class RecordingPublisher : IRealtimePublisher
    {
        public List<(string Train, string Run)> Forecasts { get; } = [];
        public Task TrainChangedAsync(string workspaceId, string trainId, int version, CancellationToken ct = default) => Task.CompletedTask;
        public Task NotificationCreatedAsync(string workspaceId, string userId, string notificationId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ForecastChangedAsync(string workspaceId, string trainId, string runId, CancellationToken ct = default) { lock (Forecasts) Forecasts.Add((trainId, runId)); return Task.CompletedTask; }
        public Task SyncAlertRaisedAsync(string? workspaceId, string alertId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeploymentChangedAsync(string workspaceId, string deploymentId, int version, string? trainId, CancellationToken ct = default) => Task.CompletedTask;
    }

    [PgFact]
    public async Task The_r26_24_scenario_yields_exactly_its_expected_block_with_the_escalations_on_the_fake_clock()
    {
        var scenario = JsonDocument.Parse(File.ReadAllText(Path.Combine(Fixtures(), "r26-24-scenario.json"))).RootElement;
        var expected = scenario.GetProperty("expected");
        var setup = scenario.GetProperty("setup");
        var e = await fx.NewEmptyEnvAsync();
        var db = e.Db;

        var users = setup.GetProperty("users").EnumerateArray().Select((u, i) => (Id: $"u{i}", Email: u.GetProperty("email").GetString()!, Name: u.GetProperty("displayName").GetString()!, Role: u.GetProperty("role").GetString()!)).ToList();
        var teams = setup.GetProperty("teams").EnumerateArray().Select((t, i) => (Id: $"team{i}", Handle: t.GetProperty("handle").GetString()!, Name: t.GetProperty("name").GetString()!)).ToList();
        var products = setup.GetProperty("products").EnumerateArray().Select((p, i) => (Id: $"p{i}", Name: p.GetProperty("productName").GetString()!, Version: p.GetProperty("versionTag").GetString()!, Code: p.GetProperty("projectCode").GetString()!)).ToList();
        foreach (var u in users) e.Sql("INSERT INTO \"Users\"(\"Id\",\"Email\",\"DisplayName\",\"Role\") VALUES($1,$2,$3,$4)", u.Id, u.Email, u.Name, u.Role);
        e.Sql("INSERT INTO \"WorkspaceMembers\"(\"WorkspaceId\",\"UserId\",\"Role\",\"AddedAt\") SELECT 'default', \"Id\", \"Role\", '2026-10-01T00:00:00Z' FROM \"Users\"");
        foreach (var t in teams) e.Sql("INSERT INTO \"Teams\"(\"Id\",\"Handle\",\"Name\") VALUES($1,$2,$3)", t.Id, t.Handle, t.Name);
        e.Sql("INSERT INTO \"ReleaseTrains\"(\"Id\",\"Title\",\"TargetReleaseDate\",\"RiskTier\",\"CurrentStatus\",\"CreatedAt\",\"UpdatedAt\") VALUES('train','R26.24','2026-10-30','High','Executing','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z')");
        var w = setup.GetProperty("deploymentWindow");
        e.Sql("INSERT INTO \"DeploymentWindows\"(\"Id\",\"ReleaseTrainId\",\"StartsAt\",\"EndsAt\") VALUES('win','train',$1,$2)", w.GetProperty("startsAt").GetString(), w.GetProperty("endsAt").GetString());
        foreach (var p in products) e.Sql("INSERT INTO \"BundledProducts\"(\"Id\",\"ReleaseTrainId\",\"ProductName\",\"VersionTag\",\"ProjectCode\") VALUES($1,'train',$2,$3,$4)", p.Id, p.Name, p.Version, p.Code);
        var csv = File.ReadAllLines(Path.Combine(Fixtures(), "r26-24-runbook.csv")).Skip(1).Select(l => l.Split(',')).ToList();
        foreach (var f in csv)
        {
            var ownerUser = f[6].StartsWith('@') ? null : users.Single(u => u.Email == f[6]).Id;
            var ownerTeam = f[6].StartsWith('@') ? teams.Single(t => "@" + t.Handle == f[6]).Id : null;
            var product = f[7] == "" ? null : products.Single(p => p.Name == f[7]).Id;
            e.Sql("INSERT INTO \"RunbookSteps\"(\"Id\",\"ReleaseTrainId\",\"BundledProductId\",\"StepCode\",\"Section\",\"Title\",\"OwnerUserId\",\"OwnerTeamId\",\"PlannedStartAt\",\"PlannedDurationMin\") VALUES($1,'train',$2,$3,$4,$5,$6,$7,$8,$9)",
                "s-" + f[1], product, f[1], f[3], f[2], ownerUser, ownerTeam, f[4], int.Parse(f[5]));
        }
        foreach (var f in csv.Where(f => f[8] != "")) foreach (var dep in f[8].Split(';')) e.Sql("INSERT INTO \"StepDependencies\"(\"StepId\",\"DependsOnStepId\") VALUES($1,$2)", "s-" + f[1], "s-" + dep);

        var time = new FakeTimeProvider(new DateTimeOffset(U(setup.GetProperty("run").GetProperty("startedAt").GetString()!)));
        var push = new RecordingPublisher();
        var runs = new RunService(db, time, push, new Notifier(db, time, push));
        var marcus = new Actor(users.Single(u => u.Name == "Marcus Bell").Id);

        var started = await runs.StartRunAsync("train", "Live", marcus);
        Assert.True(started.IsOk, string.Join("; ", started.Failures.Select(f => f.Message)));
        var runId = started.Value!.Id;

        var events = new List<(DateTime At, int Order, string Code, bool IsStart)>();
        foreach (var f in csv)
        {
            if (f[9] != "") events.Add((U(f[9]), 1, f[1], true));
            if (f[10] != "") events.Add((U(f[10]), 0, f[1], false));
        }
        foreach (var ev in events.OrderBy(x => x.At).ThenBy(x => x.Order))
        {
            time.SetUtcNow(new DateTimeOffset(ev.At));
            var r = ev.IsStart ? await runs.StartStepAsync(runId, "s-" + ev.Code, null, marcus) : await runs.DoneStepAsync(runId, "s-" + ev.Code, null, marcus);
            Assert.True(r.IsOk, $"{(ev.IsStart ? "start" : "done")} {ev.Code}: {string.Join("; ", r.Failures.Select(f => f.Message))}");
        }
        time.SetUtcNow(new DateTimeOffset(U(scenario.GetProperty("clockNow").GetString()!)));

        var fc = (await new ForecastService(db, time).ComputeAsync(runId)).Value!;
        Assert.Equal(expected.GetProperty("forecastFinish").GetString(), fc.ForecastFinish);
        Assert.Equal(expected.GetProperty("plannedFinish").GetString(), fc.PlannedFinish);
        Assert.Equal(expected.GetProperty("rollbackPlannedMin").GetInt32(), fc.RollbackPlannedMin);
        Assert.Equal(expected.GetProperty("rollbackDeadline").GetString(), fc.RollbackDeadline);
        Assert.Equal(expected.GetProperty("crossesDeadlineByMin").GetInt32(), fc.CrossesDeadlineByMin);
        Assert.Equal(expected.GetProperty("alertRaised").GetBoolean(), fc.AlertRaised);
        Assert.Equal(expected.GetProperty("windowClosesInSec").GetInt32(), fc.WindowClosesInSec);
        var exp = expected.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(exp.Count, fc.Steps.Count);
        for (var i = 0; i < exp.Count; i++)
        {
            Assert.Equal(exp[i].GetProperty("step").GetString(), fc.Steps[i].Step);
            Assert.Equal(exp[i].GetProperty("state").GetString(), fc.Steps[i].State);
            Assert.Equal(exp[i].GetProperty("start").GetString(), fc.Steps[i].Start);
            Assert.Equal(exp[i].GetProperty("end").GetString(), fc.Steps[i].End);
            Assert.Equal(exp[i].GetProperty("endVarianceMin").GetInt32(), fc.Steps[i].EndVarianceMin);
        }

        var late = e.Query("SELECT \"EntityId\", \"UserId\", \"EscalationLevel\", \"Message\", \"CreatedAt\" FROM \"Notifications\" WHERE \"Kind\"='StepLate' ORDER BY \"CreatedAt\", \"UserId\"");
        Assert.Equal(9, late.Count);
        Assert.All(late, n => Assert.Equal(1L, Convert.ToInt64(n[2])));
        var rtes = users.Where(u => u.Role == "RTE").Select(u => u.Id).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(rtes, late.Select(n => (string)n[1]!).Distinct().Order(StringComparer.Ordinal).ToList());
        Assert.Contains(late, n => ((string)n[3]!).Contains(": Step R-004 started 5 min"));
        Assert.Equal("2026-10-30T06:35:00Z", late.First(n => ((string)n[3]!).Contains(": Step R-004"))[4]);

        var crossed = e.Query("SELECT \"UserId\", \"EscalationLevel\", \"CreatedAt\" FROM \"Notifications\" WHERE \"Kind\"='RollbackDeadline' ORDER BY \"UserId\"");
        Assert.Equal(users.Count, crossed.Count);
        Assert.All(crossed, n => { Assert.Equal(2L, Convert.ToInt64(n[1])); Assert.Equal("2026-10-30T07:06:00Z", n[2]); });

        Assert.Equal(11, push.Forecasts.Count);
        Assert.All(push.Forecasts, f => Assert.Equal(runId, f.Run));
        Assert.Equal("2026-10-30T07:06:00Z", e.Scalar("SELECT MAX(\"OccurredAt\") FROM \"AuditEvents\" WHERE \"Action\"='Done' AND \"AfterJson\" LIKE '%R-004%'"));
    }

    [PgFact]
    public async Task The_service_table_and_the_trigger_allow_exactly_the_same_moves()
    {
        const string now = PgFixture.Now;
        var e = await fx.NewEmptyEnvAsync();
        e.Sql($"INSERT INTO \"Environments\"(\"Id\",\"Name\",\"Kind\",\"CreatedAt\") VALUES('e1','Staging','Staging','{now}')");
        e.Sql($"INSERT INTO \"CatalogServices\"(\"Id\",\"ServiceKey\",\"Name\",\"CreatedAt\") VALUES('sv1','payments-api','Payments','{now}')");
        var disagreements = new List<string>();
        var n = 0;
        foreach (var from in DeploymentStates.All)
            foreach (var to in DeploymentStates.All.Where(t => t != from))
            {
                var id = $"d{++n}";
                var finished = DeploymentStates.IsTerminal(from) ? $"'{now}'" : "NULL";
                e.Sql($"INSERT INTO \"Deployments\"(\"Id\",\"ExternalId\",\"CatalogServiceId\",\"EnvironmentId\",\"ReleaseVersion\",\"State\",\"StartedAt\",\"FinishedAt\",\"CreatedAt\",\"UpdatedAt\") VALUES('{id}','x-{id}','sv1','e1','1.0','{from}','{now}',{finished},'{now}','{now}')");
                var toFinished = DeploymentStates.IsTerminal(to) ? $"'{now}'" : "NULL";
                bool allowedByDb;
                try { e.Sql($"UPDATE \"Deployments\" SET \"State\"='{to}', \"FinishedAt\"={toFinished} WHERE \"Id\"='{id}'"); allowedByDb = true; }
                catch (PostgresException ex) when (ex.SqlState == "RE001" && ex.MessageText.Contains("Illegal deployment state transition")) { allowedByDb = false; }
                if (allowedByDb != DeploymentStates.CanMove(from, to)) disagreements.Add($"{from} -> {to}: trigger {(allowedByDb ? "allows" : "refuses")}, CanMove {(DeploymentStates.CanMove(from, to) ? "allows" : "refuses")}");
            }
        Assert.Empty(disagreements);
        Assert.Equal(11, DeploymentStates.All.SelectMany(f => DeploymentStates.All.Select(t => (f, t))).Count(x => DeploymentStates.CanMove(x.f, x.t)));
    }

    /// <summary>EF.Functions.Glob in the shipped FreezeService (FindBlockingAsync, ListAsync, OverlappingAsync) on Npgsql, through <see cref="PgGlobRewriter"/> and the generated <c>app_glob</c>.
    /// Case sensitive, like SQLite: "Payments*" covers "Payments API", "payments*" does not, a NULL pattern covers every product.</summary>
    [PgFact]
    public async Task A_freeze_window_pattern_covers_a_product_through_Glob()
    {
        var e = await fx.NewEnvAsync();
        e.Sql("INSERT INTO \"FreezeWindows\"(\"Id\",\"Name\",\"Kind\",\"StartsAt\",\"EndsAt\",\"ProductPattern\",\"CreatedByUserId\") VALUES('f1','Payments freeze','Freeze','2026-10-30T00:00:00Z','2026-10-31T00:00:00Z','Payments*','rm'),('f2','Lower case','Freeze','2026-10-30T00:00:00Z','2026-10-31T00:00:00Z','payments*','rm')");
        var at = new DateTime(2026, 10, 30, 2, 10, 0, DateTimeKind.Utc);
        await using var db = e.Db.CreateDbContext();
        var step = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Set<ReleaseMgmt.Domain.Entities.RunbookSteps>(), x => x.Id == "s2");   // R-002 Deploy, product p1 "Payments API"

        var blocking = await FreezeService.FindBlockingAsync(db, step, "Live", at);
        Assert.Equal("f1", blocking?.Id);                                  // f2 ("payments*") does not match "Payments API"

        e.Sql("UPDATE \"FreezeWindows\" SET \"ProductPattern\"='Card*' WHERE \"Id\"='f1'");
        Assert.Null(await FreezeService.FindBlockingAsync(db, step, "Live", at));

        var overlapping = await FreezeService.OverlappingAsync(db, "t1", at.AddHours(-1), at.AddHours(1));
        Assert.Equal(["f1"], overlapping.Select(w => w.Id).ToArray());   // t1 also bundles "Card Portal", which "Card*" covers; "payments*" still covers nothing

        var views = await new FreezeService(e.Db, e.Time).ListAsync("t1");
        Assert.Equal([("f1", true), ("f2", false)], views.OrderBy(v => v.Window.Id).Select(v => (v.Window.Id, v.CoversTrain == true)).ToArray());
    }
}
