using System.Globalization;
using System.Text;

namespace ReleaseMgmt.Infrastructure.Observability;

/// <summary>One SLO of one tenant over the window. <c>Status</c> is a word (Met, AtRisk, Breached, NoData), never colour alone.</summary>
public sealed record SloResult(string Name, double Target, double Sli, long Good, long Total, double BudgetUsed, double BudgetRemaining, double BurnRate, string Status);

public sealed record TenantSlo(string Tenant, int WindowMinutes, long Requests, double P95Ms, SloResult Availability, SloResult Latency, IReadOnlyList<QuotaUse> Quota);

/// <summary>
/// REOS-206: error-budget arithmetic. Budget = (1 − target) × requests; used = bad / budget; burn rate = bad ratio ÷ (1 − target). AtRisk from 75% of the budget used.
/// </summary>
public static class Slo
{
    /// <summary>A ratio as a percentage with a plain percent sign (the invariant culture would print "99.50 %").</summary>
    public static string Pct(double ratio, int decimals = 2) => (ratio * 100).ToString("F" + decimals, CultureInfo.InvariantCulture) + "%";

    public const double AtRiskFrom = 0.75;

    public static SloResult Evaluate(string name, double target, long total, long bad)
    {
        if (total == 0) return new SloResult(name, target, 1, 0, 0, 0, 1, 0, "NoData");
        var allowed = (1 - target) * total;
        var used = bad / allowed;
        var sli = (double)(total - bad) / total;
        var burn = ((double)bad / total) / (1 - target);
        var status = sli < target ? "Breached" : used >= AtRiskFrom ? "AtRisk" : "Met";
        return new SloResult(name, target, sli, total - bad, total, used, 1 - used, burn, status);
    }

    public static TenantSlo ForTenant(TenantMetrics m, ObservabilityOptions o, string tenant, int? windowMinutes = null)
    {
        var w = m.Window(tenant, windowMinutes ?? o.WindowMinutes);
        return new TenantSlo(w.Tenant, w.WindowMinutes, w.Requests, w.P95Ms,
            Evaluate("Availability", o.AvailabilityTarget, w.Requests, w.Errors),
            Evaluate("Latency", o.LatencyTarget, w.Requests, w.Slow),
            m.Quota(tenant));
    }

    /// <summary>
    /// The generated SLO report (Markdown): the targets and where they come from, then one row per tenant. Counts and tenant ids only. <paramref name="tenants"/> is every tenant
    /// for the operator; a tenant's own report passes just itself.
    /// </summary>
    public static string Report(TenantMetrics m, ObservabilityOptions o, DateTime nowUtc, IEnumerable<string> tenants)
    {
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("# SLO report\n\n");
        sb.Append(c, $"Generated {nowUtc:yyyy-MM-dd HH:mm:ss}Z (UTC). Window: the last {o.WindowMinutes} minutes.\n\n");
        sb.Append("Targets are provisional defaults until the owner decides them (docs/QUESTIONS.md Q-206a); each is a configuration key.\n\n");
        sb.Append("| SLO | Target | Key |\n|---|---|---|\n");
        sb.Append(c, $"| Availability: requests not failing with a 5xx | {Pct(o.AvailabilityTarget)} | `Observability:Slo:AvailabilityTarget` |\n");
        sb.Append(c, $"| Latency: requests answered within {o.LatencyThresholdMs} ms | {Pct(o.LatencyTarget)} | `Observability:Slo:LatencyTarget`, `Observability:Slo:LatencyThresholdMs` |\n\n");
        sb.Append("| Tenant | Requests | Availability | Status | Budget left | Latency | Status | Budget left | p95 (ms, bucket bound) |\n|---|---|---|---|---|---|---|---|---|\n");
        foreach (var t in tenants.OrderBy(x => x, StringComparer.Ordinal))
        {
            var s = ForTenant(m, o, t);
            sb.Append(c, $"| {s.Tenant} | {s.Requests} | {Pct(s.Availability.Sli)} | {s.Availability.Status} | {Pct(s.Availability.BudgetRemaining, 0)} | {Pct(s.Latency.Sli)} | {s.Latency.Status} | {Pct(s.Latency.BudgetRemaining, 0)} | {s.P95Ms:0} |\n");
        }
        sb.Append("\nA negative budget means the SLO is already breached in this window. Counters are in memory and restart with the host (Q-206b).\n");
        return sb.ToString();
    }
}
