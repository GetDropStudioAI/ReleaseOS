using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Sync;
using static ReleaseMgmt.Infrastructure.Tests.SyncTestKit;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-201 group A: the sync poller and the sync watchdog on the durable queue (<c>Jobs:Queue:SyncPoller</c>, <c>Jobs:Queue:SyncWatchdog</c>). Two hosts are two <see cref="JobRunner"/>s with their own worker identity over one database and
/// one frozen clock, racing on real threads. Proved: a slot's cycle runs ONCE however many hosts look, a restarted host repeats nothing, the window pass and the regular pass split the workspaces so none is polled twice, a failed
/// watchdog check is the same alert as the loop's, and <c>/healthz</c>'s heartbeat follows the queue rather than the loop that is not running.
/// </summary>
public sealed class SyncOnQueueTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private static Env Queued(TriggerSuiteFixture fx, string now = "2026-10-30T01:00:00Z") =>
        NewEnv(fx, now, new() { ["Jobs:Queue:SyncPoller"] = "true", ["Jobs:Queue:SyncWatchdog"] = "true", ["Sync:StartDelaySeconds"] = "0" });

    private static JobRunner Host(Env e, string id)
    {
        var options = JobOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Worker:Enabled"] = "true", ["Jobs:LeaseSeconds"] = "60", ["Jobs:BackoffSeconds"] = "10" }).Build());
        var queue = new JobQueueService(e.Db, e.Time, options, e.Alerts, new ServiceCollection().BuildServiceProvider(), NullLogger<JobQueueService>.Instance);
        var poll = new SyncPollJobHandler(e.Poller, e.Options);
        var dog = new SyncWatchdogJobHandler(new SyncWatchdogService(e.Db, e.Time, e.Alerts, e.Sink, e.Options, NullLogger<SyncWatchdogService>.Instance, e.Config), e.Options);
        return new JobRunner(queue, [poll, dog], [poll, dog], options, new JobWorkerIdentity(id), e.Time, NullLogger<JobRunner>.Instance);
    }

    private static async Task Race(params JobRunner[] hosts) => await Task.WhenAll(hosts.Select(h => Task.Run(() => h.RunOnceAsync())));

    [Fact]
    public async Task With_the_keys_off_nothing_is_scheduled()
    {
        var e = NewEnv(fx);
        var poll = new SyncPollJobHandler(e.Poller, e.Options);
        Assert.Empty(poll.Schedules());
        Assert.Empty(new SyncWatchdogJobHandler(e.NewWatchdog(), e.Options).Schedules());
        Assert.False(e.Poller.OnQueue);
    }

    [Fact]
    public async Task Two_hosts_never_run_the_same_slot_twice_and_a_restart_repeats_nothing()
    {
        var e = Queued(fx);
        e.AddSnLink(); e.SnAnswers();                                   // no window: the regular pass polls the one link
        JobRunner a = Host(e, "host-a"), b = Host(e, "host-b");
        await a.EnsureSchedulesAsync(); await b.EnsureSchedulesAsync();
        Assert.Equal(3, e.Count("SELECT COUNT(*) FROM JobSchedules"));                                                    // sync.poll, sync.poll.window, sync.watchdog: one row each however many hosts
        Assert.Equal(300, e.Count("SELECT IntervalSeconds FROM JobSchedules WHERE Name='sync.poll'"));
        Assert.Equal(60, e.Count("SELECT IntervalSeconds FROM JobSchedules WHERE Name='sync.poll.window'"));
        Assert.Equal("default", (string)e.Query("SELECT TenantId FROM JobSchedules WHERE Name='sync.watchdog'")[0][0]!);   // host-wide work: the default tenant

        await Race(a, b);                                                // the first slot of each schedule is due at once
        Assert.Equal(2, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='sync.poll' AND Status='Done' AND AttemptCount=1"));
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='sync.watchdog' AND Status='Done' AND AttemptCount=1"));
        Assert.Equal(1, e.Http.Count);                                   // the regular pass read the link once, not once per host

        var restarted = Host(e, "host-a-restarted");                     // the same host after a restart: a new process identity, nothing in memory
        await restarted.EnsureSchedulesAsync();
        await Race(a, b, restarted);
        Assert.Equal(3, e.Count("SELECT COUNT(*) FROM Jobs"));           // the slot is in the database: nothing repeats
        Assert.Equal(1, e.Http.Count);

        e.Time.Advance(TimeSpan.FromSeconds(60));                        // next slot of the 60 s schedules only
        await Race(a, b, restarted);
        Assert.Equal(2, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='sync.watchdog'"));
        Assert.Equal(3, e.Count("SELECT COUNT(*) FROM Jobs WHERE Type='sync.poll'"));
        Assert.Equal(1, e.Http.Count);                                   // the window schedule polled nobody: no window is open

        e.Time.Advance(TimeSpan.FromSeconds(240));                       // five minutes in: the regular schedule's second slot
        await Race(a, b, restarted);
        Assert.Equal(2, e.Http.Count);
        Assert.Equal(0, e.Count("SELECT COUNT(*) FROM Jobs WHERE AttemptCount > 1"));
    }

    [Fact]
    public async Task The_window_pass_and_the_regular_pass_split_the_workspaces()
    {
        var e = Queued(fx, "2026-10-30T02:30:00Z");
        e.AddSnLink(); e.SnAnswers();
        await e.Poller.RunPassAsync(windowPass: true);                   // no window is open: nothing for the window pass
        Assert.Equal(0, e.Http.Count);
        await e.Poller.RunPassAsync(windowPass: false);
        Assert.Equal(1, e.Http.Count);

        e.Sql("INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('w','t1','2026-10-30T02:00:00Z','2026-10-30T09:00:00Z')");
        await e.Poller.RunPassAsync(windowPass: false);                  // a window is open: this workspace is the window pass's
        Assert.Equal(1, e.Http.Count);
        await e.Poller.RunPassAsync(windowPass: true);
        Assert.Equal(2, e.Http.Count);
    }

    [Fact]
    public async Task A_stalled_poller_is_raised_by_the_queued_watchdog_as_the_loop_does_and_resolved_when_a_cycle_completes()
    {
        var e = NewEnv(fx, "2026-10-30T01:00:00Z", new() { ["Jobs:Queue:SyncWatchdog"] = "true" });   // only the watchdog is on the queue: no queued poll cycle completes and stamps the connector
        var host = Host(e, "host-a");
        await host.EnsureSchedulesAsync();
        e.Time.Advance(TimeSpan.FromMinutes(20));                        // no cycle has completed for more than three poll intervals
        await host.RunOnceAsync();
        Assert.Equal(1, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND ErrorMessage LIKE 'No ServiceNow sync cycle%' AND IsResolved=0"));
        Assert.Single(e.Realtime.Alerts);                              // and its SignalR push

        e.Sql("UPDATE ConnectorState SET LastCycleCompletedAt=? WHERE SourceSystem='ServiceNow'", "2026-10-30T01:20:00Z");
        e.Time.Advance(TimeSpan.FromSeconds(60));
        await host.RunOnceAsync();
        Assert.Equal(0, e.Count("SELECT COUNT(*) FROM SyncAlerts WHERE Kind='Stalled' AND ErrorMessage LIKE 'No ServiceNow sync cycle%' AND IsResolved=0"));
    }

    [Fact]
    public async Task The_heartbeat_follows_the_queue_not_the_loop_and_a_finish_from_before_the_start_is_not_a_beat()
    {
        var e = Queued(fx);
        var host = Host(e, "host-a");
        await host.EnsureSchedulesAsync();
        await host.RunOnceAsync();                                       // a poll finished at 01:00:00
        e.Time.Advance(TimeSpan.FromHours(1));                           // this host "starts" an hour later

        var late = new ServiceHeartbeat(e.Time, true, TimeSpan.FromMinutes(15), TimeSpan.Zero);
        using var stop = new CancellationTokenSource();
        var mirror = Task.Run(() => QueueLiveness.MirrorAsync(e.Db, e.Time, "sync.poll", late, TimeSpan.FromSeconds(10), NullLogger.Instance, stop.Token));
        await Until(() => e.Time.Timers > 0);
        e.Time.Advance(TimeSpan.FromSeconds(10)); await Task.Delay(300);
        Assert.Null(late.Read().LastCycleUtc);                           // the old finish is ignored: only the start grace applies

        await host.RunOnceAsync();                                       // the schedule's next slot runs now
        e.Time.Advance(TimeSpan.FromSeconds(10));
        await Until(() => late.Read().LastCycleUtc is not null);
        Assert.Equal(ServiceHeartbeat.Running, late.Read().State);

        e.Time.Advance(TimeSpan.FromMinutes(16));                        // nothing finishes for more than three intervals: stalled, as the loop would report
        Assert.Equal(ServiceHeartbeat.Stalled, late.Read().State);
        stop.Cancel(); await mirror;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(50);
        Assert.True(done(), "the condition was not reached in 5 s");
    }
}
