using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Sync;

/// <summary>
/// REOS-201: <c>/healthz</c> reads the poller's and the watchdog's <see cref="ServiceHeartbeat"/>. With a service on the durable queue its in-process loop does not run, and the pass may be run by ANY host, so a heartbeat beaten
/// by the loop would read "stalled" (503) on every host. Instead each host mirrors the queue: it looks at the latest finished try of the service's job type (Done, or failed and waiting for its retry: a pass that failed still
/// proves the schedule is alive, as in the loop) and beats at that time. A finish from before this host started is ignored, so a restart is not a stall (the heartbeat's own start grace applies).
/// </summary>
public static class QueueLiveness
{
    public static async Task MirrorAsync(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, string jobType, ServiceHeartbeat heartbeat, TimeSpan every, ILogger log, CancellationToken stop)
    {
        var startedAt = time.GetUtcNow().UtcDateTime;
        heartbeat.Started();
        var seen = DateTime.MinValue;
        using var timer = new PeriodicTimer(every < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : every, time);
        try
        {
            do
            {
                try
                {
                    var latest = await LatestFinishAsync(dbf, jobType, stop);
                    if (latest is { } t && t > seen && t >= startedAt - heartbeat.StallAfter) { seen = t; heartbeat.BeatAt(t); }   // a finish that is recent enough not to be a stall is true whoever ran it, even if it was just before this host's mirror started (the worker can run the first job first)
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Could not read the {JobType} jobs for the health check", jobType); }   // the heartbeat then ages and /healthz says so
            } while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    public static async Task<DateTime?> LatestFinishAsync(IDbContextFactory<ReleaseDbContext> dbf, string jobType, CancellationToken ct)
    {
        using (TenantScope.HostWide()) using (WorkspaceScope.HostWide())
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            return await db.Set<Jobs>().AsNoTracking().Where(j => j.Type == jobType && (j.Status == "Done" || j.Status == "Retrying" || j.Status == "DeadLetter")).MaxAsync(j => j.LastChangedAt, ct);
        }
    }
}
