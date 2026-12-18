using System.Text.Json;

namespace ReleaseMgmt.Infrastructure.JobQueue;

/// <summary>What a handler is told about the job it runs. The payload names what to do (ids), never a secret.</summary>
public sealed record JobContext(string Id, string TenantId, string Type, JsonElement Payload, int Attempt, int MaxAttempts)
{
    public string? String(string name) => Payload.ValueKind == JsonValueKind.Object && Payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// One kind of background work (REOS-201). <see cref="RunAsync"/> is called with the lease held and must be safe to run twice: a worker that dies after the side effect and before the job is marked done is replaced by
/// the next worker, so the queue promises at-least-once execution and exactly-once COMPLETION, and a handler makes the effect idempotent (the email outbox's own row state, an export's deterministic file).
/// A handler that finishes without throwing is Done. One that throws is retried with backoff; <see cref="JobRetryException"/> says how.
/// </summary>
public interface IJobHandler
{
    string Type { get; }
    Task RunAsync(JobContext job, CancellationToken ct);
    /// <summary>The job is out of attempts (or failed for good). The queue has already recorded the dead letter and raised its alert; this lets the owner of the work make its own record say so (an export row becomes Failed).</summary>
    Task OnDeadLetterAsync(JobContext job, string reason, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// REOS-201 / Q-201i: names the external INSTALLATION a job of one type talks to (a Jira site, a GitHub org, a ServiceNow instance) from its payload, so the claim can keep the jobs of all tenants that share an installation within
/// that installation's own rate limit (<c>Jobs:InstallationMax</c>, counted over all hosts). Register one per handler type that needs it (<c>services.AddSingleton&lt;IJobInstallationKey, ...&gt;</c>); a type without one is unlimited
/// by this rule. Return null when the payload names no installation. Pure and cheap: it runs inside the claim transaction.
/// </summary>
public interface IJobInstallationKey
{
    string Type { get; }
    string? KeyFor(string tenantId, JsonElement payload);
}

/// <summary>A failure the handler understands. <see cref="RetryAfter"/> (a provider's Retry-After) can only lengthen the queue's own backoff; <see cref="Permanent"/> goes straight to the dead letter.</summary>
public sealed class JobRetryException(string message, TimeSpan? retryAfter = null, bool permanent = false, Exception? inner = null) : Exception(message, inner)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool Permanent { get; } = permanent;
}

/// <summary>This process's name as a lease holder: host, process and a random suffix, so two processes on one host (or one process restarted) never share a lease.</summary>
public sealed record JobWorkerIdentity(string Id)
{
    public static JobWorkerIdentity ForThisProcess()
    {
        var id = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";
        return new(id.Length <= 100 ? id : id[^100..]);
    }
}
