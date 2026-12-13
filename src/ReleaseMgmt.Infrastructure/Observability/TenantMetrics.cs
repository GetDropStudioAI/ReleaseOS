using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using ReleaseMgmt.Domain.Common;

namespace ReleaseMgmt.Infrastructure.Observability;

/// <summary>What the counters hold for one tenant over a window. Numbers only: no path, no user, no customer text.</summary>
public sealed record TenantWindow(string Tenant, int WindowMinutes, long Requests, long Errors, long Slow, double P95Ms);

public sealed record QuotaUse(string Integration, long Used, long Limit, double Fraction, string Status);

/// <summary>
/// REOS-206: per-tenant request counters kept in memory (no table: upgrades 034 and 035 belong to other stories). One bucket per UTC minute per tenant, pruned beyond the longest
/// window, so a window is the sum of its buckets. Every record also goes to the <c>ReleaseMgmt</c> meter with a <c>tenant.id</c> tag (an OpenTelemetry exporter picks it up).
/// The tenant id is the only identifier stored: a value that is not a plain id (letters, digits, dot, dash, underscore, up to 64) is counted as <c>unattributed</c>, so a
/// header or a name can never become a metric label. Restarting the host empties the counters (Q-206b).
/// </summary>
public sealed partial class TenantMetrics
{
    public const string Unattributed = "unattributed";
    public const string MeterName = "ReleaseMgmt";
    /// <summary>Upper bounds of the latency histogram in milliseconds; a request above the last one lands in the overflow bucket.</summary>
    public static readonly int[] Bounds = [25, 50, 100, 250, 500, 1000, 2500, 5000];
    private const int MaxTenants = 1000;   // bounds memory and metric cardinality; further tenants count as unattributed

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")] private static partial Regex Plain();

    private sealed class Bucket { public long Requests, Errors, Slow; public readonly long[] Hist = new long[Bounds.Length + 1]; }
    private sealed class State
    {
        public readonly Dictionary<long, Bucket> Minutes = new();
        public readonly Dictionary<(string Integration, long Day), long> Calls = new();
    }

    private readonly TimeProvider _time;
    private readonly ObservabilityOptions _o;
    private readonly Dictionary<string, State> _tenants = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _requests, _calls;
    private readonly Histogram<double> _duration;

    public TenantMetrics(TimeProvider time, ObservabilityOptions options)
    {
        _time = time; _o = options;
        _requests = _meter.CreateCounter<long>("reos.http.requests", description: "API requests by tenant and status class");
        _duration = _meter.CreateHistogram<double>("reos.http.duration", "ms", "API request duration by tenant");
        _calls = _meter.CreateCounter<long>("reos.integration.calls", description: "Outbound integration calls by tenant and integration");
    }

    /// <summary>The tenant of the code that is running: the entered tenant, else the tenant of the entered workspace (background services), else null.</summary>
    public static string? CurrentTenant() =>
        TenantScope.Current ?? (WorkspaceScope.Current is { } w && ReleaseMgmt.Infrastructure.Persistence.WorkspaceTenants.TryGet(w, out var t) ? t : null);

    /// <summary>Counts one outbound call for the current tenant. A null <paramref name="usage"/> (a test that builds the service by hand) records nothing.</summary>
    public static void Used(TenantMetrics? usage, string integration) => usage?.RecordIntegrationCall(CurrentTenant(), integration);

    public static string Normalise(string? tenant) => tenant is not null && Plain().IsMatch(tenant) ? tenant : Unattributed;

    private long Minute => _time.GetUtcNow().ToUnixTimeSeconds() / 60;
    private long Day => _time.GetUtcNow().ToUnixTimeSeconds() / 86400;

    private State Of(string tenant)
    {
        if (_tenants.TryGetValue(tenant, out var s)) return s;
        if (_tenants.Count >= MaxTenants) tenant = Unattributed;
        if (!_tenants.TryGetValue(tenant, out s)) _tenants[tenant] = s = new State();
        return s;
    }

    /// <summary>One API request: its status code and how long it took.</summary>
    public void Record(string? tenant, int statusCode, double elapsedMs)
    {
        tenant = Normalise(tenant);
        var failed = statusCode >= 500;
        lock (_gate)
        {
            var s = Of(tenant);
            var m = Minute;
            if (!s.Minutes.TryGetValue(m, out var b)) { s.Minutes[m] = b = new Bucket(); Prune(s, m); }
            b.Requests++;
            if (failed) b.Errors++;
            if (elapsedMs > _o.LatencyThresholdMs) b.Slow++;
            var i = 0;
            while (i < Bounds.Length && elapsedMs > Bounds[i]) i++;
            b.Hist[i]++;
        }
        _requests.Add(1, new KeyValuePair<string, object?>("tenant.id", tenant), new KeyValuePair<string, object?>("status.class", $"{statusCode / 100}xx"));
        _duration.Record(elapsedMs, new KeyValuePair<string, object?>("tenant.id", tenant));
    }

