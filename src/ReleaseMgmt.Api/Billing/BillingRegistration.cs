using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Domain.Billing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Billing;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Billing;

public static class BillingRegistration
{
    /// <summary>
    /// REOS-203 (D57): plans, entitlements and billing (docs/PRICING.md). <c>Billing:*</c> (every key has a default that works untouched; <c>Billing:Enabled</c> is off, so a host that never sets it behaves as before: every module allowed,
    /// nothing limited), the provider (only the in-process sandbox exists; <c>Billing:Provider</c> naming any other stops the start: no real provider is called anywhere), the entitlement service the modules ask, the limits the services
    /// ask, the subscription service and the housekeeping worker. Replaces the allow-all entitlements of REOS-174.
    /// </summary>
    public static IServiceCollection AddBilling(this IServiceCollection services, IConfiguration config)
    {
        var options = BillingConfig.From(config);
        if (!string.Equals(options.Provider, "sandbox", StringComparison.Ordinal))
            throw new InvalidOperationException($"Billing:Provider '{options.Provider}' is not built: only 'sandbox' exists in this build (REOS-203). A real adapter implements IBillingProvider and keeps its keys in the secret store.");
        services.AddSingleton(options);
        services.TryAddSingleton<SandboxBillingProvider>();
        services.TryAddSingleton<IBillingProvider>(sp => sp.GetRequiredService<SandboxBillingProvider>());
        services.RemoveAll<IModuleEntitlements>();
        services.AddSingleton<IModuleEntitlements, PlanModuleEntitlements>();
        services.AddSingleton<IPlanLimits, PlanLimits>();
        services.AddSingleton<SubscriptionService>();
        services.AddHostedService<BillingMaintenanceWorker>();
        return services;
    }
}

/// <summary>
/// Housekeeping every <c>Billing:MaintenanceMinutes</c> (default 15, only with <c>Billing:Enabled</c>): applies downgrades whose paid period ended and switches off modules the plan no longer includes (a trial or grace period that ended
/// with time passing). A downgrade that no longer fits is cancelled and reported (<c>Notifications/Mismatch</c> alert); a failed pass is logged, raised as a host-wide alert (<c>Notifications/DeliveryFailed</c>) and retried: never silent (rule 8).
/// </summary>
public sealed class BillingMaintenanceWorker(SubscriptionService service, BillingOptions options, SyncAlertWriter alerts, IConfiguration config, ILogger<BillingMaintenanceWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!options.Enabled) return;
        var interval = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Billing:MaintenanceMinutes", 15), 1, 24 * 60));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Billing:StartDelaySeconds", 20), 0, 600)), stop);
            var failing = false;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var r = await service.RunMaintenanceAsync(stop);
                    foreach (var b in r.Blocked) { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Notifications", "Mismatch", "billing-plan-change", b, ct: stop); }
                    if (failing) { using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Notifications", "DeliveryFailed", "billing-maintenance", stop); failing = false; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failing = true;
                    log.LogError(ex, "Billing maintenance failed");
                    using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Notifications", "DeliveryFailed", "billing-maintenance", $"Billing maintenance (scheduled plan changes, modules a plan no longer includes) failed: {ex.GetType().Name}: {ex.Message}", ct: stop);
                }
                await Task.Delay(interval, stop);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
