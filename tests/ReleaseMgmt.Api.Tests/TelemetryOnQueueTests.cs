using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.JobQueue;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-201: telemetry housekeeping (stale control calls, retention) on the durable queue (<c>Jobs:Queue:Telemetry</c>), through the real host with a frozen clock. The queue is driven by hand
/// (<c>Jobs:Worker:Enabled</c> false keeps the hosted loop out of the way). Key off: nothing is scheduled and the in-process worker is the only owner. Key on: the same stale call is closed by a queued
/// <c>telemetry.sweep</c> job, one job per slot, and a pass that fails is retried by the queue and raises the same alert as the loop (rule 8).
/// </summary>
public class TelemetryOnQueueTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-14T12:00:00Z");

    private static async Task<(ApiFactory F, FakeTimeProvider Clock)> Start(bool queue)
    {
        var clock = new FakeTimeProvider(T0);
        var f = new ApiFactory(settings: new Dictionary<string, string> { ["Jobs:Queue:Telemetry"] = queue ? "true" : "false", ["Jobs:Worker:Enabled"] = "false", ["Telemetry:Maintenance:Enabled"] = "true" }) { Clock = clock };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var env = JsonDocument.Parse(await (await rte.PostAsJsonAsync("/api/v1/environments", new { name = "Staging", kind = "Staging" })).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
        var now = T0.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"); var old = T0.AddMinutes(-10).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        Sql(f, $@"INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv1','payments-api','Payments API','{now}');
                 INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseVersion,State,StartedAt,CreatedAt,UpdatedAt) VALUES('d1','ci-1','sv1','{env}','1.0','Running','{old}','{old}','{old}');
                 INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt) VALUES('lost','d1','Pause','Manual',(SELECT Id FROM Users WHERE Email='rte@x.com'),'{old}')");
        return (f, clock);
    }

    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));

    [Fact]
    public async Task With_the_key_off_nothing_is_scheduled_and_nothing_is_queued()
    {
        var (f, _) = await Start(queue: false);
        using var _ = f;
        await f.Services.GetRequiredService<JobRunner>().EnsureSchedulesAsync();
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM JobSchedules WHERE Name LIKE 'telemetry.%'"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM Jobs"));
        Assert.Equal("Pending", Scalar(f, "SELECT Status FROM DeploymentControlActions WHERE Id='lost'"));   // only the in-process loop (its own tests) closes it
    }

    [Fact]
    public async Task With_the_key_on_a_queued_sweep_closes_the_stale_call_once_per_slot_and_retention_runs_on_its_own_schedule()
    {
        var (f, clock) = await Start(queue: true);
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        await runner.EnsureSchedulesAsync();
        Assert.Equal(60, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='telemetry.sweep'"));
        Assert.Equal(3600, Count(f, "SELECT IntervalSeconds FROM JobSchedules WHERE Name='telemetry.retention'"));
        Assert.Equal("default", Scalar(f, "SELECT TenantId FROM JobSchedules WHERE Name='telemetry.sweep'"));   // host-wide work: the default tenant

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(2, await runner.RunOnceAsync());                                                          // a new schedule's first slot is due at once: the sweep and the retention each run
        Assert.Equal("Failed", Scalar(f, "SELECT Status FROM DeploymentControlActions WHERE Id='lost'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE Kind='ControlFailed' AND IsResolved=0"));
        Assert.Equal("Done", Scalar(f, "SELECT Status FROM Jobs WHERE Type='telemetry.sweep'"));
        Assert.Equal(0, await runner.RunOnceAsync());                                                          // looking again in the same slot queues nothing
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='telemetry.sweep'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='telemetry.retention' AND Status='Done'"));

        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(2, await runner.RunOnceAsync());                                                          // a missed stretch fires once per schedule, not once per missed slot
        Assert.Equal(2, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='telemetry.retention' AND Status='Done'"));
        Assert.Equal(2, Count(f, "SELECT COUNT(*) FROM Jobs WHERE Type='telemetry.sweep' AND Status='Done'"));
    }

    [Fact]
    public async Task A_sweep_that_fails_is_retried_by_the_queue_and_raises_the_same_alert_and_a_clean_sweep_resolves_it()
    {
        var (f, clock) = await Start(queue: true);
        using var _ = f;
        var runner = f.Services.GetRequiredService<JobRunner>();
        await runner.EnsureSchedulesAsync();
        Scalar(f, "ALTER TABLE DeploymentControlActions RENAME TO DeploymentControlActionsAway");                // the table is gone: every sweep throws
        clock.Advance(TimeSpan.FromSeconds(60));
        await runner.RunOnceAsync();
        Assert.Equal("Retrying", Scalar(f, "SELECT Status FROM Jobs WHERE Type='telemetry.sweep'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Deployment' AND Kind='ControlFailed' AND IsResolved=0"));   // the alert the in-process loop raises

        Scalar(f, "ALTER TABLE DeploymentControlActionsAway RENAME TO DeploymentControlActions");
        clock.Advance(TimeSpan.FromSeconds(30));                                                                // past the 10 s backoff
        await runner.RunOnceAsync();
        Assert.Equal("Done", Scalar(f, "SELECT Status FROM Jobs WHERE Type='telemetry.sweep' ORDER BY CreatedAt LIMIT 1"));
        Assert.Equal("Failed", Scalar(f, "SELECT Status FROM DeploymentControlActions WHERE Id='lost'"));
    }
}
