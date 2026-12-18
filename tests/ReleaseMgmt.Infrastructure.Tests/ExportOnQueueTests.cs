using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Analytics;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-201: export jobs on the durable queue (<c>Jobs:Queue:Exports</c>). The render is the in-process worker's own, so the proof is that the same request ends in the same state through the queue: a Done export with its hash and
/// file, a crash that costs nothing, an export that cannot be rendered still ends Failed with its alert, and an export whose worker keeps dying ends Failed too (not Running for ever). With the key off nothing is queued.
/// </summary>
public sealed class ExportOnQueueTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private sealed class Factory(string path) : IDbContextFactory<ReleaseDbContext>
    {
        public ReleaseDbContext CreateDbContext() => TestDb.Context(path);
    }

    private sealed class Sink : IAlertSink
    {
        public List<(string Source, string Kind, string Key, string Message)> Raised { get; } = [];
        public Task RaiseAsync(string sourceSystem, string kind, string key, string message, CancellationToken ct = default) { Raised.Add((sourceSystem, kind, key, message)); return Task.CompletedTask; }
    }

    private sealed class Env
    {
        public required string Path, Dir;
        public required FakeTimeProvider Time;
        public required ExportService Jobs;
        public required ExportWorker Worker;
        public required Sink Alerts;
        public required JobQueueService Queue;
        public required JobRunner Runner;
        public object? Scalar(string sql, params object?[] p)
        {
            using var c = TriggerSuiteFixture.Open(Path); using var cmd = c.CreateCommand();
            TriggerSuiteFixture.Bind(cmd, sql, p);
            var v = cmd.ExecuteScalar();
            return v is DBNull ? null : v;
        }
        public long Count(string sql, params object?[] p) => Convert.ToInt64(Scalar(sql, p));
        public void Sql(string sql, params object?[] p) { using var c = TriggerSuiteFixture.Open(Path); TriggerSuiteFixture.Run(c, sql, p); }
    }

    private Env NewEnv(bool queue, string workerId = "host-a", string? sharedPath = null, string? sharedDir = null)
    {
        var path = sharedPath ?? fx.FreshPath();
        var dir = sharedDir ?? System.IO.Path.Combine(fx.Dir, "exports-" + Guid.NewGuid().ToString("N")[..8]);
        var time = new FakeTimeProvider(); time.SetUtcNow(DateTimeOffset.Parse("2026-12-04T10:00:00Z"));
        var db = new Factory(path);
        var options = new ExportOptions(dir, "Community", true, 5, TimeSpan.FromSeconds(300), 2, 5000, null, UseJobQueue: queue);
        var jobOptions = JobOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Worker:Enabled"] = "true", ["Jobs:MaxAttempts"] = "2", ["Jobs:LeaseSeconds"] = "60" }).Build());
        var sink = new Sink();
        var alerts = new SyncAlertWriter(db, time, NullLogger<SyncAlertWriter>.Instance);
        var jobs = new ExportService(db, time, options, alerts, sink, NullLogger<ExportService>.Instance);
        var loader = new ExportModelLoader(db, new AuditQueryService(db), new DisplayClock(TimeZoneInfo.FindSystemTimeZoneById("America/Chicago")), options);
        var store = new AttachmentService(db, time, new AttachmentOptions(System.IO.Path.Combine(fx.Dir, "att-" + Guid.NewGuid().ToString("N")[..8]), 1_000_000), sink);
        var snaps = new MetricSnapshotService(db, time, new AnalyticsService(new SqliteAnalyticsConnectionFactory(path)));
        var worker = new ExportWorker(jobs, loader, snaps, store, options, time, NullLogger<ExportWorker>.Instance);
        var handlers = new IJobHandler[] { new ExportRenderHandler(jobs, worker), new ExportMaintenanceHandler(worker, options) };
        var services = new ServiceCollection(); foreach (var h in handlers) services.AddSingleton(h);
        var jq = new JobQueueService(db, time, jobOptions, alerts, services.BuildServiceProvider(), NullLogger<JobQueueService>.Instance);
        var runner = new JobRunner(jq, handlers, handlers.OfType<IJobScheduleSource>(), jobOptions, new JobWorkerIdentity(workerId), time, NullLogger<JobRunner>.Instance);
        return new Env { Path = path, Dir = dir, Time = time, Jobs = jobs, Worker = worker, Alerts = sink, Queue = jq, Runner = runner };
    }

    [SqliteOnlyFact("uses SqliteAnalyticsConnectionFactory (db/analytics.sql is SQLite SQL; on Postgres the analytics answer 501 until it is translated)")]
    public async Task With_the_key_off_nothing_is_queued_and_the_in_process_worker_renders_as_before()
    {
        var e = NewEnv(queue: false);
        var r = await e.Jobs.EnqueueAsync("t1", "ReleaseReport", null, new Actor("rte"));
        Assert.True(r.IsOk);
        Assert.Equal(0, e.Count("SELECT COUNT(*) FROM Jobs"));
        await e.Worker.RunOnceAsync();
        Assert.Equal("Done", e.Scalar("SELECT Status FROM ExportJobs WHERE Id=?", r.Value!.Id));
    }

    [SqliteOnlyFact("uses SqliteAnalyticsConnectionFactory (db/analytics.sql is SQLite SQL; on Postgres the analytics answer 501 until it is translated)")]
    public async Task The_queue_renders_the_export_once_with_its_hash_and_file_and_a_second_pass_does_nothing()
    {
        var e = NewEnv(queue: true);
        var r = await e.Jobs.EnqueueAsync("t1", "ReleaseReport", null, new Actor("rte"));
        var id = r.Value!.Id;
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='export.render' AND IdempotencyKey=?", "export:" + id));   // queued in the same transaction, keyed by the export's id
        Assert.Equal("default", e.Scalar("SELECT TenantId FROM Jobs"));
        Assert.Equal(1, await e.Runner.RunOnceAsync());
        Assert.Equal("Done", e.Scalar("SELECT Status FROM ExportJobs WHERE Id=?", id));
        var sha = (string)e.Scalar("SELECT Sha256 FROM ExportJobs WHERE Id=?", id)!;
        var file = System.IO.Path.Combine(e.Dir, (string)e.Scalar("SELECT StoragePath FROM ExportJobs WHERE Id=?", id)!);
        Assert.True(File.Exists(file));
        Assert.Equal(sha, await ExportFiles.Sha256HexAsync(file, CancellationToken.None));
        Assert.Equal("Done", e.Scalar("SELECT Status FROM Jobs WHERE IdempotencyKey=?", "export:" + id));
        Assert.Equal(0, await e.Runner.RunOnceAsync());
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExportJob' AND EntityId=? AND Action='Complete'", id));
    }

    [SqliteOnlyFact("uses SqliteAnalyticsConnectionFactory (db/analytics.sql is SQLite SQL; on Postgres the analytics answer 501 until it is translated)")]
    public async Task A_host_that_dies_mid_render_costs_nothing_another_host_renders_it_after_the_lease()
    {
        var a = NewEnv(queue: true, "host-a");
        var r = await a.Jobs.EnqueueAsync("t1", "ReleaseReport", null, new Actor("rte"));
        var id = r.Value!.Id;
        // host A claims the queue job and the export row (so the export is Running), then dies before rendering
        var claimed = await a.Queue.ClaimAsync("host-a", [JobOptions.ExportRender]);
        Assert.NotNull(claimed);
        using (WorkspaceScope.Enter(WorkspaceIds.Default)) Assert.NotNull(await a.Jobs.ClaimByIdAsync(id));
        Assert.Equal("Running", a.Scalar("SELECT Status FROM ExportJobs WHERE Id=?", id));

        var b = NewEnv(queue: true, "host-b", a.Path, a.Dir);
        b.Time.SetUtcNow(DateTimeOffset.Parse("2026-12-04T10:00:30Z"));
        Assert.Equal(0, await b.Runner.RunOnceAsync());                                                          // the lease still holds
        b.Time.SetUtcNow(DateTimeOffset.Parse("2026-12-04T10:01:30Z"));
        Assert.Equal(1, await b.Runner.RunOnceAsync());
        Assert.Equal("Done", b.Scalar("SELECT Status FROM ExportJobs WHERE Id=?", id));
        Assert.Equal("Done", b.Scalar("SELECT Status FROM Jobs WHERE IdempotencyKey=?", "export:" + id));
        Assert.Equal(1, b.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExportJob' AND EntityId=? AND Action='Resume'", id));
    }

    [SqliteOnlyFact("uses SqliteAnalyticsConnectionFactory (db/analytics.sql is SQLite SQL; on Postgres the analytics answer 501 until it is translated)")]
    public async Task An_export_that_cannot_be_rendered_still_ends_Failed_with_its_alert_and_the_queue_job_is_done()
    {
        var e = NewEnv(queue: true);
        var r = await e.Jobs.EnqueueAsync("t1", "ReleaseReport", null, new Actor("rte"));
        e.Sql("UPDATE ReleaseTrains SET Id=Id WHERE Id='t1'");
        e.Sql("PRAGMA foreign_keys=OFF"); e.Sql("UPDATE ExportJobs SET ReleaseTrainId=NULL WHERE Id=?", r.Value!.Id);   // the train it was requested for no longer exists
        await e.Runner.RunOnceAsync();
        Assert.Equal("Failed", e.Scalar("SELECT Status FROM ExportJobs WHERE Id=?", r.Value.Id));
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Export' AND Kind='ExportFailed' AND IsResolved=0"));
        Assert.Equal("Done", e.Scalar("SELECT Status FROM Jobs WHERE IdempotencyKey=?", "export:" + r.Value.Id));   // the failure is the export's own record; the queue's work is complete
    }

    [SqliteOnlyFact("uses SqliteAnalyticsConnectionFactory (db/analytics.sql is SQLite SQL; on Postgres the analytics answer 501 until it is translated)")]
    public async Task An_export_whose_worker_keeps_dying_ends_Failed_not_Running_for_ever()
    {
        var e = NewEnv(queue: true);
        var r = await e.Jobs.EnqueueAsync("t1", "ReleaseReport", null, new Actor("rte"));
        var id = r.Value!.Id;
        for (var i = 0; i < 2; i++)
        {
            Assert.NotNull(await e.Queue.ClaimAsync($"dead-{i}", [JobOptions.ExportRender]));
            using (WorkspaceScope.Enter(WorkspaceIds.Default)) await e.Jobs.ClaimByIdAsync(id);
            e.Time.Advance(TimeSpan.FromSeconds(61));
            await e.Queue.ReclaimExpiredAsync();
        }
        Assert.Equal("DeadLetter", e.Scalar("SELECT Status FROM Jobs WHERE IdempotencyKey=?", "export:" + id));
        Assert.Equal("Failed", e.Scalar("SELECT Status FROM ExportJobs WHERE Id=?", id));                       // the owner of the work says so too
        Assert.True(e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Export' AND Kind='ExportFailed' AND IsResolved=0") >= 1);   // the dead letter and the failed export are both visible (rule 8)
    }

    [SqliteOnlyFact("uses SqliteAnalyticsConnectionFactory (db/analytics.sql is SQLite SQL; on Postgres the analytics answer 501 until it is translated)")]
    public async Task The_queue_runs_the_retention_purge_as_an_hourly_schedule_only_in_queue_mode()
    {
        var off = NewEnv(queue: false);
        await off.Runner.EnsureSchedulesAsync();
        Assert.Equal(0, off.Count("SELECT COUNT(*) FROM JobSchedules"));
        var on = NewEnv(queue: true);
        await on.Runner.EnsureSchedulesAsync();
        Assert.Equal(3600, on.Count("SELECT IntervalSeconds FROM JobSchedules WHERE Name='export.maintenance'"));
        Assert.Equal(1, await on.Runner.RunOnceAsync());                                                         // the purge job runs (nothing to purge)
        Assert.Equal("Done", on.Scalar("SELECT Status FROM Jobs WHERE Type='export.maintenance'"));
    }
}
