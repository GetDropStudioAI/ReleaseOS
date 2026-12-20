using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Backup;

public sealed record BackupOptions(string ConnectionString, string Directory, TimeSpan Interval, ReleaseMgmt.Infrastructure.Persistence.DbProvider Provider = ReleaseMgmt.Infrastructure.Persistence.DbProvider.Sqlite)
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);
}

/// <summary>Backup every 15 min; the first backup of each UTC day is also written as a nightly (kept 30 days; the rest 2 days). Failures raise an alert (D30).</summary>
public sealed class BackupService(BackupOptions options, TimeProvider time, IAlertSink alerts, ILogger<BackupService> log, IConfiguration? config = null)
    : BackgroundService
{
    public DateTime? LastSuccessUtc { get; private set; }
    private DateTime? _lastAttemptUtc;

    /// <summary>One backup, as the loop runs it: a failure is logged and raised as an alert, never thrown.</summary>
    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        try { await BackupOrThrowAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Backup failed");
            await alerts.RaiseAsync("Backup", "BackupFailed", "backup", ex.Message, ct);
        }
    }

    /// <summary>
    /// REOS-201: one backup that THROWS on failure after raising the same alert, so the durable queue (<c>Jobs:Queue:Backup</c>, <see cref="BackupJobHandler"/>) retries it with backoff and dead-letters it. Same work, same files.
    /// </summary>
    public async Task RunOrThrowAsync(CancellationToken ct = default)
    {
        try { await BackupOrThrowAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Backup failed");
            await alerts.RaiseAsync("Backup", "BackupFailed", "backup", ex.Message, ct);
            throw;
        }
    }

    private async Task BackupOrThrowAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (options.Provider == ReleaseMgmt.Infrastructure.Persistence.DbProvider.Postgres)
        {
            // REOS-230: a pg_dump of the database, same names, cadence and retention as the SQLite copy (PgBackupRunner). Point-in-time recovery stays the database service's job; this is the portable dump.
            var tools = new PgBackupRunner.Tools(config?["Backup:Postgres:PgDump"] ?? "pg_dump", config?["Backup:Postgres:PgRestore"] ?? "pg_restore");
            var dump = PgBackupRunner.Backup(options.ConnectionString, options.Directory, now, tools);
            var nightlyDone = System.IO.Directory.EnumerateFiles(options.Directory, $"{BackupRunner.NightlyPrefix}{now:yyyyMMdd}T*{PgBackupRunner.Extension}").Any();
            if (!nightlyDone) PgBackupRunner.Backup(options.ConnectionString, options.Directory, now, tools, nightly: true);
            BackupRunner.Prune(options.Directory, now, PgBackupRunner.Extension);
            LastSuccessUtc = now;
            log.LogInformation("Backup written to {File}", dump);
            return;
        }
        {
            var file = BackupRunner.Backup(options.ConnectionString, options.Directory, now);
            var nightlyToday = System.IO.Directory.Exists(options.Directory) && System.IO.Directory.EnumerateFiles(options.Directory,
                $"{BackupRunner.NightlyPrefix}{now:yyyyMMdd}T*{BackupRunner.Extension}").Any();
            if (!nightlyToday) BackupRunner.Backup(options.ConnectionString, options.Directory, now, nightly: true);
            BackupRunner.Prune(options.Directory, now);
            LastSuccessUtc = now;
            log.LogInformation("Backup written to {File}", file);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (config is not null && DeliveryQueue.On(config, DeliveryQueue.Backup)) return;   // REOS-201: the durable queue takes the backups (Jobs:Queue:Backup)
        using var timer = new PeriodicTimer(options.Interval, time);
        await RunLoopOnceAsync(stoppingToken);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            // A clock that jumps (a suspended host, a test's fake clock moved by days) makes the timer deliver one tick per missed interval, back to back, and every one would write the same
            // second-stamped file again (REOS-229: 724 pg_dump runs in one test on Postgres). Backups are of the database as it is now, so missed ticks coalesce: a tick less than half an interval
            // after the last attempt is skipped (half, not a full interval, so ordinary timer jitter never skips a real tick).
            if (_lastAttemptUtc is { } last && time.GetUtcNow().UtcDateTime - last < options.Interval / 2) continue;
            await RunLoopOnceAsync(stoppingToken);
        }
    }

    private async Task RunLoopOnceAsync(CancellationToken ct)
    {
        _lastAttemptUtc = time.GetUtcNow().UtcDateTime;
        await Task.Run(() => RunOnceAsync(ct), ct);   // the dump runs external processes and waits on them synchronously: keep that off the loop's (thread-pool) caller
    }
}

/// <summary>
/// REOS-201, backups on the durable queue (<c>Jobs:Queue:Backup</c>, default off): one <c>backup.run</c> job per backup interval slot (15 min) for the default tenant; the type's ceiling of one means two hosts never back up at the same time.
/// The payload is empty. A backup is a file named by the clock's second, integrity-checked and deleted if it fails (<see cref="BackupRunner"/>), and the nightly is written only if none exists for the day, so a job run twice
/// leaves no second nightly and at worst one extra rolling file. A failure raises the loop's <c>Backup/BackupFailed</c> alert and is thrown so the queue retries with backoff and, out of attempts, dead-letters (rule 8).
/// Note <see cref="BackupService.LastSuccessUtc"/> (read by /healthz) is per process: on the queue it is only set on the host that ran the backup.
/// </summary>
public sealed class BackupJobHandler(BackupService backup, BackupOptions options, IConfiguration config, SyncAlertWriter alerts) : IJobHandler, IJobScheduleSource
{
    public const string JobType = "backup.run";
    public string Type => JobType;

    /// <summary>The loop's failure alert only reaches the log (<c>IAlertSink</c>); on the queue a failed backup is ALSO a host-wide <c>SyncAlerts</c> row (and its SignalR push) that the next good backup resolves (rule 8).</summary>
    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        try
        {
            await backup.RunOrThrowAsync(ct);
            using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Backup", "BackupFailed", "backup", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Backup", "BackupFailed", "backup", $"The backup failed: {ex.GetType().Name}: {ex.Message}", ct: ct);
            throw;
        }
    }
    public IEnumerable<ScheduleSpec> Schedules() => DeliveryQueue.On(config, DeliveryQueue.Backup) ? [new(TenantIds.Default, JobType, JobType, options.Interval)] : [];
}
