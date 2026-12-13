using System.Diagnostics;
using Serilog.Core;
using Serilog.Events;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Observability;

namespace ReleaseMgmt.Api.Observability;

/// <summary>
/// REOS-206: every log event carries <c>TenantId</c>, taken from the ambient <see cref="TenantScope"/> of the flow that logs (the signed-in person's tenant for a request, the
/// tenant a job runs for). Outside any tenant it is <c>host</c> (declared host-wide work) or <c>none</c> (start-up, an unauthenticated call). The file sink prints it
/// at the end of the line (<see cref="OutputTemplate"/>, <c>[tenant=acme]</c>: the start of a line stays as it was), so a line can be filtered by tenant. Only the id is added; never a name, an address or anything else about the customer.
/// </summary>
public sealed class TenantLogEnricher : ILogEventEnricher
{
    public const string Property = "TenantId";
    public const string OutputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} [tenant={TenantId}]{NewLine}{Exception}";

    public static string Current() => TenantMetrics.CurrentTenant() is { } t ? TenantMetrics.Normalise(t) : TenantScope.IsHostWide ? "host" : "none";

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory) =>
        logEvent.AddOrUpdateProperty(new LogEventProperty(Property, new ScalarValue(Current())));
}

/// <summary>
/// REOS-206: after sign-in and workspace resolution (so the request is inside its tenant), times each API request and records it for the tenant: the in-memory counters behind
/// the dashboards, error budgets and alerts, the <c>reos.http.*</c> metrics, and a <c>tenant.id</c> tag on the request's trace. Only <c>/api/</c> calls count; health, status, the live
/// channel and static files do not. A 5xx, or an exception that leaves the pipeline, is an error; a 4xx is the caller's. Nothing but the tenant id, the status and the duration is kept.
/// </summary>
public sealed class TenantTelemetryMiddleware(RequestDelegate next, TenantMetrics metrics)
{
    public static bool Counts(PathString p) => p.StartsWithSegments("/api") && !p.StartsWithSegments("/api/public");

    public async Task InvokeAsync(HttpContext http)
    {
        if (!Counts(http.Request.Path)) { await next(http); return; }
        var tenant = TenantMetrics.CurrentTenant() ?? http.User.FindFirst(WorkspaceResolution.TenantClaim)?.Value;
        Activity.Current?.SetTag("tenant.id", TenantMetrics.Normalise(tenant));
        var started = Stopwatch.GetTimestamp();
        var status = 500;
        try { await next(http); status = http.Response.StatusCode; }
        catch { status = 500; throw; }   // the exception handler answers it; this only counts it
        finally { metrics.Record(tenant, status, Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }
}
