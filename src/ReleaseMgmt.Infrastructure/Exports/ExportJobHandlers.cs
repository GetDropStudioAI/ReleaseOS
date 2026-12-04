using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;

namespace ReleaseMgmt.Infrastructure.Exports;

/// <summary>
/// REOS-201: renders one export on the durable queue (<c>Jobs:Queue:Exports</c>). The payload names the export row and its workspace; the render is the existing <see cref="ExportWorker"/>'s, unchanged. It is safe to run twice:
/// the file is written under a temporary name and moved into place, and the job's hash is computed over the final bytes, so a render that died half way and is picked up by another worker starts clean. A render that fails (a
/// missing train, a licence problem) is already recorded as a Failed export with its alert, exactly as before, so the queue job ends Done; only a crash or a stall is the queue's to retry, and when its attempts
/// (<c>Exports:MaxAttempts</c>) are used up the export row is marked Failed too (<see cref="OnDeadLetterAsync"/>).
/// </summary>
public sealed class ExportRenderHandler(ExportService jobs, ExportWorker worker) : IJobHandler
{
    public string Type => JobOptions.ExportRender;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var (id, workspace) = Read(job);
        using (WorkspaceScope.Enter(workspace))
        {
            if (await jobs.ClaimByIdAsync(id, ct) is not { } export) return;   // finished or removed meanwhile
            await worker.RenderClaimedAsync(export, ct);
        }
    }

    public async Task OnDeadLetterAsync(JobContext job, string reason, CancellationToken ct)
    {
        var (id, workspace) = Read(job);
        using (WorkspaceScope.Enter(workspace)) await jobs.FailAsync(id, $"The export was interrupted {job.Attempt} time(s) (server stopped or the job stalled) and is out of attempts", ct);
    }

    private static (string Id, string Workspace) Read(JobContext job) =>
        (job.String("exportJobId") ?? throw new JobRetryException("The job names no export", permanent: true), job.String("workspaceId") ?? WorkspaceIds.Default);
}

/// <summary>REOS-201: the retention purge (files past <c>Exports:RetentionDays</c>) and the sweep of abandoned temporary files, hourly, host-wide. Only scheduled while exports run on the queue.</summary>
public sealed class ExportMaintenanceHandler(ExportWorker worker, ExportOptions options) : IJobHandler, IJobScheduleSource
{
    public string Type => JobOptions.ExportMaintenance;
    public Task RunAsync(JobContext job, CancellationToken ct) => worker.MaintainAsync(ct);
    public IEnumerable<ScheduleSpec> Schedules() => options.UseJobQueue ? [new(TenantIds.Default, JobOptions.ExportMaintenance, JobOptions.ExportMaintenance, ExportOptions.PurgeInterval)] : [];
}
