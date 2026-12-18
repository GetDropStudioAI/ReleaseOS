using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-201 group A: the notification scheduler, the executive digest clock and the scheduled-report clock on the durable queue (<c>Jobs:Queue:Notifications</c>, <c>ExecDigest</c>, <c>ScheduledReports</c>), with the sync poller and watchdog
/// keys on beside them, through the real host with a frozen clock. The queue is driven by hand (<c>Jobs:Worker:Enabled</c> false keeps the hosted loop out of the way); a second host is a second <see cref="JobRunner"/> with its own worker
/// identity over the same database. Key off: nothing is scheduled. Key on: one job per slot however many hosts look, a restarted host repeats nothing, the same reminder is written, and a failing pass raises the same alert as the
/// loop (rule 8), is retried by the queue, and is resolved by whichever host next runs it cleanly.
/// </summary>
public class SchedulersOnQueueTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-16T12:00:00Z");
    private static readonly string[] Keys = ["Jobs:Queue:SyncPoller", "Jobs:Queue:SyncWatchdog", "Jobs:Queue:Notifications", "Jobs:Queue:ExecDigest", "Jobs:Queue:ScheduledReports"];

    private static async Task<(ApiFactory F, FakeTimeProvider Clock, string RteId, string GovId)> Start(bool queue)
    {
        var clock = new FakeTimeProvider(T0);
        var settings = new Dictionary<string, string>
        {
            ["Notifications:Smtp:Enabled"] = "true", ["Notifications:Email:From:Address"] = "releaseos@example.com", ["Notifications:Email:Smtp:Host"] = "smtp.example.com", ["App:PublicBaseUrl"] = "https://releaseos.example.com",
            ["Jobs:Worker:Enabled"] = "false", ["Notifications:ExecDigest:Worker:Enabled"] = "true", ["Notifications:ScheduledReports:Worker:Enabled"] = "true",
            ["Notifications:ExecDigest:PollSeconds"] = "30", ["Notifications:ScheduledReports:PollSeconds"] = "30",
        };
        foreach (var k in Keys) settings[k] = queue ? "true" : "false";
        var f = new ApiFactory(settings: settings) { Clock = clock };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        await As(f, Roles.GovernanceOfficer, "gov@x.com");
        return (f, clock, UserId(f, "rte@x.com"), UserId(f, "gov@x.com"));
    }

    /// <summary>A second host: its own queue service and runner (own worker identity), the same handlers, schedules, database and clock.</summary>
    private static JobRunner Host(ApiFactory f, FakeTimeProvider clock, string id)
    {
        var options = f.Services.GetRequiredService<JobOptions>();
        var queue = new JobQueueService(f.Services.GetRequiredService<IDbContextFactory<ReleaseDbContext>>(), clock, options, f.Services.GetRequiredService<SyncAlertWriter>(), f.Services, NullLogger<JobQueueService>.Instance);
        return new JobRunner(queue, f.Services.GetServices<IJobHandler>(), f.Services.GetServices<IJobScheduleSource>(), options, new JobWorkerIdentity(id), clock, NullLogger<JobRunner>.Instance);
    }

    private static async Task Race(params JobRunner[] hosts) => await Task.WhenAll(hosts.Select(h => Task.Run(() => h.RunOnceAsync())));
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));
    private static long Jobs(ApiFactory f, string type) => Count(f, $"SELECT COUNT(*) FROM Jobs WHERE Type='{type}'");

    [Fact]
    public async Task With_the_keys_off_nothing_is_scheduled_and_nothing_is_queued()
    {
        var (f, _, _, _) = await Start(queue: false);
        using var _ = f;
        await f.Services.GetRequiredService<JobRunner>().EnsureSchedulesAsync();
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM JobSchedules"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM Jobs"));
        Assert.False(f.Services.GetRequiredService<JobOptions>().WorkerEnabled);
    }

    [Fact]
    public async Task Any_one_key_turns_the_worker_on_by_default_and_an_explicit_setting_wins()
    {
        var on = JobOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Queue:ScheduledReports"] = "true" }).Build());
        Assert.True(on.WorkerEnabled);
        var off = JobOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Queue:Notifications"] = "true", ["Jobs:Worker:Enabled"] = "false" }).Build());
        Assert.False(off.WorkerEnabled);
        Assert.False(JobOptions.From(new ConfigurationBuilder().Build()).WorkerEnabled);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task With_the_keys_on_every_service_has_its_schedule_and_two_hosts_and_a_restart_never_repeat_a_slot()
    {
        var (f, clock, _, _) = await Start(queue: true);
        using var _ = f;
        JobRunner a = f.Services.GetRequiredService<JobRunner>(), b = Host(f, clock, "host-b");
        await a.EnsureSchedulesAsync(); await b.EnsureSchedulesAsync();
        Assert.Equal(6, Count(f, "SELECT COUNT(*) FROM JobSchedules"));
        Assert.Equal(3600, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='notifications.scan'"));   // Notifications:ScanSeconds (the factory sets it to 3600)
        Assert.Equal(30, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='digest.exec'"));
        Assert.Equal(30, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='reports.scheduled'"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM JobSchedules WHERE TenantId <> 'default'"));                // host-wide work belongs to the default tenant

        await Race(a, b);                                                                                          // each schedule's first slot is due at once
        Assert.Equal(6, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Status='Done' AND AttemptCount=1"));
        var restarted = Host(f, clock, "host-a-restarted");                                                        // a new process identity, nothing in memory
        await restarted.EnsureSchedulesAsync();
        await Race(a, b, restarted);
        Assert.Equal(6, Count(f, "SELECT COUNT(*) FROM Jobs"));

        for (var slot = 2; slot <= 4; slot++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            await Race(a, b, restarted);
            Assert.Equal(slot, Jobs(f, "digest.exec"));                                                           // one job per slot, not one per host
            Assert.Equal(slot, Jobs(f, "reports.scheduled"));
        }
        Assert.Equal(1, Jobs(f, "notifications.scan"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM Jobs WHERE AttemptCount > 1"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Status NOT IN ('Done')"));
    }

    [Fact]
    public async Task A_queued_scan_writes_the_same_reminder_once_and_a_failing_rule_raises_the_loops_alert()
    {
        var (f, clock, rte, gov) = await Start(queue: true);
        using var _ = f;
        SeedTrain(f, rte, gov);                                                                                    // gate g2 is InProgress, owned by the governance officer
        var runner = f.Services.GetRequiredService<JobRunner>();
        await runner.EnsureSchedulesAsync();
        await runner.RunOnceAsync();
        Assert.Equal(1, Count(f, $"SELECT COUNT(*) FROM Notifications WHERE Kind='GateEntered' AND EntityId='g2' AND UserId='{gov}'"));
        Assert.Equal("Done", Scalar(f, "SELECT Status FROM Jobs WHERE Type='notifications.scan'"));

        clock.Advance(TimeSpan.FromHours(1));                                                                      // the next slot scans again: nothing is repeated
        await runner.RunOnceAsync();
        Assert.Equal(2, Jobs(f, "notifications.scan"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM Notifications WHERE Kind='GateEntered' AND EntityId='g2'"));

        Scalar(f, "ALTER TABLE GoNoGoDecisions RENAME TO GoNoGoDecisionsAway");                                  // one rule's table is gone
        clock.Advance(TimeSpan.FromHours(1));
        await runner.RunOnceAsync();
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='DeliveryFailed' AND IsResolved=0 AND ErrorMessage LIKE '%rule ''conditions'' failed%'"));
        Assert.Equal(3, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='notifications.scan' AND Status='Done'"));   // the loop's behaviour: the rule's alert, the other rules still ran, the scan is done
    }

    [Theory]
    [InlineData("digest.exec", "ExecDigestSettings", "The executive digest stopped a pass%")]
    [InlineData("reports.scheduled", "ScheduledReportSends", "Scheduled reports stopped a pass%")]
    public async Task A_failing_pass_is_alerted_and_retried_and_the_other_host_that_runs_it_cleanly_resolves_the_alert(string type, string table, string message)
    {
        var (f, clock, _, _) = await Start(queue: true);
        using var _ = f;
        JobRunner a = f.Services.GetRequiredService<JobRunner>(), b = Host(f, clock, "host-b");
        await a.EnsureSchedulesAsync();
        Scalar(f, $"ALTER TABLE {table} RENAME TO {table}Away");                                                   // every pass throws
        await a.RunOnceAsync();
        Assert.Equal("Retrying", Scalar(f, $"SELECT Status FROM Jobs WHERE Type='{type}'"));                        // the queue retries it with backoff
        Assert.Equal(1, Count(f, $"SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='DeliveryFailed' AND IsResolved=0 AND ErrorMessage LIKE '{message}'"));   // the alert the loop raises

        Scalar(f, $"ALTER TABLE {table}Away RENAME TO {table}");
        clock.Advance(TimeSpan.FromSeconds(30));                                                                    // past the 10 s backoff
        await b.RunOnceAsync();                                                                                     // ANOTHER host takes the retry: the in-memory "failing" set of the first host is no use
        Assert.Equal("Done", Scalar(f, $"SELECT Status FROM Jobs WHERE Type='{type}' ORDER BY CreatedAt LIMIT 1"));
        Assert.Equal(1, Count(f, $"SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='DeliveryFailed' AND IsResolved=1 AND ErrorMessage LIKE '{message}'"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%stopped a pass%'"));
    }

    [Fact]
    public async Task A_pass_that_keeps_failing_is_a_dead_letter_with_the_queues_alert_and_the_workspace_alert()
    {
        var (f, clock, _, _) = await Start(queue: true);
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        await runner.EnsureSchedulesAsync();
        Scalar(f, "ALTER TABLE ExecDigestSettings RENAME TO ExecDigestSettingsAway");
        for (var i = 0; i < 5; i++) { await runner.RunOnceAsync(); clock.Advance(TimeSpan.FromHours(2)); }       // out of its five attempts
        Assert.Equal("DeadLetter", Scalar(f, "SELECT Status FROM Jobs WHERE Type='digest.exec' ORDER BY CreatedAt LIMIT 1"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0 AND ErrorMessage LIKE '%digest.exec%'"));
    }
}
