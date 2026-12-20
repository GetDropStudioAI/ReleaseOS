using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Jobs;

public static class JobQueueRegistration
{
    /// <summary>
    /// REOS-201: the durable job queue (docs/JOB_QUEUE.md): options, this process's worker identity, the queue service, the runner and its hosted worker, and the queue's own housekeeping job. A service moves onto the queue by
    /// registering an <see cref="IJobHandler"/> (and an <see cref="IJobScheduleSource"/> if it repeats) and being switched with its <c>Jobs:Queue:*</c> key; the email sender and the export renderer are the first two. The worker
    /// starts only when something runs on the queue (<c>Jobs:Worker:Enabled</c> overrides). Needs the DbContext factory, TimeProvider and the alert writer registered first.
    /// </summary>
    public static IServiceCollection AddJobQueue(this IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(JobOptions.From(config));
        services.TryAddSingleton(JobWorkerIdentity.ForThisProcess());
        services.TryAddSingleton<SyncAlertWriter>();
        services.TryAddSingleton<JobQueueService>();
        services.TryAddSingleton<InstallationFanOut>();   // REOS-228: per-installation fan-out of the four integration passes
        services.TryAddSingleton<JobsMaintenanceHandler>();
        services.AddSingleton<IJobHandler>(sp => sp.GetRequiredService<JobsMaintenanceHandler>());
        services.AddSingleton<IJobScheduleSource>(sp => sp.GetRequiredService<JobsMaintenanceHandler>());
        // REOS-228 (Q-201n): the installation keys of the Jira, ServiceNow, GitHub write-back and webhook delivery handlers, so Jobs:InstallationMax applies to them
        foreach (var key in IntegrationInstallationKeys.All) services.AddSingleton(key);
        services.TryAddSingleton<JobRunner>();
        services.AddHostedService<JobWorker>();
        return services;
    }
}
