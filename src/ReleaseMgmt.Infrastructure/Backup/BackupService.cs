using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;

namespace ReleaseMgmt.Infrastructure.Backup;

public sealed record BackupOptions(string ConnectionString, string Directory, TimeSpan Interval, ReleaseMgmt.Infrastructure.Persistence.DbProvider Provider = ReleaseMgmt.Infrastructure.Persistence.DbProvider.Sqlite)
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);
}

/// <summary>Backup every 15 min; the first backup of each UTC day is also written as a nightly (kept 30 days; the rest 2 days). Failures raise an alert (D30).</summary>
public sealed class BackupService(BackupOptions options, TimeProvider time, IAlertSink alerts, ILogger<BackupService> log)
    : BackgroundService
{
    public DateTime? LastSuccessUtc { get; private set; }
    private bool _postgresAlerted;

    public async Task RunOnceAsync(CancellationToken ct = default)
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
        try
        {
            var file = BackupRunner.Backup(options.ConnectionString, options.Directory, now);
            var nightlyToday = System.IO.Directory.Exists(options.Directory) && System.IO.Directory.EnumerateFiles(options.Directory,
                $"{BackupRunner.NightlyPrefix}{now:yyyyMMdd}T*{BackupRunner.Extension}").Any();
            if (!nightlyToday) BackupRunner.Backup(options.ConnectionString, options.Directory, now, nightly: true);
            BackupRunner.Prune(options.Directory, now);
            LastSuccessUtc = now;
            log.LogInformation("Backup written to {File}", file);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Backup failed");
            await alerts.RaiseAsync("Backup", "BackupFailed", "backup", ex.Message, ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Interval, time);
        await RunOnceAsync(stoppingToken);
        while (await timer.WaitForNextTickAsync(stoppingToken)) await RunOnceAsync(stoppingToken);
    }
}
