using Microsoft.Extensions.Configuration;

namespace ReleaseMgmt.Infrastructure.JobQueue;

/// <summary>
/// REOS-201 group A (schedulers and pollers): the <c>Jobs:Queue:*</c> keys and job types of the sync poller, the sync watchdog, the notification scheduler, the executive digest and the scheduled reports. Each key is
/// <b>false by default</b>: the in-process loop keeps running unchanged until its key is turned on, and with the key on the loop returns at once and a queued job does the pass (docs/JOB_QUEUE.md, "Schedulers and pollers").
/// Read through the indexer on purpose: several of these services are built in tests with a bare <see cref="IConfiguration"/> that does not support sections.
/// </summary>
public static class SchedulerQueueKeys
{
    public const string SyncPoller = "Jobs:Queue:SyncPoller", SyncWatchdog = "Jobs:Queue:SyncWatchdog", Notifications = "Jobs:Queue:Notifications",
        ExecDigest = "Jobs:Queue:ExecDigest", ScheduledReports = "Jobs:Queue:ScheduledReports";

    public const string SyncPollType = "sync.poll", SyncWatchdogType = "sync.watchdog", NotificationScanType = "notifications.scan", ExecDigestType = "digest.exec", ScheduledReportsType = "reports.scheduled";

    public static readonly IReadOnlyList<string> All = [SyncPoller, SyncWatchdog, Notifications, ExecDigest, ScheduledReports];

    public static bool On(IConfiguration? config, string key) => config is not null && bool.TryParse(config[key], out var v) && v;

    public static bool AnyOn(IConfiguration config) => All.Any(k => On(config, k));
}
