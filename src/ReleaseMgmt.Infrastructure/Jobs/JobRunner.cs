using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.JobQueue;

/// <summary>A schedule an owner of background work asks for at start: <c>Name</c> is its key, one job per interval's slot.</summary>
public sealed record ScheduleSpec(string TenantId, string Name, string Type, TimeSpan Interval, object? Payload = null);

/// <summary>Lists the schedules one owner needs (the email sender's pass, the export retention purge). Registered beside the handler.</summary>
public interface IJobScheduleSource
{
    IEnumerable<ScheduleSpec> Schedules();
}

/// <summary>
/// REOS-201: runs jobs. <see cref="RunOnceAsync"/> is one deterministic pass (tests drive it with a frozen clock and two instances for two hosts): fire due schedules, take back expired leases, then claim and run what is
/// eligible until nothing is. The hosted <see cref="JobWorker"/> loops the same pieces concurrently. While a handler runs, a heartbeat extends its lease; if the lease is found lost (another host reclaimed the job) the
/// handler is cancelled and nothing is written for it. A handler that throws is retried with backoff or dead-lettered by <see cref="JobQueueService.FailAsync"/>; one that is cancelled by shutdown gives the job back.
/// </summary>
public sealed class JobRunner(JobQueueService queue, IEnumerable<IJobHandler> handlers, IEnumerable<IJobScheduleSource> sources, JobOptions options, JobWorkerIdentity identity, TimeProvider time, ILogger<JobRunner> log)
{
    private readonly Dictionary<string, IJobHandler> _handlers = handlers.ToDictionary(h => h.Type, StringComparer.Ordinal);
    private readonly IJobScheduleSource[] _sources = [.. sources];
    public string WorkerId => identity.Id;
    public IReadOnlyCollection<string> Types => _handlers.Keys;

    public async Task EnsureSchedulesAsync(CancellationToken ct = default)
    {
        foreach (var s in _sources.SelectMany(x => x.Schedules()))
            await queue.EnsureScheduleAsync(s.TenantId, s.Name, s.Type, s.Interval, s.Payload, ct);
    }

    /// <summary>Fire due schedules and reclaim expired leases. Cheap; every host does it every poll.</summary>
    public async Task MaintainAsync(CancellationToken ct = default)
    {
        await queue.FireDueSchedulesAsync(ct);
        var r = await queue.ReclaimExpiredAsync(ct);
        if (r.Retrying + r.DeadLettered.Count > 0) log.LogWarning("Took back {Retrying} job(s) whose worker stopped, and gave up on {Dead}", r.Retrying, r.DeadLettered.Count);
    }

    /// <summary>Claims one job and runs it to its end. False when nothing was eligible.</summary>
    public async Task<bool> RunNextAsync(CancellationToken ct = default, CancellationToken? shutdown = null)
    {
        if (_handlers.Count == 0) return false;
        if (await queue.ClaimAsync(identity.Id, Types, ct) is not { } job) return false;
        await RunClaimedAsync(job, shutdown ?? ct);
        return true;
    }

    /// <summary>One pass: maintain, then run everything eligible one after another. Returns how many jobs ran.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        await MaintainAsync(ct);
        var ran = 0;
        while (!ct.IsCancellationRequested && await RunNextAsync(ct)) ran++;
        return ran;
    }

    public async Task RunClaimedAsync(ClaimedJob job, CancellationToken shutdown)
    {
        var handler = _handlers[job.Type];
        using var running = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var lost = false;
        using var beat = new CancellationTokenSource();
        var heartbeat = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(options.Heartbeat, time, beat.Token);
                    if (!await queue.RenewAsync(job.Id, identity.Id, CancellationToken.None)) { lost = true; running.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { /* the job ended */ }
            catch (Exception ex) { log.LogError(ex, "The lease of job {Job} could not be renewed", job.Id); }
        });
        try
        {
            await handler.RunAsync(job.Context(), running.Token);
            await StopHeartbeatAsync(beat, heartbeat);
            if (!await queue.CompleteAsync(job.Id, identity.Id, CancellationToken.None)) log.LogWarning("Job {Job} ({Type}) finished but its lease was no longer this worker's: whoever holds it now will record the result", job.Id, job.Type);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            await StopHeartbeatAsync(beat, heartbeat);
            await queue.ReleaseAsync(job.Id, identity.Id, "The worker was shutting down; the job was given back untouched", CancellationToken.None);
        }
        catch (OperationCanceledException) when (lost)
        {
            log.LogWarning("Job {Job} ({Type}) lost its lease and was stopped: another worker has it", job.Id, job.Type);
        }
        catch (Exception ex)
        {
            await StopHeartbeatAsync(beat, heartbeat);
            var retry = ex as JobRetryException;
            log.LogError(ex, "Job {Job} ({Type}) failed on attempt {Attempt} of {Max}", job.Id, job.Type, job.Attempt, job.MaxAttempts);
            await queue.FailAsync(job.Id, identity.Id, retry is not null ? retry.Message : $"{ex.GetType().Name}: {ex.Message}", retry?.RetryAfter, retry?.Permanent ?? false, CancellationToken.None);
        }
        finally { await StopHeartbeatAsync(beat, heartbeat); }
    }

    private static async Task StopHeartbeatAsync(CancellationTokenSource beat, Task heartbeat)
    {
        if (!beat.IsCancellationRequested) beat.Cancel();
        await heartbeat;
    }
}

