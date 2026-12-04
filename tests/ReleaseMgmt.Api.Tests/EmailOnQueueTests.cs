using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.JobQueue;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-201: the email sender on the durable queue (<c>Jobs:Queue:Email</c>), through the real host with the fake provider and a frozen clock. The queue is driven by hand (<c>Jobs:Worker:Enabled</c> false keeps the hosted
/// loop out of the way). With the key off nothing is scheduled; with it on the same mail is sent by a queued <c>email.pass</c> job, one job per poll slot however many times anyone looks, and a pass that fails is retried by the
/// queue and still raises the same "email-worker" alert (rule 8).
/// </summary>
public class EmailOnQueueTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-27T12:00:00Z");
    private static readonly (string, string)[] Base =
    [
        ("Notifications:Smtp:Enabled", "true"), ("Notifications:Email:From:Address", "releaseos@example.com"), ("Notifications:Email:Smtp:Host", "smtp.example.com"), ("Notifications:Email:PollSeconds", "30"),
        ("Notifications:Email:DigestHourUtc", "23"), ("App:PublicBaseUrl", "https://releaseos.example.com"), ("Jobs:Worker:Enabled", "false"), ("Notifications:Email:Worker:Enabled", "true"),
    ];

    private static async Task<(ApiFactory F, FakeTimeProvider Clock, string RteId)> Start(bool queue)
    {
        var clock = new FakeTimeProvider(T0);
        var settings = Base.Append(("Jobs:Queue:Email", queue ? "true" : "false")).ToDictionary(s => s.Item1, s => s.Item2);
        var f = new ApiFactory(settings: settings) { Clock = clock };
        await As(f, Roles.RTE, "rte@x.com");
        return (f, clock, UserId(f, "rte@x.com"));
    }

    private static async Task Notify(ApiFactory f, string userId)
    {
        using var _ = WorkspaceScope.Enter("default");
        await f.Services.GetRequiredService<INotifier>().NotifyAsync(new NotificationRequest(userId, "ApprovalRequested", "Approval", "a1", "Something happened", 0));
    }

    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));

    [Fact]
    public async Task With_the_key_off_nothing_is_scheduled_and_nothing_is_queued()
    {
        var (f, _, rte) = await Start(queue: false);
        using var _ = f;
        await Notify(f, rte);
        await f.Services.GetRequiredService<JobRunner>().EnsureSchedulesAsync();
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM JobSchedules"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM Jobs"));
        // (the in-process loop sends the mail, as it always did: its own tests; here nobody schedules or queues anything)
    }

    [Fact]
    public async Task With_the_key_on_a_queued_pass_sends_the_mail_once_per_slot()
    {
        var (f, clock, rte) = await Start(queue: true);
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        await Notify(f, rte);
        Assert.Equal("Pending", Scalar(f, "SELECT Status FROM EmailOutbox"));   // with the key on the in-process loop is not started, so only the queue can send it

        await runner.EnsureSchedulesAsync();
        Assert.Equal(30, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='email.pass'"));
        Assert.Equal(1, await runner.RunOnceAsync());                                                          // the slot's job runs the pass
        Assert.Equal("Sent", Scalar(f, "SELECT Status FROM EmailOutbox"));
        Assert.Single(f.EmailProvider.Sent);
        Assert.Equal("Done", Scalar(f, "SELECT Status FROM Jobs WHERE Type='email.pass'"));

        Assert.Equal(0, await runner.RunOnceAsync());                                                          // looking again in the same slot queues nothing
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='email.pass'"));
        await Notify(f, rte);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, await runner.RunOnceAsync());                                                          // the next slot, the next pass
        Assert.Equal(2, f.EmailProvider.Sent.Count);
        Assert.Equal(2, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='email.pass'"));
    }

    [Fact]
    public async Task A_pass_that_fails_is_retried_by_the_queue_and_raises_the_same_alert_and_a_clean_pass_resolves_it()
    {
        var (f, clock, rte) = await Start(queue: true);
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        await Notify(f, rte);
        await runner.EnsureSchedulesAsync();
        Scalar(f, "ALTER TABLE EmailOutbox RENAME TO EmailOutboxAway");                                         // the sender's table is gone: every pass throws
        await runner.RunOnceAsync();
        Assert.Equal("Retrying", Scalar(f, "SELECT Status FROM Jobs WHERE Type='email.pass'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='DeliveryFailed' AND IsResolved=0"));   // the same alert the in-process loop raises
        Scalar(f, "ALTER TABLE EmailOutboxAway RENAME TO EmailOutbox");
        clock.Advance(TimeSpan.FromMinutes(1));
        await runner.RunOnceAsync();
        Assert.Equal("Sent", Scalar(f, "SELECT Status FROM EmailOutbox"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='DeliveryFailed' AND IsResolved=1"));
    }
}
