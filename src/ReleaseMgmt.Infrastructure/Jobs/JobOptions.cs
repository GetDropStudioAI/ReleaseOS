using Microsoft.Extensions.Configuration;

namespace ReleaseMgmt.Infrastructure.JobQueue;

/// <summary>
/// REOS-201: the durable job queue's settings (docs/JOB_QUEUE.md). Every key is optional; a bad value stops the start rather than being corrected quietly.
/// <c>Jobs:Worker:Enabled</c> defaults to ON only when some service is switched to the queue (or Slack is switched on: <c>Slack:Enabled</c>, REOS-173, whose <c>slack.send</c> is new with the queue) (so a host that uses none of it does no queue work at all); a type new with the queue sets it true.
/// <c>Jobs:Queue:Email</c> and <c>Jobs:Queue:Exports</c> switch the email sender and the export renderer from their own in-process loop to the queue (default OFF: the existing service keeps running unchanged
/// until its key is turned on, one service at a time). A type that is new with the queue has no legacy loop, so it always runs on the queue.
/// </summary>
public sealed record JobOptions(
    bool WorkerEnabled, TimeSpan Poll, TimeSpan Lease, TimeSpan Heartbeat, int DefaultMaxAttempts, TimeSpan BackoffBase, TimeSpan BackoffMax, int MaxConcurrentPerHost, int PerTenantMax, int DefaultTypeConcurrency,
    IReadOnlyDictionary<string, int> TypeConcurrency, int ClaimWindow, int RetentionDays, TimeSpan Shutdown, bool QueueEmail, bool QueueExports, int InstallationMax = 2)
{
    public const string EmailPass = "email.pass", ExportRender = "export.render", ExportMaintenance = "export.maintenance", JobsMaintenance = "jobs.maintenance";

    /// <summary>How many jobs of this type may run at once across ALL hosts (the claim counts Running rows, so two hosts share the limit).</summary>
    public int LimitFor(string type) => TypeConcurrency.TryGetValue(type, out var n) ? n
        : IntegrationInstallationKeys.All.Any(k => k.Type == type) ? Math.Max(DefaultTypeConcurrency, IntegrationTypeConcurrency) : DefaultTypeConcurrency;

    /// <summary>REOS-228: the default per-type ceiling of the four integration types (Jira, ServiceNow, GitHub write-back, webhook delivery). They now run one job per installation, so the type ceiling must not serialise them: <c>Jobs:InstallationMax</c>, the tenant and host ceilings do. <c>Jobs:Concurrency:&lt;type&gt;</c> still overrides.</summary>
    public const int IntegrationTypeConcurrency = 16;

    /// <summary>Exponential backoff after a failed try (1-based attempt), capped. A Retry-After from the failure can only lengthen it (see the queue's FailAsync).</summary>
    public TimeSpan Backoff(int attempt)
    {
        var seconds = BackoffBase.TotalSeconds * Math.Pow(2, Math.Max(0, Math.Min(attempt, 30) - 1));
        return TimeSpan.FromSeconds(Math.Min(seconds, BackoffMax.TotalSeconds));
    }

    /// <summary>REOS-201 group A: the worker also defaults on when one of the scheduler and poller keys (<see cref="SchedulerQueueKeys"/>) is on; an explicit <c>Jobs:Worker:Enabled</c> always wins.</summary>
    public static JobOptions From(IConfiguration c)
    {
        var o = FromKeys(c);
        return !o.WorkerEnabled && c["Jobs:Worker:Enabled"] is null && SchedulerQueueKeys.AnyOn(c) ? o with { WorkerEnabled = true } : o;
    }

    private static JobOptions FromKeys(IConfiguration c)
    {
        int Int(string key, int fallback, int min, int max)
        {
            var v = c.GetValue<int?>(key) ?? fallback;
            if (v < min || v > max) throw new InvalidOperationException($"{key} must be between {min} and {max} (it is {v})");
            return v;
        }
        var lease = Int("Jobs:LeaseSeconds", 60, 5, 3600);
        var limits = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in c.GetSection("Jobs:Concurrency").GetChildren())
        {
            if (!int.TryParse(kv.Value, out var n) || n is < 1 or > 100) throw new InvalidOperationException($"Jobs:Concurrency:{kv.Key} must be a whole number from 1 to 100");
            limits[kv.Key] = n;
        }
        return new JobOptions(
            c.GetValue<bool?>("Jobs:Worker:Enabled") ?? (c.GetValue("Jobs:Queue:Email", false) || c.GetValue("Jobs:Queue:Exports", false) || c.GetValue("Jobs:Queue:Microsoft365", false) || c.GetValue("Jobs:Queue:Telemetry", false) || c.GetValue("Slack:Enabled", false) || c.GetValue("Offboarding:Enabled", false)
                || DeliveryQueue.AnyOn(c)), TimeSpan.FromSeconds(Int("Jobs:PollSeconds", 2, 1, 3600)), TimeSpan.FromSeconds(lease), TimeSpan.FromSeconds(Math.Max(1, lease / 3)),
            Int("Jobs:MaxAttempts", 5, 1, 50), TimeSpan.FromSeconds(Int("Jobs:BackoffSeconds", 10, 1, 3600)), TimeSpan.FromSeconds(Int("Jobs:BackoffMaxSeconds", 3600, 1, 86400)),
            Int("Jobs:MaxConcurrentPerHost", 4, 1, 64), Int("Jobs:PerTenantMax", 2, 1, 64), Int("Jobs:DefaultTypeConcurrency", 1, 1, 100), limits,
            Int("Jobs:ClaimWindow", 500, 10, 5000), Int("Jobs:RetentionDays", 14, 1, 3650), TimeSpan.FromSeconds(Int("Jobs:ShutdownSeconds", 30, 1, 600)),
            c.GetValue("Jobs:Queue:Email", false), c.GetValue("Jobs:Queue:Exports", false), Int("Jobs:InstallationMax", 2, 1, 64));
    }

    /// <summary>Defaults for a test or a tool that builds the queue by hand.</summary>
    public static JobOptions Default => From(new ConfigurationBuilder().Build());
}
