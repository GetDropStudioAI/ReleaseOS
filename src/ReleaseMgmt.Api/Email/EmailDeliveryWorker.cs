using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Email;

/// <summary>
/// REOS-167: the background sender. Every <c>Notifications:Email:PollSeconds</c> (and at once after mail was queued) it sends what is due, queues each workspace's daily digests once the hour has come, and once an hour prunes
/// finished messages past retention. A failed pass is logged and raised as a host-wide <c>Notifications/DeliveryFailed</c> alert keyed "email-worker", then retried: never silent (rule 8); a clean pass resolves it.
/// <b>With <c>Notifications:Smtp:Enabled</c> off it does nothing at all</b> (no query, no alert), as it does with <c>Notifications:Email:Worker:Enabled</c> false (tests that drive the processor with a frozen clock).
/// </summary>
public sealed class EmailDeliveryWorker(EmailPass pass, EmailOptions options, JobOptions jobs, ILogger<EmailDeliveryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!options.Enabled || !options.WorkerEnabled) return;
        if (jobs.QueueEmail) return;   // REOS-201: the durable queue sends mail (Jobs:Queue:Email); this loop is not started
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try { await pass.RunAsync(stop); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogDebug(ex, "The email sender's pass failed; it is retried after the poll interval (already logged and alerted)"); }
                try { await EmailSignal.WaitAsync(options.Poll, stop); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
