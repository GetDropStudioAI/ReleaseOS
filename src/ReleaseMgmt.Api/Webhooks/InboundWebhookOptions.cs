using System.Collections.Concurrent;

namespace ReleaseMgmt.Api.Webhooks;

/// <summary>
/// REOS-166: configuration of the inbound webhook receiver (<c>Webhooks:In:*</c>). Defaults: MaxBodyBytes 262144 (larger is 413, unread), ToleranceSeconds 300 (the replay window of the signed scheme),
/// RetentionDays 30 (processed and ignored deliveries, which are also the idempotency record: a GitHub event repeated after this is processed again, harmlessly, because the ingest is idempotent),
/// DeadLetterRetentionDays 90, MaxPerWorkspace 20 endpoints, RequestsPerSecond 50 and Burst 100 per endpoint (429 beyond), FailuresPerMinutePerAddress 30 (a caller that fails more is 429 without any database work),
/// AlertWritesPerMinute 20 and AuditRejectionsPerMinute 10 per endpoint (a flood of forged requests is one alert row whose count rises, and a bounded number of audit rows), Worker:Enabled true.
/// </summary>
public sealed record InboundWebhookOptions(long MaxBodyBytes, int ToleranceSeconds, int RetentionDays, int DeadLetterRetentionDays, int MaxPerWorkspace, double RequestsPerSecond, double Burst,
    int FailuresPerMinutePerAddress, int AlertWritesPerMinute, int AuditRejectionsPerMinute, bool WorkerEnabled)
{
    public static InboundWebhookOptions From(IConfiguration c)
    {
        static double D(IConfiguration c, string key, double def, double min, double max) =>
            Math.Clamp(double.TryParse(c[key], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def, min, max);
        var rate = D(c, "Webhooks:In:RequestsPerSecond", 50, 1, 10_000);
        return new((long)D(c, "Webhooks:In:MaxBodyBytes", 262_144, 1_024, 1_048_576), (int)D(c, "Webhooks:In:ToleranceSeconds", 300, 30, 3_600), (int)D(c, "Webhooks:In:RetentionDays", 30, 1, 3_650),
            (int)D(c, "Webhooks:In:DeadLetterRetentionDays", 90, 1, 3_650), (int)D(c, "Webhooks:In:MaxPerWorkspace", 20, 1, 200), rate, Math.Max(rate, D(c, "Webhooks:In:Burst", 100, 1, 100_000)),
            (int)D(c, "Webhooks:In:FailuresPerMinutePerAddress", 30, 1, 100_000), (int)D(c, "Webhooks:In:AlertWritesPerMinute", 20, 1, 100_000), (int)D(c, "Webhooks:In:AuditRejectionsPerMinute", 10, 0, 100_000),
            !string.Equals(c["Webhooks:In:Worker:Enabled"], "false", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>In-memory budgets (a restart refills them): a token bucket per endpoint for accepted requests, and fixed one-minute windows per key for failures, alert writes and audit rows.</summary>
public sealed class InboundLimiter(TimeProvider time, InboundWebhookOptions options)
{
    private readonly ConcurrentDictionary<string, (double Tokens, long Ticks)> _buckets = new();
    private readonly ConcurrentDictionary<string, (long Minute, int Count)> _windows = new();

    /// <summary>Takes one request from the endpoint's bucket. False when it is empty; <paramref name="retryAfterSeconds"/> says when a token will be back.</summary>
    public bool TryTake(string endpointId, out int retryAfterSeconds)
    {
        var now = time.GetTimestamp();
        var allowed = false; var wait = 1;
        _buckets.AddOrUpdate(endpointId,
            _ => { allowed = true; return (options.Burst - 1, now); },
            (_, s) =>
            {
                var tokens = Math.Min(options.Burst, s.Tokens + time.GetElapsedTime(s.Ticks, now).TotalSeconds * options.RequestsPerSecond);
                if (tokens >= 1) { allowed = true; return (tokens - 1, now); }
                allowed = false; wait = Math.Max(1, (int)Math.Ceiling((1 - tokens) / options.RequestsPerSecond));
                return (tokens, now);
            });
        retryAfterSeconds = wait;
        if (_buckets.Count > 20_000) _buckets.Clear();
        return allowed;
    }

    /// <summary>Counts one use of a per-minute budget and says whether it is still within <paramref name="limit"/>.</summary>
    public bool Within(string key, int limit)
    {
        var minute = time.GetUtcNow().ToUnixTimeSeconds() / 60;
        var count = _windows.AddOrUpdate(key, _ => (minute, 1), (_, s) => s.Minute == minute ? (minute, s.Count + 1) : (minute, 1)).Count;
        if (_windows.Count > 50_000) { foreach (var k in _windows.Where(w => w.Value.Minute != minute).Select(w => w.Key).ToList()) _windows.TryRemove(k, out _); }
        return count <= limit;
    }

    /// <summary>True when this address has already used up its failure budget this minute (does not count).</summary>
    public bool AddressBlocked(string address)
    {
        var minute = time.GetUtcNow().ToUnixTimeSeconds() / 60;
        return _windows.TryGetValue("fail:" + address, out var s) && s.Minute == minute && s.Count > options.FailuresPerMinutePerAddress;
    }

    public void NoteFailure(string address) => Within("fail:" + address, int.MaxValue);
}
