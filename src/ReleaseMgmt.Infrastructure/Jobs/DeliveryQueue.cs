using Microsoft.Extensions.Configuration;

namespace ReleaseMgmt.Infrastructure.JobQueue;

/// <summary>
/// REOS-201 (group B: delivery and write-back workers): the <c>Jobs:Queue:*</c> keys of the services that send things out or write back to another system, and the one helper they share. Each key is default OFF: the in-process
/// loop keeps running, unchanged, until its key is turned on (docs/JOB_QUEUE.md, "Delivery and write-back workers"). The keys are read straight from configuration (as <c>Jobs:Queue:Microsoft365</c> is) so adding one touches no record.
/// </summary>
public static class DeliveryQueue
{
    public const string WebhooksOut = "Jobs:Queue:WebhooksOut", WebhooksIn = "Jobs:Queue:WebhooksIn", Jira = "Jobs:Queue:Jira", ServiceNow = "Jobs:Queue:ServiceNow",
        GitHub = "Jobs:Queue:GitHub", Backup = "Jobs:Queue:Backup", AuditSeal = "Jobs:Queue:AuditSeal";

    public static readonly string[] Keys = [WebhooksOut, WebhooksIn, Jira, ServiceNow, GitHub, Backup, AuditSeal];

    /// <summary>True when the key is the word <c>true</c> (any case). Anything else, or nothing, leaves the service in-process.</summary>
    public static bool On(IConfiguration c, string key) => string.Equals(c[key], "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when any group-B service runs on the queue; the hosted worker then starts by default (<c>Jobs:Worker:Enabled</c> still overrides).</summary>
    public static bool AnyOn(IConfiguration c) => Keys.Any(k => On(c, k));

    /// <summary>Throws <paramref name="failure"/> with its original stack, so a pass that collected a failure hands it to the queue's retry and dead letter.</summary>
    public static void Rethrow(Exception? failure) { if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw(); }
}
