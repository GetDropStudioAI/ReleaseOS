using Microsoft.Extensions.Configuration;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-201: several queue workers RACING over one SQLite file, on real threads (the single-host tests in <see cref="JobQueueTests"/> take turns). Each "host" is its own <see cref="JobQueueService"/> and
/// <see cref="JobRunner"/> with its own worker identity and its own connections, as a second process would have; the clock is frozen so a lease, a backoff and a schedule slot are exact. What is proved: no job
/// runs twice, the per-type and per-tenant ceilings hold across hosts while they race, retries and dead letters end in the right state exactly once, a crashed host's jobs are recovered once however many hosts
/// look, and a schedule slot is queued once however many hosts fire it. Two OS processes are NOT used (Q-201 in docs/reviews/REOS-201.md).
/// </summary>
public sealed class JobQueueMultiWorkerTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private const string Start = "2026-12-04T10:00:00Z";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);

    private sealed class Factory(string path) : IDbContextFactory<ReleaseDbContext>
    {
        public ReleaseDbContext CreateDbContext() => TestDb.Context(path);
    }

    /// <summary>One handler shared by every host: it records each run and how many ran at once, so the tests can see across hosts.</summary>
    private sealed class SharedHandler(Func<JobContext, Task>? body = null) : IJobHandler
    {
        public string Type => "t.work";
        public ConcurrentDictionary<string, int> Runs { get; } = new();
        public ConcurrentDictionary<string, int> DeadLetters { get; } = new();
        public ConcurrentDictionary<string, int> InFlightByTenant { get; } = new();
        public int MaxInFlight, MaxTenantInFlight;
        // REOS-224: a Postgres claim (advisory lock, several queries over the wire) takes longer than 3 ms, so a 3 ms handler is gone before the next worker claims and nothing ever overlaps: the test would prove nothing about racing.
        private static readonly int HandlerMillis = TestDb.IsPostgres ? 60 : 3;
        private int _inFlight;

        public async Task RunAsync(JobContext job, CancellationToken ct)
        {
            Runs.AddOrUpdate(job.Id, 1, (_, n) => n + 1);
            var now = Interlocked.Increment(ref _inFlight);
            var tenant = InFlightByTenant.AddOrUpdate(job.TenantId, 1, (_, n) => n + 1);
            int Raise(ref int max, int v) { int seen; while ((seen = Volatile.Read(ref max)) < v && Interlocked.CompareExchange(ref max, v, seen) != seen) { } return v; }
            Raise(ref MaxInFlight, now); Raise(ref MaxTenantInFlight, tenant);
            try { await Task.Delay(HandlerMillis, ct); if (body is not null) await body(job); }
            finally { Interlocked.Decrement(ref _inFlight); InFlightByTenant.AddOrUpdate(job.TenantId, 0, (_, n) => n - 1); }
        }

        public Task OnDeadLetterAsync(JobContext job, string reason, CancellationToken ct) { DeadLetters.AddOrUpdate(job.Id, 1, (_, n) => n + 1); return Task.CompletedTask; }
    }

    private sealed class FixedSchedules(params ScheduleSpec[] specs) : IJobScheduleSource { public IEnumerable<ScheduleSpec> Schedules() => specs; }

    private sealed class Host(string id, JobQueueService queue, JobRunner runner)
    {
        public string Id => id;
        public JobQueueService Queue => queue;
        public JobRunner Runner => runner;
    }

    private sealed class Env(string path, FakeTimeProvider time, IDbContextFactory<ReleaseDbContext> db, JobOptions options, SharedHandler handler)
    {
        public FakeTimeProvider Time => time;
        public SharedHandler Handler => handler;
        public List<Host> Hosts { get; } = [];

        public Host AddHost(string id, ScheduleSpec[]? schedules = null)
        {
            var services = new ServiceCollection(); services.AddSingleton<IJobHandler>(handler);
            var alerts = new SyncAlertWriter(db, time, NullLogger<SyncAlertWriter>.Instance);
            var queue = new JobQueueService(db, time, options, alerts, services.BuildServiceProvider(), NullLogger<JobQueueService>.Instance);
            var runner = new JobRunner(queue, [handler], schedules is null ? [] : [new FixedSchedules(schedules)], options, new JobWorkerIdentity(id), time, NullLogger<JobRunner>.Instance);
            var h = new Host(id, queue, runner); Hosts.Add(h); return h;
        }

        public object? Scalar(string sql, params object?[] p)
        {
            using var c = TriggerSuiteFixture.Open(path); using var cmd = c.CreateCommand();
            TriggerSuiteFixture.Bind(cmd, sql, p);
            var v = cmd.ExecuteScalar();
            return v is DBNull ? null : v;
        }
        public long Count(string sql, params object?[] p) => Convert.ToInt64(Scalar(sql, p));
        public void Sql(string sql, params object?[] p) { using var c = TriggerSuiteFixture.Open(path); TriggerSuiteFixture.Run(c, sql, p); }
        public string Status(string id) => (string)Scalar("SELECT Status FROM Jobs WHERE Id=?", id)!;

        /// <summary>Every host drains what is eligible AT THE SAME TIME (each on its own thread) and the call ends when all of them have found nothing more to claim.</summary>
        public async Task DrainConcurrentlyAsync(IEnumerable<Host>? hosts = null)
        {
            using var cts = new CancellationTokenSource(Deadline);
            await Task.WhenAll((hosts ?? Hosts).Select(h => Task.Run(async () =>
            {
                await h.Runner.MaintainAsync(cts.Token);
                // a ceiling can make a claim return nothing while work remains (another host holds the slot): keep asking until the queue is quiet for this instant
                for (var idle = 0; idle < 3; idle++) { if (await h.Runner.RunNextAsync(cts.Token)) idle = -1; else await Task.Delay(5, cts.Token); }
            }, cts.Token)));
        }
    }

    private Env NewEnv(Action<Dictionary<string, string?>>? config = null, SharedHandler? handler = null, int hosts = 0)
    {
        var path = fx.FreshPath();
        var time = new FakeTimeProvider(); time.SetUtcNow(DateTimeOffset.Parse(Start));
        var values = new Dictionary<string, string?> { ["Jobs:Worker:Enabled"] = "true", ["Jobs:LeaseSeconds"] = "60", ["Jobs:BackoffSeconds"] = "10", ["Jobs:MaxAttempts"] = "3", ["Jobs:Concurrency:t.work"] = "64", ["Jobs:PerTenantMax"] = "64" };
        config?.Invoke(values);
        var options = JobOptions.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var e = new Env(path, time, new Factory(path), options, handler ?? new SharedHandler());
        e.Sql("INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?),('globex','Globex','globex',?)", Start, Start);
        for (var i = 0; i < hosts; i++) e.AddHost($"host-{i}");
        return e;
    }

    private static async Task<List<string>> EnqueueAsync(Env e, int count, string tenant = "acme", string prefix = "j")
    {
        var ids = new List<string>();
        for (var i = 0; i < count; i++) ids.Add((await e.Hosts[0].Queue.EnqueueAsync(tenant, "t.work", new { i }, key: $"{prefix}{i}")).Job.Id);
        return ids;
    }

    [Fact]
    public async Task Six_workers_racing_over_one_database_run_every_job_exactly_once()
    {
        var e = NewEnv(hosts: 6);
        var acme = await EnqueueAsync(e, 90, "acme"); var globex = await EnqueueAsync(e, 60, "globex");
        var all = acme.Concat(globex).ToList();

        await e.DrainConcurrentlyAsync();

        Assert.Equal(all.Count, e.Handler.Runs.Count);                                                       // every job ran...
        Assert.All(e.Handler.Runs, r => Assert.Equal(1, r.Value));                                           // ...once: no two workers took the same row
        Assert.Equal(all.Count, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Done'"));
        Assert.Equal(0, e.Count("SELECT COUNT(*) FROM Jobs WHERE AttemptCount<>1 OR LeaseOwner IS NOT NULL"));
        Assert.Equal(0, e.Count("SELECT COUNT(*) FROM SyncAlerts"));                                         // nothing failed, nothing was raised
        Assert.True(e.Handler.MaxInFlight > 1, "the workers should have overlapped, or this proves nothing about racing");
    }

    [Fact]
    public async Task The_type_and_tenant_ceilings_hold_while_the_workers_race()
    {
        var e = NewEnv(c => { c["Jobs:Concurrency:t.work"] = "4"; c["Jobs:PerTenantMax"] = "2"; }, hosts: 6);
        await EnqueueAsync(e, 40, "acme"); await EnqueueAsync(e, 40, "globex");

        await e.DrainConcurrentlyAsync();

        Assert.Equal(80, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Done'"));
        Assert.True(e.Handler.MaxInFlight <= 4, $"at most 4 of the type at once across all hosts, saw {e.Handler.MaxInFlight}");
        Assert.True(e.Handler.MaxTenantInFlight <= 2, $"at most 2 of one tenant at once across all hosts, saw {e.Handler.MaxTenantInFlight}");
        Assert.True(e.Handler.MaxInFlight >= 2, "the ceiling should have been approached");
    }

    [Fact]
    public async Task Retries_and_dead_letters_across_several_workers_end_in_the_right_state_once_each()
    {
        static int N(JobContext j) => j.Payload.GetProperty("i").GetInt32();
        var attempts = new ConcurrentDictionary<string, int>();
        var handler = new SharedHandler(job =>
        {
            var n = N(job); var attempt = attempts.AddOrUpdate(job.Id, 1, (_, a) => a + 1);
            if (n % 10 == 0) throw new InvalidOperationException("always fails");                           // every tenth job never succeeds
            if (n % 3 == 0 && attempt == 1) throw new InvalidOperationException("fails once");              // every third fails once, then succeeds
            return Task.CompletedTask;
        });
        var e = NewEnv(handler: handler, hosts: 5);
        var ids = await EnqueueAsync(e, 60, "acme");

        await e.DrainConcurrentlyAsync();                                                                   // try 1
        e.Time.Advance(TimeSpan.FromSeconds(10)); await e.DrainConcurrentlyAsync();                          // try 2 after the 10 s backoff
        e.Time.Advance(TimeSpan.FromSeconds(20)); await e.DrainConcurrentlyAsync();                          // try 3 after the 20 s backoff
        e.Time.Advance(TimeSpan.FromHours(1)); await e.DrainConcurrentlyAsync();                             // nothing is left to run

        var always = ids.Where((_, i) => i % 10 == 0).ToList();
        var once = ids.Where((_, i) => i % 3 == 0 && i % 10 != 0).ToList();
        var clean = ids.Except(always).Except(once).ToList();
        Assert.All(clean, id => { Assert.Equal("Done", e.Status(id)); Assert.Equal(1, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", id)); });
        Assert.All(once, id => { Assert.Equal("Done", e.Status(id)); Assert.Equal(2, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", id)); });
        Assert.All(always, id =>
        {
            Assert.Equal("DeadLetter", e.Status(id));
            Assert.Equal(3, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", id));                       // MaxAttempts, no more
            Assert.Equal(1, e.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND EntityId=? AND Action='DeadLetter'", id));
            Assert.Equal(1, handler.DeadLetters[id]);                                                        // the owner of the work was told once
        });
        Assert.Equal(always.Count, handler.DeadLetters.Count);
        Assert.Equal(always.Count, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0"));   // one alert per dead letter
        Assert.All(ids, id => Assert.Equal((int)e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", id), handler.Runs[id]));   // no hidden extra runs
    }

    [Fact]
    public async Task A_crashed_workers_jobs_are_recovered_and_completed_once_by_the_others_even_when_they_all_look_at_once()
    {
        var e = NewEnv(hosts: 5);
        var ids = await EnqueueAsync(e, 30, "acme");
        // host-crash takes three jobs under its lease and is never heard from again
        var crashed = new List<string>();
        for (var i = 0; i < 3; i++) crashed.Add((await e.Hosts[0].Queue.ClaimAsync("host-crash", ["t.work"]))!.Id);

        await e.DrainConcurrentlyAsync(e.Hosts.Skip(1));
        Assert.Equal(27, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Done'"));
        Assert.All(crashed, id => Assert.Equal("Running", e.Status(id)));                                    // the lease still holds: the others leave them alone
        e.Time.Advance(TimeSpan.FromSeconds(59)); await e.DrainConcurrentlyAsync(e.Hosts.Skip(1));
        Assert.All(crashed, id => Assert.Equal("Running", e.Status(id)));

        e.Time.Advance(TimeSpan.FromSeconds(2));                                                             // the lease ended: all four live hosts reclaim at the same moment
        await e.DrainConcurrentlyAsync(e.Hosts.Skip(1));

        Assert.Equal(30, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Done'"));
        Assert.All(crashed, id =>
        {
            Assert.Equal(2, e.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", id));                        // the dead worker's try counted
            Assert.Equal(1, e.Handler.Runs[id]);                                                             // it never reached the handler; the survivors ran it once
            Assert.Equal(1, e.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND EntityId=? AND Action='LeaseExpired'", id));   // one reclaim, however many hosts looked
        });
        Assert.All(ids, id => Assert.Equal(1, e.Handler.Runs[id]));
        Assert.False(await e.Hosts[0].Queue.CompleteAsync(crashed[0], "host-crash"));                        // the dead worker waking up late writes nothing
    }

    [Fact]
    public async Task A_schedule_slot_fired_by_every_host_at_once_queues_one_job()
    {
        var e = NewEnv();
        var schedule = new ScheduleSpec("acme", "tick", "t.work", TimeSpan.FromMinutes(1));
        for (var i = 0; i < 6; i++) e.AddHost($"host-{i}", [schedule]);
        foreach (var h in e.Hosts) await h.Runner.EnsureSchedulesAsync();                                    // every host registers it at start: one row
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM JobSchedules"));

        for (var slot = 0; slot < 3; slot++)
        {
            e.Time.Advance(TimeSpan.FromMinutes(1));
            await Task.WhenAll(e.Hosts.Select(h => Task.Run(() => h.Queue.FireDueSchedulesAsync())));
            Assert.Equal(slot + 1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='t.work'"));               // one job per slot, not one per host
            await e.DrainConcurrentlyAsync();                                                                // (a slot whose predecessor is still queued is skipped, so each slot's job runs before the next)
        }
        Assert.Equal(3, e.Count("SELECT COUNT(*) FROM Jobs WHERE Status='Done'"));
        Assert.All(e.Handler.Runs, r => Assert.Equal(1, r.Value));
    }
}
