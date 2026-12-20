using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.GitHub.Protection;

/// <summary>
/// REOS-201, the GitHub deployment-protection pass on the durable queue (<c>Jobs:Queue:GitHub</c>, default off): one <c>github.protection</c> job per <c>GitHubProtection:IntervalSeconds</c> (30) slot for the default tenant; the type's
/// ceiling of one means two hosts never judge the same held deployment at once. The payload is empty (the App's credentials come from the per-tenant secret store). The pass is idempotent: a held deployment is judged again from its
/// gate and an answered decision is not sent twice (the decision row records the callback). A failing pass raises the loop's own <c>SyncEngine/Stalled</c> alert keyed "github-protection", is rethrown for the queue's retry and dead letter,
/// and a clean pass resolves it (rule 8). GitHub's inbound events are applied by the inbound receiver in the request, so they are not a loop and stay there.
/// </summary>
public sealed class GitHubProtectionJobHandler(GitHubProtectionPass pass, SyncAlertWriter alerts, GitHubProtectionOptions options, IConfiguration config, Microsoft.Extensions.Logging.ILogger<GitHubProtectionJobHandler> log, InstallationFanOut? fanOut = null) : IJobHandler, IJobScheduleSource
{
    public const string JobType = "github.protection";
    public string Type => JobType;
    public IEnumerable<ScheduleSpec> Schedules() => DeliveryQueue.On(config, DeliveryQueue.GitHub) ? [new(TenantIds.Default, JobType, JobType, options.Interval)] : [];

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        if (fanOut is not null)   // REOS-228: one job per GitHub App installation account (the fan-out raises and resolves the alerts, naming the installation)
        {
            await fanOut.RunAsync(job, new InstallationPass(JobType, "deployment protection", "SyncEngine", "Stalled", GitHubProtectionWorker.StallKey, fanOut.ByGitHubAccountAsync,
                (u, c) => pass.RunWorkspaceAsync(u.Unit, c)), ct);
            return;
        }
        try
        {
            await pass.RunAsync(ct);
            using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("SyncEngine", "Stalled", GitHubProtectionWorker.StallKey, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "The deployment protection pass failed");
            try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("SyncEngine", "Stalled", GitHubProtectionWorker.StallKey, $"The deployment protection pass failed: {ex.GetType().Name}", ct: ct); }
            catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The deployment protection failure could not be raised as an alert"); }
            throw;
        }
    }
}
