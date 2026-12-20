using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Sync;

/// <summary>
/// REOS-201: ONE pass of a write-back (every workspace in turn), shared by the in-process loop and the durable queue. A workspace that fails does not stop the next; the first failure is raised as the same host-wide
/// <c>SyncEngine/Stalled</c> alert the loop raises (keyed as before), a clean pass resolves it, and the failure is rethrown so the queue retries with backoff and, out of attempts, dead-letters (rule 8). A single item that the
/// provider refuses is the service's own ledger row (Failed, with its reason): that is not a pass failure and never reaches here.
/// </summary>
public sealed class WritebackPass(IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, ILogger<WritebackPass> log)
{
    public async Task RunAsync(string what, string stallKey, Func<CancellationToken, Task> perWorkspace, CancellationToken ct)
    {
        Exception? first = null;
        foreach (var ws in await WorkspaceLoop.ActiveAsync(dbf, ct))
        {
            ct.ThrowIfCancellationRequested();
            try { using (WorkspaceScope.Enter(ws)) await perWorkspace(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The {What} pass failed for workspace {Workspace}", what, ws); first ??= ex; }
        }
        using (WorkspaceScope.HostWide())
        {
            if (first is null) { await alerts.ResolveAsync("SyncEngine", "Stalled", stallKey, ct); return; }
            try { await alerts.RaiseAsync("SyncEngine", "Stalled", stallKey, $"The {what} pass failed: {first.GetType().Name}", ct: ct); }
            catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The {What} failure could not be raised as an alert", what); }
        }
        DeliveryQueue.Rethrow(first);
    }
}

/// <summary>
/// REOS-201, Jira write-back on the durable queue (<c>Jobs:Queue:Jira</c>, default off): a schedule queues one <c>jira.writeback</c> job per <c>Connectors:Jira:Writeback:IntervalSeconds</c> slot for the default tenant (host-wide work,
/// the pass visits every workspace itself; with REOS-228 that job is the FAN-OUT: it queues one job per connector host, payload <c>{"installation":"<host>"}</c>, and runs the workspaces with no connector itself, see <see cref="InstallationFanOut"/>); the type's ceiling of one means two hosts never run the pass at once. The payload is empty: the credentials stay in the per-tenant store and the ledger rows are the work. Idempotent
/// execution is the service's own (a ledger row is marked Sending before the call), which the queue's at-least-once needs. Nothing is scheduled while <c>Connectors:Jira:Writeback:Enabled</c> is false.
/// </summary>
public sealed class JiraWritebackJobHandler(JiraWritebackService service, WritebackPass pass, IConfiguration config, InstallationFanOut? fanOut = null) : IJobHandler, IJobScheduleSource
{
    public const string JobType = "jira.writeback";
    public string Type => JobType;
    public Task RunAsync(JobContext job, CancellationToken ct) => fanOut is null
        ? pass.RunAsync("Jira write-back", JiraWritebackWorker.StallKey, service.RunOnceAsync, ct)   // no fan-out registered (a bare test kit): the host-wide pass
        : fanOut.RunAsync(job, new InstallationPass(JobType, "Jira write-back", "SyncEngine", "Stalled", JiraWritebackWorker.StallKey, c => fanOut.ByConnectorAsync("Jira", c),
            async (u, c) => { using (WorkspaceScope.Enter(u.Unit)) await service.RunOnceAsync(c); }), ct);
    public IEnumerable<ScheduleSpec> Schedules() => DeliveryQueue.On(config, DeliveryQueue.Jira) && JiraWritebackConfig.HostEnabled(config)
        ? [new(TenantIds.Default, JobType, JobType, JiraWritebackConfig.Interval(config))] : [];
}

/// <summary>REOS-201, ServiceNow write-back on the durable queue (<c>Jobs:Queue:ServiceNow</c>, default off). As <see cref="JiraWritebackJobHandler"/>: one <c>servicenow.writeback</c> job per <c>Connectors:ServiceNow:Writeback:IntervalSeconds</c> slot.</summary>
public sealed class ServiceNowWritebackJobHandler(ServiceNowWritebackService service, WritebackPass pass, IConfiguration config, InstallationFanOut? fanOut = null) : IJobHandler, IJobScheduleSource
{
    public const string JobType = "servicenow.writeback";
    public string Type => JobType;
    public Task RunAsync(JobContext job, CancellationToken ct) => fanOut is null
        ? pass.RunAsync("ServiceNow write-back", ServiceNowWritebackWorker.StallKey, service.RunOnceAsync, ct)   // no fan-out registered (a bare test kit): the host-wide pass
        : fanOut.RunAsync(job, new InstallationPass(JobType, "ServiceNow write-back", "SyncEngine", "Stalled", ServiceNowWritebackWorker.StallKey, c => fanOut.ByConnectorAsync("ServiceNow", c),
            async (u, c) => { using (WorkspaceScope.Enter(u.Unit)) await service.RunOnceAsync(c); }), ct);
    public IEnumerable<ScheduleSpec> Schedules() => DeliveryQueue.On(config, DeliveryQueue.ServiceNow) && ServiceNowWritebackConfig.HostEnabled(config)
        ? [new(TenantIds.Default, JobType, JobType, ServiceNowWritebackConfig.Interval(config))] : [];
}
