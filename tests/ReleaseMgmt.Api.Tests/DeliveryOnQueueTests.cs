using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Api.Control;
using ReleaseMgmt.Api.Webhooks;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Backup;
using ReleaseMgmt.Infrastructure.GitHub.Protection;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-201 group B: the delivery workers (outbound webhooks and their retention, inbound retention, the deployment-protection pass, backups, the audit-chain sealer) on the durable queue, through the real host with a frozen clock.
/// The queue is driven by hand (<c>Jobs:Worker:Enabled</c> false keeps the hosted loop out of the way) and a second <see cref="JobRunner"/> with another worker id is a second host over the same database.
/// Key off: nothing is scheduled. Key on: the same work happens once per slot, a job claimed twice never sends twice, a failing pass raises the loop's own alert and is retried, and no job carries a secret.
/// (The Jira and ServiceNow write-backs have their own file in the Infrastructure tests, beside their recorded fakes.)
/// </summary>
public class DeliveryOnQueueTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-16T12:00:00Z");
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));

    private static async Task<(ApiFactory F, FakeTimeProvider Clock)> Start(Dictionary<string, string> settings, Action<IServiceCollection>? configure = null)
    {
        var clock = new FakeTimeProvider(T0);
        settings["Jobs:Worker:Enabled"] = "false";
        var f = new ApiFactory(settings: settings) { Clock = clock, ConfigureServices = configure };
        await As(f, Roles.RTE, "rte@x.com");
        return (f, clock);
    }

    private static JobRunner Host(ApiFactory f, string id) => new(f.Services.GetRequiredService<JobQueueService>(), f.Services.GetServices<IJobHandler>(), f.Services.GetServices<IJobScheduleSource>(),
        f.Services.GetRequiredService<JobOptions>(), new JobWorkerIdentity(id), f.Services.GetRequiredService<TimeProvider>(), NullLogger<JobRunner>.Instance);

    private static async Task RaceAsync(params JobRunner[] hosts) => await Task.WhenAll(hosts.Select(h => Task.Run(() => h.RunOnceAsync())));

    private const string GroupTypes = "'webhook.out.send','webhook.out.prune','webhook.in.prune','jira.writeback','servicenow.writeback','github.protection','backup.run','audit.seal','audit.verify'";

    // ---- keys off: nothing changes ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_every_key_off_the_handlers_exist_but_nothing_is_scheduled_or_queued_and_the_worker_is_not_on_by_default()
    {
        var (f, _) = await Start(new() { ["Webhooks:Out:Worker:Enabled"] = "true", ["Webhooks:In:Worker:Enabled"] = "true", ["Audit:Seal:Enabled"] = "true" });
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        foreach (var t in new[] { "webhook.out.send", "webhook.out.prune", "webhook.in.prune", "jira.writeback", "servicenow.writeback", "github.protection", "backup.run", "audit.seal", "audit.verify" })
            Assert.Contains(t, runner.Types);
        await runner.EnsureSchedulesAsync();
        Assert.Equal(0, Count(f, $"SELECT COUNT(*) FROM JobSchedules WHERE Type IN ({GroupTypes})"));
        Assert.Equal(0, await runner.RunOnceAsync());
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM Jobs"));
        Assert.False(JobOptions.From(new ConfigurationBuilder().Build()).WorkerEnabled);                                      // no key: the worker is off
        foreach (var key in DeliveryQueue.Keys)
            Assert.True(JobOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = "true" }).Build()).WorkerEnabled, key);   // any one key turns it on
    }

    // ---- outbound webhooks ----------------------------------------------------------------------------------------------------------

    private static async Task<string> SubscribeAndTest(ApiFactory f)
    {
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var r = await rte.PostAsJsonAsync("/api/v1/webhooks", new { name = "Dashboard", url = "https://hooks.example.com/releaseos/tok3n-8f2d41c9", eventTypes = new[] { "*" } });
        Assert.Equal(System.Net.HttpStatusCode.Created, r.StatusCode);
        var id = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("subscription").GetProperty("id").GetString()!;
        Assert.Equal(System.Net.HttpStatusCode.OK, (await rte.PostAsync($"/api/v1/webhooks/{id}:test", null)).StatusCode);
        return id;
    }

    [Fact]
    public async Task Outbound_deliveries_are_sent_by_a_queued_job_once_per_slot_even_with_two_hosts_racing_and_the_loop_does_not_send()
    {
        var (f, clock) = await Start(new() { ["Jobs:Queue:WebhooksOut"] = "true", ["Webhooks:Out:Worker:Enabled"] = "true" });
        using var _ = f;
        await SubscribeAndTest(f);
        var a = f.Services.GetRequiredService<JobRunner>(); var b = Host(f, "host-b");
        await a.EnsureSchedulesAsync(); await b.EnsureSchedulesAsync();
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM JobSchedules WHERE Name='webhook.out.send'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM JobSchedules WHERE Name='webhook.out.prune'"));
        Assert.Equal("default", Scalar(f, "SELECT TenantId FROM JobSchedules WHERE Name='webhook.out.send'"));
        await Task.Delay(300);                                                                                                 // the loop's hosted worker started with the host: it must have sent nothing
        Assert.Empty(f.WebhookSender.Sent);

        clock.Advance(TimeSpan.FromSeconds(2));
        await RaceAsync(a, b);
        Assert.Single(f.WebhookSender.Sent);                                                                                   // one delivery, sent once
        Assert.Equal("Delivered", Scalar(f, "SELECT Status FROM WebhookDeliveries"));
        Assert.Equal(2, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='webhook.out.send' AND Status='Done'"));                // REOS-228: the slot's fan-out job and the one job of the receiver host
        await RaceAsync(a, b);                                                                                                 // the same slot again: nothing more
        Assert.Equal(2, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='webhook.out.send'"));
        Assert.Single(f.WebhookSender.Sent);
        Assert.Equal("{}", Scalar(f, "SELECT Payload FROM Jobs WHERE Type='webhook.out.send' AND IdempotencyKey LIKE 'webhook.out.send@%'").Replace("null", "{}"));   // the fan-out names no installation
        Assert.Equal("{\"installation\":\"hooks.example.com\"}", Scalar(f, "SELECT Payload FROM Jobs WHERE Type='webhook.out.send' AND IdempotencyKey LIKE 'inst:%'"));   // ids only, no secret, no url, no body
    }

    [Fact]
    public async Task Outbound_sending_is_one_job_per_receiver_host_and_each_host_gets_only_its_own_deliveries()
    {
        var (f, clock) = await Start(new() { ["Jobs:Queue:WebhooksOut"] = "true", ["Webhooks:Out:Worker:Enabled"] = "true" });
        using var _ = f;
        var rte = await As(f, Roles.RTE, "rte@x.com");
        foreach (var (name, url) in new[] { ("One", "https://hooks.example.com/a/tok3n-1111aaaa"), ("Two", "https://Other.example.org/b/tok3n-2222bbbb"), ("Three", "https://hooks.example.com/c/tok3n-3333cccc") })
        {
            var r = await rte.PostAsJsonAsync("/api/v1/webhooks", new { name, url, eventTypes = new[] { "*" } });
            var id = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("subscription").GetProperty("id").GetString()!;
            Assert.Equal(System.Net.HttpStatusCode.OK, (await rte.PostAsync($"/api/v1/webhooks/{id}:test", null)).StatusCode);
        }
        var runner = f.Services.GetRequiredService<JobRunner>();
        await runner.EnsureSchedulesAsync();
        clock.Advance(TimeSpan.FromSeconds(2));
        await runner.RunOnceAsync();
        Assert.Equal(2, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='webhook.out.send' AND IdempotencyKey LIKE 'inst:%'"));   // two receiver hosts, three subscriptions
        Assert.Equal(2, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='webhook.out.send' AND Payload IN ('{\"installation\":\"hooks.example.com\"}','{\"installation\":\"other.example.org\"}')"));
        Assert.Equal(3, f.WebhookSender.Sent.Count);
        Assert.Equal(3, Count(f, "SELECT COUNT(*) FROM WebhookDeliveries WHERE Status='Delivered'"));
    }

    [Fact]
    public async Task A_send_job_claimed_a_second_time_after_its_host_died_does_not_send_the_delivery_again()
    {
        var (f, clock) = await Start(new() { ["Jobs:Queue:WebhooksOut"] = "true", ["Webhooks:Out:Worker:Enabled"] = "true" });
        using var _ = f;
        await SubscribeAndTest(f);
        var b = Host(f, "host-b");
        await b.EnsureSchedulesAsync();
        clock.Advance(TimeSpan.FromSeconds(2));
        await b.MaintainAsync();
        Assert.True(await b.RunNextAsync());                                                                                   // REOS-228: the fan-out job queues the receiver host's job ...
        var queue = f.Services.GetRequiredService<JobQueueService>();
        var dead = (await queue.ClaimAsync("host-dead", ["webhook.out.send"]))!;                                                // ... which the host that dies takes
        var handler = f.Services.GetServices<IJobHandler>().Single(h => h.Type == "webhook.out.send");
        await handler.RunAsync(dead.Context(), CancellationToken.None);                                                        // the side effect happened ...
        Assert.Single(f.WebhookSender.Sent);                                                                                    // ... and the host died before it could mark the job done

        clock.Advance(TimeSpan.FromMinutes(5));                                                                                // lease and backoff pass
        await b.RunOnceAsync();                                                                                                // another host takes the job back and runs it
        Assert.Equal("Done", Scalar(f, $"SELECT Status FROM Jobs WHERE Id='{dead.Id}'"));
        Assert.Equal(2, Count(f, $"SELECT AttemptCount FROM Jobs WHERE Id='{dead.Id}'"));
        Assert.Single(f.WebhookSender.Sent);                                                                                   // the delivery was already Delivered: not sent again
        Assert.False(await queue.CompleteAsync(dead.Id, "host-dead"));                                                          // and the dead host's late completion writes nothing
    }

    [Fact]
    public async Task A_failing_outbound_pass_raises_the_loops_alert_is_retried_and_a_clean_pass_resolves_it()
    {
        var (f, clock) = await Start(new() { ["Jobs:Queue:WebhooksOut"] = "true", ["Webhooks:Out:Worker:Enabled"] = "true" });
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        await runner.EnsureSchedulesAsync();
        Scalar(f, "ALTER TABLE WebhookDeliveries RENAME TO WebhookDeliveriesAway");
        clock.Advance(TimeSpan.FromSeconds(2));
        await runner.RunOnceAsync();
        Assert.Equal("Retrying", Scalar(f, "SELECT Status FROM Jobs WHERE Type='webhook.out.send'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='DeliveryFailed' AND IsResolved=0"));
        Scalar(f, "ALTER TABLE WebhookDeliveriesAway RENAME TO WebhookDeliveries");
        clock.Advance(TimeSpan.FromMinutes(1));
        await runner.RunOnceAsync();
        Assert.Equal("Done", Scalar(f, "SELECT Status FROM Jobs WHERE Type='webhook.out.send' ORDER BY CreatedAt LIMIT 1"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='DeliveryFailed' AND IsResolved=0"));
    }

    [Fact]
    public async Task A_pass_that_keeps_failing_ends_as_a_dead_letter_with_the_queues_alert_and_the_loops_alert()
    {
        var (f, clock) = await Start(new() { ["Jobs:Queue:WebhooksIn"] = "true", ["Webhooks:In:Worker:Enabled"] = "true", ["Jobs:MaxAttempts"] = "2" });
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        await runner.EnsureSchedulesAsync();
        Assert.Equal(3600, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='webhook.in.prune'"));
        Scalar(f, "ALTER TABLE InboundWebhookDeliveries RENAME TO InboundWebhookDeliveriesAway");
        clock.Advance(TimeSpan.FromSeconds(2)); await runner.RunOnceAsync();
        Assert.Equal("Retrying", Scalar(f, "SELECT Status FROM Jobs WHERE Type='webhook.in.prune'"));
        clock.Advance(TimeSpan.FromMinutes(1)); await runner.RunOnceAsync();
        Assert.Equal("DeadLetter", Scalar(f, "SELECT Status FROM Jobs WHERE Type='webhook.in.prune' ORDER BY CreatedAt LIMIT 1"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='RetentionFailed' AND IsResolved=0"));   // the loop's alert
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0"));                                            // the queue's dead letter
        Scalar(f, "ALTER TABLE InboundWebhookDeliveriesAway RENAME TO InboundWebhookDeliveries");
    }

    // ---- the deployment-protection pass -----------------------------------------------------------------------------------------------

    private sealed class ThrowingGate : IModuleGate
    {
        public bool Broken = true;
        public Task<bool> IsEnabledAsync(string workspaceId, string moduleKey, CancellationToken ct = default) => Broken ? throw new InvalidOperationException("module gate unavailable") : Task.FromResult(false);
    }

    [Fact]
    public async Task The_protection_pass_runs_as_a_job_and_a_failure_raises_the_loops_alert_and_is_retried()
    {
        var gate = new ThrowingGate();
        var (f, clock) = await Start(new() { ["Jobs:Queue:GitHub"] = "true" }, s => { s.RemoveAll<IModuleGate>(); s.AddSingleton<IModuleGate>(gate); });
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        await runner.EnsureSchedulesAsync();
        Assert.Equal(30, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='github.protection'"));
        clock.Advance(TimeSpan.FromSeconds(2)); await runner.RunOnceAsync();
        Assert.Equal("Retrying", Scalar(f, "SELECT Status FROM Jobs WHERE Type='github.protection'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0"));
        gate.Broken = false;
        clock.Advance(TimeSpan.FromMinutes(1)); await runner.RunOnceAsync();
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND IsResolved=0"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='github.protection' AND Status='Done' AND Payload IN ('{}','null')"));
    }

    // ---- backups ----------------------------------------------------------------------------------------------------------------------

    private static string[] BackupFiles(ApiFactory f) => Directory.Exists(f.Services.GetRequiredService<BackupOptions>().Directory)
        ? Directory.GetFiles(f.Services.GetRequiredService<BackupOptions>().Directory, "*" + BackupRunner.Extension) : [];

    [SqliteOnlyFact("by design: the built-in backup copies the SQLite database file; on Postgres it takes none and says so (BackupService, REOS-224), the database service backs the database up")]
    public async Task A_backup_job_takes_one_backup_and_one_nightly_per_slot_whichever_of_two_hosts_claims_it_and_the_loop_takes_none()
    {
        var (f, clock) = await Start(new() { ["Jobs:Queue:Backup"] = "true" });
        using var _ = f;
        await Task.Delay(300);                                                                                                 // the hosted BackupService started with the host and, with the key on, took no backup
        Assert.Empty(BackupFiles(f));
        var a = f.Services.GetRequiredService<JobRunner>(); var b = Host(f, "host-b");
        await a.EnsureSchedulesAsync();
        Assert.Equal(900, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='backup.run'"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await RaceAsync(a, b);
        Assert.Equal(2, BackupFiles(f).Length);                                                                                // the rolling one and the first nightly of the day
        Assert.Single(BackupFiles(f), x => Path.GetFileName(x).StartsWith(BackupRunner.NightlyPrefix));
        await RaceAsync(a, b);
        Assert.Equal(2, BackupFiles(f).Length);                                                                                // the same slot: no second backup
        clock.Advance(TimeSpan.FromMinutes(15));
        await RaceAsync(a, b);
        Assert.Equal(3, BackupFiles(f).Length);                                                                                // the next slot: a rolling backup, no second nightly
        Assert.Equal(2, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='backup.run' AND Status='Done'"));
    }

    [Fact]
    public async Task A_backup_that_fails_raises_the_backup_alert_is_retried_and_ends_as_a_dead_letter()
    {
        var (f, clock) = await Start(new() { ["Jobs:Queue:Backup"] = "true", ["Jobs:MaxAttempts"] = "2" });
        using var _ = f;
        var dir = Path.Combine(Path.GetTempPath(), "reos-bk-" + Guid.NewGuid().ToString("N"));
        var broken = new BackupService(new BackupOptions("Data Source=" + Path.Combine(dir, "missing", "none.db") + ";Mode=ReadOnly;Pooling=False", dir, TimeSpan.FromMinutes(15)), clock, f.Services.GetRequiredService<IAlertSink>(), NullLogger<BackupService>.Instance);
        var handler = new BackupJobHandler(broken, new BackupOptions("x", dir, TimeSpan.FromMinutes(15)), f.Services.GetRequiredService<IConfiguration>(), f.Services.GetRequiredService<SyncAlertWriter>());
        var host = new JobRunner(f.Services.GetRequiredService<JobQueueService>(), [handler], [handler], f.Services.GetRequiredService<JobOptions>(), new JobWorkerIdentity("host-x"), clock, NullLogger<JobRunner>.Instance);
        try
        {
            await host.EnsureSchedulesAsync();
            clock.Advance(TimeSpan.FromSeconds(1)); await host.RunOnceAsync();
            Assert.Equal("Retrying", Scalar(f, "SELECT Status FROM Jobs WHERE Type='backup.run'"));
            Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Backup' AND Kind='BackupFailed' AND IsResolved=0"));
            clock.Advance(TimeSpan.FromMinutes(1)); await host.RunOnceAsync();
            Assert.Equal("DeadLetter", Scalar(f, "SELECT Status FROM Jobs WHERE Type='backup.run' ORDER BY CreatedAt LIMIT 1"));
            Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0"));   // the queue's dead letter
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ---- the audit-chain sealer: one writer ---------------------------------------------------------------------------------------------

    private sealed class Probe(IJobHandler inner) : IJobHandler
    {
        public static int InFlight, MaxInFlight, Runs;
        public string Type => inner.Type;
        public async Task RunAsync(JobContext job, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref InFlight);
            int seen; while ((seen = Volatile.Read(ref MaxInFlight)) < now && Interlocked.CompareExchange(ref MaxInFlight, now, seen) != seen) { }
            Interlocked.Increment(ref Runs);
            try { await Task.Delay(40, ct); await inner.RunAsync(job, ct); }
            finally { Interlocked.Decrement(ref InFlight); }
        }
    }

    /// <summary>A second (or third) host: its own chain service and its own handlers, as a separate process would have, sharing nothing in memory with the other hosts.</summary>
    private static JobRunner SealerHost(ApiFactory f, string id)
    {
        var dbf = f.Services.GetRequiredService<IDbContextFactory<ReleaseDbContext>>(); var time = f.Services.GetRequiredService<TimeProvider>();
        var cfg = f.Services.GetRequiredService<IConfiguration>(); var alerts = f.Services.GetRequiredService<SyncAlertWriter>(); var jobs = f.Services.GetRequiredService<JobOptions>();
        var chain = new AuditChainService(dbf, time, cfg, alerts);
        var seal = new AuditSealJobHandler(chain, alerts, jobs, cfg, NullLogger<AuditSealJobHandler>.Instance);
        var verify = new AuditVerifyJobHandler(chain, alerts, cfg, NullLogger<AuditVerifyJobHandler>.Instance);
        return new JobRunner(f.Services.GetRequiredService<JobQueueService>(), [new Probe(seal), verify], [seal, verify], jobs, new JobWorkerIdentity(id), time, NullLogger<JobRunner>.Instance);
    }

    [Fact]
    public async Task Three_hosts_racing_never_run_two_sealers_at_once_every_row_is_sealed_once_and_the_chain_verifies()
    {
        var (f, clock) = await Start(new() { ["Jobs:Queue:AuditSeal"] = "true", ["Audit:Seal:Enabled"] = "true" });
        using var _ = f;
        Probe.InFlight = Probe.MaxInFlight = Probe.Runs = 0;
        var rte = await As(f, Roles.RTE, "rte@x.com");
        for (var i = 0; i < 6; i++) Assert.True((await rte.PostAsJsonAsync("/api/v1/services", new { serviceKey = $"svc-{i}", name = $"Service {i}" })).IsSuccessStatusCode);
        Assert.True(Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE Hash IS NULL") > 0);                                      // the loop is off: nothing is sealed yet
        var hosts = new[] { SealerHost(f, "host-1"), SealerHost(f, "host-2"), SealerHost(f, "host-3") };
        foreach (var h in hosts) await h.EnsureSchedulesAsync();
        Assert.Equal(5, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='audit.seal'"));
        Assert.Equal(3600, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='audit.verify'"));
        for (var slot = 0; slot < 5; slot++)
        {
            clock.Advance(TimeSpan.FromSeconds(6));
            await RaceAsync(hosts);
            if (slot == 1) for (var i = 0; i < 3; i++) Assert.True((await rte.PostAsJsonAsync("/api/v1/services", new { serviceKey = $"late-{i}", name = $"Late {i}" })).IsSuccessStatusCode);   // rows written while sealing goes on
        }
        Assert.Equal(1, Probe.MaxInFlight);                                                                                    // never two sealers at once, across the three hosts
        Assert.Equal(5, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='audit.seal' AND Status='Done'"));                      // one job per slot, however many hosts looked
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE Hash IS NULL"));
        var verified = await new AuditChainService(f.Services.GetRequiredService<IDbContextFactory<ReleaseDbContext>>(), clock, f.Services.GetRequiredService<IConfiguration>(), f.Services.GetRequiredService<SyncAlertWriter>()).VerifyAllAsync();
        Assert.NotEmpty(verified);
        Assert.All(verified, v => Assert.Equal("Verified", v.Status));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='audit.verify' AND Status='Done'"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Audit' AND IsResolved=0"));
    }

    [Fact]
    public void The_sealer_refuses_to_start_when_its_ceiling_would_allow_two_writers()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Queue:AuditSeal"] = "true", ["Jobs:Concurrency:audit.seal"] = "2" }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => new AuditSealJobHandler(null!, null!, JobOptions.From(cfg), cfg, NullLogger<AuditSealJobHandler>.Instance));
        Assert.Contains("Jobs:Concurrency:audit.seal", ex.Message);
        var off = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Concurrency:audit.seal"] = "2" }).Build();
        _ = new AuditSealJobHandler(null!, null!, JobOptions.From(off), off, NullLogger<AuditSealJobHandler>.Instance);          // the key is off: the in-process sealer is the only owner, nothing to refuse
    }

    [Fact]
    public async Task The_in_process_sealer_does_not_run_with_the_key_on()
    {
        var (f, _) = await Start(new() { ["Jobs:Queue:AuditSeal"] = "true", ["Audit:Seal:Enabled"] = "true", ["Audit:Seal:IntervalSeconds"] = "1", ["Audit:Seal:StartDelaySeconds"] = "0" });
        using var _ = f;
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Assert.True((await rte.PostAsJsonAsync("/api/v1/services", new { serviceKey = "payments-api", name = "Payments API" })).IsSuccessStatusCode);
        await Task.Delay(2500);                                                                                                // two intervals of the loop that would have sealed it
        Assert.True(Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE Hash IS NULL") > 0);
    }
}
