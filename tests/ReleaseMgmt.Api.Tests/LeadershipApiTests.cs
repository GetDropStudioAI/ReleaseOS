using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Dashboard;
using ReleaseMgmt.Infrastructure.Email;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-219: the read-only Leadership page. The figures are the weekly digest's: the page and a digest built for the same instant (same builder, same scope, same previous-digest comparison) are compared
/// field by field. A Viewer reads it and cannot write anything; every non-GET call under it is refused (403 for a Viewer, 405 "read-only" for a role that could write elsewhere); two workspaces prove that a role
/// sees only the releases it may read; the export menu's report holds the same figures; reading it writes nothing.
/// </summary>
public class LeadershipApiTests
{
    private static readonly DateTimeOffset Monday = DateTimeOffset.Parse("2026-12-07T14:00:00Z");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string C = "'2026-11-01T00:00:00Z'";

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));

    private sealed record Env(ApiFactory F, HttpClient Rte, HttpClient Viewer, string RteId, string ViewerId) : IDisposable { public void Dispose() => F.Dispose(); }

    private static async Task<Env> Start()
    {
        var f = new ApiFactory(settings: new Dictionary<string, string> { ["Display:TimeZone"] = "America/Chicago", ["App:PublicBaseUrl"] = "https://releaseos.example.com" }) { Clock = new FakeTimeProvider(Monday) };
        var rte = await As(f, Roles.RTE, "rte@ld.test");
        var viewer = await As(f, Roles.Viewer, "viewer@ld.test");
        var rteId = UserId(f, "rte@ld.test"); var vid = UserId(f, "viewer@ld.test");
        Sql(f, $@"
        INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CurrentStatus,CloseCode,ActualEndAt,OwnerUserId,CreatedAt,UpdatedAt) VALUES
          ('pa','Payments 5.2','2026-12-14','High','Gated',NULL,NULL,'{rteId}',{C},{C}),
          ('pb','Cards 3.0','2026-12-20','Low','Planning',NULL,NULL,'{rteId}',{C},{C}),
          ('pc','Ledger 7.0','2026-12-09','Moderate','Executing',NULL,NULL,NULL,{C},{C}),
          ('c1','R26.50 One','2026-12-01','Low','Complete','Successful','2026-12-02T15:00:00Z',NULL,{C},{C}),
          ('c2','R26.51 Two','2026-12-03','Low','Complete','Unsuccessful','2026-12-04T09:00:00Z',NULL,{C},{C});
        INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status) VALUES
          ('ga1','pa','Security Review','Standard',1,6,'2026-12-04','Executing','{rteId}','InProgress'),
          ('gb1','pb','Go/No-Go prep','Standard',1,4,'2026-12-11','Executing','{rteId}','Pending');
        INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerUserId,IsDone,DoneAt,DoneByUserId) VALUES
          ('m1','pa','Code complete','2026-12-02','{rteId}',1,'2026-12-03T10:00:00Z','{rteId}'),
          ('m2','pb','UAT sign-off','2026-12-03','{rteId}',0,NULL,NULL);
        INSERT INTO GateTransitions(StageGateId,FromStatus,ToStatus,ActorUserId,OccurredAt) VALUES ('gb1','InProgress','Waived','{rteId}','2026-12-02T12:00:00Z');");
        return new(f, rte, viewer, rteId, vid);
    }

    [SqliteOnlyFact("analytics by design: the leadership page is built from db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task The_page_carries_exactly_the_figures_of_the_digest_built_for_the_same_instant_with_the_previous_digest_comparison()
    {
        using var e = await Start();
        // a digest sent last week: the page compares with it, as the next email does
        Sql(e.F, $$"""
            INSERT INTO ExecDigestSends(Id,WorkspaceId,PeriodKey,Kind,Status,Scope,SenderUserId,CreatedAt,NextAttemptAt,FinishedAt,AttemptCount,BodyHash,BodyText,BodyHtml,Subject,RecipientCount,ScopeWorkspaceIds,SnapshotJson)
            VALUES('prev','default','schedule:2026-11-30T14:00:00Z','Schedule','Queued','Workspace','{{e.RteId}}','2026-11-30T14:00:00Z',NULL,'2026-11-30T14:00:05Z',1,'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa','t','<p>t</p>','Weekly',1,'["default"]','{"inFlight":2,"onTrack":1,"atRisk":1,"offTrack":0}')
            """);

        var res = await e.Viewer.GetAsync("/api/v1/leadership");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var page = await Json(res);

        DigestModel expected;
        using (WorkspaceScope.Enter("default"))
        {
            var builder = e.F.Services.GetRequiredService<ExecDigestBuilder>();
            var scope = await builder.ResolveScopeAsync("Workspace", "default", e.ViewerId, default);
            Assert.True(scope.IsOk);
            var previous = await e.F.Services.GetRequiredService<ExecDashboardService>().PreviousAsync(default);
            Assert.NotNull(previous);
            expected = await builder.BuildAsync(scope.Value!, "America/Chicago", Monday.UtcDateTime, previous, ExecDashboardService.MaxReleases, default);
        }
        Assert.Equal(JsonSerializer.Serialize(expected, Web), page.GetProperty("model").GetRawText());   // every figure, field by field

        var h = page.GetProperty("model").GetProperty("headline");
        Assert.Equal(3, h.GetProperty("inFlight").GetInt32());
        Assert.Equal(2, h.GetProperty("previousInFlight").GetInt32());
        Assert.Equal("Workspace", page.GetProperty("scope").GetString());
        Assert.Equal("2026-12-07T14:00:00Z", page.GetProperty("quality").GetProperty("generatedAtUtc").GetString());   // the injected clock
        // every release has a word for its health and a reason
        foreach (var r in page.GetProperty("model").GetProperty("releases").EnumerateArray()) { Assert.Contains(r.GetProperty("health").GetString(), new[] { "On track", "At risk", "Off track" }); Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("reason").GetString())); }
    }

    [SqliteOnlyFact("analytics by design: the leadership page is built from db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task A_figure_that_cannot_be_computed_is_a_dash_with_the_reason_in_the_data_quality_footer_never_zero()
    {
        using var e = await Start();
        Sql(e.F, "DELETE FROM Deployments");
        var page = await Json(await e.Rte.GetAsync("/api/v1/leadership"));
        var dep = page.GetProperty("model").GetProperty("delivery").GetProperty("deploymentsThisWeek");
        Assert.Equal(JsonValueKind.Null, dep.GetProperty("value").ValueKind);
        Assert.Contains("no deployment finished", dep.GetProperty("why").GetString());
        var gaps = page.GetProperty("quality").GetProperty("gaps").EnumerateArray().Select(g => g.GetProperty("figure").GetString()).ToList();
        Assert.Contains("Deployments this week", gaps);
        Assert.Contains("Week-on-week change", gaps);   // no digest has been sent yet
    }

    [SqliteOnlyFact("analytics by design: the leadership page is built from db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task A_Viewer_reads_it_and_every_non_GET_call_under_it_is_refused_while_nothing_is_written()
    {
        using var e = await Start();
        Assert.Equal(HttpStatusCode.OK, (await e.Viewer.GetAsync("/api/v1/leadership")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await e.F.CreateClient().GetAsync("/api/v1/leadership")).StatusCode);
        var before = (Count(e.F, "SELECT COUNT(*) FROM AuditEvents"), Count(e.F, "SELECT COUNT(*) FROM ExportJobs"), Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends"));
        foreach (var m in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            foreach (var url in new[] { "/api/v1/leadership", "/api/v1/leadership/anything", "/api/v1/leadership/releases/pa" })
            {
                var asViewer = await e.Viewer.SendAsync(new HttpRequestMessage(m, url) { Content = JsonContent.Create(new { }) });
                Assert.Equal(HttpStatusCode.Forbidden, asViewer.StatusCode);
                var asRte = await e.Rte.SendAsync(new HttpRequestMessage(m, url) { Content = JsonContent.Create(new { }) });
                Assert.Equal(HttpStatusCode.MethodNotAllowed, asRte.StatusCode);
                Assert.Equal("ReadOnly", (await Json(asRte)).GetProperty("guard").GetString());
            }
        Assert.Equal(before, (Count(e.F, "SELECT COUNT(*) FROM AuditEvents"), Count(e.F, "SELECT COUNT(*) FROM ExportJobs"), Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await e.Viewer.GetAsync("/api/v1/leadership?scope=Everything")).StatusCode);
    }

    [SqliteOnlyFact("analytics by design: the leadership page is built from db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task A_role_sees_only_the_releases_it_may_read_across_two_workspaces()
    {
        using var e = await Start();
        Sql(e.F, $@"
            INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w-eu','EU','eu',{C}),('w-secret','Secret','secret',{C});
            INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w-eu','{e.ViewerId}','Viewer',{C});
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES
              ('eu1','ZQEU Payments','2026-12-15',{C},{C},'w-eu'),('sec1','ZQSECRET Merger','2026-12-15',{C},{C},'w-secret');");
        var own = await (await e.Viewer.GetAsync("/api/v1/leadership")).Content.ReadAsStringAsync();
        Assert.Contains("Payments 5.2", own); Assert.DoesNotContain("ZQEU", own); Assert.DoesNotContain("ZQSECRET", own);
        var all = await (await e.Viewer.GetAsync("/api/v1/leadership?scope=AllReadable")).Content.ReadAsStringAsync();
        Assert.Contains("ZQEU Payments", all); Assert.Contains("Payments 5.2", all); Assert.DoesNotContain("ZQSECRET", all);
        // the EU workspace alone, through its own address: the Viewer is a member there, and the default workspace's releases are not in it
        var eu = await (await e.Viewer.GetAsync("/api/v1/w/eu/leadership")).Content.ReadAsStringAsync();
        Assert.Contains("ZQEU Payments", eu); Assert.DoesNotContain("Payments 5.2", eu); Assert.DoesNotContain("ZQSECRET", eu);
        // a workspace the person does not belong to reads nothing, and says why
        Assert.NotEqual(HttpStatusCode.OK, (await e.Viewer.GetAsync("/api/v1/w/secret/leadership")).StatusCode);
    }

    [SqliteOnlyFact("analytics by design: the leadership page is built from db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task The_export_menus_report_is_listed_for_a_Viewer_and_its_csv_and_html_hold_the_pages_figures()
    {
        using var e = await Start();
        var catalogue = await Json(await e.Viewer.GetAsync("/api/v1/reports"));
        var entry = catalogue.EnumerateArray().Single(r => r.GetProperty("key").GetString() == "leadership");
        Assert.Equal(["csv", "pdf", "html"], entry.GetProperty("formats").EnumerateArray().Select(x => x.GetString()!).ToArray());

        var csv = await e.Viewer.GetAsync("/api/v1/reports/leadership.csv?section=releases");
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        var text = await csv.Content.ReadAsStringAsync();
        Assert.Contains("Payments 5.2", text); Assert.Contains("At risk", text);
        var summary = await (await e.Viewer.GetAsync("/api/v1/reports/leadership.csv?section=summary")).Content.ReadAsStringAsync();
        Assert.Contains("In flight,3,", summary);
        var html = await e.Viewer.GetAsync("/api/v1/reports/leadership.html");
        Assert.Equal(HttpStatusCode.OK, html.StatusCode);
        Assert.Contains("Leadership", await html.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await e.Viewer.GetAsync("/api/v1/reports/leadership.csv?section=quality")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await e.Viewer.GetAsync("/api/v1/reports/leadership.csv?scope=Nope")).StatusCode);
    }
}
