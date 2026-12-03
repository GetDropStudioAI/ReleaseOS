using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Email;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-218: the Data quality panel through the real host with a frozen clock (Wednesday 2026-12-09 12:00 UTC). A seeded history with known defects yields exactly the committed expected list; fixing the data
/// clears a finding on the next read; mutes are audited, still counted, and end by themselves; a person without connector access sees none of the connector findings; a check that cannot run says why.
/// </summary>
public class DataQualityTests
{
    private static readonly DateTimeOffset Wed = DateTimeOffset.Parse("2026-12-09T12:00:00Z");

    /// <summary>The committed expected list for the seeded history below: every rule fires on exactly the rows named, and nowhere else.</summary>
    private static readonly string[] Expected =
    [
        "connector-failing:ServiceNow", "connector-no-credential:ServiceNow", "connector-stale:ServiceNow",
        "deployment-no-release:d-nolink", "deployment-out-of-order:d-ooo",
        "gate-compliance-no-evidence:g-comp", "gate-no-owner:g-orphan", "gate-overdue-quiet:g-quiet",
        "milestone-no-owner:m-noowner", "milestone-overdue-quiet:m-quiet",
        "release-no-external-link:t-bare", "release-no-gates:t-bare", "release-no-owner:t-bare", "release-no-runbook:t-bare", "release-no-window:t-bare", "release-past-target:t-late",
        "service-no-owner:s-orphan", "webhook-quiet:wh-quiet",
    ];

    private sealed record World(ApiFactory F, FakeTimeProvider Clock, HttpClient Rte, HttpClient Viewer, string RteId) : IDisposable
    {
        public void Dispose() => F.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static string[] Keys(JsonElement report, string list = "findings") => [.. report.GetProperty(list).EnumerateArray().Select(f => f.GetProperty("key").GetString()!).Order(StringComparer.Ordinal)];

