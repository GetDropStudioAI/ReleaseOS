using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Email;

/// <summary>
/// REOS-214: the clock of the executive digest. Every <c>Notifications:ExecDigest:PollSeconds</c> it runs <see cref="ExecDigestService.RunDueAsync"/> in each workspace: claim the scheduled digest if its time has come,
/// build what is due. A workspace that fails does not stop the others; its failure is logged and raised as a <c>Notifications/DeliveryFailed</c> alert keyed to the workspace (never silent), and resolved by its next clean pass.
/// <b>With email off it does nothing at all</b> (no query, no alert), as with <c>Notifications:ExecDigest:Worker:Enabled</c> false (tests that drive the service with a frozen clock).
/// Two hosts may both run it: the claim row's unique key decides who builds a digest, and a lease lets the other take over a dead host's.
/// </summary>
public sealed class ExecDigestWorker(ExecDigestPass pass, EmailOptions email, ExecDigestOptions options, IConfiguration config, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!email.Enabled || !options.WorkerEnabled) return;
        if (SchedulerQueueKeys.On(config, SchedulerQueueKeys.ExecDigest)) return;   // REOS-201: the durable queue runs the pass (Jobs:Queue:ExecDigest); this loop is not started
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
