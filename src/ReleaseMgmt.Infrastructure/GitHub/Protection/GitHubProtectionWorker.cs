using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.GitHub.Protection;

/// <summary>
/// One pass over every workspace whose <c>deployment-gate</c> module is on: held deployments are judged again and unanswered decisions are sent. A workspace with the module off, or an App that is not Active, does nothing. A failure in
/// one workspace does not stop the next; the first failure is rethrown afterwards, so the loop's stall alert sees it: never silent (rule 8).
/// </summary>
public sealed class GitHubProtectionPass(GitHubProtectionDecisionService service, IModuleGate modules, IDbContextFactory<ReleaseDbContext> dbf, ILogger<GitHubProtectionPass> log)
{
    public async Task RunAsync(CancellationToken ct)
    {
        Exception? first = null;
        foreach (var ws in await WorkspaceLoop.ActiveAsync(dbf, ct))
        {
            ct.ThrowIfCancellationRequested();
            try { await RunWorkspaceAsync(ws, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The deployment protection pass failed for workspace {Workspace}", ws); first ??= ex; }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    /// <summary>REOS-228: the pass of one workspace (a no-op with the module off), what a per-installation job runs for each workspace of its installation.</summary>
    public async Task RunWorkspaceAsync(string ws, CancellationToken ct)
    {
        if (!await modules.IsEnabledAsync(ws, ModuleKeys.DeploymentGate, ct)) return;
        using (WorkspaceScope.Enter(ws)) await service.RunOnceAsync(ct);
    }
}

/// <summary>Every <c>GitHubProtection:IntervalSeconds</c> (30) looks at held deployments again, so a deployment is approved soon after its gate is Certified. A pass that throws is logged and raised as a host-wide <c>SyncEngine/Stalled</c> alert keyed "github-protection" and tried again; a clean pass resolves it.</summary>
public sealed class GitHubProtectionWorker(GitHubProtectionPass pass, SyncAlertWriter alerts, TimeProvider time, GitHubProtectionOptions options, ILogger<GitHubProtectionWorker> log, Microsoft.Extensions.Configuration.IConfiguration? config = null) : BackgroundService
{
    public const string StallKey = "github-protection";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var outerLoopHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: the outer loop works across tenants (host role on Postgres); per workspace it enters that workspace, and so its tenant
        if (config is not null && JobQueue.DeliveryQueue.On(config, JobQueue.DeliveryQueue.GitHub)) return;   // REOS-201: the durable queue runs the pass (Jobs:Queue:GitHub)
        var failing = false;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(7), time, stop);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await pass.RunAsync(stop);
                    if (failing) { using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("SyncEngine", "Stalled", StallKey, stop); failing = false; }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failing = true;
                    log.LogError(ex, "The deployment protection pass failed");
                    try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("SyncEngine", "Stalled", StallKey, $"The deployment protection pass failed: {ex.GetType().Name}", ct: stop); }
                    catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The deployment protection failure could not be raised as an alert"); }
                }
                await Task.Delay(options.Interval, time, stop);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
