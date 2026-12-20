using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Webhooks;

/// <summary>
/// REOS-201, webhooks on the durable queue (docs/JOB_QUEUE.md, "Delivery and write-back workers"). Three job types, all default-tenant host-wide work with a ceiling of one across hosts, payload empty (the delivery rows are the work,
/// the signing secrets stay in the per-tenant store): <c>webhook.out.send</c> (every <c>Webhooks:Out:PollSeconds</c>, key <c>Jobs:Queue:WebhooksOut</c>), <c>webhook.out.prune</c> (hourly, same key) and <c>webhook.in.prune</c>
/// (hourly, key <c>Jobs:Queue:WebhooksIn</c>). The inbound RECEIVER stays a request handler: it answers the sender with the outcome of applying the event, so only its retention loop moves.
/// A pass that throws raises the loop's own host-wide alert (<c>Webhook/DeliveryFailed</c> "worker", <c>Webhook/RetentionFailed</c> "inbound-retention"), is rethrown for the queue's backoff and dead letter, and a clean pass resolves the alert.
/// </summary>
public static class WebhookJobs
{
    public const string SendType = "webhook.out.send", OutPruneType = "webhook.out.prune", InPruneType = "webhook.in.prune";
}

/// <summary>Sends what is due. A delivery is recorded after the call, so a host that dies in between sends it once more; the delivery id is stable and a receiver drops a repeat (the processor's documented at-least-once). A claimed-twice job finds the row already Delivered and sends nothing.</summary>
public sealed class WebhookSendJobHandler(WebhookDeliveryProcessor processor, WebhookOutOptions options, SyncAlertWriter alerts, IConfiguration config, ILogger<WebhookSendJobHandler> log, InstallationFanOut? fanOut = null) : IJobHandler, IJobScheduleSource
{
    public string Type => WebhookJobs.SendType;
    public IEnumerable<ScheduleSpec> Schedules() => DeliveryQueue.On(config, DeliveryQueue.WebhooksOut) && options.WorkerEnabled ? [new(TenantIds.Default, Type, Type, options.Poll)] : [];

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        if (fanOut is not null)   // REOS-228: one job per subscription receiver host; the fan-out job itself only queues them (no subscription: the host-wide pass)
        {
            await fanOut.RunAsync(job, new InstallationPass(Type, "webhook sender", "Webhook", "DeliveryFailed", "worker", fanOut.ByWebhookHostAsync, async (u, c) =>
            {
                var host = u.Installation;
                while (await processor.ProcessDueAsync(host, c) >= options.Batch) { }   // a full batch: more may be due
            }, ex => $"The webhook sender stopped a pass: {ex.GetType().Name}: {ex.Message}"), ct);
            return;
        }
        try
        {
            while (await processor.ProcessDueAsync(ct) >= options.Batch) { }   // a full batch: more may be due
            using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Webhook", "DeliveryFailed", "worker", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "The webhook sender failed");
            try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Webhook", "DeliveryFailed", "worker", $"The webhook sender stopped a pass: {ex.GetType().Name}: {ex.Message}", ct: ct); }
            catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The webhook sender's failure could not be raised as an alert"); }
            throw;
        }
    }
}

/// <summary>Prunes finished outbound deliveries past <c>Webhooks:Out:RetentionDays</c>, hourly. Idempotent (it only touches what is past the cut-off).</summary>
public sealed class WebhookOutPruneJobHandler(WebhookSubscriptionService subscriptions, WebhookOutOptions options, IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, IConfiguration config, ILogger<WebhookOutPruneJobHandler> log) : IJobHandler, IJobScheduleSource
{
    public string Type => WebhookJobs.OutPruneType;
    public IEnumerable<ScheduleSpec> Schedules() => DeliveryQueue.On(config, DeliveryQueue.WebhooksOut) && options.WorkerEnabled ? [new(TenantIds.Default, Type, Type, TimeSpan.FromHours(1))] : [];

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        try
        {
            await WorkspaceLoop.ForEachAsync(dbf, async _ => await subscriptions.PruneAsync(ct), ct);
            using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Webhook", "RetentionFailed", "outbound-retention", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Pruning the outbound webhook record failed");
            try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Webhook", "RetentionFailed", "outbound-retention", $"Pruning the outbound webhook record failed: {ex.GetType().Name}: {ex.Message}", ct: ct); }
            catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The outbound webhook retention failure could not be raised as an alert"); }
            throw;
        }
    }
}

/// <summary>Prunes the inbound delivery record (handled deliveries past <c>Webhooks:In:RetentionDays</c>, dead letters past <c>Webhooks:In:DeadLetterRetentionDays</c>), hourly, as the loop does.</summary>
public sealed class InboundPruneJobHandler(InboundWebhookService service, InboundWebhookOptions options, IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, IConfiguration config, ILogger<InboundPruneJobHandler> log) : IJobHandler, IJobScheduleSource
{
    public string Type => WebhookJobs.InPruneType;
    public IEnumerable<ScheduleSpec> Schedules() => DeliveryQueue.On(config, DeliveryQueue.WebhooksIn) && options.WorkerEnabled ? [new(TenantIds.Default, Type, Type, TimeSpan.FromHours(1))] : [];

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        try
        {
            await WorkspaceLoop.ForEachAsync(dbf, async _ => await service.PruneAsync(ct), ct);
            using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Webhook", "RetentionFailed", "inbound-retention", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Pruning the inbound webhook record failed");
            try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Webhook", "RetentionFailed", "inbound-retention", $"Pruning the inbound webhook record failed: {ex.GetType().Name}: {ex.Message}", ct: ct); }
            catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The inbound webhook retention failure could not be raised as an alert"); }
            throw;
        }
    }
}