/// <summary>
/// REOS-201: the hosted loop. Every <see cref="JobOptions.Poll"/> (and as soon as a job ends) it fires schedules, takes back expired leases and starts as many jobs as it has room for
/// (<see cref="JobOptions.MaxConcurrentPerHost"/>; the per-type and per-tenant ceilings are enforced in the claim, over all hosts). On shutdown it stops claiming, gives running jobs <see cref="JobOptions.Shutdown"/> to finish, then
/// cancels them so each is given back untouched. A failing pass is logged and raised as a host-wide SyncEngine/Stalled alert "job-worker", then retried; a clean pass resolves it (rule 8).
/// </summary>
public sealed class JobWorker(JobRunner runner, JobQueueService queue, JobOptions options, SyncAlertWriter alerts, TimeProvider time, ILogger<JobWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (!options.WorkerEnabled) return;
        var running = new List<Task>();
        using var drain = new CancellationTokenSource();
        var failing = false;
        try
        {
            await WithAlertAsync("start-up", () => runner.EnsureSchedulesAsync(stop), stop);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await runner.MaintainAsync(stop);
                    running.RemoveAll(t => t.IsCompleted);
                    while (running.Count < options.MaxConcurrentPerHost && !stop.IsCancellationRequested && await queue.ClaimAsync(runner.WorkerId, runner.Types, stop) is { } job)
                    {
                        running.Add(Task.Run(() => runner.RunClaimedAsync(job, drain.Token), CancellationToken.None));
                        running.RemoveAll(t => t.IsCompleted);
                    }
                    if (failing) { failing = false; using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("SyncEngine", "Stalled", "job-worker", stop); }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failing = true;
                    await RaiseAsync("a pass", ex, stop);
                }
                try { await Task.WhenAny([.. running.DefaultIfEmpty(Task.CompletedTask), Task.Delay(options.Poll, time, stop)]); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        // Graceful shutdown: running jobs get the grace period to finish, then they are cancelled and given back untouched.
        var grace = Task.Delay(options.Shutdown, time);
        if (running.Count > 0 && await Task.WhenAny(Task.WhenAll(running), grace) == grace) { log.LogWarning("{Count} job(s) did not finish within {Seconds}s of shutdown; giving them back", running.Count, options.Shutdown.TotalSeconds); await drain.CancelAsync(); }
        try { await Task.WhenAll(running); } catch (Exception ex) { log.LogError(ex, "A job task ended badly during shutdown"); }
    }

    private async Task WithAlertAsync(string what, Func<Task> body, CancellationToken stop)
    {
        try { await body(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { await RaiseAsync(what, ex, stop); }
    }

    private async Task RaiseAsync(string what, Exception ex, CancellationToken stop)
    {
        log.LogError(ex, "The job worker's {What} failed", what);
        try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("SyncEngine", "Stalled", "job-worker", $"The job worker's {what} failed: {ex.GetType().Name}: {ex.Message}", ct: stop); }
        catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The job worker's failure could not be raised as an alert"); }
    }
}

/// <summary>The queue's own housekeeping: prune finished jobs past retention. Scheduled hourly for the default tenant (host-wide work).</summary>
public sealed class JobsMaintenanceHandler(JobQueueService queue, JobOptions options) : IJobHandler, IJobScheduleSource
{
    public string Type => JobOptions.JobsMaintenance;
    public Task RunAsync(JobContext job, CancellationToken ct) => queue.PruneAsync(ct);
    public IEnumerable<ScheduleSpec> Schedules() => options.WorkerEnabled ? [new(TenantIds.Default, JobOptions.JobsMaintenance, JobOptions.JobsMaintenance, TimeSpan.FromHours(1))] : [];
}