    private static async Task<World> Start()
    {
        var clock = new FakeTimeProvider(Wed);
        var f = new ApiFactory { Clock = clock };
        var rte = await As(f, Roles.RTE, "rte@dq.test");
        var viewer = await As(f, Roles.Viewer, "viewer@dq.test");
        var id = UserId(f, "rte@dq.test");
        var vid = UserId(f, "viewer@dq.test");
        Sql(f, $@"
            INSERT INTO Teams(Id,Handle,Name) VALUES('tm-empty','empty','Empty team'),('tm-full','full','Full team');
            INSERT INTO TeamMembers(TeamId,UserId) VALUES('tm-full','{id}');
            INSERT INTO ConnectorState(SourceSystem,BaseUrl,IsEnabled,LastSuccessAt,ConsecutiveFailures) VALUES
              ('Jira','https://jira.example.com',1,'2026-12-09T11:58:00Z',0),
              ('ServiceNow','https://snow.example.com',1,'2026-12-08T11:00:00Z',4);
            INSERT INTO InboundWebhookEndpoints(Id,Name,Source,Status,LastReceivedAt,CreatedByUserId,CreatedAt) VALUES
              ('wh-quiet','Build hook','GitHub','Active','2026-11-20T00:00:00Z','{id}','2026-10-01T00:00:00Z'),
              ('wh-live','Live hook','GitHub','Active','2026-12-09T11:00:00Z','{id}','2026-10-01T00:00:00Z'),
              ('wh-paused','Paused hook','Jenkins','Paused','2026-11-01T00:00:00Z','{id}','2026-10-01T00:00:00Z');
            INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('env1','Production','Production','2026-10-01T00:00:00Z');
            INSERT INTO CatalogServices(Id,ServiceKey,Name,OwnerTeamId,CreatedAt) VALUES('s-owned','billing','Billing','tm-full','2026-10-01T00:00:00Z'),('s-orphan','search','Search',NULL,'2026-10-01T00:00:00Z');");
        // Jira has a credential; ServiceNow has none
        await f.Services.GetRequiredService<ICredentialStore>().SetAsync("Jira", new ConnectorCredentials(ConnectorCredentials.ApiToken, "a@example.com", "secret-token"));

        Full(f, id, "t-ok", "Healthy", "2026-12-30");
        Full(f, id, "t-late", "Late", "2026-12-01");
        Full(f, id, "t-gates", "Gates", "2026-12-30");
        Sql(f, $"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt) VALUES('t-bare','Bare','2026-12-30','Low','2026-12-01T00:00:00Z','2026-12-01T00:00:00Z')");
        Sql(f, $@"
            INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,OwnerTeamId,Status,LastChangedByUserId,LastChangedAt) VALUES
              ('g-orphan','t-gates','Orphan','Standard',2,5,'2026-12-20','Gated',NULL,'tm-empty','Pending','{id}',NULL),
              ('g-quiet','t-gates','Quiet','Standard',3,5,'2026-11-27','Gated','{id}',NULL,'Pending','{id}',NULL),
              ('g-busy','t-gates','Busy','Standard',4,5,'2026-11-27','Gated','{id}',NULL,'Pending','{id}','2026-12-08T10:00:00Z'),
              ('g-comp','t-gates','Compliance sign-off','Compliance',5,5,'2026-12-20','Executing','{id}',NULL,'Pending','{id}',NULL),
              ('g-comp-ok','t-gates','Compliance with checklist','Compliance',6,5,'2026-12-20','Executing','{id}',NULL,'Pending','{id}',NULL);
            INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder) VALUES('k-ok','g-comp-ok','Collect evidence','{id}',1);
            INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerUserId) VALUES('m-noowner','t-gates','Code complete','2026-12-28',NULL);
            INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerUserId) VALUES('m-quiet','t-gates','UAT sign-off','2026-11-20','{id}');
            INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerUserId,LastChangedAt) VALUES('m-busy','t-gates','Docs','2026-11-20','{id}','2026-12-08T09:00:00Z');
            INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseTrainId,ReleaseVersion,State,StartedAt,FinishedAt,CreatedAt,UpdatedAt) VALUES
              ('d-nolink','ext-1','s-owned','env1',NULL,'1.0','Successful','2026-12-05T10:00:00Z','2026-12-05T10:10:00Z','2026-12-05T10:00:00Z','2026-12-05T10:10:00Z'),
              ('d-old','ext-2','s-owned','env1',NULL,'0.9','Successful','2026-10-01T10:00:00Z','2026-10-01T10:10:00Z','2026-10-01T10:00:00Z','2026-10-01T10:10:00Z'),
              ('d-ooo','ext-3','s-owned','env1','t-ok','1.1','Successful','2026-12-06T10:00:00Z','2026-12-06T10:10:00Z','2026-12-06T10:00:00Z','2026-12-06T10:10:00Z'),
              ('d-ordered','ext-4','s-owned','env1','t-ok','1.2','Successful','2026-12-07T10:00:00Z','2026-12-07T10:10:00Z','2026-12-07T10:00:00Z','2026-12-07T10:10:00Z');
            INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message) VALUES
              ('d-ooo','2026-12-06T10:05:00Z','2026-12-06T10:05:01Z','Info','finished'),
              ('d-ooo','2026-12-06T10:01:00Z','2026-12-06T10:05:02Z','Info','started'),
              ('d-ordered','2026-12-07T10:01:00Z','2026-12-07T10:01:01Z','Info','started'),
              ('d-ordered','2026-12-07T10:05:00Z','2026-12-07T10:05:01Z','Info','finished');");
        _ = vid;
        return new(f, clock, rte, viewer, id);
    }

    /// <summary>A release with everything the rules look for: an owner, a gate that is not late, a runbook step, a deployment window and a linked Jira issue.</summary>
    private static void Full(ApiFactory f, string owner, string id, string title, string target)
    {
        Sql(f, $@"
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt,OwnerUserId) VALUES('{id}','{title}','{target}','Low','2026-12-01T00:00:00Z','2026-12-01T00:00:00Z','{owner}');
            INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status,LastChangedByUserId) VALUES('g-{id}','{id}','Code freeze','Standard',1,5,'2026-12-20','Gated','{owner}','Pending','{owner}');
            INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('r-{id}','{id}','R-001','Deploy','{owner}','2026-12-30T10:00:00Z',30);
            INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('w-{id}','{id}','2026-12-30T10:00:00Z','2026-12-30T12:00:00Z');
            INSERT INTO ExternalLinks(Id,ReleaseTrainId,EntityType,EntityId,SourceSystem,ExternalKey) VALUES('l-{id}','{id}','Train','{id}','Jira','REL-{id}');");
    }

    private static Task<HttpResponseMessage> Mute(HttpClient c, string key, string? reason = "Waiting on the vendor, agreed in CAB", int? days = null) =>
        c.PostAsJsonAsync("/api/v1/data-quality/mutes", new { findingKey = key, reason, days });

    private static long Audits(ApiFactory f, string action) => long.Parse(Scalar(f, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='DataQualityFinding' AND Action='{action}'"));

    [Fact]
    public async Task A_seeded_history_with_known_defects_yields_exactly_the_expected_findings()
    {
        using var w = await Start();
        var r = await Json(await w.Rte.GetAsync("/api/v1/data-quality"));
        Assert.Equal(Expected, Keys(r));
        Assert.Empty(Keys(r, "muted"));
        Assert.Empty(r.GetProperty("notEvaluated").EnumerateArray());
        Assert.Equal(Expected.Length, r.GetProperty("needsAction").GetInt32() + r.GetProperty("worthALook").GetInt32());
        // every rule has a name, a threshold and a severity as a word; every finding points at a screen and says who can fix it
        foreach (var rule in r.GetProperty("rules").EnumerateArray())
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.GetProperty("name").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(rule.GetProperty("threshold").GetString()));
            Assert.Contains(rule.GetProperty("severity").GetString(), new[] { "NeedsAction", "WorthALook" });
        }
        foreach (var f in r.GetProperty("findings").EnumerateArray())
        {
            Assert.StartsWith("/", f.GetProperty("path").GetString());
            Assert.False(string.IsNullOrWhiteSpace(f.GetProperty("whoCanFix").GetString()));
            Assert.Contains(f.GetProperty("severityWord").GetString(), new[] { "Needs action", "Worth a look" });
        }
        // the quiet gate counts from its due day; the busy one was touched yesterday, and the deployment outside the look-back is ignored
        Assert.Contains("no change for 8 business days", r.GetProperty("findings").EnumerateArray().First(f => f.GetProperty("key").GetString() == "gate-overdue-quiet:g-quiet").GetProperty("detail").GetString());
        Assert.DoesNotContain("deployment-no-release:d-old", Keys(r));
        // the findings are ordered Needs action first
        var sev = r.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("severity").GetString()).ToList();
        Assert.Equal(sev.OrderBy(s => s == "NeedsAction" ? 0 : 1), sev);
    }

    [Fact]
    public async Task Fixing_the_data_clears_the_finding_on_the_next_read_and_nothing_is_written()
    {
        using var w = await Start();
        var auditsBefore = Scalar(w.F, "SELECT COUNT(*) FROM AuditEvents");
        var before = Keys(await Json(await w.Rte.GetAsync("/api/v1/data-quality")));
        Sql(w.F, $"UPDATE ReleaseTrains SET OwnerUserId='{w.RteId}' WHERE Id='t-bare'");
        Sql(w.F, "UPDATE CatalogServices SET OwnerTeamId='tm-full' WHERE Id='s-orphan'");
        Sql(w.F, "UPDATE StageGates SET LastChangedAt='2026-12-09T09:00:00Z' WHERE Id='g-quiet'");
        var after = Keys(await Json(await w.Rte.GetAsync("/api/v1/data-quality")));
        Assert.Equal(["gate-overdue-quiet:g-quiet", "release-no-owner:t-bare", "service-no-owner:s-orphan"], before.Except(after).Order(StringComparer.Ordinal));
        Assert.Empty(after.Except(before));
        Assert.Equal(auditsBefore, Scalar(w.F, "SELECT COUNT(*) FROM AuditEvents"));   // a read writes nothing
        w.Clock.Advance(TimeSpan.FromDays(8));   // later still (six business days after the touch): the quiet gate is quiet again and the clock is the injected one
        using var again = await As(w.F, Roles.RTE, "rte@dq.test");   // the session idled out with the clock
        Assert.Contains("gate-overdue-quiet:g-quiet", Keys(await Json(await again.GetAsync("/api/v1/data-quality"))));
    }

    [Fact]
    public async Task A_person_without_connector_access_sees_no_connector_findings_and_cannot_mute()
    {
        using var w = await Start();
        var r = await Json(await w.Viewer.GetAsync("/api/v1/data-quality"));
        var keys = Keys(r);
        Assert.DoesNotContain(keys, k => k.StartsWith("connector-") || k.StartsWith("webhook-") || k.StartsWith("release-no-external-link"));
        Assert.Equal(Expected.Where(k => !k.StartsWith("connector-") && !k.StartsWith("webhook-") && !k.StartsWith("release-no-external-link")), keys);
        Assert.DoesNotContain(r.GetProperty("rules").EnumerateArray().Select(x => x.GetProperty("group").GetString()), g => g == "Connectors");
        Assert.Equal(HttpStatusCode.Forbidden, (await Mute(w.Viewer, "release-no-owner:t-bare")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Viewer.DeleteAsync("/api/v1/data-quality/mutes?findingKey=x")).StatusCode);
        var s = await Json(await w.Viewer.GetAsync("/api/v1/data-quality/summary"));
        Assert.Equal(keys.Length, s.GetProperty("needsAction").GetInt32() + s.GetProperty("worthALook").GetInt32());
    }

    [Fact]
    public async Task A_mute_is_audited_keeps_the_count_ends_by_itself_and_can_be_ended_early()
    {
        using var w = await Start();
        var key = "release-no-owner:t-bare";
        var total = Expected.Length;
        var r = await Mute(w.Rte, key);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var after = await Json(await w.Rte.GetAsync("/api/v1/data-quality"));
        Assert.DoesNotContain(key, Keys(after));
        Assert.Equal([key], Keys(after, "muted"));
        Assert.Equal(1, after.GetProperty("mutedCount").GetInt32());
        Assert.Equal(total - 1, after.GetProperty("needsAction").GetInt32() + after.GetProperty("worthALook").GetInt32());
        var mute = after.GetProperty("muted")[0].GetProperty("mute");
        Assert.Equal("Waiting on the vendor, agreed in CAB", mute.GetProperty("reason").GetString());
        Assert.Equal("2026-12-23T12:00:00Z", mute.GetProperty("expiresAt").GetString());   // the default is 14 days from the injected clock
        Assert.Equal(1, Audits(w.F, "DataQualityMuted"));
        Assert.Contains("Waiting on the vendor", Scalar(w.F, "SELECT AfterJson FROM AuditEvents WHERE Action='DataQualityMuted'"));
        Assert.Equal(1, (await Json(await w.Rte.GetAsync("/api/v1/data-quality/summary"))).GetProperty("muted").GetInt32());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Mute(w.Rte, key)).StatusCode);   // already muted

        w.Clock.Advance(TimeSpan.FromDays(14).Add(TimeSpan.FromMinutes(1)));   // the mute ends by itself and the finding is back
        using var rte = await As(w.F, Roles.RTE, "rte@dq.test");   // the session idled out with the clock
        var later = await Json(await rte.GetAsync("/api/v1/data-quality"));
        Assert.Contains(key, Keys(later));
        Assert.Equal(0, later.GetProperty("mutedCount").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await Mute(rte, key, "Second look, still the vendor", 3)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rte.DeleteAsync($"/api/v1/data-quality/mutes?findingKey={Uri.EscapeDataString(key)}")).StatusCode);
        Assert.Contains(key, Keys(await Json(await rte.GetAsync("/api/v1/data-quality"))));
        Assert.Equal(1, Audits(w.F, "DataQualityUnmuted"));
        Assert.Equal(HttpStatusCode.NotFound, (await rte.DeleteAsync($"/api/v1/data-quality/mutes?findingKey={Uri.EscapeDataString(key)}")).StatusCode);
    }

    [Theory]
    [InlineData("short", null, "DataQualityMuteReason")]
    [InlineData(null, null, "DataQualityMuteReason")]
    [InlineData("A perfectly good reason", 0, "DataQualityMuteDays")]
    [InlineData("A perfectly good reason", 91, "DataQualityMuteDays")]
    public async Task A_mute_needs_a_written_reason_and_a_sane_length(string? reason, int? days, string guard)
    {
        using var w = await Start();
        var r = await Mute(w.Rte, "release-no-owner:t-bare", reason, days);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal(guard, (await Json422(r)).GetProperty("guard").GetString());
        Assert.Equal(0, Audits(w.F, "DataQualityMuted"));
    }

    [Fact]
    public async Task Muting_a_finding_that_is_not_there_is_refused()
    {
        using var w = await Start();
        var r = await Mute(w.Rte, "release-no-owner:t-ok");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("DataQualityUnknownFinding", (await Json422(r)).GetProperty("guard").GetString());
    }

    [Fact]
    public async Task A_check_that_cannot_run_says_why_instead_of_passing()
    {
        using var w = await Start();
        // the stored Jira credential can no longer be unprotected (a lost key ring looks like this)
        var dir = Path.GetDirectoryName(Directory.GetFiles(Path.GetDirectoryName(w.F.DbPath)!, "Jira.cred", SearchOption.AllDirectories).First())!;
        File.WriteAllText(Path.Combine(dir, "Jira.cred"), "not a protected payload");
        var r = await Json(await w.Rte.GetAsync("/api/v1/data-quality"));
        var not = r.GetProperty("notEvaluated").EnumerateArray().ToList();
        Assert.Single(not);
        Assert.Equal("connector-no-credential", not[0].GetProperty("ruleKey").GetString());
        Assert.Contains("could not be read", not[0].GetProperty("reason").GetString());
        Assert.DoesNotContain("connector-no-credential:Jira", Keys(r));   // not a finding, and not a pass either
        Assert.Equal(1, (await Json(await w.Rte.GetAsync("/api/v1/data-quality/summary"))).GetProperty("notEvaluated").GetInt32());
    }

    [Fact]
    public async Task An_unreadable_mutes_file_is_said_and_no_mute_is_applied()
    {
        using var w = await Start();
        Assert.Equal(HttpStatusCode.OK, (await Mute(w.Rte, "release-no-owner:t-bare")).StatusCode);
        var path = w.F.Services.GetRequiredService<ReleaseMgmt.Infrastructure.Settings.DataQualityMuteStore>().Path;
        File.WriteAllText(path, "{ this is not json");
        var r = await Json(await w.Rte.GetAsync("/api/v1/data-quality"));
        Assert.False(string.IsNullOrEmpty(r.GetProperty("muteProblem").GetString()));
        Assert.Contains("release-no-owner:t-bare", Keys(r));   // shown rather than silently hidden
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Mute(w.Rte, "release-no-gates:t-bare")).StatusCode);   // and a new mute is refused instead of overwriting the file
    }

    [Fact]
    public async Task The_shared_export_menu_offers_the_report_in_csv_and_html_with_the_same_rows()
    {
        using var w = await Start();
        var catalog = await Json(await w.Rte.GetAsync("/api/v1/reports"));
        var entry = catalog.EnumerateArray().First(e => e.GetProperty("key").GetString() == "data-quality");
        Assert.Equal(["findings", "muted", "not-evaluated", "rules"], entry.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("key").GetString()));
        var csv = await w.Rte.GetStringAsync("/api/v1/reports/data-quality.csv");
        Assert.Equal(Expected.Length, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length - 1);   // a header and one line per finding
        Assert.Contains("Needs action", csv);
        Assert.Contains("Worth a look", csv);
        var html = await w.Rte.GetStringAsync("/api/v1/reports/data-quality.html");
        Assert.Contains("Data quality", html);
        Assert.Contains("Release without an owner", html);
        // a person without connector access gets the file of the rows they see
        var vcsv = await w.Viewer.GetStringAsync("/api/v1/reports/data-quality.csv");
        Assert.DoesNotContain("ServiceNow", vcsv);
    }

    [Theory]
    [InlineData(0, 0, "Data quality: no findings need action.")]
    [InlineData(1, 0, "Data quality: 1 finding needs action, so some figures above may be incomplete or out of date.")]
    [InlineData(3, 2, "Data quality: 3 findings need action, so some figures above may be incomplete or out of date. 2 checks could not run.")]
    [InlineData(0, 1, "Data quality: no findings need action. 1 check could not run.")]
    public void The_digest_footer_says_how_far_to_trust_the_figures(int needs, int notRun, string line) => Assert.Equal(line, ExecDigestBuilder.DataQualityLine(needs, notRun));

    private static async Task<JsonElement> Json422(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
}
