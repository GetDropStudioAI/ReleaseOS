using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Api.Control;

/// <summary>
/// Seals the audit chain (REOS-114): right after commits (<see cref="AuditSealSignal"/>), every <c>Audit:Seal:IntervalSeconds</c> (default 5) for rows written by triggers or outside the services,
/// and once at start for the rows from before the chain; and verifies every chain each <c>Audit:Verify:IntervalMinutes</c> (default 60), raising <c>Audit/IntegrityFailed</c> when one does not verify.
/// <c>Audit:Seal:Enabled</c> false stops it (tests that compare whole databases). A failed pass is logged and raised as a host-wide alert, then retried: never silent (rule 8).
/// </summary>
public sealed class AuditChainWorker(AuditChainService chain, SyncAlertWriter alerts, IConfiguration config, TimeProvider time, ILogger<AuditChainWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!config.GetValue("Audit:Seal:Enabled", true)) return;
        var interval = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Audit:Seal:IntervalSeconds", 5), 1, 3600));
        var verifyEvery = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Audit:Verify:IntervalMinutes", 60), 1, 24 * 60));
        var nextVerify = time.GetUtcNow();
        var failing = false;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Audit:Seal:StartDelaySeconds", 2), 0, 600)), stop);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await chain.SealPendingAsync(stop);
                    if (time.GetUtcNow() >= nextVerify) { await chain.VerifyAllAsync(stop); nextVerify = time.GetUtcNow() + verifyEvery; }
                    if (failing) { using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Audit", "IntegrityFailed", "worker", stop); failing = false; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failing = true;
                    log.LogError(ex, "Audit chain sealing or verification failed");
                    using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Audit", "IntegrityFailed", "worker", $"The audit chain could not be sealed or verified: {ex.GetType().Name}: {ex.Message}", ct: stop);
                }
                try { if (await AuditSealSignal.WaitAsync(interval, stop)) await Task.Delay(TimeSpan.FromMilliseconds(200), stop); }   // a little after a signal, so one pass takes a burst of writes
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}

/// <summary>
/// The telemetry housekeeping body, shared by the in-process loop (<see cref="TelemetryMaintenanceWorker"/>) and the durable queue (<c>Jobs:Queue:Telemetry</c>, <see cref="TelemetryJobs"/>): per active workspace, stale Pending control calls
/// are closed as Failed (<see cref="SweepAsync"/>) and old samples are summarised and dropped (<see cref="RetentionAsync"/>). A failure raises the same alert as before, a clean run resolves it, and the first failure is
/// returned to the caller (the loop swallows it because the alert is raised and the next tick retries; the queue rethrows it so the job is retried and, out of attempts, dead-lettered): never silent (rule 8).
/// </summary>
public sealed class TelemetryMaintenancePass(IDbContextFactory<ReleaseDbContext> dbf, TelemetryService telemetry, DeploymentControlService control, SyncAlertWriter alerts, ILogger<TelemetryMaintenancePass> log)
{
    public async Task<Exception?> SweepAsync(CancellationToken stop)
    {
        Exception? first = null;
        await WorkspaceLoop.ForEachAsync(dbf, async ws => first ??= await SweepWorkspaceAsync(ws, stop), stop);
        return first;
    }

    public async Task<Exception?> RetentionAsync(CancellationToken stop)
    {
        Exception? first = null;
        await WorkspaceLoop.ForEachAsync(dbf, async ws => first ??= await RetentionWorkspaceAsync(ws, stop), stop);
        return first;
    }

    /// <summary>Inside the workspace's scope. Returns the failure (already logged and raised), or null.</summary>
    public async Task<Exception?> SweepWorkspaceAsync(string ws, CancellationToken stop)
    {
        try { await control.FailStalePendingAsync(stop); await alerts.ResolveAsync("Deployment", "ControlFailed", "sweeper", stop); return null; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Closing stale control calls failed in workspace {Workspace}", ws);
            await alerts.RaiseAsync("Deployment", "ControlFailed", "sweeper", $"Control calls left pending could not be closed: {ex.GetType().Name}: {ex.Message}", ct: stop);
            return ex;
        }
    }

    public async Task<Exception?> RetentionWorkspaceAsync(string ws, CancellationToken stop)
    {
        try
        {
            var r = await telemetry.RunRetentionAsync(stop);
            if (!r.IsOk) throw new InvalidOperationException(r.Failures.Count > 0 ? r.Failures[0].Message : "retention was refused");
            await alerts.ResolveAsync("Telemetry", "RetentionFailed", "retention", stop);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Telemetry retention failed in workspace {Workspace}", ws);
            await alerts.RaiseAsync("Telemetry", "RetentionFailed", "retention", $"Summarising old telemetry failed: {ex.GetType().Name}: {ex.Message}", ct: stop);
            return ex;
        }
    }
}

