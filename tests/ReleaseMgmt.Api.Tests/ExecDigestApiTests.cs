using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Analytics;
using ReleaseMgmt.Infrastructure.Email;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-214 (D61): the executive weekly digest, through the real host with a fake provider (no mail is ever sent) and a frozen clock. A recorded week of data (Monday 2026-12-07 08:00 in America/Chicago, 14:00 UTC)
/// produces a digest whose figures tie out to the portfolio, the risk score and the analytics lists; the preview is what is sent; the schedule fires once across a restart and two hosts; a failed build is retried then alerted;
/// unsubscribe works; email-not-configured, a missing public address, no data and the sender's reach are each handled in words.
/// </summary>
public class ExecDigestApiTests
{
    private static readonly DateTimeOffset Monday = DateTimeOffset.Parse("2026-12-07T14:00:00Z");   // 08:00 in America/Chicago (CST, UTC-6)
    private static readonly (string, string)[] On =
    [
        ("Notifications:Smtp:Enabled", "true"), ("Notifications:Email:From:Address", "releaseos@example.com"), ("Notifications:Email:Smtp:Host", "smtp.example.com"),
        ("Notifications:Email:BackoffBaseSeconds", "60"), ("Notifications:Email:MaxAttempts", "3"), ("App:PublicBaseUrl", "https://releaseos.example.com"),
        ("Display:TimeZone", "America/Chicago"), ("Notifications:ExecDigest:RetryMinutes", "5"), ("Notifications:ExecDigest:MaxAttempts", "3"),
    ];

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));
    private static async Task<string> Guard(HttpResponseMessage r) => (await Json(r)).GetProperty("guard").GetString()!;

    private sealed record Env(ApiFactory F, FakeTimeProvider Clock, HttpClient Rte, string RteId) : IDisposable
    {
        public void Dispose() => F.Dispose();
        public ExecDigestService Digest => F.Services.GetRequiredService<ExecDigestService>();
        public EmailDeliveryProcessor Processor => F.Services.GetRequiredService<EmailDeliveryProcessor>();
        public async Task<int> RunDue(string ws = "default") { using var _ = WorkspaceScope.Enter(ws); return await Digest.RunDueAsync(); }
        public async Task<ExecDigestPreview> Preview(string ws = "default", string? userId = null)
        {
            using var _ = WorkspaceScope.Enter(ws);
            var r = await Digest.PreviewAsync(new Actor(userId ?? RteId), "America/Chicago");
            Assert.True(r.IsOk, string.Join("; ", r.Failures.Select(x => x.Message)));
            return r.Value!;
        }
        public async Task Sleep(TimeSpan by) { Clock.Advance(by); await Task.CompletedTask; }
    }

    private static async Task<Env> Start(bool email = true, DateTimeOffset? at = null, Action<IServiceCollection>? configure = null, params (string, string)[] extra)
    {
        var clock = new FakeTimeProvider(at ?? Monday);
        var settings = (email ? On : [("App:PublicBaseUrl", "https://releaseos.example.com"), ("Display:TimeZone", "America/Chicago")]).Concat(extra).GroupBy(s => s.Item1).ToDictionary(g => g.Key, g => g.Last().Item2);
        var f = new ApiFactory(settings: settings) { Clock = clock, ConfigureServices = configure };
        var rte = await As(f, Roles.RTE, "rte@dg.test");
        return new(f, clock, rte, UserId(f, "rte@dg.test"));
    }

    private static async Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string url, object? body = null, string? ifMatch = null)
    {
        var req = new HttpRequestMessage(m, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (ifMatch is not null) req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await c.SendAsync(req);
    }

    /// <summary>The recorded week. Open: pa (Gated, High, a gate 3 days late, a Compliance gate ready to certify and a waiver to approve), pb (Planning, Low), pc (Executing); pd is open but 8 weeks away. Closed this week: c1 Successful, c2 Unsuccessful;
    /// the four weeks before: c3 Successful, c4 With issues, c5 Successful. Deployments: 3 this week (1 rolled back), 4 before (1 failed, 1 rolled back).</summary>
    private static void SeedWeek(ApiFactory f, string rteId, string rmId, string govId)
    {
        const string c = "'2026-11-01T00:00:00Z'";
        Sql(f, $@"
        INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CurrentStatus,CloseCode,ActualEndAt,OwnerUserId,CreatedAt,UpdatedAt) VALUES
          ('pa','Payments 5.2','2026-12-14','High','Gated',NULL,NULL,'{rteId}',{c},{c}),
          ('pb','Cards 3.0','2026-12-20','Low','Planning',NULL,NULL,'{rmId}',{c},{c}),
          ('pc','Ledger 7.0','2026-12-09','Moderate','Executing',NULL,NULL,NULL,{c},{c}),
          ('pd','Search 9','2027-02-01','Low','Planning',NULL,NULL,'{rteId}',{c},{c}),
          ('c1','R26.50 One','2026-12-01','Low','Complete','Successful','2026-12-02T15:00:00Z',NULL,{c},{c}),
          ('c2','R26.51 Two','2026-12-03','Low','Complete','Unsuccessful','2026-12-04T09:00:00Z',NULL,{c},{c}),
          ('c3','R26.40 Three','2026-11-19','Low','Complete','Successful','2026-11-20T10:00:00Z',NULL,{c},{c}),
          ('c4','R26.41 Four','2026-11-24','Low','Complete','SuccessfulWithIssues','2026-11-24T10:00:00Z',NULL,{c},{c}),
          ('c5','R26.42 Five','2026-11-26','Low','Complete','Successful','2026-11-26T10:00:00Z',NULL,{c},{c});
        INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status) VALUES
          ('ga1','pa','Security Review','Standard',1,6,'2026-12-04','Executing','{rteId}','InProgress'),
          ('ga2','pa','Compliance Sign-off','Compliance',2,2,'2026-12-12','Executing','{govId}','InProgress'),
          ('gb1','pb','Go/No-Go prep','Standard',1,4,'2026-12-11','Executing','{rmId}','Pending'),
          ('gc1','pc','Ops Readiness','Standard',1,1,'2026-12-06','Executing','{rteId}','Pending');
        INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,IsCompleted,SequenceOrder,CompletedAt,CompletedByUserId) VALUES
          ('k1','ga2','Evidence pack filed','{rteId}',1,1,'2026-12-05T10:00:00Z','{rteId}');
        INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES('wv1','gc1','The ops review happens in the CAB on Monday','{rteId}','2026-12-05T10:00:00Z');
        INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerUserId,IsDone,DoneAt,DoneByUserId) VALUES
          ('m1','pa','Code complete','2026-12-02','{rteId}',1,'2026-12-03T10:00:00Z','{rteId}'),
          ('m2','pb','UAT sign-off','2026-12-03','{rmId}',0,NULL,NULL),
          ('m3','pa','Docs ready','2026-12-10','{rteId}',0,NULL,NULL);
        INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv1','payments-api','Payments API',{c});
        INSERT INTO Environments(Id,Name,Kind,SortOrder,CreatedAt) VALUES('env1','Production','Production',10,{c});
        INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseTrainId,ReleaseVersion,State,StartedAt,FinishedAt,CreatedAt,UpdatedAt) VALUES
          ('d1','ci-1','sv1','env1','c1','5.1','Successful','2026-12-03T10:00:00Z','2026-12-03T10:30:00Z',{c},{c}),
          ('d2','ci-2','sv1','env1','c2','5.1.1','RolledBack','2026-12-04T09:00:00Z','2026-12-04T09:20:00Z',{c},{c}),
          ('d3','ci-3','sv1','env1','c2','5.1.2','Successful','2026-12-05T09:00:00Z','2026-12-05T09:20:00Z',{c},{c}),
          ('d4','ci-4','sv1','env1','c3','5.0','Successful','2026-11-18T09:00:00Z','2026-11-18T09:20:00Z',{c},{c}),
          ('d5','ci-5','sv1','env1','c4','5.0.1','Successful','2026-11-25T09:00:00Z','2026-11-25T09:20:00Z',{c},{c}),
          ('d6','ci-6','sv1','env1','c5','5.0.2','Failed','2026-11-27T09:00:00Z','2026-11-27T09:20:00Z',{c},{c}),
          ('d7','ci-7','sv1','env1','c5','5.0.3','RolledBack','2026-11-30T09:00:00Z','2026-11-30T09:20:00Z',{c},{c});
        INSERT INTO GateTransitions(StageGateId,FromStatus,ToStatus,ActorUserId,OccurredAt) VALUES
          ('ga1','InProgress','Certified','{rteId}','2026-12-03T12:00:00Z'),('gb1','InProgress','Waived','{rmId}','2026-12-02T12:00:00Z'),('ga2','InProgress','Certified','{govId}','2026-11-20T12:00:00Z');");
    }

    private static async Task<Env> Week(Action<IServiceCollection>? configure = null, bool email = true, params (string, string)[] extra)
    {
        var e = await Start(email, null, configure, extra);
        await As(e.F, Roles.ReleaseManager, "rm@dg.test"); await As(e.F, Roles.GovernanceOfficer, "gov@dg.test");
        SeedWeek(e.F, e.RteId, UserId(e.F, "rm@dg.test"), UserId(e.F, "gov@dg.test"));
        return e;
    }

    private static async Task<string> Configure(Env e, bool enable = true, string scope = "Workspace", params string[] external)
    {
        Assert.Equal(HttpStatusCode.OK, (await e.Rte.PutAsJsonAsync("/api/v1/exec-digest", new { scope, weekDay = 1, sendTime = "08:00", zoneId = "America/Chicago", subject = "Weekly release status" })).StatusCode);
        var rm = await Json(await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { userId = UserId(e.F, "rm@dg.test") }));
        foreach (var a in external) Assert.Equal(HttpStatusCode.Created, (await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { address = a })).StatusCode);
        if (enable) Assert.Equal(HttpStatusCode.OK, (await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest/enabled", new { enabled = true })).StatusCode);
        return rm.GetProperty("id").GetString()!;
    }

    // ---- off, and email not configured ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Off_by_default_nothing_is_built_queued_sent_or_alerted_and_the_screen_data_says_so()
    {
        using var e = await Week();
        var o = await Json(await e.Rte.GetAsync("/api/v1/exec-digest"));
        Assert.False(o.GetProperty("settings").GetProperty("configured").GetBoolean());
        Assert.False(o.GetProperty("settings").GetProperty("enabled").GetBoolean());
        Assert.Equal("Monday", o.GetProperty("settings").GetProperty("weekDayName").GetString());
        Assert.Equal("08:00", o.GetProperty("settings").GetProperty("sendTime").GetString());
        Assert.Equal("America/Chicago", o.GetProperty("settings").GetProperty("zoneId").GetString());
        Assert.Equal(0, await e.RunDue());
        e.Clock.Advance(TimeSpan.FromDays(10)); Assert.Equal(0, await e.RunDue());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends"));
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'"));
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE ErrorMessage LIKE '%executive digest%'"));
        Assert.Empty(e.F.EmailProvider.Attempts);
    }

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task With_email_not_configured_the_screen_says_so_and_nothing_pretends_to_send()
    {
        using var e = await Week(email: false);
        var o = await Json(await e.Rte.GetAsync("/api/v1/exec-digest"));
        var status = o.GetProperty("status");
        Assert.False(status.GetProperty("emailEnabled").GetBoolean());
        Assert.False(status.GetProperty("canSend").GetBoolean());
        Assert.Contains("Email delivery is off", status.GetProperty("cannotSendBecause").GetString());
        // the preview still works: a person can see what would go out
        var p = await e.Rte.GetAsync("/api/v1/exec-digest/preview");
        Assert.Equal(HttpStatusCode.OK, p.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Rte.PutAsJsonAsync("/api/v1/exec-digest", new { scope = "Workspace", weekDay = 1, sendTime = "08:00", zoneId = "America/Chicago", subject = "Weekly" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { address = "ceo@example.com" })).StatusCode);
        // but it cannot be switched on, sent now or tested
        var on = await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest/enabled", new { enabled = true });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, on.StatusCode); Assert.Equal("EmailOff", await Guard(on));
        foreach (var url in new[] { "/api/v1/exec-digest:send", "/api/v1/exec-digest:test" })
        {
            var r = await e.Rte.PostAsync(url, null);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode); Assert.Equal("EmailOff", await Guard(r));
            Assert.Contains("Notifications:Smtp:Enabled", (await Json(r)).GetProperty("message").GetString());
        }
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends")); Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'"));
    }

    [Fact]
    public async Task Without_the_public_address_there_is_no_unsubscribe_link_so_the_digest_is_refused_in_words()
    {
        using var e = await Start(extra: ("App:PublicBaseUrl", ""));
        Assert.Equal(HttpStatusCode.OK, (await e.Rte.PutAsJsonAsync("/api/v1/exec-digest", new { scope = "Workspace", weekDay = 1, sendTime = "08:00", zoneId = "UTC", subject = "Weekly" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { address = "ceo@example.com" })).StatusCode);
        foreach (var r in new[] { await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest/enabled", new { enabled = true }), await e.Rte.PostAsync("/api/v1/exec-digest:send", null) })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode); Assert.Equal("PublicUrlMissing", await Guard(r));
        }
        Assert.Contains("App:PublicBaseUrl", (await Json(await e.Rte.GetAsync("/api/v1/exec-digest"))).GetProperty("status").GetProperty("cannotSendBecause").GetString());
    }

    // ---- settings, recipients and who may ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_the_administrators_reach_any_of_it_and_every_change_is_audited_with_a_version()
    {
        using var e = await Week();
        foreach (var role in new[] { Roles.Viewer, Roles.GovernanceOfficer })
        {
            var c = await As(e.F, role, $"{role.ToLowerInvariant()}@dg.test");
            foreach (var (m, u) in new[] { (HttpMethod.Get, "/api/v1/exec-digest"), (HttpMethod.Put, "/api/v1/exec-digest"), (HttpMethod.Get, "/api/v1/exec-digest/preview"), (HttpMethod.Post, "/api/v1/exec-digest:send"),
                         (HttpMethod.Post, "/api/v1/exec-digest:test"), (HttpMethod.Post, "/api/v1/exec-digest/recipients"), (HttpMethod.Get, "/api/v1/exec-digest/sends"), (HttpMethod.Put, "/api/v1/exec-digest/enabled") })
                Assert.Equal(HttpStatusCode.Forbidden, (await Send(c, m, u, new { })).StatusCode);
        }
        
        var save = await e.Rte.PutAsJsonAsync("/api/v1/exec-digest", new { scope = "Workspace", weekDay = 2, sendTime = "09:30", zoneId = "Europe/London", subject = "Release status for the board" });
        var s = await Json(save);
        Assert.Equal((2, "Tuesday", "09:30", "Europe/London", 1), (s.GetProperty("weekDay").GetInt32(), s.GetProperty("weekDayName").GetString(), s.GetProperty("sendTime").GetString(), s.GetProperty("zoneId").GetString(), s.GetProperty("version").GetInt32()));
        Assert.False(s.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExecDigest' AND Action='SettingsSaved'"));
        // a stale If-Match is a conflict that carries the current row
        var stale = await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest", new { scope = "Workspace", weekDay = 3, sendTime = "09:30", zoneId = "Europe/London", subject = "X" }, "\"7\"");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var again = await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest", new { scope = "AllReadable", weekDay = 3, sendTime = "09:30", zoneId = "Europe/London", subject = "X" }, "\"1\"");
        Assert.Equal(2, (await Json(again)).GetProperty("version").GetInt32());
        Assert.Equal(UserId(e.F, "rte@dg.test"), Scalar(e.F, "SELECT SenderUserId FROM ExecDigestSettings"));

        foreach (var (body, why) in new (object, string)[]
                 {
                     (new { scope = "Everything", weekDay = 1, sendTime = "08:00", zoneId = "UTC", subject = "x" }, "BadScope"), (new { scope = "Workspace", weekDay = 9, sendTime = "08:00", zoneId = "UTC", subject = "x" }, "BadWeekDay"),
                     (new { scope = "Workspace", weekDay = 1, sendTime = "8am", zoneId = "UTC", subject = "x" }, "BadTime"), (new { scope = "Workspace", weekDay = 1, sendTime = "25:00", zoneId = "UTC", subject = "x" }, "BadTime"),
                     (new { scope = "Workspace", weekDay = 1, sendTime = "08:00", zoneId = "Mars/Olympus", subject = "x" }, "BadZone"), (new { scope = "Workspace", weekDay = 1, sendTime = "08:00", zoneId = "UTC", subject = "a\nb" }, "BadSubject"),
                 })
        {
            var r = await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest", body, "\"2\"");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode); Assert.Equal(why, await Guard(r));
        }
        Assert.Equal(2, Count(e.F, "SELECT Version FROM ExecDigestSettings"));
    }

    [Fact]
    public async Task Switching_on_needs_settings_and_someone_to_send_to_and_removing_the_last_recipient_of_a_live_digest_is_refused()
    {
        using var e = await Week();
        var early = await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest/enabled", new { enabled = true });
        Assert.Equal("NotSet", await Guard(early));
        Assert.Equal(HttpStatusCode.OK, (await e.Rte.PutAsJsonAsync("/api/v1/exec-digest", new { scope = "Workspace", weekDay = 1, sendTime = "08:00", zoneId = "America/Chicago", subject = "Weekly" })).StatusCode);
        Assert.Equal("NoRecipients", await Guard(await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest/enabled", new { enabled = true })));
        var bad = await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { address = "not an address" });
        Assert.Equal("BadAddress", await Guard(bad));
        Assert.Equal("BadAddress", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { userId = e.RteId, address = "a@example.com" })));
        Assert.Equal("NotMember", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { userId = "nobody" })));
        var ext = await Json(await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { address = "ceo@example.com" }));
        Assert.Equal("AlreadyRecipient", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { address = "CEO@example.com" })));
        var on = await Json(await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest/enabled", new { enabled = true }));
        Assert.True(on.GetProperty("enabled").GetBoolean());
        Assert.Equal("2026-12-07T14:00:00Z", on.GetProperty("enabledAt").GetString());
        Assert.Equal("2026-12-14T14:00:00Z", on.GetProperty("nextFireAt").GetString());   // the next Monday 08:00 in Chicago
        var del = await Send(e.Rte, HttpMethod.Delete, $"/api/v1/exec-digest/recipients/{ext.GetProperty("id").GetString()}", null, "\"1\"");
        Assert.Equal("NoRecipients", await Guard(del));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExecDigest' AND Action='Enabled'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExecDigestRecipient' AND Action='Added'"));
        Assert.Equal(HttpStatusCode.OK, (await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest/enabled", new { enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(e.Rte, HttpMethod.Delete, $"/api/v1/exec-digest/recipients/{ext.GetProperty("id").GetString()}", null, "\"1\"")).StatusCode);
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExecDigestRecipient' AND Action='Removed'"));
    }

    // ---- the content ------------------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_recorded_week_ties_out_to_the_portfolio_the_risk_score_and_the_analytics_lists()
    {
        using var e = await Week();
        var p = await e.Preview();
        Assert.False(p.NothingToReport);
        var text = p.Text; var html = p.Html;

        // REOS-218: the footer says how many Needs-action data-quality findings there are, the number the Data quality screen shows (connector rules included: the digest speaks for the workspace)
        var dq = await Json(await e.Rte.GetAsync("/api/v1/data-quality"));
        var dqLine = ExecDigestBuilder.DataQualityLine(dq.GetProperty("needsAction").GetInt32(), dq.GetProperty("notEvaluated").GetArrayLength());
        Assert.Contains(dqLine, text);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(dqLine), html);

        // headline = the open releases, and it equals the Organization overview's card
        var ov = await Json(await e.Rte.GetAsync("/api/v1/overview"));
        var active = ov.GetProperty("cards").GetProperty("activeReleases").GetProperty("value").GetInt32();
        Assert.Equal(4, active);
        Assert.Equal(4, Count(e.F, "SELECT COUNT(*) FROM ReleaseTrains WHERE CurrentStatus IN ('Planning','Gated','Executing') AND ArchivedAt IS NULL"));

        // health = the risk score's level in words, for every open release; the counts add up to the releases in flight
        var risk = e.F.Services.GetRequiredService<IReleaseRisk>();
        var healths = new Dictionary<string, string>();
        using (WorkspaceScope.Enter("default"))
            foreach (var id in new[] { "pa", "pb", "pc", "pd" })
            {
                var v = (await risk.GetAsync(id)).Value!;
                healths[id] = ExecDigestHealth.FromRiskLevel(v.Level!);
                if (id != "pd") Assert.Contains($"{ExecDigestHealth.Shape(healths[id])} {healths[id]}: {Title(id)} (RLS-", text);
            }
        int N(string h) => healths.Values.Count(x => x == h);
        Assert.Contains($"4 releases in flight: {N(ExecDigestHealth.OnTrack)} On track, {N(ExecDigestHealth.AtRisk)} At risk, {N(ExecDigestHealth.OffTrack)} Off track.", text);
        Assert.Contains("Week on week: –, there is no earlier digest to compare with.", text);
        Assert.DoesNotContain("Search 9", text);   // 8 weeks away: in the headline, not in the next 30 days
        Assert.Contains("Payments 5.2 (RLS-1), target 2026-12-14, Gated, owner rte", text);
        Assert.Contains("owner No owner set", text);   // pc has none
        // the reason is the risk rule that added the most, in its own words
        using (WorkspaceScope.Enter("default"))
        {
            var pa = (await risk.GetAsync("pa")).Value!;
            Assert.Contains(ExecDigestHealth.Reason(pa), text);
        }

        // gates: from the gate and transition tables
        Assert.Contains("Passed this week: 2", text);   // ga1 certified 12-03, gb1 waived 12-02; ga2's was 11-20
        Assert.Contains("Overdue: 2", text);            // ga1 (12-04) and gc1 (12-06)... ga1 is InProgress and past due; gc1 Pending past due
        Assert.Contains("Due next week: 2", text);      // ga2 12-12 is outside (6 days after the 7th is the 13th: inside), gb1 12-11
        Assert.Contains("Waivers granted this week: 0", text);
        // milestones
        Assert.Contains("Hit this week: 1", text);
        Assert.Contains("UAT sign-off (Cards 3.0), 4 days late", text);
        Assert.Contains("Docs ready (Payments 5.2), due 2026-12-10", text);
        // decisions needed = the overview's approvals
        var approvals = ov.GetProperty("attention").EnumerateArray().Where(a => a.GetProperty("category").GetString() == "Approval").ToList();
        Assert.NotEmpty(approvals);
        foreach (var a in approvals) Assert.Contains(a.GetProperty("title").GetString()!, text);
        Assert.Contains("https://releaseos.example.com/", text);

        // delivery = analytics M10 and M23 over the same windows
        var an = e.F.Services.GetRequiredService<AnalyticsService>();
        AnalyticsWindow W(string from, string to) => new(DateOnly.Parse(from), DateOnly.Parse(to), Monday.UtcDateTime) { Workspaces = ["default"], WorkspaceId = "default" };
        var m10 = (await an.M10Async(W("2026-12-01", "2026-12-07"))).Single();
        var m10b = (await an.M10Async(W("2026-11-03", "2026-11-30"))).Single();
        var m23 = (await an.M23Async(W("2026-12-01", "2026-12-07"))).Single();
        var m23b = (await an.M23Async(W("2026-11-03", "2026-11-30"))).Single();
        Assert.Equal((2L, 50.0), (m10.Completed, m10.ChangeFailPct!.Value));
        Assert.Equal((3L, 33.3), (m10b.Completed, m10b.ChangeFailPct!.Value));
        Assert.Equal((3L, 1L, 4L, 1L), (m23.Deployments, m23.RolledBack!.Value, m23b.Deployments, m23b.RolledBack!.Value));
        Assert.Contains("Change failure rate: 50.0% of 2 releases this week; 33.3% of 3 releases in the four weeks before", text);
        Assert.Contains("Rollbacks: 1 rolled back this week; 0.25 a week over the four weeks before", text);
        Assert.Contains("Deployments: 3 deployments this week; 1 a week over the four weeks before", text);
        Assert.Contains("UTC", text);
        Assert.Contains("(2026-12-07 08:00 America/Chicago)", text);
        Assert.Contains("RLS-1", html);
    }

    /// <summary>The digest copies the provider took (the scheduler's own mail is not counted).</summary>
    private static IReadOnlyList<EmailEnvelope> Digests(Env e) => [.. e.F.EmailProvider.Sent.Where(m => m.Subject.StartsWith("Weekly release status", StringComparison.Ordinal))];

    private static string Title(string id) => id switch { "pa" => "Payments 5.2", "pb" => "Cards 3.0", "pc" => "Ledger 7.0", _ => "Search 9" };

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_figure_that_cannot_be_computed_is_a_dash_with_the_reason_never_zero()
    {
        using var e = await Start();
        Sql(e.F, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('only','The only release','2026-12-20','2026-11-01T00:00:00Z','2026-11-01T00:00:00Z')");
        var p = await e.Preview();
        Assert.Contains("Change failure rate: – this week (no release finished this week); – in the four weeks before (no release finished in the four weeks before)", p.Text);
        Assert.Contains("Rollbacks: – rolled back this week (no deployment finished this week); – over the four weeks before (no deployment finished in the four weeks before)", p.Text);
        Assert.Contains("Deployments: – deployments this week (no deployment finished this week)", p.Text);
        Assert.DoesNotContain("0.0%", p.Text);
        Assert.DoesNotContain("0 rolled back", p.Text);
        Assert.DoesNotContain("0 deployments", p.Text);
    }

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task The_html_is_for_mail_clients_tables_and_inline_styles_with_a_word_beside_every_status_and_no_remote_content()
    {
        using var e = await Week();
        var html = (await e.Preview()).Html;
        Assert.StartsWith("<!doctype html><html lang=\"en\">", html);
        Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("url(", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("display:flex", html); Assert.DoesNotContain("display:grid", html); Assert.DoesNotContain("display: flex", html); Assert.DoesNotContain("display: grid", html);
        Assert.DoesNotContain("var(--", html);
        Assert.Contains("<table role=\"presentation\"", html);
        Assert.Contains("●", html + "●");   // (a shape is always followed by its word, checked next)
        foreach (Match m in Regex.Matches(html, "(?<shape>[●▲■]) (?<word>[A-Za-z ]+)</td>")) Assert.Contains(m.Groups["word"].Value, new[] { "On track", "At risk", "Off track" });
        Assert.Matches("[●▲■] (On track|At risk|Off track)", html);
        // every http(s) address in it is a link to this app or the unsubscribe page; nothing else is fetched
        foreach (Match m in Regex.Matches(html, "(?:href|src)=\"([^\"]+)\"")) Assert.StartsWith("https://releaseos.example.com/", m.Groups[1].Value);
        Assert.True(html.Length < 40_000, $"fits the stored copy: {html.Length}");
    }

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_workspace_with_nothing_to_report_says_so_and_sends_nothing_to_the_team_but_a_test_to_yourself_still_arrives()
    {
        using var e = await Start();
        await As(e.F, Roles.ReleaseManager, "rm@dg.test");
        await Configure(e, true, "Workspace", "ceo@example.com");
        var p = await e.Preview();
        Assert.True(p.NothingToReport);
        Assert.Contains("NOTHING TO REPORT", p.Text);
        Assert.Contains("Nothing to report.", p.Html);
        Assert.DoesNotContain("0.0%", p.Text);
        var now = await Json(await e.Rte.PostAsync("/api/v1/exec-digest:send", null));
        Assert.Equal("NoData", now.GetProperty("status").GetString());
        Assert.Equal(0, now.GetProperty("recipientCount").GetInt32());
        Assert.Contains("nothing to report", now.GetProperty("lastError").GetString());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExecDigestSend' AND Action='NoData'"));
        var test = await Json(await e.Rte.PostAsync("/api/v1/exec-digest:test", null));
        Assert.Equal("Queued", test.GetProperty("status").GetString());
        Assert.Equal("rte@dg.test", Scalar(e.F, "SELECT ToAddress FROM EmailOutbox WHERE Category='ExecDigest'"));
    }

    // ---- preview equals sent --------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task What_is_sent_is_the_preview_byte_for_byte_apart_from_each_recipients_own_unsubscribe_address_and_every_send_is_audited_and_stored()
    {
        using var e = await Week();
        var rmRecipient = await Configure(e, true, "Workspace", "ceo@example.com");
        var preview = await e.Preview();
        var sent = await Json(await e.Rte.PostAsync("/api/v1/exec-digest:send", null));
        Assert.Equal("Queued", sent.GetProperty("status").GetString());
        Assert.Equal(2, sent.GetProperty("recipientCount").GetInt32());
        var id = sent.GetProperty("id").GetString()!;

        await e.Processor.ProcessDueAsync();
        var mails = Digests(e);
        Assert.Equal(["ceo@example.com", "rm@dg.test"], mails.Select(m => m.To).Order().ToArray());
        var seen = new HashSet<string>();
        foreach (var m in mails)
        {
            Assert.Equal(preview.Subject, m.Subject);
            var url = Regex.Match(m.Html, "href=\"(https://releaseos\\.example\\.com/api/v1/exec-digest/unsubscribe\\?t=[^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(url); Assert.True(seen.Add(url), "each recipient has their own link");
            Assert.NotEqual(preview.UnsubscribePlaceholder, url);
            Assert.Equal(preview.Html, m.Html.Replace(url, preview.UnsubscribePlaceholder));
            Assert.Equal(preview.Text, m.Text.Replace(url, preview.UnsubscribePlaceholder));
            Assert.Contains(url, m.Text);
        }
        // the stored copy and its hash are the preview's
        var copy = await Json(await e.Rte.GetAsync($"/api/v1/exec-digest/sends/{id}"));
        Assert.Equal(preview.Html, copy.GetProperty("html").GetString()); Assert.Equal(preview.Text, copy.GetProperty("text").GetString()); Assert.Equal(preview.Subject, copy.GetProperty("subject").GetString());
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(preview.Subject + "\n" + preview.Text + "\n" + preview.Html)));
        Assert.Equal(sha, preview.BodyHash); Assert.Equal(sha, copy.GetProperty("send").GetProperty("bodyHash").GetString()); Assert.Equal(sha, Scalar(e.F, "SELECT BodyHash FROM ExecDigestSends"));
        // audited: who asked, the scope, the recipients and the hash
        var audit = JsonDocument.Parse(Scalar(e.F, "SELECT AfterJson FROM AuditEvents WHERE EntityType='ExecDigestSend' AND Action='Queued'")).RootElement;
        Assert.Equal(sha, audit.GetProperty("sha256").GetString());
        Assert.Equal("Workspace", audit.GetProperty("scope").GetString());
        Assert.Equal(["default"], audit.GetProperty("workspaces").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(["ceo@example.com", "rm@dg.test"], audit.GetProperty("recipients").EnumerateArray().Select(x => x.GetProperty("address").GetString()!).Order().ToArray());
        Assert.Equal(e.RteId, audit.GetProperty("requestedBy").GetString());
        // the log shows what happened to every copy
        var log = (await Json(await e.Rte.GetAsync("/api/v1/exec-digest/sends"))).GetProperty("sends").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);
        Assert.Equal((2, 0, "Manual"), (log.GetProperty("sent").GetInt32(), log.GetProperty("waiting").GetInt32(), log.GetProperty("kind").GetString()));
        _ = rmRecipient;
    }

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_test_goes_to_the_person_who_asked_only_and_is_never_the_previous_digest_for_the_week_on_week_change()
    {
        using var e = await Week();
        await Configure(e, true, "Workspace", "ceo@example.com");
        var test = await Json(await e.Rte.PostAsync("/api/v1/exec-digest:test", null));
        Assert.Equal(1, test.GetProperty("recipientCount").GetInt32());
        await e.Processor.ProcessDueAsync();
        Assert.Equal(["rte@dg.test"], Digests(e).Select(m => m.To).ToArray());
        // the next preview still has nothing to compare with
        Assert.Contains("there is no earlier digest to compare with", (await e.Preview()).Text);
        // a real send becomes the one to compare with a week later
        await e.Rte.PostAsync("/api/v1/exec-digest:send", null);
        e.Clock.Advance(TimeSpan.FromDays(7));
        var later = (await e.Preview()).Text;
        Assert.Contains("Week on week (since the digest of 2026-12-07):", later);
        Assert.Matches(@"On track [+−±]\d+, At risk [+−±]\d+, Off track [+−±]\d+", later);
    }

    // ---- the schedule ---------------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task The_schedule_fires_once_at_its_time_even_across_a_restart_and_two_hosts_and_never_before_it_was_switched_on()
    {
        using var e = await Week();
        await Configure(e, true, "Workspace", "ceo@example.com");   // switched on Monday 14:00 UTC: this Monday's time is not later than that, so nothing fires for it
        Assert.Equal(0, await e.RunDue());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends"));
        e.Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));   // Monday 2026-12-14 13:59 UTC
        Assert.Equal(0, await e.RunDue());
        e.Clock.Advance(TimeSpan.FromMinutes(1));   // 14:00 UTC = 08:00 in Chicago
        // two hosts on one database, racing, each pass run twice (a restart repeats the pass)
        using var second = e.F.WithWebHostBuilder(_ => { });
        var other = second.Services.GetRequiredService<ExecDigestService>();
        async Task<int> Pass(ExecDigestService s) { using var _ = WorkspaceScope.Enter("default"); return await s.RunDueAsync(); }
        var results = await Task.WhenAll(Pass(e.Digest), Pass(other), Pass(e.Digest), Pass(other));
        Assert.Equal(1, results.Sum());
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends WHERE Kind='Schedule'"));
        Assert.Equal("schedule:2026-12-14T14:00:00Z", Scalar(e.F, "SELECT PeriodKey FROM ExecDigestSends"));
        Assert.Equal("Queued", Scalar(e.F, "SELECT Status FROM ExecDigestSends"));
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'"));
        Assert.Equal(0, await e.RunDue());
        e.Clock.Advance(TimeSpan.FromHours(3)); Assert.Equal(0, await e.RunDue());
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'"));
        // the next week is the next period
        e.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(1, await e.RunDue());
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends WHERE Kind='Schedule'"));
        // sent by the provider once each: delivering twice does not repeat a message
        await e.Processor.ProcessDueAsync(); await e.Processor.ProcessDueAsync();
        Assert.Equal(4, Digests(e).Count);
    }

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_host_that_dies_while_building_leaves_a_lease_and_another_host_takes_the_digest_over_without_a_second_mail()
    {
        using var e = await Week();
        await Configure(e, true, "Workspace", "ceo@example.com");
        e.Clock.Advance(TimeSpan.FromDays(7));
        // a host claimed the digest and died: the row is Pending and leased for ten minutes
        Sql(e.F, $"INSERT INTO ExecDigestSends(Id,WorkspaceId,PeriodKey,Kind,Status,Scope,SenderUserId,CreatedAt,NextAttemptAt,AttemptCount) VALUES('dead','default','schedule:2026-12-14T14:00:00Z','Schedule','Pending','Workspace','{e.RteId}','2026-12-14T14:00:00Z','2026-12-14T14:10:00Z',1)");
        Assert.Equal(0, await e.RunDue());   // the lease holds
        Assert.Equal("Pending", Scalar(e.F, "SELECT Status FROM ExecDigestSends"));
        e.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, await e.RunDue());
        Assert.Equal(("Queued", "2"), (Scalar(e.F, "SELECT Status FROM ExecDigestSends"), Scalar(e.F, "SELECT AttemptCount FROM ExecDigestSends")));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends"));
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'"));
    }

    [Fact]
    public async Task A_digest_missed_by_more_than_the_catch_up_window_is_recorded_and_alerted_never_sent_late()
    {
        using var e = await Week();
        await Configure(e, true, "Workspace", "ceo@example.com");
        e.Clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromHours(13));   // the host was down at 08:00 and is back at 21:00 local
        Assert.Equal(0, await e.RunDue());
        Assert.Equal(("Failed", 0L), (Scalar(e.F, "SELECT Status FROM ExecDigestSends"), Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'")));
        Assert.Contains("was not sent late", Scalar(e.F, "SELECT LastError FROM ExecDigestSends"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='DeliveryFailed' AND IsResolved=0 AND ErrorMessage LIKE '%not sent late%'"));
        Assert.Equal(0, await e.RunDue());   // and it is not claimed again
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends"));
    }

    // ---- failure: retried, then alerted -----------------------------------------------------------------------------------------------

    private sealed class FlakyRisk(IReleaseRisk inner) : IReleaseRisk
    {
        public static volatile bool Fail;
        public Task<ServiceResult<ReleaseRiskView>> GetAsync(string trainId, CancellationToken ct = default) => Fail ? throw new InvalidOperationException("the risk score is unavailable") : inner.GetAsync(trainId, ct);
        public Task<ServiceResult<ReleaseRiskComputation>> ComputationAsync(string trainId, CancellationToken ct = default) => inner.ComputationAsync(trainId, ct);
        public Task RecordSnapshotAsync(ReleaseRiskView view, string? aiActionId, Actor actor, CancellationToken ct = default) => inner.RecordSnapshotAsync(view, aiActionId, actor, ct);
        public Task<RiskAccuracyReport> AccuracyAsync(CancellationToken ct = default) => inner.AccuracyAsync(ct);
    }

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_build_that_fails_is_retried_with_growing_waits_then_given_up_with_an_alert_that_resolves_when_it_works_again()
    {
        FlakyRisk.Fail = false;
        using var e = await Week(s => { var real = s.Single(d => d.ServiceType == typeof(IReleaseRisk)); s.Remove(real); s.AddSingleton<IReleaseRisk>(sp => new FlakyRisk(sp.GetRequiredService<ReleaseMgmt.Infrastructure.Services.ReleaseRiskService>())); });
        await Configure(e, true, "Workspace", "ceo@example.com");
        e.Clock.Advance(TimeSpan.FromDays(7));
        FlakyRisk.Fail = true;
        try
        {
            Assert.Equal(1, await e.RunDue());   // attempt 1 fails: tried again in 5 minutes
            Assert.Equal(("Pending", "1"), (Scalar(e.F, "SELECT Status FROM ExecDigestSends"), Scalar(e.F, "SELECT AttemptCount FROM ExecDigestSends")));
            Assert.Equal("2026-12-14T14:05:00Z", Scalar(e.F, "SELECT NextAttemptAt FROM ExecDigestSends"));
            Assert.Contains("the risk score is unavailable", Scalar(e.F, "SELECT LastError FROM ExecDigestSends"));
            var alert = Scalar(e.F, "SELECT ErrorMessage FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%executive digest%'");
            Assert.Contains("attempt 1 of 3", alert); Assert.Contains("will be tried again", alert);
            Assert.Equal(0, await e.RunDue());   // not before its time
            e.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(1, await e.RunDue());   // attempt 2: the wait doubles
            Assert.Equal("2026-12-14T14:15:00Z", Scalar(e.F, "SELECT NextAttemptAt FROM ExecDigestSends"));
            e.Clock.Advance(TimeSpan.FromMinutes(10));
            Assert.Equal(1, await e.RunDue());   // attempt 3: given up
            Assert.Equal(("Failed", "3"), (Scalar(e.F, "SELECT Status FROM ExecDigestSends"), Scalar(e.F, "SELECT AttemptCount FROM ExecDigestSends")));
            Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'"));
            Assert.Contains("given up on after 3 attempts", Scalar(e.F, "SELECT ErrorMessage FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%executive digest%'"));
            Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%executive digest%'"));   // one alert, bumped, not three
            Assert.True(Count(e.F, "SELECT OccurrenceCount FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%executive digest%'") >= 3);
            Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExecDigestSend' AND Action='Failed'"));
            Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExecDigestSend' AND Action='Retry'"));
        }
        finally { FlakyRisk.Fail = false; }
        // a send now works again and clears the alert (a new sign-in: the clock moved by a week)
        var ok = await Json(await (await As(e.F, Roles.RTE, "rte@dg.test")).PostAsync("/api/v1/exec-digest:send", null));
        Assert.Equal("Queued", ok.GetProperty("status").GetString());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%executive digest%'"));
    }

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_message_the_provider_will_not_take_is_retried_by_the_email_sender_then_given_up_and_alerted_for_that_address()
    {
        using var e = await Week();
        await Configure(e, true, "Workspace", "ceo@example.com");
        await e.Rte.PostAsync("/api/v1/exec-digest:send", null);
        e.F.EmailProvider.FailTimes["ceo@example.com"] = 99;
        for (var i = 0; i < 3; i++) { await e.Processor.ProcessDueAsync(); e.Clock.Advance(TimeSpan.FromMinutes(5)); }
        Assert.Equal("DeadLetter", Scalar(e.F, "SELECT Status FROM EmailOutbox WHERE ToAddress='ceo@example.com'"));
        Assert.Equal("Sent", Scalar(e.F, "SELECT Status FROM EmailOutbox WHERE ToAddress='rm@dg.test'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%ceo@example.com%'"));
        var log = (await Json(await e.Rte.GetAsync("/api/v1/exec-digest/sends"))).GetProperty("sends")[0];
        Assert.Equal((1, 1), (log.GetProperty("sent").GetInt32(), log.GetProperty("givenUp").GetInt32()));
    }

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_hard_bounce_suppresses_the_address_and_the_next_digest_records_it_as_suppressed_not_sent()
    {
        using var e = await Week();
        await Configure(e, true, "Workspace", "gone@example.com");
        e.F.EmailProvider.Rejected.Add("gone@example.com");
        await e.Rte.PostAsync("/api/v1/exec-digest:send", null);
        await e.Processor.ProcessDueAsync();
        Assert.Equal("Bounced", Scalar(e.F, "SELECT Status FROM EmailOutbox WHERE ToAddress='gone@example.com'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM EmailSuppressions WHERE Address='gone@example.com'"));
        e.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await Json(await e.Rte.PostAsync("/api/v1/exec-digest:send", null));
        Assert.Equal(1, second.GetProperty("suppressed").GetInt32());
        Assert.Equal("Suppressed", Scalar(e.F, "SELECT Status FROM EmailOutbox WHERE ToAddress='gone@example.com' ORDER BY CreatedAt DESC, Id DESC LIMIT 1"));
    }

    // ---- unsubscribe ------------------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task The_signed_link_unsubscribes_after_a_question_a_forged_one_changes_nothing_and_nobody_unsubscribed_is_mailed_again()
    {
        using var e = await Week();
        await Configure(e, true, "Workspace", "ceo@example.com");
        await e.Rte.PostAsync("/api/v1/exec-digest:send", null);
        await e.Processor.ProcessDueAsync();
        var ceo = Digests(e).Single(m => m.To == "ceo@example.com");
        var url = Regex.Match(ceo.Text, "Unsubscribe: (\\S+)").Groups[1].Value;
        Assert.StartsWith("https://releaseos.example.com/api/v1/exec-digest/unsubscribe?t=", url);
        var anon = e.F.CreateClient();
        var path = url["https://releaseos.example.com".Length..];

        // opening the link (a mail scanner does) asks, and changes nothing
        var page = await anon.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var text = await page.Content.ReadAsStringAsync();
        Assert.Contains("Unsubscribe from the executive digest?", text); Assert.Contains("ceo@example.com", text); Assert.Contains("<form method=\"post\"", text);
        Assert.DoesNotContain("checkbox", text);
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ExecDigestRecipients WHERE UnsubscribedAt IS NOT NULL"));

        // a forged or edited token is refused and changes nothing
        foreach (var bad in new[] { path + "x", path[..^6], "/api/v1/exec-digest/unsubscribe?t=abc", "/api/v1/exec-digest/unsubscribe" })
        {
            Assert.Contains("This link is not valid", await (await anon.GetAsync(bad)).Content.ReadAsStringAsync());
            var post = await anon.PostAsync(bad, null);
            Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
        }
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ExecDigestRecipients WHERE UnsubscribedAt IS NOT NULL"));

        // the button posts; it is idempotent
        var token = path[(path.IndexOf("?t=", StringComparison.Ordinal) + 3)..];
        var done = await anon.PostAsync("/api/v1/exec-digest/unsubscribe", new FormUrlEncodedContent([new("t", Uri.UnescapeDataString(token))]));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Contains("You are unsubscribed", await done.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await anon.PostAsync(path, null)).StatusCode);
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ExecDigestRecipients WHERE UnsubscribedAt IS NOT NULL AND Address='ceo@example.com'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExecDigestRecipient' AND Action='Unsubscribed' AND ActorUserId IS NULL"));
        Assert.Contains("was already unsubscribed", await (await anon.GetAsync(path)).Content.ReadAsStringAsync());

        // the next digest does not go to them, and an administrator cannot add them again by mistake
        e.Clock.Advance(TimeSpan.FromMinutes(1));
        var next = await Json(await e.Rte.PostAsync("/api/v1/exec-digest:send", null));
        Assert.Equal(1, next.GetProperty("recipientCount").GetInt32());
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE ToAddress='ceo@example.com'"));
        Assert.Equal("Unsubscribed", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/exec-digest/recipients", new { address = "ceo@example.com" })));
        var view = (await Json(await e.Rte.GetAsync("/api/v1/exec-digest"))).GetProperty("recipients").EnumerateArray().Single(r => r.GetProperty("address").GetString() == "ceo@example.com");
        Assert.True(view.GetProperty("unsubscribed").GetBoolean());
        // a token is for one workspace and one recipient, signed by this host's key ring
        Assert.Contains("This link is not valid", await (await anon.GetAsync("/api/v1/exec-digest/unsubscribe?t=" + Uri.EscapeDataString("default|" + view.GetProperty("id").GetString()))).Content.ReadAsStringAsync());
    }

    // ---- who can read what ------------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("analytics by design: the digest is built from db/analytics.sql (portfolio, risk, metrics), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task The_content_is_bounded_by_what_the_sender_can_read_this_workspace_or_every_workspace_they_belong_to_and_never_another()
    {
        using var e = await Week();
        var rm = UserId(e.F, "rm@dg.test");
        Sql(e.F, $@"
            INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w-eu','EU','eu','2026-11-01T00:00:00Z'),('w-secret','Secret','secret','2026-11-01T00:00:00Z');
            INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w-eu','{e.RteId}','RTE','2026-11-01T00:00:00Z'),('w-secret','{rm}','ReleaseManager','2026-11-01T00:00:00Z');
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES
              ('eu1','ZQEU Payments','2026-12-15','2026-11-01T00:00:00Z','2026-11-01T00:00:00Z','w-eu'),('sec1','ZQSECRET Merger','2026-12-15','2026-11-01T00:00:00Z','2026-11-01T00:00:00Z','w-secret');");
        Assert.Equal(HttpStatusCode.OK, (await e.Rte.PutAsJsonAsync("/api/v1/exec-digest", new { scope = "Workspace", weekDay = 1, sendTime = "08:00", zoneId = "UTC", subject = "x" })).StatusCode);
        var one = await e.Preview();
        Assert.DoesNotContain("ZQEU", one.Text); Assert.DoesNotContain("ZQSECRET", one.Text); Assert.Contains("Payments 5.2", one.Text);

        Assert.Equal(HttpStatusCode.OK, (await Send(e.Rte, HttpMethod.Put, "/api/v1/exec-digest", new { scope = "AllReadable", weekDay = 1, sendTime = "08:00", zoneId = "UTC", subject = "x" }, "\"1\"")).StatusCode);
        var all = await e.Preview();
        Assert.Contains("ZQEU Payments", all.Text); Assert.Contains("Payments 5.2", all.Text);
        Assert.DoesNotContain("ZQSECRET", all.Text); Assert.DoesNotContain("ZQSECRET", all.Html);
        Assert.Contains("EU · RLS-1", all.Text);   // with several workspaces a release names its workspace
        Assert.Contains("5 releases in flight", all.Text);   // the four of the default workspace and the EU one; not the secret one

        // a sender who left the workspace reads nothing, and the schedule says why instead of sending
        await Configure(e, true, "AllReadable", "ceo@example.com");
        Sql(e.F, $"UPDATE Users SET IsActive=0 WHERE Id='{e.RteId}'");
        var asRm = await As(e.F, Roles.ReleaseManager, "rm@dg.test");
        e.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(1, await e.RunDue());
        Assert.Equal("Failed", Scalar(e.F, "SELECT Status FROM ExecDigestSends"));
        Assert.Contains("no longer an active user", Scalar(e.F, "SELECT LastError FROM ExecDigestSends"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%no longer an active user%'"));
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ExecDigest'"));
        _ = asRm;
    }

    [Fact]
    public async Task Each_workspace_has_its_own_digest_and_one_administrator_cannot_see_or_change_the_other_workspaces()
    {
        using var e = await Week();
        await Configure(e, false, "Workspace", "ceo@example.com");
        Sql(e.F, $@"INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w-b','B','beta','2026-11-01T00:00:00Z');
                    INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w-b','{e.RteId}','RTE','2026-11-01T00:00:00Z');");
        var inB = await Json(await e.Rte.GetAsync("/api/v1/w/beta/exec-digest"));
        Assert.False(inB.GetProperty("settings").GetProperty("configured").GetBoolean());
        Assert.Empty(inB.GetProperty("recipients").EnumerateArray());
        var inA = await Json(await e.Rte.GetAsync("/api/v1/exec-digest"));
        Assert.True(inA.GetProperty("settings").GetProperty("configured").GetBoolean());
        Assert.Equal(2, inA.GetProperty("recipients").GetArrayLength());
    }
}
