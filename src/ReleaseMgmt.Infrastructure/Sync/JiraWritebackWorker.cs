using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Sync;

/// <summary>
/// REOS-168: every <c>Connectors:Jira:Writeback:IntervalSeconds</c> (30) queues and sends the Jira write-backs of every workspace (<see cref="JiraWritebackService.RunOnceAsync"/>). It does nothing for a workspace that has not opted in.
/// A pass that throws is logged and raised as a host-wide <c>SyncEngine/Stalled</c> alert keyed "jira-writeback" and tried again: never silent (rule 8); a clean pass resolves it.
/// </summary>
public sealed class JiraWritebackWorker(JiraWritebackService service, IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, TimeProvider time, IConfiguration config, ILogger<JiraWritebackWorker> log) : BackgroundService
{
    public const string StallKey = "jira-writeback";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!JiraWritebackConfig.HostEnabled(config)) { log.LogInformation("Jira write-back is off for the host; the worker is not running"); return; }
        if (JobQueue.DeliveryQueue.On(config, JobQueue.DeliveryQueue.Jira)) return;   // REOS-201: the durable queue runs the pass (Jobs:Queue:Jira)
        var failing = false;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), time, stop);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await WorkspaceLoop.ForEachAsync(dbf, async _ => await service.RunOnceAsync(stop), stop);
                    if (failing) { using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("SyncEngine", "Stalled", StallKey, stop); failing = false; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failing = true;
                    log.LogError(ex, "The Jira write-back pass failed");
                    try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("SyncEngine", "Stalled", StallKey, $"The Jira write-back pass failed: {ex.GetType().Name}", ct: stop); }
                    catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The Jira write-back failure could not be raised as an alert"); }
                }
                await Task.Delay(JiraWritebackConfig.Interval(config), time, stop);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
