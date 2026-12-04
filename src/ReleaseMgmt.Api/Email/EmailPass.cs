using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Api.Email;

/// <summary>
/// REOS-167 / REOS-201: ONE pass of the email sender, shared by the in-process loop (<see cref="EmailDeliveryWorker"/>) and the durable queue (<see cref="EmailPassHandler"/>), so the two cannot drift. A pass queues each
/// workspace's daily digests once the hour has come, sends what is due (a full batch means more may be due), and once an hour prunes finished messages past retention. A failed pass raises a host-wide
/// <c>Notifications/DeliveryFailed</c> alert keyed "email-worker" and rethrows (the loop retries after its poll; the queue retries with backoff); a clean pass resolves the alert (rule 8).
/// </summary>
public sealed class EmailPass(EmailDeliveryProcessor processor, EmailDigestService digest, IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, EmailOptions options, TimeProvider time, ILogger<EmailPass> log)
{
    private DateTime _nextPrune;
    private bool _failing;
    private bool _started;

    public async Task RunAsync(CancellationToken stop)
    {
        if (!_started) { _nextPrune = time.GetUtcNow().UtcDateTime; _started = true; }
        try
        {
            await WorkspaceLoop.ForEachAsync(dbf, async _ => await digest.QueueAsync(stop), stop);
            while (await processor.ProcessDueAsync(stop) >= options.Batch) { }   // a full batch: more may be due
            if (time.GetUtcNow().UtcDateTime >= _nextPrune)
            {
                await WorkspaceLoop.ForEachAsync(dbf, async _ => await processor.PruneAsync(stop), stop);
                _nextPrune = time.GetUtcNow().UtcDateTime.AddHours(1);
            }
            if (_failing) { using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Notifications", "DeliveryFailed", "email-worker", stop); _failing = false; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _failing = true;
            log.LogError(ex, "The email sender failed");
            try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Notifications", "DeliveryFailed", "email-worker", $"The email sender stopped a pass: {ex.GetType().Name}: {ex.Message}", ct: stop); }
            catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The email sender's failure could not be raised as an alert"); }
            throw;
        }
    }
}

/// <summary>
/// REOS-201: the email sender on the durable queue (<c>Jobs:Queue:Email</c>). A schedule queues one <c>email.pass</c> job per <c>Notifications:Email:PollSeconds</c> slot for the default tenant (host-wide work); the type's ceiling
/// of one means two hosts never run a pass at the same time, which the in-process loop could not promise. The pass itself, the outbox row states, the backoff and the alerts are the existing ones. Nothing is scheduled while
/// email is off (<c>Notifications:Smtp:Enabled</c>), exactly as the in-process loop does nothing then. Mail queued between slots waits for the next slot (at most the poll interval).
/// </summary>
public sealed class EmailPassHandler(EmailPass pass, EmailOptions options, JobOptions jobs) : IJobHandler, IJobScheduleSource
{
    public string Type => JobOptions.EmailPass;
    public Task RunAsync(JobContext job, CancellationToken ct) => pass.RunAsync(ct);
    public IEnumerable<ScheduleSpec> Schedules() => jobs.QueueEmail && options.Enabled && options.WorkerEnabled ? [new(TenantIds.Default, JobOptions.EmailPass, JobOptions.EmailPass, options.Poll)] : [];
}
