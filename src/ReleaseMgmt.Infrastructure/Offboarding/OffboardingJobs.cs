using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;

namespace ReleaseMgmt.Infrastructure.Offboarding;

/// <summary>REOS-205: renders one tenant export on the durable queue and proves it (docs/OFFBOARDING.md). The job belongs to the exporting tenant. A deterministic failure (a stored file that is missing or altered, a check import that did not match) is recorded as a Failed export with an alert and the job ends Done; only a crash or a stall is the queue's to retry, and when attempts run out the export row is marked Failed too.</summary>
public sealed class TenantExportHandler(OffboardingService service) : IJobHandler
{
    public string Type => OffboardingService.ExportJob;
    public Task RunAsync(JobContext job, CancellationToken ct) => service.RunExportAsync(job.String("exportId") ?? throw new JobRetryException("The job names no export", permanent: true), ct);
    public Task OnDeadLetterAsync(JobContext job, string reason, CancellationToken ct) =>
        job.String("exportId") is { } id ? service.MarkExportFailedAsync(id, $"The export was interrupted {job.Attempt} time(s) and is out of attempts: {reason}", ct) : Task.CompletedTask;
}

/// <summary>REOS-205: the deletion. Owned by the default tenant (host-wide work: the purge must not delete its own job row), queued at the recorded request to run at the earliest date, and re-queued hourly by the maintenance pass while a request is due. The service re-checks the retention period and the legal holds itself: a refusal is a normal end (nothing changed), a failure is retried with backoff and ends as a dead letter with an alert.</summary>
public sealed class TenantDeleteHandler(OffboardingService service) : IJobHandler
{
    public string Type => OffboardingService.DeleteJob;
    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var id = job.String("offboardingId") ?? throw new JobRetryException("The job names no offboarding", permanent: true);
        var outcome = await service.ExecuteDeletionAsync(id, ct);
        if (outcome.Result == "Failed") throw new JobRetryException(outcome.Message);
    }
}

/// <summary>REOS-205: hourly housekeeping, host-wide: queues due deletions, re-queues exports that lost their job, expires exports past their download window, purges audit data after its retention (never under a hold), and checks that backups made before a deletion have aged out (an alert when one has not). Only scheduled with <c>Offboarding:Enabled</c>.</summary>
public sealed class OffboardingMaintenanceHandler(OffboardingService service) : IJobHandler, IJobScheduleSource
{
    public string Type => OffboardingService.MaintenanceJob;
    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var report = await service.RunMaintenanceAsync(ct);
        if (report.Problems.Count > 0) throw new JobRetryException("Offboarding maintenance found problems: " + string.Join("; ", report.Problems.Take(3)));
    }
    public IEnumerable<ScheduleSpec> Schedules() => service.Options.Enabled ? [new(TenantIds.Default, OffboardingService.MaintenanceJob, OffboardingService.MaintenanceJob, TimeSpan.FromHours(1))] : [];
}
