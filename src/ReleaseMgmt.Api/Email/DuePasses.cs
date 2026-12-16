using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Email;

/// <summary>
/// REOS-201: ONE pass of a "run what is due in every workspace" clock, shared by the in-process loop and the durable queue so the two cannot drift. In each active workspace it runs the service's own <c>RunDueAsync</c> (which claims
/// a send by a unique key and a lease, so two hosts never build one twice). A workspace that fails does not stop the others: its failure is logged and raised as a <c>Notifications/DeliveryFailed</c> alert keyed to the workspace
/// (never silent, rule 8) and the FIRST failure is returned, so the loop ignores it (the next poll is the retry) and the queue rethrows it (retry with backoff, and out of attempts a dead letter). A clean workspace resolves its alert.
/// In-process the loop remembers which workspaces failed; on the queue the pass may run on another host than the one that raised the alert, so it resolves against the table every time (<paramref name="durable"/>).
/// </summary>
public abstract class DueWorkspacePass(IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, ILogger log, string what, string keyPrefix)
{
    private readonly HashSet<string> _failing = [];

    protected abstract Task RunDueAsync(CancellationToken ct);

    public async Task<Exception?> RunAsync(bool durable, CancellationToken stop)
    {
        Exception? first = null;
        IReadOnlyList<string> workspaces;
        try { workspaces = await WorkspaceLoop.ActiveAsync(dbf, stop); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "{What} could not list the workspaces", what); return ex; }
        foreach (var ws in workspaces)
        {
            stop.ThrowIfCancellationRequested();
            using var scope = WorkspaceScope.Enter(ws);
            try
            {
                await RunDueAsync(stop);
                if (_failing.Remove(ws) || durable) await alerts.ResolveAsync("Notifications", "DeliveryFailed", keyPrefix + ws, stop);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _failing.Add(ws);
                first ??= ex;
                log.LogError(ex, "{What} failed a pass in workspace {Workspace}", what, ws);
                try { await alerts.RaiseAsync("Notifications", "DeliveryFailed", keyPrefix + ws, $"{what} stopped a pass: {ex.GetType().Name}: {ex.Message}", ct: stop); }
                catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "{What}: the failure could not be raised as an alert", what); }
            }
        }
        return first;
    }

    public static void Rethrow(Exception? failure) { if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw(); }
}

public sealed class ExecDigestPass(ExecDigestService digest, IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, ILogger<ExecDigestPass> log)
    : DueWorkspacePass(dbf, alerts, log, "The executive digest", "exec-digest-worker:")
{
    protected override Task RunDueAsync(CancellationToken ct) => digest.RunDueAsync(ct);
}

public sealed class ScheduledReportPass(ScheduledReportService reports, IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, ILogger<ScheduledReportPass> log)
    : DueWorkspacePass(dbf, alerts, log, "Scheduled reports", "scheduled-report-worker:")
{
    protected override Task RunDueAsync(CancellationToken ct) => reports.RunDueAsync(ct);
}

/// <summary>
/// REOS-201, the executive digest clock on the durable queue (<c>Jobs:Queue:ExecDigest</c>, default off): one <c>digest.exec</c> job per <c>Notifications:ExecDigest:PollSeconds</c> slot, default tenant, ceiling one. Nothing is scheduled while
/// email is off or <c>Notifications:ExecDigest:Worker:Enabled</c> is false, exactly as the loop does nothing then. Idempotent: the digest's claim row (unique key plus lease) decides who builds a digest.
/// </summary>
public sealed class ExecDigestJobHandler(ExecDigestPass pass, EmailOptions email, ExecDigestOptions options, IConfiguration config) : IJobHandler, IJobScheduleSource
{
    public string Type => SchedulerQueueKeys.ExecDigestType;
    public async Task RunAsync(JobContext job, CancellationToken ct) => DueWorkspacePass.Rethrow(await pass.RunAsync(durable: true, ct));
    public IEnumerable<ScheduleSpec> Schedules() => SchedulerQueueKeys.On(config, SchedulerQueueKeys.ExecDigest) && email.Enabled && options.WorkerEnabled ? [new(TenantIds.Default, Type, Type, options.Poll)] : [];
}

/// <summary>REOS-201, scheduled reports on the durable queue (<c>Jobs:Queue:ScheduledReports</c>, default off): one <c>reports.scheduled</c> job per <c>Notifications:ScheduledReports:PollSeconds</c> slot; otherwise as <see cref="ExecDigestJobHandler"/>.</summary>
public sealed class ScheduledReportJobHandler(ScheduledReportPass pass, EmailOptions email, ScheduledReportOptions options, IConfiguration config) : IJobHandler, IJobScheduleSource
{
    public string Type => SchedulerQueueKeys.ScheduledReportsType;
    public async Task RunAsync(JobContext job, CancellationToken ct) => DueWorkspacePass.Rethrow(await pass.RunAsync(durable: true, ct));
    public IEnumerable<ScheduleSpec> Schedules() => SchedulerQueueKeys.On(config, SchedulerQueueKeys.ScheduledReports) && email.Enabled && options.WorkerEnabled ? [new(TenantIds.Default, Type, Type, options.Poll)] : [];
}
