using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Observability;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Observability;

/// <summary>
/// REOS-206: runs the alert rules every <c>Observability:EvaluateSeconds</c>. A failed pass is logged and becomes a host-wide <c>SyncAlerts</c> row (CLAUDE.md rule 8); the loop goes on.
/// </summary>
public sealed class ObservabilityWorker(ObservabilityEvaluator evaluator, ObservabilityOptions o, SyncAlertWriter alerts, TimeProvider time, ILogger<ObservabilityWorker> log) : BackgroundService
{
    public const string Key = "observability-evaluator";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!o.Enabled) { log.LogWarning("Observability:Enabled is false: per-tenant alert rules are not evaluated (counters are still collected)"); return; }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(o.EvaluateSeconds), time);
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                try { await evaluator.EvaluateAsync(stop); await ResolveAsync(stop); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "The observability evaluator's pass failed");
                    try { using var _ = WorkspaceScope.HostWide(); await alerts.RaiseAsync(ObservabilityEvaluator.Source, "Stalled", Key, "The per-tenant observability rules could not be evaluated; see the host log", null, stop); }
                    catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The observability evaluator's failure could not be raised as an alert"); }
                }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task ResolveAsync(CancellationToken ct) { using var _ = WorkspaceScope.HostWide(); await alerts.ResolveAsync(ObservabilityEvaluator.Source, "Stalled", Key, ct); }
}