/// <summary>
/// Telemetry housekeeping (REOS-111, 112), per workspace: samples past <c>Telemetry:RetentionDays</c> are summarised and dropped each <c>Telemetry:MaintenanceMinutes</c> (default 60), and control calls left
/// Pending by a host that stopped mid-call are closed as Failed every minute. A failure raises <c>Telemetry/RetentionFailed</c> (or the control alert) and is retried next pass. <c>Telemetry:Maintenance:Enabled</c> false stops it.
/// With <c>Jobs:Queue:Telemetry</c> on (REOS-201) the durable queue runs both and this loop does not start.
/// </summary>
public sealed class TelemetryMaintenanceWorker(IDbContextFactory<ReleaseDbContext> dbf, TelemetryMaintenancePass pass, SyncAlertWriter alerts, IConfiguration config,
    TimeProvider time, ILogger<TelemetryMaintenanceWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!config.GetValue("Telemetry:Maintenance:Enabled", true)) return;
        if (TelemetryJobs.OnQueue(config)) return;   // the durable queue runs the sweep and the retention (Jobs:Queue:Telemetry)
        var every = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Telemetry:MaintenanceMinutes", 60), 1, 24 * 60));
        var nextRetention = time.GetUtcNow().AddSeconds(Math.Clamp(config.GetValue("Telemetry:Maintenance:StartDelaySeconds", 30), 0, 3600));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Control:SweepSeconds", 60), 1, 3600)));
        try
        {
            do
            {
                try
                {
                    await WorkspaceLoop.ForEachAsync(dbf, async ws =>
                    {
                        await pass.SweepWorkspaceAsync(ws, stop);
                        if (time.GetUtcNow() < nextRetention) return;
                        await pass.RetentionWorkspaceAsync(ws, stop);
                    }, stop);
                    if (time.GetUtcNow() >= nextRetention) nextRetention = time.GetUtcNow() + every;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Telemetry maintenance failed");
                    using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Telemetry", "RetentionFailed", "maintenance", $"Telemetry maintenance failed: {ex.GetType().Name}: {ex.Message}", ct: stop);
                }
            } while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}

/// <summary>
/// REOS-201, on the durable queue (<c>Jobs:Queue:Telemetry</c>, default off; docs/JOB_QUEUE.md "Adding a service"): two schedules for the default tenant (host-wide work, the pass visits every workspace itself):
/// <c>telemetry.sweep</c> every <c>Control:SweepSeconds</c> (60) and <c>telemetry.retention</c> every <c>Telemetry:MaintenanceMinutes</c> (60). Each type's ceiling of one means two hosts never run the same pass at once. Both are
/// idempotent (a closed call is no longer Pending; retention summarises only what is past the cut-off), which the queue's at-least-once execution needs. <c>Telemetry:Maintenance:Enabled</c> false schedules nothing.
/// </summary>
public static class TelemetryJobs
{
    public const string SweepType = "telemetry.sweep", RetentionType = "telemetry.retention", QueueKey = "Jobs:Queue:Telemetry";
    public static bool OnQueue(IConfiguration config) => config.GetValue(QueueKey, false);
    internal static void Rethrow(Exception? failure) { if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw(); }
}

public sealed class TelemetrySweepHandler(TelemetryMaintenancePass pass) : IJobHandler
{
    public string Type => TelemetryJobs.SweepType;
    public async Task RunAsync(JobContext job, CancellationToken ct) => TelemetryJobs.Rethrow(await pass.SweepAsync(ct));
}

public sealed class TelemetryRetentionHandler(TelemetryMaintenancePass pass) : IJobHandler
{
    public string Type => TelemetryJobs.RetentionType;
    public async Task RunAsync(JobContext job, CancellationToken ct) => TelemetryJobs.Rethrow(await pass.RetentionAsync(ct));
}

public sealed class TelemetryJobSchedules(IConfiguration config) : IJobScheduleSource
{
    public IEnumerable<ScheduleSpec> Schedules() => TelemetryJobs.OnQueue(config) && config.GetValue("Telemetry:Maintenance:Enabled", true)
        ? [new(TenantIds.Default, TelemetryJobs.SweepType, TelemetryJobs.SweepType, TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Control:SweepSeconds", 60), 1, 3600))),
           new(TenantIds.Default, TelemetryJobs.RetentionType, TelemetryJobs.RetentionType, TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Telemetry:MaintenanceMinutes", 60), 1, 24 * 60)))] : [];
}
