using ReleaseMgmt.Domain.Common;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Email;

/// <summary>
/// REOS-217: the clock of scheduled reports. Every <c>Notifications:ScheduledReports:PollSeconds</c> it runs <see cref="ScheduledReportService.RunDueAsync"/> in each workspace: claim each active schedule's send if its time has come, build what is
/// due. A workspace that fails does not stop the others; its failure is logged and raised as a <c>Notifications/DeliveryFailed</c> alert keyed to the workspace (never silent), and resolved by its next clean pass.
/// <b>With email off it does nothing at all</b> (no query, no alert), as with <c>Notifications:ScheduledReports:Worker:Enabled</c> false (tests that drive the service with a frozen clock). Two hosts may both run it: the claim row's unique key decides
/// who builds a send, and a lease lets the other take over a dead host's.
/// </summary>
public sealed class ScheduledReportWorker(ScheduledReportPass pass, EmailOptions email, ScheduledReportOptions options, IConfiguration config, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!email.Enabled || !options.WorkerEnabled) return;
        if (SchedulerQueueKeys.On(config, SchedulerQueueKeys.ScheduledReports)) return;   // REOS-201: the durable queue runs the pass (Jobs:Queue:ScheduledReports); this loop is not started
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await pass.RunAsync(durable: false, stop);   // a failing workspace is already logged and alerted by the pass; the next poll is the retry
                try { await Task.Delay(options.Poll, time, stop); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
