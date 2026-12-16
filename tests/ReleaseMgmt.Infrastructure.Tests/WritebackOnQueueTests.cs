using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Sync;
using static ReleaseMgmt.Infrastructure.Tests.SyncTestKit;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-201 group B: the Jira and ServiceNow write-back passes on the durable queue (<c>Jobs:Queue:Jira</c>, <c>Jobs:Queue:ServiceNow</c>), against the recorded fake Jira (no socket is opened). Two hosts are two
/// <see cref="JobRunner"/>s with their own <see cref="JobQueueService"/> over one database file. The proofs: nothing is scheduled with the key off; with it on a slot's job runs once on any number of hosts and writes
/// exactly what the in-process pass writes; a job claimed a second time after its host died writes nothing again (the ledger is the idempotency); a failing pass raises the loop's own <c>SyncEngine/Stalled</c> alert
/// and is retried; and no job carries a secret.
/// </summary>
public sealed class WritebackOnQueueTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private static readonly Actor Rte = new("rte");
    private const string T0 = "2026-12-02T10:00:00Z";

    private sealed class Host(JobQueueService queue, JobRunner runner)
    {
        public JobQueueService Queue => queue;
        public JobRunner Runner => runner;
    }

    private sealed class Kit
    {
        public required Env E { get; init; }
        public required IJobHandler Handler { get; init; }
        public RecordedJira? Jira { get; init; }
        public JiraWritebackService? JiraSvc { get; init; }
        public List<Host> Hosts { get; } = [];
        public Host AddHost(string id)
        {
            var jobOptions = JobOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Worker:Enabled"] = "true", ["Jobs:MaxAttempts"] = "3", ["Jobs:LeaseSeconds"] = "60" }).Build());
            var services = new ServiceCollection(); services.AddSingleton(Handler);
            var queue = new JobQueueService(E.Db, E.Time, jobOptions, E.Alerts, services.BuildServiceProvider(), NullLogger<JobQueueService>.Instance);
            var runner = new JobRunner(queue, [Handler], [(IJobScheduleSource)Handler], jobOptions, new JobWorkerIdentity(id), E.Time, NullLogger<JobRunner>.Instance);
            var h = new Host(queue, runner); Hosts.Add(h); return h;
        }
        public Task RaceAsync() => Task.WhenAll(Hosts.Select(h => Task.Run(() => h.Runner.RunOnceAsync())));
        public int Writes => Jira!.Writes.Count();
    }

    private Kit NewJira(bool queueOn = true)
    {
        var cfg = new Dictionary<string, string?> { [JiraWritebackConfig.ClientIdKey] = "client-1", [JiraWritebackConfig.ClientSecretKey] = "client-secret-xyz", [JiraWritebackConfig.AuthKey] = JiraWritebackConfig.ApiToken, ["Sync:TimeoutSeconds"] = "5" };
        if (queueOn) cfg[DeliveryQueue.Jira] = "true";
        var e = NewEnv(fx, T0, cfg, serviceNow: false, jira: true);
        var jira = new RecordedJira();
        var http = new FakeHttpFactory(jira);
        var oauth = new JiraOAuth(http, e.Creds, e.Options, e.Time, e.Config, new TestEnv());
        var writers = new JiraWriterFactory(http, e.Creds, e.Options, e.Time, new TestEnv(), e.Config, oauth);
        var svc = new JiraWritebackService(e.Db, e.Time, writers, e.Creds, e.Alerts, e.Sink, e.Config, new PublicLinks("https://releaseos.example.com"), NullLogger<JiraWritebackService>.Instance, e.Realtime);
        e.Creds.Items[ExternalKeys.JiraWriteSlot] = new ConnectorCredentials(ConnectorCredentials.ApiToken, "rae@example.com", Secret);
        e.Sql("INSERT INTO ReleaseVersions(Id,Name,CreatedAt) VALUES('v1','4.5.0',?)", T0);
        e.Sql("INSERT INTO ReleaseTypes(Id,Name) VALUES('ty1','CERT')");
        e.Sql("UPDATE ReleaseTrains SET ReleaseTypeId='ty1', ReleaseVersionId='v1' WHERE Id='t1'");
        e.AddJiraLink("l1", "PAY-12"); e.AddJiraLink("l2", "PAY-13", entityId: "p2");
        var handler = new JiraWritebackJobHandler(svc, new WritebackPass(e.Db, e.Alerts, NullLogger<WritebackPass>.Instance), e.Config);
        return new Kit { E = e, Handler = handler, Jira = jira, JiraSvc = svc };
    }

    private static string Text(Env e, string sql, params object?[] p) => Convert.ToString(e.Query(sql, p)[0][0]) ?? "";

    private static async Task EnableAsync(Kit k) => Assert.True((await k.JiraSvc!.SaveSettingsAsync(true, false, null, null, null, Rte, null)).IsOk);

    // ---- Jira ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void With_the_key_off_nothing_is_scheduled_and_with_it_on_there_is_one_schedule_at_the_configured_interval_for_the_default_tenant()
    {
        var off = NewJira(queueOn: false);
        Assert.Empty(((IJobScheduleSource)off.Handler).Schedules());
        var on = NewJira();
        var s = Assert.Single(((IJobScheduleSource)on.Handler).Schedules());
        Assert.Equal(("default", "jira.writeback", "jira.writeback", TimeSpan.FromSeconds(30)), (s.TenantId, s.Name, s.Type, s.Interval));
        Assert.Null(s.Payload);                                                                                              // ids and secrets never travel in a payload
        var killed = NewJira(); killed.E.Config[JiraWritebackConfig.EnabledKey] = "false";
        Assert.Empty(((IJobScheduleSource)killed.Handler).Schedules());                                                       // the host kill switch schedules nothing, as it stops the loop
    }

    [Fact]
    public async Task Two_hosts_racing_write_each_change_to_jira_once_and_the_next_slot_writes_nothing_more()
    {
        var k = NewJira();
        await EnableAsync(k);
        k.AddHost("host-a"); k.AddHost("host-b");
        foreach (var h in k.Hosts) await h.Runner.EnsureSchedulesAsync();
        Assert.Equal(1, k.E.Count("SELECT COUNT(*) FROM JobSchedules WHERE Name='jira.writeback'"));
        k.E.Time.Advance(TimeSpan.FromSeconds(1));
        await k.RaceAsync();
        Assert.Equal(1, k.E.Count("SELECT COUNT(*) FROM Jobs WHERE Type='jira.writeback' AND Status='Done'"));
        var applied = k.E.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Status='Applied'");
        Assert.Equal(6, applied);                                                                                            // status, fix version and comment for two issues
        var writes = k.Writes;
        Assert.Equal(6, writes);                                                                                             // one write each: never a second send
        await k.RaceAsync();                                                                                                 // the same slot
        k.E.Time.Advance(TimeSpan.FromSeconds(31));
        await k.RaceAsync();                                                                                                 // the next slot: a replay, nothing changed
        Assert.Equal(2, k.E.Count("SELECT COUNT(*) FROM Jobs WHERE Type='jira.writeback' AND Status='Done'"));
        Assert.Equal(writes, k.Writes);
        Assert.DoesNotContain("secret", Text(k.E, "SELECT group_concat(COALESCE(Payload,''), '|') FROM Jobs"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_jira_job_claimed_again_after_its_host_died_writes_nothing_a_second_time()
    {
        var k = NewJira();
        await EnableAsync(k);
        var b = k.AddHost("host-b");
        await b.Runner.EnsureSchedulesAsync();
        k.E.Time.Advance(TimeSpan.FromSeconds(1));
        await b.Runner.MaintainAsync();
        var dead = (await b.Queue.ClaimAsync("host-dead", ["jira.writeback"]))!;
        await k.Handler.RunAsync(dead.Context(), CancellationToken.None);                                                    // the writes happened ...
        Assert.Equal(6, k.Writes);                                                                                           // ... and the host died before marking the job done
        k.E.Time.Advance(TimeSpan.FromMinutes(5));
        await b.Runner.RunOnceAsync();
        Assert.Equal("Done", Text(k.E, "SELECT Status FROM Jobs WHERE Id=?", dead.Id));
        Assert.Equal(2, k.E.Count("SELECT AttemptCount FROM Jobs WHERE Id=?", dead.Id));
        Assert.Equal(6, k.Writes);
        Assert.False(await b.Queue.CompleteAsync(dead.Id, "host-dead"));
    }

    [Fact]
    public async Task A_failing_jira_pass_raises_the_loops_stall_alert_is_retried_and_a_clean_pass_resolves_it()
    {
        var k = NewJira();
        await EnableAsync(k);
        var a = k.AddHost("host-a");
        await a.Runner.EnsureSchedulesAsync();
        k.E.Sql("ALTER TABLE JiraWritebackSettings RENAME TO JiraWritebackSettingsAway");
        k.E.Time.Advance(TimeSpan.FromSeconds(1)); await a.Runner.RunOnceAsync();
        Assert.Equal("Retrying", Text(k.E, "SELECT Status FROM Jobs WHERE Type='jira.writeback'"));
        Assert.Equal(1, k.E.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0"));
        Assert.NotEmpty(k.E.Realtime.Alerts);                                                                // the push that goes with the row (rule 8)
        k.E.Sql("ALTER TABLE JiraWritebackSettingsAway RENAME TO JiraWritebackSettings");
        k.E.Time.Advance(TimeSpan.FromMinutes(1)); await a.Runner.RunOnceAsync();
        Assert.Equal("Done", Text(k.E, "SELECT Status FROM Jobs WHERE Type='jira.writeback' ORDER BY CreatedAt LIMIT 1"));
        Assert.Equal(0, k.E.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND IsResolved=0"));
    }

    // ---- ServiceNow -----------------------------------------------------------------------------------------------------------------

    private Kit NewServiceNow(bool queueOn = true)
    {
        var cfg = new Dictionary<string, string?> { ["Sync:TimeoutSeconds"] = "5", [ServiceNowWritebackConfig.CabIntervalKey] = "300" };
        if (queueOn) cfg[DeliveryQueue.ServiceNow] = "true";
        var e = NewEnv(fx, T0, cfg, serviceNow: true);
        var sn = new RecordedServiceNow();
        var writers = new ServiceNowWriterFactory(new FakeHttpFactory(sn), e.Creds, e.Options, e.Time, new TestEnv(), e.Config);
        var svc = new ServiceNowWritebackService(e.Db, e.Time, writers, e.Creds, e.Alerts, e.Sink, e.Config, new PublicLinks("https://releaseos.example.com"), NullLogger<ServiceNowWritebackService>.Instance, e.Realtime);
        e.Creds.Items[ExternalKeys.ServiceNowWriteSlot] = new ConnectorCredentials(ConnectorCredentials.OAuth, "client-1", "client-secret-xyz");
        return new Kit { E = e, Handler = new ServiceNowWritebackJobHandler(svc, new WritebackPass(e.Db, e.Alerts, NullLogger<WritebackPass>.Instance), e.Config) };
    }

    [Fact]
    public async Task ServiceNow_with_the_key_off_schedules_nothing_and_on_runs_one_job_per_slot_on_two_hosts()
    {
        Assert.Empty(((IJobScheduleSource)NewServiceNow(queueOn: false).Handler).Schedules());
        var k = NewServiceNow();
        var s = Assert.Single(((IJobScheduleSource)k.Handler).Schedules());
        Assert.Equal(("default", "servicenow.writeback", TimeSpan.FromSeconds(30)), (s.TenantId, s.Type, s.Interval));
        k.AddHost("host-a"); k.AddHost("host-b");
        foreach (var h in k.Hosts) await h.Runner.EnsureSchedulesAsync();
        k.E.Time.Advance(TimeSpan.FromSeconds(1)); await k.RaceAsync();
        await k.RaceAsync();
        Assert.Equal(1, k.E.Count("SELECT COUNT(*) FROM Jobs WHERE Type='servicenow.writeback' AND Status='Done'"));
        Assert.Equal(1, k.E.Count("SELECT COUNT(*) FROM Jobs WHERE Type='servicenow.writeback'"));
    }

    [Fact]
    public async Task A_failing_servicenow_pass_raises_the_loops_stall_alert_and_is_retried_until_it_dead_letters_with_the_queues_alert()
    {
        var k = NewServiceNow();
        var a = k.AddHost("host-a");
        await a.Runner.EnsureSchedulesAsync();
        k.E.Sql("ALTER TABLE ServiceNowWritebackSettings RENAME TO ServiceNowWritebackSettingsAway");
        for (var i = 0; i < 3; i++) { k.E.Time.Advance(TimeSpan.FromMinutes(1) * (i + 1)); await a.Runner.RunOnceAsync(); }   // three attempts: out of attempts on the third
        Assert.Equal("DeadLetter", Text(k.E, "SELECT Status FROM Jobs WHERE Type='servicenow.writeback' ORDER BY CreatedAt LIMIT 1"));
        Assert.True(k.E.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='Stalled' AND IsResolved=0") >= 1);
    }
}
