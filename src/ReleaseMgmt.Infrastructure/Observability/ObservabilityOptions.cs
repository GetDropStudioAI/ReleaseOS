using Microsoft.Extensions.Configuration;

namespace ReleaseMgmt.Infrastructure.Observability;

/// <summary>
/// REOS-206: every SLO target and alert threshold, read from configuration under <c>Observability:</c>. The availability and latency targets are owner decisions that are
/// not made yet, so these are provisional defaults behind named keys (docs/QUESTIONS.md Q-206a). A value out of range stops the host at start-up (fail fast).
/// </summary>
public sealed record ObservabilityOptions
{
    /// <summary><c>Observability:Slo:AvailabilityTarget</c>: share of requests that must not fail with a 5xx. Provisional 99.5%.</summary>
    public double AvailabilityTarget { get; init; } = 0.995;
    /// <summary><c>Observability:Slo:LatencyThresholdMs</c>: a request at or under this is "fast". Provisional 500 ms.</summary>
    public int LatencyThresholdMs { get; init; } = 500;
    /// <summary><c>Observability:Slo:LatencyTarget</c>: share of requests that must be fast. Provisional 95%.</summary>
    public double LatencyTarget { get; init; } = 0.95;
    /// <summary><c>Observability:Slo:WindowMinutes</c>: the window budgets and the report are computed over. Provisional 24 h (counters live in memory; a 30-day window needs a table, Q-206b).</summary>
    public int WindowMinutes { get; init; } = 1440;
    /// <summary><c>Observability:Alert:WindowMinutes</c>: the short window alerts look at. Provisional 15 min.</summary>
    public int AlertWindowMinutes { get; init; } = 15;
    /// <summary><c>Observability:Alert:BurnRate</c>: alert when the error budget burns this many times faster than it is earned. Provisional 6.</summary>
    public double BurnRate { get; init; } = 6;
    /// <summary><c>Observability:Alert:MinRequests</c>: a tenant with fewer requests in the alert window is never alerted on (one failure of two is not a trend). Provisional 20.</summary>
    public int MinRequests { get; init; } = 20;
    /// <summary><c>Observability:Noisy:Share</c>: a tenant using at least this share of all requests in the alert window is noisy. Provisional 50%.</summary>
    public double NoisyShare { get; init; } = 0.5;
    /// <summary><c>Observability:Noisy:MinRequests</c>: and the host must have served at least this many in the window, with two or more tenants active. Provisional 200.</summary>
    public int NoisyMinRequests { get; init; } = 200;
    /// <summary><c>Observability:Quota:DailyCalls</c>: calls per integration per tenant per UTC day. Provisional 10 000; <c>Observability:Quota:Integrations:&lt;name&gt;</c> overrides one integration.</summary>
    public long DailyQuota { get; init; } = 10_000;
    public IReadOnlyDictionary<string, long> IntegrationQuotas { get; init; } = new Dictionary<string, long>();
    /// <summary><c>Observability:Quota:WarnAt</c>: warn at this share of the quota. Provisional 80%.</summary>
    public double QuotaWarnAt { get; init; } = 0.8;
    /// <summary><c>Observability:EvaluateSeconds</c>: how often the alert rules run. Provisional 30 s.</summary>
    public int EvaluateSeconds { get; init; } = 30;
    /// <summary><c>Observability:Enabled</c>: the evaluator loop (collection always runs). Default on.</summary>
    public bool Enabled { get; init; } = true;

    public long QuotaFor(string integration) => IntegrationQuotas.TryGetValue(integration, out var q) ? q : DailyQuota;

    public static ObservabilityOptions From(IConfiguration c)
    {
        var s = c.GetSection("Observability");
        var quotas = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in s.GetSection("Quota:Integrations").GetChildren())
            if (long.TryParse(kv.Value, out var v) && v > 0) quotas[kv.Key] = v; else throw new InvalidOperationException($"Observability:Quota:Integrations:{kv.Key} must be a positive whole number");
        var d = new ObservabilityOptions();
        var o = new ObservabilityOptions
        {
            AvailabilityTarget = s.GetValue("Slo:AvailabilityTarget", d.AvailabilityTarget),
            LatencyThresholdMs = s.GetValue("Slo:LatencyThresholdMs", d.LatencyThresholdMs),
            LatencyTarget = s.GetValue("Slo:LatencyTarget", d.LatencyTarget),
            WindowMinutes = s.GetValue("Slo:WindowMinutes", d.WindowMinutes),
            AlertWindowMinutes = s.GetValue("Alert:WindowMinutes", d.AlertWindowMinutes),
            BurnRate = s.GetValue("Alert:BurnRate", d.BurnRate),
            MinRequests = s.GetValue("Alert:MinRequests", d.MinRequests),
            NoisyShare = s.GetValue("Noisy:Share", d.NoisyShare),
            NoisyMinRequests = s.GetValue("Noisy:MinRequests", d.NoisyMinRequests),
            DailyQuota = s.GetValue("Quota:DailyCalls", d.DailyQuota),
            IntegrationQuotas = quotas,
            QuotaWarnAt = s.GetValue("Quota:WarnAt", d.QuotaWarnAt),
            EvaluateSeconds = s.GetValue("EvaluateSeconds", d.EvaluateSeconds),
            Enabled = s.GetValue("Enabled", d.Enabled),
        };
        o.Validate();
        return o;
    }

    public void Validate()
    {
        static void Need(bool ok, string key, string rule) { if (!ok) throw new InvalidOperationException($"Observability:{key} {rule}"); }
        Need(AvailabilityTarget is > 0 and < 1, "Slo:AvailabilityTarget", "must be above 0 and below 1 (for example 0.995)");
        Need(LatencyTarget is > 0 and < 1, "Slo:LatencyTarget", "must be above 0 and below 1 (for example 0.95)");
        Need(LatencyThresholdMs is >= 1 and <= 60_000, "Slo:LatencyThresholdMs", "must be 1 to 60000");
        Need(WindowMinutes is >= 5 and <= 10_080, "Slo:WindowMinutes", "must be 5 to 10080 (the counters are kept in memory)");
        Need(AlertWindowMinutes >= 1 && AlertWindowMinutes <= WindowMinutes, "Alert:WindowMinutes", "must be 1 up to Slo:WindowMinutes");
        Need(BurnRate > 0, "Alert:BurnRate", "must be above 0");
        Need(MinRequests >= 1, "Alert:MinRequests", "must be at least 1");
        Need(NoisyShare is > 0 and <= 1, "Noisy:Share", "must be above 0 and at most 1");
        Need(NoisyMinRequests >= 1, "Noisy:MinRequests", "must be at least 1");
        Need(DailyQuota >= 1, "Quota:DailyCalls", "must be at least 1");
        Need(QuotaWarnAt is > 0 and < 1, "Quota:WarnAt", "must be above 0 and below 1");
        Need(EvaluateSeconds >= 1, "EvaluateSeconds", "must be at least 1");
    }
}
