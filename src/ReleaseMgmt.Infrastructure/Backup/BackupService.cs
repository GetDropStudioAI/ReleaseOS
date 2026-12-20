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
    private bool _postgresAlerted;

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
            // REOS-198: BackupRunner copies a SQLite file. A Postgres database is backed up by the database service (pg_dump, base backups with WAL archiving, or the managed provider's PITR); say so, loudly, once per start.
            if (!_postgresAlerted)
            {
                _postgresAlerted = true;
                log.LogWarning("Built-in backups are SQLite-only; this host runs on Postgres and takes none. Back the database up with the database service");
                await alerts.RaiseAsync("Backup", "NotSupportedOnPostgres", "backup", "The built-in backup copies a SQLite file and takes none on Postgres: back the database up with pg_dump or the database service's own backups", ct);
            }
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
        await RunOnceAsync(stoppingToken);
        while (await timer.WaitForNextTickAsync(stoppingToken)) await RunOnceAsync(stoppingToken);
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
