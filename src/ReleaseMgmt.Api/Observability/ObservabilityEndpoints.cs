using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.Endpoints;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Observability;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Api.Observability;

/// <summary>
/// REOS-206. Per-tenant observability, behind the Observability module (off: 404). Admin only. A tenant reads only its own numbers: the tenant is the signed-in person's, never a
/// parameter. The operator view (every tenant: noisy neighbours, the host SLO report) is for an administrator of the <c>default</c> tenant, the host's own (Q-206d); anyone else gets 404.
/// The public status page (<c>GET /status.json</c>, the SPA's <c>/status</c>) is anonymous and shows component states and host-wide percentages only: no tenant id, no name, no count of one tenant.
/// </summary>
public static class ObservabilityEndpoints
{
    public static void MapObservability(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/observability").RequireModule(ModuleKeys.Observability).RequireAuthorization(Policies.Admin);

        // GET /observability/tenant -> { tenant, targets, slo{...}, quota[], findings[], alerts[], isOperator }
        g.MapGet("/tenant", async (ClaimsPrincipal u, TenantMetrics m, ObservabilityOptions o, ObservabilityEvaluator ev, IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, CancellationToken ct) =>
        {
            var tenant = TenantOf(u);
            var slo = Slo.ForTenant(m, o, tenant);
            await using var db = await dbf.CreateDbContextAsync(ct);
            var alerts = await db.Set<SyncAlerts>().AsNoTracking().Where(a => a.SourceSystem == ObservabilityEvaluator.Source)
                .OrderByDescending(a => a.LastOccurredAt).Take(50)
                .Select(a => new { a.Id, a.Kind, message = a.ErrorMessage, a.OccurrenceCount, firstAt = a.FirstOccurredAt, lastAt = a.LastOccurredAt, resolved = a.IsResolved }).ToListAsync(ct);
            return Results.Ok(new
            {
                tenant, generatedAt = time.GetUtcNow().UtcDateTime, isOperator = IsOperator(u),
                targets = new { availability = o.AvailabilityTarget, latency = o.LatencyTarget, latencyThresholdMs = o.LatencyThresholdMs, windowMinutes = o.WindowMinutes, burnRate = o.BurnRate },
                slo = new { slo.Requests, slo.P95Ms, slo.WindowMinutes, availability = slo.Availability, latency = slo.Latency },
                quota = slo.Quota,
                findings = ev.Findings().Where(f => f.Tenant == tenant).Select(f => new { f.Rule, message = f.Message.Split('|')[0] }),
                alerts,
            });
        });

        // GET /observability/slo-report[?scope=all][&format=json] -> Markdown (text/markdown) of the tenant's own SLOs, or of every tenant for the operator
        g.MapGet("/slo-report", (ClaimsPrincipal u, string? scope, string? format, TenantMetrics m, ObservabilityOptions o, TimeProvider time) =>
        {
            var all = string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);
            if (all && !IsOperator(u)) return Results.NotFound();
            var tenants = all ? m.Tenants() : [TenantOf(u)];
            if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
                return Results.Ok(tenants.Select(t => Slo.ForTenant(m, o, t)));
            return Results.Text(Slo.Report(m, o, time.GetUtcNow().UtcDateTime, tenants), "text/markdown; charset=utf-8");
        });

        // GET /observability/operator -> every tenant's SLO and the findings, noisy neighbours first. Operator only.
        g.MapGet("/operator", (ClaimsPrincipal u, TenantMetrics m, ObservabilityOptions o, ObservabilityEvaluator ev) =>
        {
            if (!IsOperator(u)) return Results.NotFound();
            var findings = ev.Findings();
            return Results.Ok(new
            {
                tenants = m.Tenants().Select(t => Slo.ForTenant(m, o, t)).OrderByDescending(s => s.Requests),
                findings = findings.OrderBy(f => f.Rule == "NoisyNeighbour" ? 0 : 1).Select(f => new { f.Tenant, f.Rule, message = f.Message.Split('|')[0] }),
            });
        });
    }

    private static string TenantOf(ClaimsPrincipal u) => TenantMetrics.Normalise(u.FindFirstValue(WorkspaceResolution.TenantClaim));
    private static bool IsOperator(ClaimsPrincipal u) => u.FindFirstValue(WorkspaceResolution.TenantClaim) == TenantIds.Default;

    public static void MapPublicStatus(this WebApplication app) =>
        app.MapGet("/status.json", [Microsoft.AspNetCore.Authorization.AllowAnonymous] async (StatusService s, HttpResponse r, CancellationToken ct) =>
        {
            r.Headers.CacheControl = "public, max-age=15";
            return Results.Ok(await s.ReadAsync(ct));
        });
}

/// <summary>
/// The public status page's data (REOS-206): is the app up, and how has the host done against its targets. Component states reuse what <c>/healthz</c> checks; the percentages
/// are host-wide. Words, not colour: Operational, Degraded, Outage.
/// </summary>
public sealed class StatusService(IDbContextFactory<ReleaseDbContext> dbf, TenantMetrics m, ObservabilityOptions o, SyncPollerService poller, SyncWatchdogService watchdog, TimeProvider time, ILogger<StatusService> log)
{
    public async Task<object> ReadAsync(CancellationToken ct)
    {
        string db;
        try { await using var ctx = await dbf.CreateDbContextAsync(ct); await ctx.Database.ExecuteSqlRawAsync("SELECT 1", ct); db = "Operational"; }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "status page DB check failed"); db = "Outage"; }

        static string Loop(HeartbeatSnapshot s) => s.State == ServiceHeartbeat.Stalled ? "Outage" : "Operational";
        var recent = m.HostWindow(o.AlertWindowMinutes);
        var api = "Operational";
        if (recent.Requests >= o.MinRequests)
        {
            var a = Slo.Evaluate("Availability", o.AvailabilityTarget, recent.Requests, recent.Errors);
            api = (double)recent.Errors / recent.Requests >= 0.5 ? "Outage" : a.BurnRate >= o.BurnRate ? "Degraded" : "Operational";
        }
        var components = new[]
        {
            new { name = "Application programming interface", state = api },
            new { name = "Database", state = db },
            new { name = "Background synchronisation", state = Loop(poller.Heartbeat.Read()) },
            new { name = "Scheduled checks", state = Loop(watchdog.Heartbeat.Read()) },
        };
        var overall = components.Any(c => c.state == "Outage") ? "Outage" : components.Any(c => c.state == "Degraded") ? "Degraded" : "Operational";
        var day = m.HostWindow(o.WindowMinutes);
        return new
        {
            generatedAt = time.GetUtcNow().UtcDateTime, overall, components,
            windowMinutes = o.WindowMinutes,
            availability = Slo.Evaluate("Availability", o.AvailabilityTarget, day.Requests, day.Errors),
            latency = Slo.Evaluate("Latency", o.LatencyTarget, day.Requests, day.Slow),
        };
    }
}
