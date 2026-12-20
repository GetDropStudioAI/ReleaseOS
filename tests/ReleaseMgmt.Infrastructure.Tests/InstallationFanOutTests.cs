using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using static ReleaseMgmt.Infrastructure.Tests.SyncTestKit;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-228 (Q-201o, Q-228a): the integration passes fan out one job per installation. A scheduled job with an EMPTY payload queues <c>{"installation":"&lt;id&gt;"}</c> jobs (id = the connector base URL host) and runs the workspaces
/// that name none itself; a job that names an installation runs only that installation's workspaces. Proven against a real migrated database and the real queue claim, with the provider-specific work replaced by a recorder:
/// the ceiling (<c>Jobs:InstallationMax</c>) bites per installation while other installations and other providers run in parallel; one installation failing alerts naming it and does not stop the others; and with no installation
/// the old host-wide pass still runs.
/// </summary>
public sealed class InstallationFanOutTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private const string Start = "2026-12-20T10:00:00Z";

    private sealed class Factory(string path) : IDbContextFactory<ReleaseDbContext> { public ReleaseDbContext CreateDbContext() => TestDb.Context(path); }

    /// <summary>A handler of one integration type whose pass is <see cref="InstallationFanOut"/> over the connector hosts of <paramref name="source"/>; the unit work is the recorder.</summary>
    private sealed class Handler(string type, string source, InstallationFanOut fanOut, Func<InstallationUnit, Task> unit) : IJobHandler
    {
        public string Type => type;
        public Task RunAsync(JobContext job, CancellationToken ct) =>
            fanOut.RunAsync(job, new InstallationPass(type, type, "SyncEngine", "Stalled", "key-" + type, c => fanOut.ByConnectorAsync(source, c), (u, _) => unit(u)), ct);
    }

    private sealed class Env
    {
        public required string Path { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required JobQueueService Queue { get; init; }
        public required JobRunner Runner { get; init; }
        public required RecordingRealtime Realtime { get; init; }
        public required List<string> Ran { get; init; }
        public object? Scalar(string sql, params object?[] p)
        {
            using var c = TriggerSuiteFixture.Open(Path); using var cmd = c.CreateCommand();
            TriggerSuiteFixture.Bind(cmd, sql, p);
            var v = cmd.ExecuteScalar();
            return v is DBNull ? null : v;
        }
        public void Sql(string sql, params object?[] p) { using var c = TriggerSuiteFixture.Open(Path); TriggerSuiteFixture.Run(c, sql, p); }
        public long Count(string sql, params object?[] p) => Convert.ToInt64(Scalar(sql, p));
        public void Workspace(string id, string? jira = null, string? serviceNow = null)
        {
            if (id != "default") Sql("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES(?,?,?,?)", id, id, id, Start);
            if (jira is not null) Sql("INSERT INTO ConnectorState(WorkspaceId,SourceSystem,BaseUrl) VALUES(?,'Jira',?)", id, jira);
            if (serviceNow is not null) Sql("INSERT INTO ConnectorState(WorkspaceId,SourceSystem,BaseUrl) VALUES(?,'ServiceNow',?)", id, serviceNow);
        }
    }

    private Env NewEnv(Func<InstallationUnit, Task>? jira = null, Func<InstallationUnit, Task>? serviceNow = null, int installationMax = 1)
    {
        var path = fx.FreshPath();
        var time = new FakeTimeProvider(); time.SetUtcNow(DateTimeOffset.Parse(Start));
        var options = JobOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Jobs:Worker:Enabled"] = "true", ["Jobs:InstallationMax"] = installationMax.ToString(), ["Jobs:PerTenantMax"] = "20", ["Jobs:MaxConcurrentPerHost"] = "20", ["Jobs:BackoffSeconds"] = "10", ["Jobs:MaxAttempts"] = "3" }).Build());
        var db = new Factory(path);
        var realtime = new RecordingRealtime();
        var alerts = new SyncAlertWriter(db, time, NullLogger<SyncAlertWriter>.Instance, null, realtime);
        var ran = new List<string>();
        var handlers = new List<IJobHandler>();
        // the queue resolves its handlers lazily, so the handlers (which need the queue through the fan-out) can be built after it
        var late = new ServiceCollection(); foreach (var k in IntegrationInstallationKeys.All) late.AddSingleton(k);
        late.AddSingleton<IEnumerable<IJobHandler>>(_ => handlers);
        var queue = new JobQueueService(db, time, options, alerts, new LateServices(late.BuildServiceProvider(), handlers), NullLogger<JobQueueService>.Instance, realtime);
        var fanOut = new InstallationFanOut(queue, alerts, db, NullLogger<InstallationFanOut>.Instance);
        Task Record(string type, InstallationUnit u, Func<InstallationUnit, Task>? body) { lock (ran) ran.Add($"{type}:{u.Installation ?? "-"}:{u.Unit}"); return body?.Invoke(u) ?? Task.CompletedTask; }
        handlers.Add(new Handler("jira.writeback", "Jira", fanOut, u => Record("jira", u, jira)));
        handlers.Add(new Handler("servicenow.writeback", "ServiceNow", fanOut, u => Record("sn", u, serviceNow)));
        var runner = new JobRunner(queue, handlers, [], options, new JobWorkerIdentity("host-a"), time, NullLogger<JobRunner>.Instance);
        var result = new Env { Path = path, Time = time, Realtime = realtime, Queue = queue, Runner = runner, Ran = ran };
        result.Sql("INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?),('globex','Globex','globex',?)", Start, Start);
        return result;
    }

    private static List<string> RanOf(Env e) => e.Ran;

    /// <summary>Lets the queue resolve <see cref="IJobHandler"/>s and <see cref="IJobInstallationKey"/>s from a list built after it.</summary>
    private sealed class LateServices(IServiceProvider inner, List<IJobHandler> handlers) : IServiceProvider
    {
        public object? GetService(Type t) => t == typeof(IEnumerable<IJobHandler>) ? handlers : inner.GetService(t);
    }

    private static Task<(ReleaseMgmt.Infrastructure.JobQueue.JobView, bool)> FanOutJob(Env e, string type) => e.Queue.EnqueueAsync("default", type, null, key: $"slot-{Guid.NewGuid():N}");

    [Fact]
    public async Task The_fan_out_job_queues_one_job_per_installation_with_the_id_in_its_payload_and_runs_nothing_for_them_itself()
    {
        var e = NewEnv();
        e.Workspace("default", jira: "https://Acme.atlassian.net/");
        e.Workspace("w2", jira: "https://beta.atlassian.net");
        e.Workspace("w3", jira: "https://acme.atlassian.net");                       // the same site as the default workspace, another spelling
        await FanOutJob(e, "jira.writeback");
        Assert.True(await e.Runner.RunNextAsync());                                  // the fan-out job
        Assert.Empty(RanOf(e));                                                      // it ran no pass: every workspace has an installation
        var payloads = new List<string>();
        using (var c = TriggerSuiteFixture.Open(e.Path)) { using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Payload FROM Jobs WHERE Type='jira.writeback' AND Payload <> '{}' ORDER BY Payload"; using var r = cmd.ExecuteReader(); while (r.Read()) payloads.Add(r.GetString(0)); }
        Assert.Equal(["{\"installation\":\"acme.atlassian.net\"}", "{\"installation\":\"beta.atlassian.net\"}"], payloads);   // two installations, not three workspaces
        await e.Runner.RunOnceAsync();
        Assert.Equal(["jira:acme.atlassian.net:default", "jira:acme.atlassian.net:w3", "jira:beta.atlassian.net:w2"], RanOf(e).Order().ToList());   // each child ran only its own installation's workspaces
        // the next slot queues them again once the earlier jobs are done, but an installation whose job is still waiting is not doubled
        await FanOutJob(e, "jira.writeback"); Assert.True(await e.Runner.RunNextAsync());
        Assert.Equal(2, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='jira.writeback' AND Payload <> '{}' AND Status='Queued'"));
        Assert.False(await e.Queue.EnqueueInstallationAsync("jira.writeback", "acme.atlassian.net", "another-fan-out"));
        Assert.Equal(2, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='jira.writeback' AND Payload <> '{}' AND Status='Queued'"));
    }

    [Fact]
    public async Task With_a_ceiling_of_one_one_installation_runs_one_job_at_a_time_while_other_installations_and_other_providers_run_in_parallel()
    {
        var e = NewEnv(installationMax: 1);
        e.Workspace("default", jira: "https://a.atlassian.net", serviceNow: "https://a.service-now.com");
        e.Workspace("w2", jira: "https://b.atlassian.net");
        await FanOutJob(e, "jira.writeback"); await FanOutJob(e, "servicenow.writeback");
        Assert.True(await e.Runner.RunNextAsync()); Assert.True(await e.Runner.RunNextAsync());   // both fan-outs
        // a second job for Jira site a (as another tenant that shares the site would queue)
        await e.Queue.EnqueueAsync("acme", "jira.writeback", new { installation = "A.atlassian.net" }, key: "acme-a");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var types = new[] { "jira.writeback", "servicenow.writeback" };
        var running = new List<ClaimedJob>();
        for (var i = 0; i < 6; i++) { e.Time.Advance(TimeSpan.FromSeconds(1)); if (await e.Queue.ClaimAsync($"w{i}", types) is { } c) running.Add(c); }
        // Jira a, Jira b and ServiceNow a run together; the second Jira a job waits
        Assert.Equal(3, running.Count);
        Assert.Equal(1, running.Count(c => c.Type == "servicenow.writeback"));
        Assert.Equal(1, running.Count(c => c.Payload.Contains("a.atlassian.net", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, running.Count(c => c.Payload.Contains("b.atlassian.net", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Queued' AND Type='jira.writeback'"));
        var a = running.Single(c => c.Payload.Contains("a.atlassian.net", StringComparison.OrdinalIgnoreCase));
        await e.Queue.CompleteAsync(a.Id, $"w{running.IndexOf(a)}");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(await e.Queue.ClaimAsync("w9", types));                       // the held job runs once the site is free
    }

    [Fact]
    public async Task One_installation_failing_alerts_naming_it_is_retried_alone_and_does_not_stop_the_others()
    {
        var e = NewEnv(jira: u => u.Installation == "bad.atlassian.net" ? throw new InvalidOperationException("boom") : Task.CompletedTask);
        e.Workspace("default", jira: "https://bad.atlassian.net");
        e.Workspace("w2", jira: "https://good.atlassian.net");
        e.Workspace("w3", jira: "https://also-good.atlassian.net");
        await FanOutJob(e, "jira.writeback");
        await e.Runner.RunOnceAsync();
        var r = RanOf(e);
        Assert.Contains("jira:good.atlassian.net:w2", r); Assert.Contains("jira:also-good.atlassian.net:w3", r);   // the others ran
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='jira.writeback' AND Payload LIKE '%good.atlassian.net%' AND Status='Done'") - e.Count("SELECT COUNT(*) FROM Jobs WHERE Payload LIKE '%also-good%' AND Status='Done'"));
        Assert.Equal(2, e.Count("SELECT COUNT(*) FROM Jobs WHERE Payload LIKE '%good.atlassian.net%' AND Status='Done'"));
        Assert.Equal("Retrying", (string)e.Scalar("SELECT Status FROM Jobs WHERE Payload LIKE '%bad.atlassian.net%'")!);   // only the failing installation's job is retried
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND SourceSystem='SyncEngine' AND Kind='Stalled'"));
        var alert = (string)e.Scalar("SELECT ErrorMessage FROM SyncAlerts WHERE IsResolved=0")!;
        Assert.Contains("bad.atlassian.net", alert); Assert.DoesNotContain("good.atlassian.net", alert.Replace("bad.atlassian.net", ""));
        Assert.NotEmpty(e.Realtime.Alerts);                                          // and the live push went out (rule 8)
    }

    [Fact]
    public async Task A_failing_installation_recovers_and_its_alert_resolves_on_a_clean_pass()
    {
        var fail = true;
        var e = NewEnv(jira: _ => fail ? throw new InvalidOperationException("boom") : Task.CompletedTask);
        e.Workspace("default", jira: "https://flaky.atlassian.net");
        await FanOutJob(e, "jira.writeback");
        await e.Runner.RunOnceAsync();
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0"));
        fail = false;
        e.Time.Advance(TimeSpan.FromMinutes(5));                                     // past the backoff
        await e.Runner.RunOnceAsync();
        Assert.Equal(0, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0"));
        Assert.Equal("Done", (string)e.Scalar("SELECT Status FROM Jobs WHERE Payload LIKE '%flaky%'")!);
    }

    [Fact]
    public async Task With_no_installation_the_one_job_per_type_host_wide_pass_still_runs_every_workspace()
    {
        var e = NewEnv(jira: u => u.Unit == "w2" ? throw new InvalidOperationException("boom") : Task.CompletedTask);
        e.Workspace("default"); e.Workspace("w2"); e.Workspace("w3");                // no connector anywhere
        await FanOutJob(e, "jira.writeback");
        Assert.True(await e.Runner.RunNextAsync());
        Assert.Equal(["jira:-:default", "jira:-:w2", "jira:-:w3"], RanOf(e).Order().ToList());   // the failing w2 did not stop w3
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='jira.writeback'"));        // no per-installation job exists
        Assert.Equal("Retrying", (string)e.Scalar("SELECT Status FROM Jobs WHERE Type='jira.writeback'")!);
        var alert = (string)e.Scalar("SELECT ErrorMessage FROM SyncAlerts WHERE IsResolved=0")!;
        Assert.DoesNotContain("installation", alert);                                // the host-wide alert, as before
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND SourceSystem='SyncEngine' AND Kind='Stalled'"));
    }

    [Fact]
    public async Task A_workspace_without_a_connector_is_run_by_the_fan_out_itself_next_to_the_queued_installations()
    {
        var e = NewEnv();
        e.Workspace("default"); e.Workspace("w2", jira: "https://x.atlassian.net");
        await FanOutJob(e, "jira.writeback");
        Assert.True(await e.Runner.RunNextAsync());
        Assert.Equal(["jira:-:default"], RanOf(e));                                  // inline: the workspace that names no installation
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Payload LIKE '%x.atlassian.net%'"));
    }

    [Theory]
    [InlineData("https://Site.Example.com/jira", "site.example.com")]
    [InlineData("  https://SITE.example.com:8443  ", "site.example.com")]
    [InlineData("", null)]
    [InlineData("not a url", null)]
    public void The_installation_of_a_connector_is_the_host_of_its_base_url(string url, string? host) => Assert.Equal(host, InstallationFanOut.HostOf(url));
}
