using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Webhooks;

/// <summary>
/// REOS-166: once an hour, prunes the inbound delivery record (handled deliveries older than <c>Webhooks:In:RetentionDays</c>, dead letters older than <c>Webhooks:In:DeadLetterRetentionDays</c>) in every workspace.
/// A failed pass is logged and raised as a host-wide <c>Webhook/RetentionFailed</c> alert keyed "inbound-retention", then retried: never silent (rule 8); a clean pass resolves it. <c>Webhooks:In:Worker:Enabled</c> false stops it.
/// </summary>
public sealed class InboundWebhookWorker(InboundWebhookService service, IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, InboundWebhookOptions options, ILogger<InboundWebhookWorker> log, IConfiguration? config = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!options.WorkerEnabled) return;
        if (config is not null && ReleaseMgmt.Infrastructure.JobQueue.DeliveryQueue.On(config, ReleaseMgmt.Infrastructure.JobQueue.DeliveryQueue.WebhooksIn)) return;   // REOS-201: the durable queue prunes (Jobs:Queue:WebhooksIn)
        var failing = false;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await WorkspaceLoop.ForEachAsync(dbf, async _ => await service.PruneAsync(stop), stop);
                    if (failing) { using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Webhook", "RetentionFailed", "inbound-retention", stop); failing = false; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failing = true;
                    log.LogError(ex, "Pruning the inbound webhook record failed");
                    try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Webhook", "RetentionFailed", "inbound-retention", $"Pruning the inbound webhook record failed: {ex.GetType().Name}: {ex.Message}", ct: stop); }
                    catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The inbound webhook retention failure could not be raised as an alert"); }
                }
                try { await Task.Delay(TimeSpan.FromHours(1), stop); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
