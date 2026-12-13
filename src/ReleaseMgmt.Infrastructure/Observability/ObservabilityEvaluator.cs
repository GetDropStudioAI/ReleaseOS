using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Observability;

/// <summary>A rule that holds for one tenant right now. <c>Message</c> names that tenant and no other, and holds numbers only.</summary>
public sealed record ObservabilityFinding(string Tenant, string Rule, string Message);

/// <summary>
/// REOS-206: runs the alert rules over every tenant's counters and turns each into a <c>SyncAlerts</c> row (source Telemetry) inside the tenant's own workspace, so
/// the alert, its in-app notice and its live push reach that tenant's planners only; a rule that no longer holds resolves its alert. Rules: error-budget burn,
/// latency-budget burn, noisy neighbour, integration quota (warning at the warn share, exhausted at the limit). The SyncAlerts CHECK has no SLO kind, so burns use
/// <c>Mismatch</c> and noisy/quota use <c>RateLimited</c> until a schema story adds kinds (Q-206c).
/// </summary>
public sealed class ObservabilityEvaluator(TenantMetrics metrics, ObservabilityOptions o, SyncAlertWriter alerts, IDbContextFactory<ReleaseDbContext> dbf, IAlertSink sink, ILogger<ObservabilityEvaluator> log)
{
    public const string Source = "Telemetry";
    public static readonly string[] Rules = ["ErrorBudgetBurn", "LatencyBudgetBurn", "NoisyNeighbour", "QuotaWarning", "QuotaExhausted"];
    private static string KindOf(string rule) => rule is "NoisyNeighbour" or "QuotaWarning" or "QuotaExhausted" ? "RateLimited" : "Mismatch";
    private static string KeyOf(string tenant, string rule, string? part = null) => $"obs:{tenant}:{rule}{(part is null ? "" : ":" + part)}";

    /// <summary>The findings for the counters as they are now (no side effects).</summary>
    public IReadOnlyList<ObservabilityFinding> Findings()
    {
        var found = new List<ObservabilityFinding>();
        var tenants = metrics.Tenants().Where(t => t != TenantMetrics.Unattributed).ToList();
        var windows = tenants.ToDictionary(t => t, t => metrics.Window(t, o.AlertWindowMinutes));
        var total = windows.Values.Sum(w => w.Requests);
        foreach (var (t, w) in windows)
        {
            if (w.Requests >= o.MinRequests)
            {
                var a = Slo.Evaluate("Availability", o.AvailabilityTarget, w.Requests, w.Errors);
                if (a.BurnRate >= o.BurnRate)
                    found.Add(new(t, "ErrorBudgetBurn", $"Tenant '{t}': availability error budget burning {a.BurnRate:0.#}x faster than earned ({w.Errors} of {w.Requests} requests failed in the last {o.AlertWindowMinutes} min; target {Slo.Pct(o.AvailabilityTarget, 1)})"));
                var l = Slo.Evaluate("Latency", o.LatencyTarget, w.Requests, w.Slow);
                if (l.BurnRate >= o.BurnRate)
                    found.Add(new(t, "LatencyBudgetBurn", $"Tenant '{t}': latency budget burning {l.BurnRate:0.#}x faster than earned ({w.Slow} of {w.Requests} requests slower than {o.LatencyThresholdMs} ms in the last {o.AlertWindowMinutes} min; target {Slo.Pct(o.LatencyTarget, 1)})"));
            }
            if (windows.Count >= 2 && total >= o.NoisyMinRequests && (double)w.Requests / total >= o.NoisyShare)
                found.Add(new(t, "NoisyNeighbour", $"Tenant '{t}': using {Slo.Pct((double)w.Requests / total, 0)} of the host's requests in the last {o.AlertWindowMinutes} min ({w.Requests}); its traffic may be slowing other tenants"));
        }
        foreach (var t in tenants)
            foreach (var q in metrics.Quota(t).Where(q => q.Status != "Ok"))
                found.Add(new(t, q.Status == "Exhausted" ? "QuotaExhausted" : "QuotaWarning",
                    $"Tenant '{t}': integration '{q.Integration}' has used {q.Used} of {q.Limit} calls today ({Slo.Pct(q.Fraction, 0)}, UTC day)|{q.Integration}"));
        return found;
    }

    /// <summary>Raises the alert of every finding and resolves the alert of every rule that no longer holds. Returns the findings.</summary>
    public async Task<IReadOnlyList<ObservabilityFinding>> EvaluateAsync(CancellationToken ct = default)
    {
        var findings = Findings();
        var tenants = metrics.Tenants().Where(t => t != TenantMetrics.Unattributed).ToList();
        var workspaces = await WorkspacesAsync(ct);
        foreach (var t in tenants)
        {
            if (!workspaces.TryGetValue(t, out var ws))
            {
                // A tenant id with no workspace has nowhere to alert: say so loudly instead of dropping it (rule 8).
                if (findings.Any(f => f.Tenant == t)) log.LogError("Observability: tenant {TenantId} has findings but no workspace to alert in", t);
                continue;
            }
            using var scope = WorkspaceScope.Enter(ws);
            var mine = findings.Where(f => f.Tenant == t).ToList();
            foreach (var f in mine)
            {
                var (msg, part) = Split(f.Message);
                var key = KeyOf(t, f.Rule, part);
                log.LogError("ALERT {Rule} for tenant {TenantId}: {Message}", f.Rule, t, msg);
                await sink.RaiseAsync(Source, KindOf(f.Rule), key, msg, ct);
                await alerts.RaiseAsync(Source, KindOf(f.Rule), key, msg, null, ct);
            }
            var open = mine.Select(f => KeyOf(t, f.Rule, Split(f.Message).Part)).ToHashSet();
            var resolve = new List<(string, string, string)>();
            foreach (var rule in Rules.Where(r => !r.StartsWith("Quota")))
                if (!open.Contains(KeyOf(t, rule))) resolve.Add((Source, KindOf(rule), KeyOf(t, rule)));
            foreach (var q in metrics.Quota(t))
                foreach (var rule in new[] { "QuotaWarning", "QuotaExhausted" })
                    if (!open.Contains(KeyOf(t, rule, q.Integration))) resolve.Add((Source, "RateLimited", KeyOf(t, rule, q.Integration)));
            await alerts.ResolveAsync(resolve, ct);
        }
        return findings.Select(f => f with { Message = Split(f.Message).Msg }).ToList();
    }

    private static (string Msg, string? Part) Split(string m) { var i = m.LastIndexOf('|'); return i < 0 ? (m, null) : (m[..i], m[(i + 1)..]); }

    private async Task<Dictionary<string, string>> WorkspacesAsync(CancellationToken ct)
    {
        using var _ = WorkspaceScope.HostWide();   // the outer loop of a background service: it looks across tenants on purpose
        await using var db = await dbf.CreateDbContextAsync(ct);
        var rows = await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.ArchivedAt == null).OrderBy(w => w.CreatedAt).Select(w => new { w.TenantId, w.Id }).ToListAsync(ct);
        return rows.GroupBy(r => r.TenantId).ToDictionary(g => g.Key, g => g.First().Id);   // the tenant's oldest workspace
    }
}