    private void Prune(State s, long now)
    {
        var oldest = now - _o.WindowMinutes;
        foreach (var k in s.Minutes.Keys.Where(k => k <= oldest).ToList()) s.Minutes.Remove(k);
    }

    /// <summary>An outbound call to an integration (Jira, ServiceNow, a webhook, the AI provider) made for the tenant.</summary>
    public void RecordIntegrationCall(string? tenant, string integration, long calls = 1)
    {
        tenant = Normalise(tenant);
        integration = Normalise(integration).Equals(Unattributed) ? "other" : integration.ToLowerInvariant();
        lock (_gate)
        {
            var s = Of(tenant);
            var d = Day;
            s.Calls[(integration, d)] = s.Calls.GetValueOrDefault((integration, d)) + calls;
            foreach (var k in s.Calls.Keys.Where(k => k.Day < d - 1).ToList()) s.Calls.Remove(k);
        }
        _calls.Add(calls, new KeyValuePair<string, object?>("tenant.id", tenant), new KeyValuePair<string, object?>("integration", integration));
    }

    /// <summary>Every tenant together (unattributed requests included): what the public status page shows. No tenant is named in it.</summary>
    public TenantWindow HostWindow(int windowMinutes)
    {
        long req = 0, err = 0, slow = 0;
        var hist = new long[Bounds.Length + 1];
        lock (_gate)
        {
            var from = Minute - windowMinutes + 1;
            foreach (var s in _tenants.Values)
                foreach (var (k, b) in s.Minutes)
                {
                    if (k < from) continue;
                    req += b.Requests; err += b.Errors; slow += b.Slow;
                    for (var i = 0; i < hist.Length; i++) hist[i] += b.Hist[i];
                }
        }
        return new TenantWindow("(all)", windowMinutes, req, err, slow, Percentile(hist, req, 0.95));
    }

    public IReadOnlyList<string> Tenants()
    {
        lock (_gate) return _tenants.Keys.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The tenant's counters over the last <paramref name="windowMinutes"/> minutes (the current minute included).</summary>
    public TenantWindow Window(string? tenant, int windowMinutes)
    {
        tenant = Normalise(tenant);
        long req = 0, err = 0, slow = 0;
        var hist = new long[Bounds.Length + 1];
        lock (_gate)
        {
            if (_tenants.TryGetValue(tenant, out var s))
            {
                var from = Minute - windowMinutes + 1;
                foreach (var (k, b) in s.Minutes)
                {
                    if (k < from) continue;
                    req += b.Requests; err += b.Errors; slow += b.Slow;
                    for (var i = 0; i < hist.Length; i++) hist[i] += b.Hist[i];
                }
            }
        }
        return new TenantWindow(tenant, windowMinutes, req, err, slow, Percentile(hist, req, 0.95));
    }

    /// <summary>The upper bound of the histogram bucket that holds the percentile (twice the last bound for the overflow bucket). 0 when there is no request.</summary>
    internal static double Percentile(long[] hist, long total, double p)
    {
        if (total == 0) return 0;
        var need = (long)Math.Ceiling(total * p);
        long seen = 0;
        for (var i = 0; i < hist.Length; i++)
        {
            seen += hist[i];
            if (seen >= need) return i < Bounds.Length ? Bounds[i] : Bounds[^1] * 2;
        }
        return Bounds[^1] * 2;
    }

    /// <summary>The tenant's integration usage today (UTC), one row per integration seen or with a configured limit.</summary>
    public IReadOnlyList<QuotaUse> Quota(string? tenant)
    {
        tenant = Normalise(tenant);
        var used = new Dictionary<string, long>(StringComparer.Ordinal);
        lock (_gate)
            if (_tenants.TryGetValue(tenant, out var s))
                foreach (var ((integration, day), n) in s.Calls) if (day == Day) used[integration] = n;
        foreach (var name in _o.IntegrationQuotas.Keys) used.TryAdd(name.ToLowerInvariant(), 0);
        return used.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv =>
        {
            var limit = _o.QuotaFor(kv.Key);
            var f = (double)kv.Value / limit;
            return new QuotaUse(kv.Key, kv.Value, limit, f, f >= 1 ? "Exhausted" : f >= _o.QuotaWarnAt ? "Warning" : "Ok");
        }).ToList();
    }
}
