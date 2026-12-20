using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Microsoft365;

/// <summary>
/// One pass of the Microsoft 365 write-back over every workspace: the same code whether the in-process loop (<see cref="Microsoft365Worker"/>) or the durable queue (<c>Jobs:Queue:Microsoft365</c>) runs it. A workspace that has not opted in
/// does nothing. A failure in one workspace does not stop the next; the first failure is rethrown afterwards, so the caller (the loop's stall alert, or the queue's retry and dead letter) sees it: never silent (rule 8).
/// </summary>
public sealed class Microsoft365Pass(Microsoft365Service service, IDbContextFactory<ReleaseDbContext> dbf, ILogger<Microsoft365Pass> log)
{
    public async Task RunAsync(CancellationToken ct)
    {
        Exception? first = null;
        foreach (var ws in await WorkspaceLoop.ActiveAsync(dbf, ct))
        {
            ct.ThrowIfCancellationRequested();
            try { using (WorkspaceScope.Enter(ws)) await service.RunOnceAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The Microsoft 365 write-back pass failed for workspace {Workspace}", ws); first ??= ex; }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}

/// <summary>
/// REOS-172: every <c>Connectors:Microsoft365:Writeback:IntervalSeconds</c> (30) queues and sends the Microsoft 365 writes of every workspace. It does nothing for a workspace that has not opted in. A pass that throws is logged and raised as a host-wide
/// <c>SyncEngine/Stalled</c> alert keyed "microsoft365-writeback" and tried again: never silent (rule 8); a clean pass resolves it. With <c>Jobs:Queue:Microsoft365</c> on, the durable queue runs the pass instead and this loop does not start.
/// </summary>
public sealed class Microsoft365Worker(Microsoft365Pass pass, SyncAlertWriter alerts, TimeProvider time, IConfiguration config, ILogger<Microsoft365Worker> log) : BackgroundService
{
    public const string StallKey = "microsoft365-writeback";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!Microsoft365Config.HostEnabled(config)) { log.LogInformation("Microsoft 365 write-back is off for the host; the worker is not running"); return; }
        if (Microsoft365Config.OnQueue(config)) return;   // the durable queue runs the pass (Jobs:Queue:Microsoft365)
        var failing = false;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), time, stop);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await pass.RunAsync(stop);
                    if (failing) { using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("SyncEngine", "Stalled", StallKey, stop); failing = false; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failing = true;
                    log.LogError(ex, "The Microsoft 365 write-back pass failed");
                    try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("SyncEngine", "Stalled", StallKey, $"The Microsoft 365 write-back pass failed: {ex.GetType().Name}", ct: stop); }
                    catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The Microsoft 365 write-back failure could not be raised as an alert"); }
                }
                await Task.Delay(Microsoft365Config.Interval(config), time, stop);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}

/// <summary>
/// REOS-172, on the durable queue (<c>Jobs:Queue:Microsoft365</c>, docs/JOB_QUEUE.md "Adding a service"): a schedule queues one <c>m365.pass</c> job per interval slot for the default tenant (host-wide work, as the email pass is); the type's ceiling of one means two
/// hosts never run a pass at the same time. The pass, the ledger's row states, the backoff and the alerts are the service's own, and the pass is idempotent (a post is marked Sending first; an event is found by its UID), which is what the queue's
/// at-least-once execution needs. Nothing is scheduled while the host switch is off.
/// </summary>
public sealed class Microsoft365PassHandler(Microsoft365Pass pass, IConfiguration config) : IJobHandler, IJobScheduleSource
{
    public string Type => Microsoft365Config.PassJobType;
    public Task RunAsync(JobContext job, CancellationToken ct) => pass.RunAsync(ct);
    public IEnumerable<ScheduleSpec> Schedules() => Microsoft365Config.OnQueue(config) && Microsoft365Config.HostEnabled(config)
        ? [new(TenantIds.Default, Microsoft365Config.PassJobType, Microsoft365Config.PassJobType, TimeSpan.FromSeconds(Math.Max(1, Microsoft365Config.Interval(config).TotalSeconds)))] : [];
}
