using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-201: the durable job queue against a real migrated SQLite database and a frozen clock. Every time in these tests is the injected FakeTimeProvider (rule 4), so a lease, a backoff and a schedule slot are exact.
/// A "host" is a queue service plus a runner with its own worker identity over the SAME database file: two hosts are two of them.
/// </summary>
public sealed class JobQueueTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private const string Start = "2026-12-04T10:00:00Z";

    private sealed class Factory(string path) : IDbContextFactory<ReleaseDbContext>
    {
        public ReleaseDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ReleaseDbContext>().UseSqlite($"Data Source={path};Pooling=False").AddInterceptors(new SqliteConnectionInterceptor()).Options);
    }

    private sealed class TestHandler(string type, Func<JobContext, CancellationToken, Task>? run = null) : IJobHandler
    {
        public string Type => type;
        public List<string> Ran { get; } = [];
        public List<string> DeadLettered { get; } = [];
        public Task RunAsync(JobContext job, CancellationToken ct) { lock (Ran) Ran.Add(job.Id); return run?.Invoke(job, ct) ?? Task.CompletedTask; }
        public Task OnDeadLetterAsync(JobContext job, string reason, CancellationToken ct) { DeadLettered.Add(job.Id); return Task.CompletedTask; }
    }

    private sealed class FixedSchedules(params ScheduleSpec[] specs) : IJobScheduleSource { public IEnumerable<ScheduleSpec> Schedules() => specs; }

    private sealed class Host(JobQueueService queue, JobRunner runner, TestHandler[] handlers)
    {
        public JobQueueService Queue => queue;
        public JobRunner Runner => runner;
        public TestHandler Handler(string type) => handlers.Single(h => h.Type == type);
    }

    private sealed class Env(string path, FakeTimeProvider time, IDbContextFactory<ReleaseDbContext> db, JobOptions options)
    {
        public string Path => path;
        public FakeTimeProvider Time => time;
        public IDbContextFactory<ReleaseDbContext> Db => db;
        public JobOptions Options => options;
        public List<IJobInstallationKey> InstallationKeys { get; } = [];

        /// <summary>A host (a process): its own worker id, its own handlers, the shared database and clock.</summary>
        public Host Host(string workerId, Func<JobContext, CancellationToken, Task>? run = null, ScheduleSpec[]? schedules = null, params string[] types)
        {
            var handlers = (types.Length == 0 ? ["t.work"] : types).Select(t => new TestHandler(t, run)).ToArray();
            var services = new ServiceCollection();
            foreach (var h in handlers) services.AddSingleton<IJobHandler>(h);
            foreach (var k in InstallationKeys) services.AddSingleton(k);
            var sp = services.BuildServiceProvider();
            var alerts = new SyncAlertWriter(db, time, NullLogger<SyncAlertWriter>.Instance);
            var queue = new JobQueueService(db, time, options, alerts, sp, NullLogger<JobQueueService>.Instance);
            var runner = new JobRunner(queue, handlers, schedules is null ? [] : [new FixedSchedules(schedules)], options, new JobWorkerIdentity(workerId), time, NullLogger<JobRunner>.Instance);
            return new Host(queue, runner, handlers);
        }

        public object? Scalar(string sql, params object?[] p)
        {
            using var c = TriggerSuiteFixture.Open(path); using var cmd = c.CreateCommand();
            TriggerSuiteFixture.Bind(cmd, sql, p);
            var v = cmd.ExecuteScalar();
            return v is DBNull ? null : v;
        }
        public void Sql(string sql, params object?[] p) { using var c = TriggerSuiteFixture.Open(path); TriggerSuiteFixture.Run(c, sql, p); }
        public long Count(string sql, params object?[] p) => Convert.ToInt64(Scalar(sql, p));
        public string Status(string id) => (string)Scalar("SELECT Status FROM Jobs WHERE Id=?", id)!;
        public void At(string utc) => time.SetUtcNow(DateTimeOffset.Parse(utc, null, System.Globalization.DateTimeStyles.AssumeUniversal));
    }

    private Env NewEnv(Action<Dictionary<string, string?>>? config = null)
    {
        var path = fx.FreshPath();
        var time = new FakeTimeProvider(); time.SetUtcNow(DateTimeOffset.Parse(Start));
        var values = new Dictionary<string, string?> { ["Jobs:Worker:Enabled"] = "true", ["Jobs:LeaseSeconds"] = "60", ["Jobs:BackoffSeconds"] = "10", ["Jobs:MaxAttempts"] = "3" };
        config?.Invoke(values);
        var options = JobOptions.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var e = new Env(path, time, new Factory(path), options);
        e.Sql("INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?),('globex','Globex','globex',?)", Start, Start);
        return e;
    }

    // ---- enqueue, claim, complete ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_job_is_queued_once_per_key_claimed_under_a_lease_and_completed()
    {
        var e = NewEnv(); var h = e.Host("host-a");
        var (job, created) = await h.Queue.EnqueueAsync("acme", "t.work", new { n = 1 }, key: "k1");
        Assert.True(created); Assert.Equal("Queued", job.Status);
        var (again, createdAgain) = await h.Queue.EnqueueAsync("acme", "t.work", new { n = 2 }, key: "k1");
        Assert.False(createdAgain); Assert.Equal(job.Id, again.Id);                                     // the same key is the same job
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs"));
        var other = await h.Queue.EnqueueAsync("globex", "t.work", null, key: "k1");
        Assert.True(other.Created);                                                                      // keys are per tenant

        Assert.Equal(2, await h.Runner.RunOnceAsync());
        Assert.Equal("Done", e.Status(job.Id));
        Assert.Equal(1, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", job.Id));
        Assert.Null(e.Scalar("SELECT LeaseOwner FROM Jobs WHERE Id=?", job.Id));
        Assert.Equal(2, h.Handler("t.work").Ran.Count);
        Assert.Equal(0, await h.Runner.RunOnceAsync());                                                  // nothing runs twice
    }

    [Fact]
    public async Task A_job_that_is_not_due_yet_waits_for_the_clock()
    {
        var e = NewEnv(); var h = e.Host("host-a");
        await h.Queue.EnqueueAsync("acme", "t.work", null, runAt: DateTime.Parse("2026-12-04T10:05:00Z").ToUniversalTime());
        Assert.Equal(0, await h.Runner.RunOnceAsync());
        e.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await h.Runner.RunOnceAsync());
    }

    // ---- a worker that dies ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_job_whose_worker_died_is_taken_back_after_the_lease_and_completes_once()
    {
        var e = NewEnv(); var a = e.Host("host-a"); var b = e.Host("host-b");
        var (job, _) = await a.Queue.EnqueueAsync("acme", "t.work", null);
        var claimed = await a.Queue.ClaimAsync("host-a", ["t.work"]);                                     // host A claims it, then dies: nothing more is ever heard from it
        Assert.NotNull(claimed);
        Assert.Equal("Running", e.Status(job.Id));

        e.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(0, await b.Runner.RunOnceAsync());                                                  // the lease still holds: B leaves it alone
        Assert.Equal("Running", e.Status(job.Id));

        e.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, await b.Runner.RunOnceAsync());                                                  // the lease ended: B takes it back and runs it
        Assert.Equal("Done", e.Status(job.Id));
        Assert.Equal(2, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", job.Id));                    // the dead worker's try counted
        Assert.Single(b.Handler("t.work").Ran);
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND EntityId=? AND Action='LeaseExpired'", job.Id));

        Assert.False(await a.Queue.CompleteAsync(job.Id, "host-a"));                                      // the dead worker coming back late writes nothing
        Assert.False(await a.Queue.RenewAsync(job.Id, "host-a"));
        Assert.Equal("Done", e.Status(job.Id));
    }

    [Fact]
    public async Task A_job_that_keeps_killing_its_workers_ends_as_a_dead_letter_with_an_alert()
    {
        var e = NewEnv(); var h = e.Host("host-a");
        var (job, _) = await h.Queue.EnqueueAsync("acme", "t.work", null);
        for (var i = 0; i < 3; i++)
        {
            Assert.NotNull(await h.Queue.ClaimAsync($"dead-{i}", ["t.work"]));
            e.Time.Advance(TimeSpan.FromSeconds(61));
            await h.Queue.ReclaimExpiredAsync();
        }
        Assert.Equal("DeadLetter", e.Status(job.Id));
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0 AND ErrorMessage LIKE '%t.work%'"));
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND EntityId=? AND Action='DeadLetter'", job.Id));
        Assert.Equal([job.Id], h.Handler("t.work").DeadLettered);
    }

    // ---- retry, backoff, dead letter ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_failed_try_is_retried_with_exponential_backoff_and_a_retry_after_only_lengthens_it()
    {
        var calls = 0;
        var e = NewEnv();
        var h = e.Host("host-a", (_, _) => ++calls == 2 ? throw new JobRetryException("rate limited", TimeSpan.FromSeconds(90)) : calls < 3 ? throw new InvalidOperationException("boom") : Task.CompletedTask);
        var (job, _) = await h.Queue.EnqueueAsync("acme", "t.work", null);

        await h.Runner.RunOnceAsync();                                                                    // try 1 fails: backoff 10 s
        Assert.Equal("Retrying", e.Status(job.Id));
        Assert.Equal("2026-12-04T10:00:10Z", (string)e.Scalar("SELECT RunAt FROM Jobs WHERE Id=?", job.Id)!);
        Assert.Contains("boom", (string)e.Scalar("SELECT LastError FROM Jobs WHERE Id=?", job.Id)!);
        e.Time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(0, await h.Runner.RunOnceAsync());                                                   // not yet
        e.Time.Advance(TimeSpan.FromSeconds(1));
        await h.Runner.RunOnceAsync();                                                                    // try 2 fails with Retry-After 90 s: longer than the 20 s backoff, so 90 s
        Assert.Equal("Retrying", e.Status(job.Id));
        Assert.Equal("2026-12-04T10:01:40Z", (string)e.Scalar("SELECT RunAt FROM Jobs WHERE Id=?", job.Id)!);
        Assert.Equal(90, e.Count("SELECT NextRetryAfterSeconds FROM Jobs WHERE Id=?", job.Id));
        e.Time.Advance(TimeSpan.FromSeconds(90));
        await h.Runner.RunOnceAsync();                                                                    // try 3 succeeds
        Assert.Equal("Done", e.Status(job.Id));
        Assert.Equal(3, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", job.Id));
    }

    [Fact]
    public async Task A_job_out_of_attempts_is_a_dead_letter_that_raises_an_alert_and_a_person_can_requeue_or_discard_it()
    {
        var e = NewEnv(); var h = e.Host("host-a", (_, _) => throw new InvalidOperationException("always"));
        var (job, _) = await h.Queue.EnqueueAsync("acme", "t.work", null);
        for (var i = 0; i < 3; i++) { await h.Runner.RunOnceAsync(); e.Time.Advance(TimeSpan.FromMinutes(5)); }
        Assert.Equal("DeadLetter", e.Status(job.Id));
        Assert.Equal(3, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", job.Id));
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0"));
        Assert.Equal(0, await h.Runner.RunOnceAsync());                                                    // a dead letter waits for a person

        var viewer = await h.Queue.RequeueAsync(job.Id, new Actor("dev"), null);
        Assert.Equal(ResultKind.GuardFailed, viewer.Kind);                                                  // a Viewer cannot
        var stale = await h.Queue.RequeueAsync(job.Id, new Actor("rte"), 999);
        Assert.Equal(ResultKind.Conflict, stale.Kind);                                                      // If-Match is the Version
        var current = await h.Queue.GetAsync(job.Id);
        var requeued = await h.Queue.RequeueAsync(job.Id, new Actor("rte"), current!.Version);
        Assert.True(requeued.IsOk);
        Assert.Equal("Queued", requeued.Value!.Status); Assert.Equal(0, requeued.Value.AttemptCount);
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=1"));   // the alert resolves with the requeue
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND EntityId=? AND Action='Requeue' AND ActorUserId='rte'", job.Id));

        for (var i = 0; i < 3; i++) { await h.Runner.RunOnceAsync(); e.Time.Advance(TimeSpan.FromMinutes(5)); }
        Assert.Equal("DeadLetter", e.Status(job.Id));
        var discarded = await h.Queue.DiscardAsync(job.Id, new Actor("rm"), null);
        Assert.True(discarded.IsOk); Assert.Equal("Discarded", discarded.Value!.Status);
        Assert.Equal(ResultKind.GuardFailed, (await h.Queue.RequeueAsync(job.Id, new Actor("rte"), null)).Kind);   // a finished job is never reopened
    }

    [Fact]
    public async Task A_permanent_failure_goes_straight_to_the_dead_letter()
    {
        var e = NewEnv(); var h = e.Host("host-a", (_, _) => throw new JobRetryException("the payload names no export", permanent: true));
        var (job, _) = await h.Queue.EnqueueAsync("acme", "t.work", null);
        await h.Runner.RunOnceAsync();
        Assert.Equal("DeadLetter", e.Status(job.Id));
        Assert.Equal(1, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", job.Id));
    }

    // ---- limits and fairness -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_type_never_runs_more_at_once_than_its_limit_across_hosts()
    {
        var e = NewEnv(c => { c["Jobs:Concurrency:t.work"] = "2"; c["Jobs:PerTenantMax"] = "10"; });
        var a = e.Host("host-a"); var b = e.Host("host-b");
        for (var i = 0; i < 5; i++) await a.Queue.EnqueueAsync("acme", "t.work", new { i });
        Assert.NotNull(await a.Queue.ClaimAsync("host-a", ["t.work"]));
        Assert.NotNull(await b.Queue.ClaimAsync("host-b", ["t.work"]));
        Assert.Null(await a.Queue.ClaimAsync("host-a", ["t.work"]));                                       // two are running on two hosts: the limit is shared
        Assert.Null(await b.Queue.ClaimAsync("host-b", ["t.work"]));
        Assert.Equal(2, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Running'"));
    }

    [Fact]
    public async Task A_tenant_never_has_more_running_than_its_ceiling()
    {
        var e = NewEnv(c => { c["Jobs:Concurrency:t.work"] = "10"; c["Jobs:PerTenantMax"] = "1"; });
        var h = e.Host("host-a");
        await h.Queue.EnqueueAsync("acme", "t.work", new { n = 1 }); await h.Queue.EnqueueAsync("acme", "t.work", new { n = 2 }); await h.Queue.EnqueueAsync("globex", "t.work", new { n = 3 });
        var first = await h.Queue.ClaimAsync("w1", ["t.work"]); var second = await h.Queue.ClaimAsync("w2", ["t.work"]);
        Assert.NotNull(first); Assert.NotNull(second);
        Assert.NotEqual(first!.TenantId, second!.TenantId);                                                  // Acme's second job waits while its first runs: Globex gets the other slot
        Assert.Null(await h.Queue.ClaimAsync("w3", ["t.work"]));
    }

    [Fact]
    public async Task A_flood_from_one_tenant_does_not_delay_another_tenants_job_beyond_one_turn()
    {
        var e = NewEnv(c => c["Jobs:PerTenantMax"] = "50");
        var h = e.Host("host-a");
        for (var i = 0; i < 200; i++) await h.Queue.EnqueueAsync("acme", "t.work", new { i });          // Acme floods the queue...
        for (var i = 0; i < 5; i++) { e.Time.Advance(TimeSpan.FromSeconds(1)); var c = await h.Queue.ClaimAsync("w", ["t.work"]); Assert.Equal("acme", c!.TenantId); await h.Queue.CompleteAsync(c.Id, "w"); }
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var (globex, _) = await h.Queue.EnqueueAsync("globex", "t.work", new { who = "globex" });         // ...and Globex's one job arrives behind all of it
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var next = await h.Queue.ClaimAsync("w", ["t.work"]);
        Assert.Equal(globex.Id, next!.Id);                                                                  // served next: the tenant served longest ago goes first, whatever is queued ahead of it
        await h.Queue.CompleteAsync(next.Id, "w");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("acme", (await h.Queue.ClaimAsync("w", ["t.work"]))!.TenantId);                    // and Acme carries on
    }

    /// <summary>The acceptance's load test (REOS-201, Q-201k), deterministic on the fake clock. Acme floods far past the claim window and sits at its per-tenant ceiling with jobs running; Globex's one job arrives last.
    /// Bound: Globex's job is claimed by the FIRST claim after it is queued (0 claims of Acme's wait in front of it, one tenant turn), independent of how deep Acme's backlog is. Before the per-tenant claim the same flood
    /// starved it (the window of 10 held only Acme's oldest rows, all ineligible while Acme was at its ceiling).</summary>
    [Theory]
    [InlineData(30, 10)]
    [InlineData(600, 500)]
    public async Task A_tenant_beyond_the_claim_window_and_behind_a_flooding_tenant_at_its_ceiling_is_claimed_on_the_first_claim(int flood, int window)
    {
        var e = NewEnv(c => { c["Jobs:ClaimWindow"] = window.ToString(); c["Jobs:PerTenantMax"] = "2"; c["Jobs:Concurrency:t.work"] = "10"; });
        var h = e.Host("host-a");
        for (var i = 0; i < flood; i++) await h.Queue.EnqueueAsync("acme", "t.work", new { i }, key: $"a{i}");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var a1 = await h.Queue.ClaimAsync("w1", ["t.work"]); var a2 = await h.Queue.ClaimAsync("w2", ["t.work"]);        // Acme now has 2 running = its ceiling, and is the one served last
        Assert.Equal("acme", a1!.TenantId); Assert.Equal("acme", a2!.TenantId);
        Assert.Null(await h.Queue.ClaimAsync("w3", ["t.work"]));                                                          // Acme's other jobs wait: ceiling
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var (globex, _) = await h.Queue.EnqueueAsync("globex", "t.work", new { who = "globex" });
        var next = await h.Queue.ClaimAsync("w3", ["t.work"]);
        Assert.Equal(globex.Id, next!.Id);                                                                                // first claim after it was queued
        // and the order stays fair once Acme can run again: Globex was served last, so Acme goes next
        await h.Queue.CompleteAsync(a1.Id, "w1"); await h.Queue.CompleteAsync(next.Id, "w3");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("acme", (await h.Queue.ClaimAsync("w4", ["t.work"]))!.TenantId);
    }

    [Fact]
    public async Task A_type_at_its_ceiling_does_not_hide_the_work_of_another_type_beyond_the_window()
    {
        var e = NewEnv(c => c["Jobs:ClaimWindow"] = "10");
        var h = e.Host("host-a", types: ["t.slow", "t.fast"]);
        for (var i = 0; i < 30; i++) await h.Queue.EnqueueAsync("acme", "t.slow", new { i });
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var (fast, _) = await h.Queue.EnqueueAsync("acme", "t.fast", null);
        Assert.Equal("t.slow", (await h.Queue.ClaimAsync("w1", ["t.slow", "t.fast"]))!.Type);                            // t.slow is now at its ceiling of 1
        Assert.Equal(fast.Id, (await h.Queue.ClaimAsync("w2", ["t.slow", "t.fast"]))!.Id);
    }

    // ---- per-installation quota (Q-201i) -------------------------------------------------------------------------------------------------------

    private sealed class SiteKey(string type) : IJobInstallationKey
    {
        public string Type => type;
        public string? KeyFor(string tenantId, System.Text.Json.JsonElement payload) => payload.TryGetProperty("site", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.String ? "jira:" + s.GetString() : null;
    }

    [Fact]
    public async Task Jobs_of_different_tenants_on_one_installation_share_its_ceiling_and_other_installations_are_unaffected()
    {
        var e = NewEnv(c => { c["Jobs:InstallationMax"] = "2"; c["Jobs:Concurrency:t.work"] = "10"; });
        e.InstallationKeys.Add(new SiteKey("t.work"));
        var h = e.Host("host-a");
        await h.Queue.EnqueueAsync("acme", "t.work", new { site = "s1" }, key: "a1");
        await h.Queue.EnqueueAsync("globex", "t.work", new { site = "s1" }, key: "g1");
        await h.Queue.EnqueueAsync("acme", "t.work", new { site = "s1" }, key: "a2");                                    // third job on s1
        await h.Queue.EnqueueAsync("globex", "t.work", new { site = "s2" }, key: "g2");                                  // another installation
        var claims = new List<ClaimedJob>();
        for (var i = 0; i < 4; i++) { e.Time.Advance(TimeSpan.FromSeconds(1)); if (await h.Queue.ClaimAsync($"w{i}", ["t.work"]) is { } c) claims.Add(c); }
        Assert.Equal(3, claims.Count);                                                                                    // 2 on s1 + the one on s2; the third s1 job waits
        Assert.Equal(2, claims.Count(c => c.Payload.Contains("\"s1\"")));
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Queued'"));
        // a finished job frees the installation
        var s1 = claims.First(c => c.Payload.Contains("\"s1\""));
        await h.Queue.CompleteAsync(s1.Id, "w0");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(await h.Queue.ClaimAsync("w9", ["t.work"]));
    }

    [Fact]
    public async Task A_job_held_back_by_its_installation_does_not_block_another_job_of_the_same_tenant_or_other_tenants()
    {
        var e = NewEnv(c => { c["Jobs:InstallationMax"] = "1"; c["Jobs:Concurrency:t.work"] = "10"; c["Jobs:PerTenantMax"] = "10"; });
        e.InstallationKeys.Add(new SiteKey("t.work"));
        var h = e.Host("host-a");
        await h.Queue.EnqueueAsync("acme", "t.work", new { site = "s1" }, key: "a1");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(await h.Queue.ClaimAsync("w1", ["t.work"]));                                                       // s1 is full
        await h.Queue.EnqueueAsync("acme", "t.work", new { site = "s1" }, key: "a2");                                    // held back
        var (a3, _) = await h.Queue.EnqueueAsync("acme", "t.work", new { site = "s2" }, key: "a3");                      // same tenant, other installation
        var (g1, _) = await h.Queue.EnqueueAsync("globex", "t.work", new { }, key: "g1");                                // names no installation
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var got = new[] { await h.Queue.ClaimAsync("w2", ["t.work"]), await h.Queue.ClaimAsync("w3", ["t.work"]) }.Select(c => c!.Id).ToHashSet();
        Assert.Equal(new[] { a3.Id, g1.Id }.ToHashSet(), got);
        Assert.Null(await h.Queue.ClaimAsync("w4", ["t.work"]));
    }

    [Fact]
    public async Task A_type_with_no_installation_key_is_not_limited_by_the_installation_ceiling()
    {
        var e = NewEnv(c => { c["Jobs:InstallationMax"] = "1"; c["Jobs:Concurrency:t.work"] = "10"; c["Jobs:PerTenantMax"] = "10"; });
        var h = e.Host("host-a");
        for (var i = 0; i < 3; i++) await h.Queue.EnqueueAsync("acme", "t.work", new { site = "s1" }, key: $"k{i}");
        for (var i = 0; i < 3; i++) { e.Time.Advance(TimeSpan.FromSeconds(1)); Assert.NotNull(await h.Queue.ClaimAsync($"w{i}", ["t.work"])); }
    }

    // ---- REOS-228: the integration handlers' installation keys ---------------------------------------------------------------------------------

    public static IEnumerable<object[]> IntegrationTypes() => IntegrationInstallationKeys.All.Select(k => new object[] { k.Type });

    [Theory]
    [MemberData(nameof(IntegrationTypes))]
    public async Task Two_tenants_sharing_one_integration_installation_share_its_ceiling(string type)
    {
        var e = NewEnv(c => { c["Jobs:InstallationMax"] = "1"; c["Jobs:PerTenantMax"] = "10"; c[$"Jobs:Concurrency:{type}"] = "10"; });
        foreach (var k in IntegrationInstallationKeys.All) e.InstallationKeys.Add(k);
        var h = e.Host("host-a");
        await h.Queue.EnqueueAsync("acme", type, new { installation = "Example.atlassian.net" }, key: "a1");
        await h.Queue.EnqueueAsync("globex", type, new { installation = " example.atlassian.net " }, key: "g1");        // same installation, other spelling
        var (other, _) = await h.Queue.EnqueueAsync("globex", type, new { installation = "other.example.com" }, key: "g2");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var first = await h.Queue.ClaimAsync("w1", [type]);
        Assert.NotNull(first);
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var second = await h.Queue.ClaimAsync("w2", [type]);
        Assert.NotNull(second);
        Assert.NotEqual(first!.Id, second!.Id);
        Assert.Contains(other.Id, new[] { first.Id, second.Id });                                                          // the other installation is taken; the shared one is held to 1
        Assert.Null(await h.Queue.ClaimAsync("w3", [type]));
        await h.Queue.CompleteAsync(first.Id == other.Id ? second.Id : first.Id, first.Id == other.Id ? "w2" : "w1");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(await h.Queue.ClaimAsync("w4", [type]));                                                            // the held job runs once the installation is free
    }

    [Theory]
    [MemberData(nameof(IntegrationTypes))]
    public async Task An_integration_job_whose_payload_names_no_installation_is_not_limited(string type)
    {
        var e = NewEnv(c => { c["Jobs:InstallationMax"] = "1"; c["Jobs:PerTenantMax"] = "10"; c[$"Jobs:Concurrency:{type}"] = "10"; });
        foreach (var k in IntegrationInstallationKeys.All) e.InstallationKeys.Add(k);
        var h = e.Host("host-a");
        await h.Queue.EnqueueAsync("acme", type, new { }, key: "a1");
        await h.Queue.EnqueueAsync("globex", type, new { }, key: "g1");
        for (var i = 0; i < 2; i++) { e.Time.Advance(TimeSpan.FromSeconds(1)); Assert.NotNull(await h.Queue.ClaimAsync($"w{i}", [type])); }
    }

    [Fact]
    public async Task Different_providers_never_share_a_ceiling_and_handlers_without_a_key_stay_unlimited()
    {
        var e = NewEnv(c => { c["Jobs:InstallationMax"] = "1"; c["Jobs:PerTenantMax"] = "10"; c["Jobs:Concurrency:jira.writeback"] = "10"; c["Jobs:Concurrency:github.protection"] = "10"; c["Jobs:Concurrency:t.work"] = "10"; });
        foreach (var k in IntegrationInstallationKeys.All) e.InstallationKeys.Add(k);
        var h = e.Host("host-a");
        await h.Queue.EnqueueAsync("acme", "jira.writeback", new { installation = "acme" }, key: "j");
        await h.Queue.EnqueueAsync("acme", "github.protection", new { installation = "acme" }, key: "g");               // same id, other provider
        for (var i = 0; i < 3; i++) await h.Queue.EnqueueAsync("acme", "t.work", new { installation = "acme" }, key: $"t{i}");   // a type with no key ignores the property
        for (var i = 0; i < 5; i++) { e.Time.Advance(TimeSpan.FromSeconds(1)); Assert.NotNull(await h.Queue.ClaimAsync($"w{i}", ["jira.writeback", "github.protection", "t.work"])); }
    }

    [Fact]
    public void The_installation_ceiling_is_a_config_key_with_a_default_and_a_bad_value_stops_the_start()
    {
        Assert.Equal(2, JobOptions.Default.InstallationMax);
        var bad = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:InstallationMax"] = "0" }).Build();
        Assert.Contains("Jobs:InstallationMax", Assert.Throws<InvalidOperationException>(() => JobOptions.From(bad)).Message);
    }

    [Fact]
    public async Task A_host_without_a_handler_for_a_type_does_not_claim_it()
    {
        var e = NewEnv(); var h = e.Host("host-a", types: "t.other");
        await h.Queue.EnqueueAsync("acme", "t.work", null);
        Assert.Equal(0, await h.Runner.RunOnceAsync());
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Queued'"));
    }

    // ---- shutdown and the lease heartbeat ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_job_cancelled_by_shutdown_is_given_back_untouched()
    {
        var started = new TaskCompletionSource();
        var e = NewEnv();
        var h = e.Host("host-a", async (_, ct) => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); });
        var (job, _) = await h.Queue.EnqueueAsync("acme", "t.work", null);
        using var shutdown = new CancellationTokenSource();
        var run = Task.Run(() => h.Runner.RunNextAsync(CancellationToken.None, shutdown.Token));
        await started.Task;
        Assert.Equal("Running", e.Status(job.Id));
        shutdown.Cancel();
        await run;
        Assert.Equal("Queued", e.Status(job.Id));
        Assert.Equal(0, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", job.Id));                      // the try it had begun is not counted
        Assert.Null(e.Scalar("SELECT LeaseOwner FROM Jobs WHERE Id=?", job.Id));
        Assert.Empty(h.Handler("t.work").DeadLettered);
    }

    [Fact]
    public async Task The_heartbeat_extends_the_lease_while_a_job_runs_and_stops_a_job_whose_lease_was_lost()
    {
        var started = new TaskCompletionSource(); var release = new TaskCompletionSource(); var sawCancel = false;
        var e = NewEnv();
        var h = e.Host("host-a", async (_, ct) => { started.SetResult(); try { await release.Task.WaitAsync(ct); } catch (OperationCanceledException) { sawCancel = true; throw; } });
        var (job, _) = await h.Queue.EnqueueAsync("acme", "t.work", null);
        var run = Task.Run(() => h.Runner.RunNextAsync());
        await started.Task;
        var first = (string)e.Scalar("SELECT LeaseExpiresAt FROM Jobs WHERE Id=?", job.Id)!;
        e.Time.Advance(TimeSpan.FromSeconds(20));                                                           // one heartbeat (lease / 3) ...
        await Eventually(() => (string)e.Scalar("SELECT LeaseExpiresAt FROM Jobs WHERE Id=?", job.Id)! != first);   // ... moves the lease forward
        // another host takes the job over (as if this one had stalled past its lease)
        e.Sql("UPDATE Jobs SET LeaseOwner='someone-else' WHERE Id=?", job.Id);
        e.Time.Advance(TimeSpan.FromSeconds(20));
        await Eventually(() => sawCancel);                                                                  // the next heartbeat finds the lease lost and cancels the handler
        await run;
        Assert.Equal("Running", e.Status(job.Id));                                                          // nothing was written for it: it belongs to whoever holds it now
        Assert.Equal("someone-else", e.Scalar("SELECT LeaseOwner FROM Jobs WHERE Id=?", job.Id));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), "the condition did not become true in 5 seconds");
    }

    // ---- schedules: exactly once -------------------------------------------------------------------------------------------------------------

    private static ScheduleSpec Every(int seconds, string type = "t.work") => new("default", "tick", type, TimeSpan.FromSeconds(seconds));

    [Fact]
    public async Task A_frozen_clock_fires_each_scheduled_slot_once_across_a_restart_and_across_two_hosts()
    {
        var e = NewEnv();
        var a = e.Host("host-a", schedules: [Every(60)]); var b = e.Host("host-b", schedules: [Every(60)]);
        await a.Runner.EnsureSchedulesAsync(); await b.Runner.EnsureSchedulesAsync();                      // both hosts ask for the same schedule: it exists once
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM JobSchedules"));

        // two hosts, one slot, the same instant: both look, one job
        await Task.WhenAll(a.Runner.MaintainAsync(), b.Runner.MaintainAsync());
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='t.work'"));
        Assert.Equal("tick@2026-12-04T10:00:00Z", (string)e.Scalar("SELECT IdempotencyKey FROM Jobs")!);

        // restart: brand-new instances over the same database, the clock has not moved
        var a2 = e.Host("host-a-restarted", schedules: [Every(60)]); var b2 = e.Host("host-b-restarted", schedules: [Every(60)]);
        await a2.Runner.EnsureSchedulesAsync();
        await a2.Runner.MaintainAsync(); await b2.Runner.MaintainAsync();
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='t.work'"));                          // still the one

        // the job runs on exactly one host, once
        var ran = await a2.Runner.RunOnceAsync() + await b2.Runner.RunOnceAsync();
        Assert.Equal(1, ran);
        Assert.Equal(1, a2.Handler("t.work").Ran.Count + b2.Handler("t.work").Ran.Count);

        // the next slot, a minute later, on both hosts again: one more job, no more
        e.Time.Advance(TimeSpan.FromSeconds(60));
        await Task.WhenAll(a2.Runner.MaintainAsync(), b2.Runner.MaintainAsync());
        Assert.Equal(2, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='t.work'"));
        Assert.Equal("tick@2026-12-04T10:01:00Z", (string)e.Scalar("SELECT IdempotencyKey FROM Jobs ORDER BY IdempotencyKey DESC LIMIT 1")!);
    }

    [Fact]
    public async Task A_schedule_that_was_missed_for_a_long_time_fires_once_then_moves_to_the_next_future_slot_and_an_overrun_is_skipped()
    {
        var e = NewEnv(); var h = e.Host("host-a", schedules: [Every(60)]);
        await h.Runner.EnsureSchedulesAsync();
        await h.Runner.MaintainAsync();                                                                      // slot 10:00 queued, not run
        e.Time.Advance(TimeSpan.FromHours(3));                                                               // 180 slots pass while it still has not run: the previous job is still waiting
        await h.Runner.MaintainAsync();
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='t.work'"));                          // the overrun is skipped, not piled up
        Assert.Equal("2026-12-04T13:01:00Z", (string)e.Scalar("SELECT NextRunAt FROM JobSchedules")!);     // and the schedule moved to the next slot after now
        await h.Runner.RunOnceAsync();                                                                       // the waiting job runs
        e.Time.Advance(TimeSpan.FromSeconds(60));
        await h.Runner.MaintainAsync();
        Assert.Equal(2, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='t.work'"));
    }

    [Fact]
    public async Task Changing_a_schedules_interval_is_written_and_keeps_its_next_slot()
    {
        var e = NewEnv(); var h = e.Host("host-a", schedules: [Every(60)]);
        await h.Runner.EnsureSchedulesAsync();
        var next = (string)e.Scalar("SELECT NextRunAt FROM JobSchedules")!;
        await h.Queue.EnsureScheduleAsync("default", "tick", "t.work", TimeSpan.FromSeconds(300));
        Assert.Equal(300, e.Count("SELECT IntervalSeconds FROM JobSchedules"));
        Assert.Equal(next, (string)e.Scalar("SELECT NextRunAt FROM JobSchedules")!);
    }

    // ---- reading and housekeeping ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_summary_counts_depth_by_state_and_type_and_the_oldest_wait_comes_from_the_clock()
    {
        var e = NewEnv(c => c["Jobs:MaxAttempts"] = "1"); var h = e.Host("host-a", (j, _) => j.String("fail") is null ? Task.CompletedTask : throw new InvalidOperationException("x"));
        await h.Queue.EnqueueAsync("acme", "t.work", new { fail = "yes" });                                  // will dead-letter (one attempt)
        await h.Queue.EnqueueAsync("acme", "t.work", new { ok = 1 });
        await h.Runner.RunOnceAsync();
        e.Time.Advance(TimeSpan.FromSeconds(30));
        await h.Queue.EnqueueAsync("acme", "t.work", new { ok = 2 }, runAt: DateTime.Parse("2026-12-04T10:00:10Z").ToUniversalTime());
        var s = await h.Queue.SummaryAsync();
        Assert.Equal(1, s.DeadLetter); Assert.Equal(1, s.Queued); Assert.Equal(0, s.Running); Assert.Equal(1, s.DoneLast24Hours);
        Assert.Equal(20, s.OldestWaitingSeconds);
        Assert.Equal("t.work", Assert.Single(s.Types).Type);
        Assert.Equal(3, (await h.Queue.ListAsync(null, null, null)).Count);
        Assert.Single(await h.Queue.ListAsync("DeadLetter", null, null));
    }

    [Fact]
    public async Task Finished_jobs_are_pruned_after_the_retention_but_a_dead_letter_stays()
    {
        var e = NewEnv(c => { c["Jobs:RetentionDays"] = "7"; c["Jobs:MaxAttempts"] = "1"; });
        var h = e.Host("host-a", (j, _) => j.String("fail") is null ? Task.CompletedTask : throw new InvalidOperationException("x"));
        await h.Queue.EnqueueAsync("acme", "t.work", new { ok = 1 }); await h.Queue.EnqueueAsync("acme", "t.work", new { fail = "y" });
        await h.Runner.RunOnceAsync();
        e.Time.Advance(TimeSpan.FromDays(6));
        Assert.Equal(0, await h.Queue.PruneAsync());
        e.Time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, await h.Queue.PruneAsync());
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='DeadLetter'"));
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND Action='Pruned'"));
    }

    [Fact]
    public void A_bad_configuration_stops_the_start_naming_the_key()
    {
        var bad = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:LeaseSeconds"] = "1" }).Build();
        Assert.Contains("Jobs:LeaseSeconds", Assert.Throws<InvalidOperationException>(() => JobOptions.From(bad)).Message);
        var bad2 = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Concurrency:email.pass"] = "0" }).Build();
        Assert.Contains("Jobs:Concurrency:email.pass", Assert.Throws<InvalidOperationException>(() => JobOptions.From(bad2)).Message);
    }

    [Fact]
    public void The_worker_starts_only_when_something_runs_on_the_queue()
    {
        static JobOptions With(params (string, string)[] kv) => JobOptions.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(kv.ToDictionary(x => x.Item1, x => (string?)x.Item2)).Build());
        Assert.False(With().WorkerEnabled);
        Assert.True(With(("Jobs:Queue:Email", "true")).WorkerEnabled);
        Assert.True(With(("Jobs:Queue:Exports", "true")).WorkerEnabled);
        Assert.True(With(("Jobs:Worker:Enabled", "true")).WorkerEnabled);
        Assert.False(With(("Jobs:Queue:Email", "true"), ("Jobs:Worker:Enabled", "false")).WorkerEnabled);
    }
}
