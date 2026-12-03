using ReleaseMgmt.Domain.Common;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Email;

/// <summary>
/// REOS-217: the clock of scheduled reports. Every <c>Notifications:ScheduledReports:PollSeconds</c> it runs <see cref="ScheduledReportService.RunDueAsync"/> in each workspace: claim each active schedule's send if its time has come, build what is
/// due. A workspace that fails does not stop the others; its failure is logged and raised as a <c>Notifications/DeliveryFailed</c> alert keyed to the workspace (never silent), and resolved by its next clean pass.
/// <b>With email off it does nothing at all</b> (no query, no alert), as with <c>Notifications:ScheduledReports:Worker:Enabled</c> false (tests that drive the service with a frozen clock). Two hosts may both run it: the claim row's unique key decides
/// who builds a send, and a lease lets the other take over a dead host's.
/// </summary>
public sealed class ScheduledReportWorker(ScheduledReportService reports, IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, EmailOptions email, ScheduledReportOptions options, TimeProvider time, ILogger<ScheduledReportWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!email.Enabled || !options.WorkerEnabled) return;
        var failing = new HashSet<string>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                IReadOnlyList<string> workspaces;
                try { workspaces = await WorkspaceLoop.ActiveAsync(dbf, stop); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Scheduled reports could not list the workspaces"); workspaces = []; }
                foreach (var ws in workspaces)
                {
                    using var scope = WorkspaceScope.Enter(ws);
                    try
                    {
                        await reports.RunDueAsync(stop);
                        if (failing.Remove(ws)) await alerts.ResolveAsync("Notifications", "DeliveryFailed", "scheduled-report-worker:" + ws, stop);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failing.Add(ws);
                        log.LogError(ex, "The scheduled report pass failed in workspace {Workspace}", ws);
                        try { await alerts.RaiseAsync("Notifications", "DeliveryFailed", "scheduled-report-worker:" + ws, $"Scheduled reports stopped a pass: {ex.GetType().Name}: {ex.Message}", ct: stop); }
                        catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The scheduled report failure could not be raised as an alert"); }
                    }
                }
                try { await Task.Delay(options.Poll, time, stop); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
