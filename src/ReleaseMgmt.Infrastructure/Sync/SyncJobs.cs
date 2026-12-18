using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;

namespace ReleaseMgmt.Infrastructure.Sync;

/// <summary>
/// REOS-201, the sync poller on the durable queue (<c>Jobs:Queue:SyncPoller</c>, default off; docs/JOB_QUEUE.md "Schedulers and pollers"). Two schedules for the default tenant (host-wide work: the pass visits every workspace itself):
/// <c>sync.poll</c> every <c>Sync:PollSeconds</c> (workspaces with no open deployment window) and <c>sync.poll.window</c> every <c>Sync:WindowPollSeconds</c> (workspaces with one), both queueing the <c>sync.poll</c> job type,
/// whose ceiling of one means two hosts never run a cycle at the same time. A cycle only reads the ITSM and stamps links, so running it twice is harmless (at-least-once). Nothing is scheduled while <c>Sync:Enabled</c> is false.
/// </summary>
public sealed class SyncPollJobHandler(SyncPollerService poller, SyncOptions options) : IJobHandler, IJobScheduleSource
{
    public const string WindowKind = "window", RegularKind = "regular";
    public string Type => SchedulerQueueKeys.SyncPollType;
    public async Task RunAsync(JobContext job, CancellationToken ct) => await poller.RunPassAsync(job.String("kind") == WindowKind, ct);
    public IEnumerable<ScheduleSpec> Schedules() => poller.OnQueue && options.Enabled
        ? [new(TenantIds.Default, "sync.poll", Type, options.Poll, new { kind = RegularKind }), new(TenantIds.Default, "sync.poll.window", Type, options.WindowPoll, new { kind = WindowKind })] : [];
}

/// <summary>
/// REOS-201, the sync watchdog on the durable queue (<c>Jobs:Queue:SyncWatchdog</c>, default off): one <c>sync.watchdog</c> job per <c>Sync:WatchdogSeconds</c> slot, default tenant, ceiling one. The check is idempotent (it raises
/// or resolves by fingerprint). Unlike the loop, which can only log when the store itself fails, a failed check is thrown to the queue: retried with backoff and, out of attempts, a dead-letter alert (rule 8).
/// </summary>
public sealed class SyncWatchdogJobHandler(SyncWatchdogService watchdog, SyncOptions options) : IJobHandler, IJobScheduleSource
{
    public string Type => SchedulerQueueKeys.SyncWatchdogType;
    public async Task RunAsync(JobContext job, CancellationToken ct) => await watchdog.CheckOnceAsync(ct);
    public IEnumerable<ScheduleSpec> Schedules() => watchdog.OnQueue && options.Enabled ? [new(TenantIds.Default, Type, Type, options.Watchdog)] : [];
}
