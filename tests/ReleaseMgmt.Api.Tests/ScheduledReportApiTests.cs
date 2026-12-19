using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Api.Email;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Exports.Reports;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-217 (D61): scheduled reports, through the real host with a fake provider (no mail is ever sent) and a frozen clock (Monday 2026-12-07 08:00 in America/Chicago, 14:00 UTC). A schedule is off until its owner switches it on; it fires once
/// across a restart and two hosts; a failed build is retried then alerted; the stored copy is what the preview showed and what the provider was given, byte for byte; a report is built as its owner and never wider; an owner who loses access pauses it.
/// </summary>
public class ScheduledReportApiTests
{
    private static readonly DateTimeOffset Monday = DateTimeOffset.Parse("2026-12-07T14:00:00Z");
    private static readonly (string, string)[] On =
    [
        ("Notifications:Smtp:Enabled", "true"), ("Notifications:Email:From:Address", "releaseos@example.com"), ("Notifications:Email:Smtp:Host", "smtp.example.com"),
        ("Notifications:Email:BackoffBaseSeconds", "60"), ("Notifications:Email:MaxAttempts", "3"), ("App:PublicBaseUrl", "https://releaseos.example.com"), ("Display:TimeZone", "America/Chicago"),
        ("Notifications:ScheduledReports:RetryMinutes", "5"), ("Notifications:ScheduledReports:MaxAttempts", "3"), ("Pdf:QuestPdfLicense", "Evaluation"),
    ];

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));
    private static async Task<string> Guard(HttpResponseMessage r) => (await Json(r)).GetProperty("guard").GetString()!;

    private sealed class Env(ApiFactory F, FakeTimeProvider Clock, HttpClient rte, string RteId) : IDisposable
    {
        public ApiFactory F { get; } = F;
        public FakeTimeProvider Clock { get; } = Clock;
        public string RteId { get; } = RteId;
        public HttpClient Rte { get; private set; } = rte;
        public void Dispose() => F.Dispose();
        /// <summary>Sessions expire as the frozen clock moves: sign in again at the new time.</summary>
        public async Task Relogin() => Rte = await As(F, Roles.RTE, "rte@sr.test");
        public ScheduledReportService Reports => F.Services.GetRequiredService<ScheduledReportService>();
        public EmailDeliveryProcessor Processor => F.Services.GetRequiredService<EmailDeliveryProcessor>();
        public async Task<int> RunDue(string ws = "default") { using var _ = WorkspaceScope.Enter(ws); return await Reports.RunDueAsync(); }
    }

    private static async Task<Env> Start(bool email = true, Action<IServiceCollection>? configure = null, params (string, string)[] extra)
    {
        var clock = new FakeTimeProvider(Monday);
        var settings = (email ? On : [("App:PublicBaseUrl", "https://releaseos.example.com"), ("Display:TimeZone", "America/Chicago")]).Concat(extra).GroupBy(s => s.Item1).ToDictionary(g => g.Key, g => g.Last().Item2);
        var f = new ApiFactory(settings: settings) { Clock = clock, ConfigureServices = configure };
        var rte = await As(f, Roles.RTE, "rte@sr.test");
        var e = new Env(f, clock, rte, UserId(f, "rte@sr.test"));
        await As(f, Roles.ReleaseManager, "rm@sr.test");
        SeedGates(f, e.RteId, UserId(f, "rm@sr.test"), 0);
        return e;
    }

    /// <summary>Two releases and four gates, plus <paramref name="extra"/> more gates (to make a big report).</summary>
    private static void SeedGates(ApiFactory f, string rteId, string rmId, int extra)
    {
        const string c = "'2026-11-01T00:00:00Z'";
        Sql(f, $@"
        INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CurrentStatus,OwnerUserId,CreatedAt,UpdatedAt) VALUES
          ('pa','Payments 5.2','2026-12-14','High','Gated','{rteId}',{c},{c}), ('pb','Cards 3.0','2026-12-20','Low','Planning','{rmId}',{c},{c});
        INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status) VALUES
          ('ga1','pa','Security Review','Standard',1,6,'2026-12-04','Executing','{rteId}','InProgress'), ('ga2','pa','Compliance Sign-off','Compliance',2,2,'2026-12-12','Executing','{rmId}','InProgress'),
          ('gb1','pb','Go/No-Go prep','Standard',1,4,'2026-12-11','Executing','{rmId}','Pending'), ('gb2','pb','Ops Readiness','Standard',2,1,'2026-12-06','Executing','{rteId}','Pending');");
        if (extra > 0)
            Sql(f, "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status) VALUES "
                + string.Join(",", Enumerable.Range(0, extra).Select(i => $"('gx{i}','pa','Extra gate number {i} with a long enough name to make the file big','Standard',{10 + i},1,'2026-12-{(i % 20) + 8:00}','Executing','{rteId}','Pending')")));
    }

    private static object Body(string name = "Gate status", string format = "Html", string report = "gates", object? filters = null, string freq = "Weekly", string? runOn = null, string? section = null) =>
        new { name, reportKey = report, format, section, filters, frequency = freq, weekDay = freq == "Weekly" ? 1 : (int?)null, dayOfMonth = freq == "Monthly" ? 15 : (int?)null, runOn, sendTime = "08:00", zoneId = "America/Chicago", subject = "Gate status" };

    private static async Task<(string Id, int Version)> Make(Env e, object? body = null, params string[] external)
    {
        await e.Relogin();
        var r = await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", body ?? Body());
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await Json(r);
        var id = j.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, (await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{id}/recipients", new { userId = UserId(e.F, "rm@sr.test") })).StatusCode);
        foreach (var a in external) Assert.Equal(HttpStatusCode.Created, (await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{id}/recipients", new { address = a })).StatusCode);
        return (id, j.GetProperty("version").GetInt32());
    }

    private static async Task<HttpResponseMessage> Post(HttpClient c, string url, object? body = null, string? ifMatch = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (ifMatch is not null) req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await c.SendAsync(req);
    }

    private static async Task<JsonElement> Activate(Env e, string id)
    {
        await e.Relogin();
        var v = (await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}"))).GetProperty("schedule").GetProperty("version").GetInt32();
        var r = await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:activate", null, v.ToString());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await Json(r);
    }

    // ---- off by default, and the words when email is not configured -----------------------------------------------------------------

    [Fact]
    public async Task A_schedule_is_a_draft_and_nothing_is_built_queued_sent_or_alerted_until_its_owner_switches_it_on()
    {
        using var e = await Start();
        var (id, _) = await Make(e);
        var d = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}"));
        Assert.Equal("Draft", d.GetProperty("schedule").GetProperty("status").GetString());
        Assert.Equal("Every Monday at 08:00 (America/Chicago)", d.GetProperty("schedule").GetProperty("when").GetString());
        Assert.True(d.GetProperty("status").GetProperty("canSend").GetBoolean());
        Assert.Equal(0, await e.RunDue());
        e.Clock.Advance(TimeSpan.FromDays(14)); Assert.Equal(0, await e.RunDue());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends"));
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'"));
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE ErrorMessage LIKE '%scheduled report%'"));
        Assert.Empty(e.F.EmailProvider.Attempts);
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType IN ('ScheduledReport','ScheduledReportRecipient')"));   // created, one recipient added
    }

    [Fact]
    public async Task With_email_not_configured_the_screen_says_so_and_nothing_pretends_to_send_but_a_preview_still_works()
    {
        using var e = await Start(email: false);
        var (id, v) = await Make(e);
        var d = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}"));
        Assert.False(d.GetProperty("status").GetProperty("canSend").GetBoolean());
        Assert.Contains("Email delivery is off", d.GetProperty("status").GetProperty("cannotSendBecause").GetString());
        Assert.Equal(HttpStatusCode.OK, (await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}/preview")).StatusCode);
        var on = await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:activate", null, v.ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, on.StatusCode); Assert.Equal("EmailOff", await Guard(on));
        foreach (var url in new[] { $"/api/v1/scheduled-reports/{id}:send", $"/api/v1/scheduled-reports/{id}:test" })
        {
            var r = await Post(e.Rte, url);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode); Assert.Equal("EmailOff", await Guard(r));
        }
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends"));
    }

    [Fact]
    public async Task A_schedule_needs_a_recipient_a_report_the_owner_may_read_and_a_valid_time_and_only_its_owner_previews_sends_or_switches_it_on()
    {
        using var e = await Start();
        var bad = await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", Body(report: "nonsense"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode); Assert.Equal("UnknownReport", await Guard(bad));
        Assert.Equal("BadFormat", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", Body(format: "Xlsx"))));
        Assert.Equal("BadSection", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", Body(section: "gates"))));   // only a CSV picks a table
        Assert.Equal("BadDayOfMonth", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", new { name = "m", reportKey = "gates", format = "Html", frequency = "Monthly", dayOfMonth = 31, sendTime = "08:00", zoneId = "UTC" })));
        Assert.Equal("BadZone", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", new { name = "z", reportKey = "gates", format = "Html", frequency = "Weekly", weekDay = 1, sendTime = "08:00", zoneId = "Mars/Olympus" })));
        var r = await Json(await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", Body()));
        var id = r.GetProperty("id").GetString()!;
        Assert.Equal("DuplicateName", await Guard(await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", Body())));
        var none = await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:activate", null, "1");
        Assert.Equal("NoRecipients", await Guard(none));
        // a filter the report refuses is told when the schedule is switched on, in the report's own words, not found out by a failed send
        var badFilter = await Json(await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", Body("Bad filter", filters: new { status = "Gated" })));
        var bfId = badFilter.GetProperty("id").GetString()!;
        await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{bfId}/recipients", new { address = "ceo@example.com" });
        var refused = await Post(e.Rte, $"/api/v1/scheduled-reports/{bfId}:activate", null, "1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode); Assert.Equal("BadFilters", await Guard(refused));
        Assert.Contains("status must be one of", (await Json(refused)).GetProperty("message").GetString());
        Assert.Equal("NotMember", await Guard(await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{id}/recipients", new { userId = "nobody" })));
        Assert.Equal("BadAddress", await Guard(await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{id}/recipients", new { address = "not an address" })));
        Assert.Equal(HttpStatusCode.Created, (await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{id}/recipients", new { address = "ceo@example.com" })).StatusCode);
        Assert.Equal("AlreadyRecipient", await Guard(await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{id}/recipients", new { address = "CEO@example.com" })));
        // another administrator is not the owner: preview, test, send now and switch-on are refused (the report is built with the OWNER's access); pausing is allowed, and taking over makes it theirs
        var other = await As(e.F, Roles.ReleaseManager, "rm2@sr.test");
        foreach (var (m, url) in new[] { ("GET", $"/api/v1/scheduled-reports/{id}/preview"), ("POST", $"/api/v1/scheduled-reports/{id}:test"), ("POST", $"/api/v1/scheduled-reports/{id}:send"), ("POST", $"/api/v1/scheduled-reports/{id}:activate") })
        {
            var res = m == "GET" ? await other.GetAsync(url) : await Post(other, url, null, "1");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode); Assert.Equal("NotOwner", await Guard(res));
        }
        var took = await Post(other, $"/api/v1/scheduled-reports/{id}:take-over", null, "1");
        Assert.Equal(HttpStatusCode.OK, took.StatusCode);
        Assert.True((await Json(took)).GetProperty("ownedByViewer").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync($"/api/v1/scheduled-reports/{id}/preview")).StatusCode);
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReport' AND Action='OwnerChanged'"));
        // a stale version is 409 with the current row
        var stale = await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:take-over", null, "1");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    // ---- exactly once ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_schedule_fires_once_at_its_time_even_across_a_restart_and_two_hosts_and_never_before_it_was_switched_on()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        await Activate(e, id);   // Monday 14:00 UTC: this Monday's time is not later than that, so nothing fires for it
        Assert.Equal(0, await e.RunDue());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends"));
        e.Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        Assert.Equal(0, await e.RunDue());
        e.Clock.Advance(TimeSpan.FromMinutes(1));   // 2026-12-14 14:00 UTC = 08:00 in Chicago
        using var second = e.F.WithWebHostBuilder(_ => { });
        var other = second.Services.GetRequiredService<ScheduledReportService>();
        async Task<int> Pass(ScheduledReportService s) { using var _ = WorkspaceScope.Enter("default"); return await s.RunDueAsync(); }
        var results = await Task.WhenAll(Pass(e.Reports), Pass(other), Pass(e.Reports), Pass(other));   // two hosts racing, each pass run twice (a restart repeats the pass)
        Assert.Equal(1, results.Sum());
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends WHERE Kind='Schedule'"));
        Assert.Equal("schedule:2026-12-14T14:00:00Z", Scalar(e.F, "SELECT PeriodKey FROM ScheduledReportSends"));
        Assert.Equal("Queued", Scalar(e.F, "SELECT Status FROM ScheduledReportSends"));
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'"));
        Assert.Equal(0, await e.RunDue());
        e.Clock.Advance(TimeSpan.FromHours(3)); Assert.Equal(0, await e.RunDue());
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'"));
        e.Clock.Advance(TimeSpan.FromDays(7));   // the next week is the next period
        Assert.Equal(1, await e.RunDue());
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends WHERE Kind='Schedule'"));
        await e.Processor.ProcessDueAsync(); await e.Processor.ProcessDueAsync();   // delivering twice does not repeat a message
        Assert.Equal(4, e.F.EmailProvider.Sent.Count(m => m.Subject.StartsWith("Gate status")));
    }

    [Fact]
    public async Task A_host_that_dies_while_building_leaves_a_lease_and_another_host_takes_the_send_over_without_a_second_mail()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        await Activate(e, id);
        e.Clock.Advance(TimeSpan.FromDays(7));
        Sql(e.F, $"INSERT INTO ScheduledReportSends(Id,WorkspaceId,ScheduleId,PeriodKey,Kind,Status,OwnerUserId,ReportKey,Format,FiltersJson,CreatedAt,NextAttemptAt,AttemptCount) VALUES('dead','default','{id}','schedule:2026-12-14T14:00:00Z','Schedule','Pending','{e.RteId}','gates','Html','{{}}','2026-12-14T14:00:00Z','2026-12-14T14:10:00Z',1)");
        Assert.Equal(0, await e.RunDue());   // the lease holds
        e.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, await e.RunDue());
        Assert.Equal(("Queued", "2"), (Scalar(e.F, "SELECT Status FROM ScheduledReportSends"), Scalar(e.F, "SELECT AttemptCount FROM ScheduledReportSends")));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends"));
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'"));
    }

    [Fact]
    public async Task A_send_missed_by_more_than_the_catch_up_window_is_recorded_and_alerted_never_sent_late()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        await Activate(e, id);
        e.Clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromHours(13));
        Assert.Equal(0, await e.RunDue());
        Assert.Equal(("Failed", 0L), (Scalar(e.F, "SELECT Status FROM ScheduledReportSends"), Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'")));
        Assert.Contains("was not sent late", Scalar(e.F, "SELECT LastError FROM ScheduledReportSends"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='DeliveryFailed' AND IsResolved=0 AND ErrorMessage LIKE '%not sent late%'"));
        Assert.Equal(0, await e.RunDue());
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends"));
    }

    [Fact]
    public async Task Pausing_stops_a_schedule_and_resuming_does_not_send_what_was_missed()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        await Activate(e, id);
        var v = (await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}"))).GetProperty("schedule").GetProperty("version").GetInt32();
        var paused = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:pause", new { reason = "Holiday" }, v.ToString()));
        Assert.Equal(("Paused", "Holiday"), (paused.GetProperty("status").GetString(), paused.GetProperty("pauseReason").GetString()));
        e.Clock.Advance(TimeSpan.FromDays(8)); Assert.Equal(0, await e.RunDue());   // the Monday passed while it was paused
        await Activate(e, id);
        Assert.Equal(0, await e.RunDue());   // resumed after that Monday: nothing is sent late
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends"));
        e.Clock.Advance(TimeSpan.FromDays(6));   // resumed on a Tuesday: the next Monday 08:00 is the first send
        Assert.Equal(1, await e.RunDue());
        Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReport' AND Action IN ('Paused','Resumed')"));
    }

    [Fact]
    public async Task A_monthly_schedule_fires_on_its_day_of_the_month_in_its_zone()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body("Monthly gates", freq: "Monthly"), "ceo@example.com");   // the 15th at 08:00 Chicago
        await Activate(e, id);
        e.Clock.Advance(TimeSpan.FromDays(8));   // 2026-12-15 14:00 UTC
        Assert.Equal(1, await e.RunDue());
        Assert.Equal("schedule:2026-12-15T14:00:00Z", Scalar(e.F, "SELECT PeriodKey FROM ScheduledReportSends"));
        Assert.Equal(0, await e.RunDue());   // the next month's day is the Domain tests' (a frozen clock that jumps a month makes every timer of the host fire: minutes)
    }

    [Fact]
    public async Task A_one_off_is_refused_when_its_day_has_passed_and_completes_for_good_once_it_has_been_sent()
    {
        using var e = await Start();
        var past = await Make(e, Body("Past one-off", freq: "Once", runOn: "2026-12-01"), "ceo@example.com");
        Assert.Equal("BadRunOn", await Guard(await Post(e.Rte, $"/api/v1/scheduled-reports/{past.Id}:activate", null, "1")));
        var once = await Make(e, Body("One-off", freq: "Once", runOn: "2026-12-24"), "ceo@example.com");
        await Activate(e, once.Id);
        e.Clock.Advance(TimeSpan.FromDays(17));   // 2026-12-24 14:00 UTC = 08:00 in Chicago
        Assert.Equal(1, await e.RunDue());
        await e.Relogin();
        var done = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{once.Id}"));
        Assert.Equal("Completed", done.GetProperty("schedule").GetProperty("status").GetString());
        Assert.Equal(1, Count(e.F, $"SELECT COUNT(*) FROM ScheduledReportSends WHERE ScheduleId='{once.Id}' AND Status='Queued'"));
        e.Clock.Advance(TimeSpan.FromDays(10)); Assert.Equal(0, await e.RunDue());
        Assert.Equal(1, Count(e.F, $"SELECT COUNT(*) FROM ScheduledReportSends WHERE ScheduleId='{once.Id}'"));
        await e.Relogin();   // a completed one-off does not change again
        var back = await Post(e.Rte, $"/api/v1/scheduled-reports/{once.Id}:activate", null, done.GetProperty("schedule").GetProperty("version").GetInt32().ToString());
        Assert.Equal("WrongState", await Guard(back));
    }

    // ---- the copy ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_stored_copy_equals_the_preview_and_what_the_provider_was_given_and_every_send_is_audited_with_its_hash()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        var p = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}/preview"));
        Assert.Equal(4, p.GetProperty("rowCount").GetInt32());
        Assert.Equal(2, p.GetProperty("recipientCount").GetInt32());
        Assert.Equal(1, p.GetProperty("externalRecipientCount").GetInt32());
        Assert.Contains("Security Review", p.GetProperty("html").GetString());
        var send = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send"));
        Assert.Equal("Queued", send.GetProperty("status").GetString());
        Assert.Equal(p.GetProperty("bodyHash").GetString(), send.GetProperty("bodyHash").GetString());   // the same instant, the same render: the same hash
        var copy = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/send-log/{send.GetProperty("id").GetString()}"));
        Assert.Equal(p.GetProperty("html").GetString(), copy.GetProperty("html").GetString());
        Assert.Equal(p.GetProperty("text").GetString(), copy.GetProperty("text").GetString());
        Assert.Equal(p.GetProperty("subject").GetString(), copy.GetProperty("subject").GetString());
        await e.Processor.ProcessDueAsync();
        var sent = e.F.EmailProvider.Sent.Where(m => m.Subject.StartsWith("Gate status")).ToList();
        Assert.Equal(2, sent.Count);
        var marker = "https://releaseos.example.com/api/v1/scheduled-reports/unsubscribe?t=";
        foreach (var m in sent)   // a recipient's copy differs from the stored one only where its own unsubscribe address is
        {
            Assert.Contains(marker, m.Html);
            var norm = Regex.Replace(m.Html, Regex.Escape(marker) + "[^\"<]*", "U");
            Assert.Equal(Regex.Replace(p.GetProperty("html").GetString()!, Regex.Escape(System.Net.WebUtility.HtmlEncode(p.GetProperty("unsubscribePlaceholder").GetString()!)), "U"), norm);
        }
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReportSend' AND Action='Queued' AND AfterJson LIKE '%\"report\":\"gates\"%' AND AfterJson LIKE '%\"rows\":4%' AND AfterJson LIKE '%" + send.GetProperty("bodyHash").GetString() + "%' AND AfterJson LIKE '%ceo@example.com%'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReportSend' AND Action='Requested'"));
    }

    [Fact]
    public async Task A_csv_and_a_pdf_travel_as_an_attachment_that_is_the_stored_file_byte_for_byte_with_its_hash_in_the_log_and_the_audit_row()
    {
        using var e = await Start();
        foreach (var (fmt, ext, type) in new[] { ("Csv", "csv", "text/csv"), ("Pdf", "pdf", "application/pdf") })
        {
            var (id, _) = await Make(e, Body("Gates " + fmt, fmt), "ceo@example.com");
            var preview = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}/preview"));
            var send = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send"));
            Assert.Equal("Queued", send.GetProperty("status").GetString());
            var sha = send.GetProperty("attachmentSha256").GetString()!;
            Assert.Equal(preview.GetProperty("attachmentSha256").GetString(), sha);   // csv is byte-identical at one instant; the pdf is too (same model, same clock)
            Assert.EndsWith("." + ext, send.GetProperty("attachmentName").GetString());
            var file = await e.Rte.GetAsync($"/api/v1/scheduled-reports/send-log/{send.GetProperty("id").GetString()}/attachment");
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            var bytes = await file.Content.ReadAsByteArrayAsync();
            Assert.Equal(sha, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.Equal(sha, file.Headers.GetValues("X-Content-SHA256").Single());
            await e.Processor.ProcessDueAsync();
            var mail = e.F.EmailProvider.Sent.Where(m => m.Attachment is not null && m.Attachment.Name.EndsWith("." + ext)).ToList();
            Assert.Equal(2, mail.Count);   // the recipient and the outside address, each with the attachment
            foreach (var m in mail) { Assert.Equal(bytes, m.Attachment!.Bytes); Assert.StartsWith(type, m.Attachment.ContentType); Assert.Contains(sha[..12], m.Text); }
            Assert.Equal(1, Count(e.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReportSend' AND Action='Queued' AND AfterJson LIKE '%{sha}%'"));
            if (fmt == "Pdf") Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes[..4]));
        }
    }

    [Fact]
    public async Task A_report_with_no_rows_says_so_and_is_not_sent_to_the_team_and_a_test_to_yourself_still_arrives_saying_it()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body("Nothing", "Csv", filters: new { status = "Waived" }), "ceo@example.com");
        var p = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}/preview"));
        Assert.True(p.GetProperty("nothingToReport").GetBoolean());
        Assert.Contains("no rows", p.GetProperty("text").GetString());
        var send = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send"));
        Assert.Equal("NoData", send.GetProperty("status").GetString());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReportSend' AND Action='NoData'"));
        var test = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:test"));
        Assert.Equal("Queued", test.GetProperty("status").GetString()); Assert.Equal(1, test.GetProperty("recipientCount").GetInt32());
        await e.Processor.ProcessDueAsync();
        var mail = Assert.Single(e.F.EmailProvider.Sent, m => m.To == "rte@sr.test");
        Assert.Null(mail.Attachment);   // an empty file is never sent
        Assert.Contains("no rows", mail.Text);
    }

    [Fact]
    public async Task An_attachment_over_the_size_cap_is_refused_in_words_and_alerted_not_sent_truncated()
    {
        using var e = await Start(extra: ("Notifications:ScheduledReports:MaxAttachmentBytes", "10000"));
        Sql(e.F, "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status) VALUES " + string.Join(",", Enumerable.Range(0, 220).Select(i => $"('gz{i}','pa','Extra gate number {i} with a long enough name to make the file big','Standard',{20 + i},1,'2026-12-20','Executing','{e.RteId}','Pending')")));
        var (id, _) = await Make(e, Body("Big", "Csv"), "ceo@example.com");
        var p = await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}/preview");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, p.StatusCode); Assert.Equal("TooLarge", await Guard(p));
        Assert.Contains("limit for an attachment", (await Json(p)).GetProperty("message").GetString());
        var send = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send"));
        Assert.Equal("Failed", send.GetProperty("status").GetString());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%scheduled report%' AND ErrorMessage LIKE '%limit for an attachment%'"));
        // the same report as HTML in the email body says how many rows are shown and how many there are, never cutting silently
        var (hid, _) = await Make(e, Body("Big html", "Html"), "ceo@example.com");
        var hp = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{hid}/preview"));
        Assert.Matches(@"Showing the first \d+ of 224 rows", hp.GetProperty("text").GetString());
    }

    // ---- failure: retried, then alerted ---------------------------------------------------------------------------------------------

    private sealed class FlakySource(IScheduledReportSource inner) : IScheduledReportSource
    {
        public static volatile bool Fail;
        public Task<IReadOnlyList<ReportInfo>> CatalogAsync(string workspaceId, string userId, CancellationToken ct) => inner.CatalogAsync(workspaceId, userId, ct);
        public Task<ScheduledReportBuild> BuildAsync(string workspaceId, string ownerUserId, string reportKey, IReadOnlyDictionary<string, string> filters, CancellationToken ct) =>
            Fail ? throw new InvalidOperationException("the report source is unavailable") : inner.BuildAsync(workspaceId, ownerUserId, reportKey, filters, ct);
    }

    [Fact]
    public async Task A_build_that_fails_is_retried_with_growing_waits_then_given_up_with_an_alert_that_resolves_when_it_works_again()
    {
        FlakySource.Fail = false;
        using var e = await Start(configure: s => { s.Remove(s.Single(d => d.ServiceType == typeof(IScheduledReportSource))); s.AddSingleton<IScheduledReportSource>(sp => new FlakySource(ActivatorUtilities.CreateInstance<ScheduledReportSource>(sp))); });
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        await Activate(e, id);
        e.Clock.Advance(TimeSpan.FromDays(7));
        FlakySource.Fail = true;
        try
        {
            Assert.Equal(1, await e.RunDue());   // attempt 1 fails: tried again in 5 minutes
            Assert.Equal(("Pending", "1"), (Scalar(e.F, "SELECT Status FROM ScheduledReportSends"), Scalar(e.F, "SELECT AttemptCount FROM ScheduledReportSends")));
            Assert.Equal("2026-12-14T14:05:00Z", Scalar(e.F, "SELECT NextAttemptAt FROM ScheduledReportSends"));
            var alert = Scalar(e.F, "SELECT ErrorMessage FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%scheduled report%'");
            Assert.Contains("attempt 1 of 3", alert); Assert.Contains("will be tried again", alert);
            Assert.Equal(0, await e.RunDue());
            e.Clock.Advance(TimeSpan.FromMinutes(5)); Assert.Equal(1, await e.RunDue());
            Assert.Equal("2026-12-14T14:15:00Z", Scalar(e.F, "SELECT NextAttemptAt FROM ScheduledReportSends"));
            e.Clock.Advance(TimeSpan.FromMinutes(10)); Assert.Equal(1, await e.RunDue());
            Assert.Equal(("Failed", "3"), (Scalar(e.F, "SELECT Status FROM ScheduledReportSends"), Scalar(e.F, "SELECT AttemptCount FROM ScheduledReportSends")));
            Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'"));
            Assert.Contains("given up on after 3 attempts", Scalar(e.F, "SELECT ErrorMessage FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%scheduled report%'"));
            Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%scheduled report%'"));
            Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReportSend' AND Action='Failed'"));
            Assert.Equal(2, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReportSend' AND Action='Retry'"));
        }
        finally { FlakySource.Fail = false; }
        await e.Relogin();
        var ok = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send"));
        Assert.Equal("Queued", ok.GetProperty("status").GetString());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%scheduled report%'"));
    }

    [Fact]
    public async Task A_message_the_provider_will_not_take_is_retried_by_the_email_sender_then_given_up_and_alerted_for_that_address()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send");
        e.F.EmailProvider.FailTimes["ceo@example.com"] = 99;
        for (var i = 0; i < 3; i++) { await e.Processor.ProcessDueAsync(); e.Clock.Advance(TimeSpan.FromMinutes(5)); }
        Assert.Equal("DeadLetter", Scalar(e.F, "SELECT Status FROM EmailOutbox WHERE ToAddress='ceo@example.com'"));
        Assert.Equal("Sent", Scalar(e.F, "SELECT Status FROM EmailOutbox WHERE ToAddress='rm@sr.test'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%ceo@example.com%'"));
        var log = (await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/send-log?scheduleId={id}"))).GetProperty("sends")[0];
        Assert.Equal((1, 1), (log.GetProperty("sent").GetInt32(), log.GetProperty("givenUp").GetInt32()));
    }

    // ---- who reads what -------------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task A_report_is_built_as_its_owner_never_wider_an_analytics_tab_reads_only_the_workspaces_the_owner_belongs_to()
    {
        using var e = await Start();
        Sql(e.F, $"INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('wb','Beta Unit','beta','2026-11-01T00:00:00Z')");
        Sql(e.F, $"INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('wb','{e.RteId}','RTE','2026-11-01T00:00:00Z')");   // the RTE belongs to both; a Viewer below belongs to the default one only
        var viewer = await As(e.F, Roles.Viewer, "viewer@sr.test");
        var viewerId = UserId(e.F, "viewer@sr.test");
        var filters = new Dictionary<string, string> { ["workspaces"] = "all" };
        ScheduledReportView? made;
        using (WorkspaceScope.Enter("default"))
        {
            // an administrator makes a schedule, then it is taken over by (or its owner becomes) a Viewer: the service is asked directly, the same code the endpoint calls
            var r = await e.Reports.CreateAsync(new ScheduledReportInput("VP view", "analytics-vp", null, "Html", filters, "Weekly", 1, null, null, "08:00", "America/Chicago", "VP view"), new Actor(viewerId));
            Assert.True(r.IsOk, string.Join("; ", r.Failures.Select(f => f.Message))); made = r.Value;
            var p = await e.Reports.PreviewAsync(made!.Id, new Actor(viewerId));
            Assert.True(p.IsOk, string.Join("; ", p.Failures.Select(f => f.Message)));
            Assert.Contains("Default", p.Value!.Html); Assert.DoesNotContain("Beta Unit", p.Value.Html);   // the Viewer is a member of one workspace: the "all" of their scope is that one
            Assert.DoesNotContain("Beta Unit", p.Value.Text);
        }
        // the administrator who belongs to both: the same filter reads both (so the filter above did bound the Viewer, it did not just fail to find anything)
        var both = await e.Rte.PostAsJsonAsync("/api/v1/scheduled-reports", Body("VP both", report: "analytics-vp", filters: filters));
        var bid = (await Json(both)).GetProperty("id").GetString()!;
        var bp = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{bid}/preview"));
        Assert.Contains("Beta Unit", bp.GetProperty("html").GetString());
        // a Viewer is not an administrator: the endpoints keep schedules to RTE and Release Manager
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/scheduled-reports", Body("Nope"))).StatusCode);
        // a person who is not a member of the workspace cannot be added as a recipient
        Sql(e.F, "INSERT INTO Users(Id,Email,DisplayName,Role,Handle) VALUES('outsider','out@sr.test','Outsider','Viewer','outsider')");
        Assert.Equal("NotMember", await Guard(await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{bid}/recipients", new { userId = "outsider" })));
    }

    [Fact]
    public async Task An_owner_who_loses_access_pauses_the_schedule_with_the_reason_and_an_alert_and_nothing_is_sent_on_their_behalf()
    {
        using var e = await Start();
        var other = await As(e.F, Roles.ReleaseManager, "owner2@sr.test");
        var (id, _) = await Make(other, e);
        await Activate(other, id);
        e.Clock.Advance(TimeSpan.FromDays(7));
        Sql(e.F, $"UPDATE Users SET IsActive=0 WHERE Id='{UserId(e.F, "owner2@sr.test")}'");   // the owner is deactivated
        Assert.Equal(1, await e.RunDue());
        Assert.Equal(("Failed", 0L), (Scalar(e.F, "SELECT Status FROM ScheduledReportSends"), Count(e.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='ScheduledReport'")));
        await e.Relogin();
        var d = await Json(await e.Rte.GetAsync($"/api/v1/scheduled-reports/{id}"));
        Assert.Equal("Paused", d.GetProperty("schedule").GetProperty("status").GetString());
        Assert.Contains("no longer an active member", d.GetProperty("schedule").GetProperty("pauseReason").GetString());
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%scheduled report%' AND ErrorMessage LIKE '%no longer an active member%'"));
        e.Clock.Advance(TimeSpan.FromDays(7)); Assert.Equal(0, await e.RunDue());   // paused: nothing more is tried
        await e.Relogin();
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportSends"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReport' AND Action='Paused' AND ActorUserId IS NULL"));
    }

    private static async Task<(string Id, int Version)> Make(HttpClient owner, Env e)
    {
        var r = await owner.PostAsJsonAsync("/api/v1/scheduled-reports", Body("Owned by two"));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await Json(r); var id = j.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync($"/api/v1/scheduled-reports/{id}/recipients", new { address = "ceo@example.com" })).StatusCode);
        return (id, j.GetProperty("version").GetInt32());
    }

    private static async Task<JsonElement> Activate(HttpClient owner, string id)
    {
        var v = (await Json(await owner.GetAsync($"/api/v1/scheduled-reports/{id}"))).GetProperty("schedule").GetProperty("version").GetInt32();
        var r = await Post(owner, $"/api/v1/scheduled-reports/{id}:activate", null, v.ToString());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await Json(r);
    }

    [Fact]
    public async Task A_person_recipient_who_left_the_workspace_is_skipped_and_the_audit_row_says_so()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        Sql(e.F, $"DELETE FROM WorkspaceMembers WHERE UserId='{UserId(e.F, "rm@sr.test")}' AND WorkspaceId='default'");
        var send = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send"));
        Assert.Equal(1, send.GetProperty("recipientCount").GetInt32());
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReportSend' AND Action='Queued' AND AfterJson LIKE '%not an active member%'"));
    }

    // ---- unsubscribe ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_unsubscribe_link_asks_first_and_only_the_press_unsubscribes_and_a_forged_link_changes_nothing()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send");
        await e.Processor.ProcessDueAsync();
        var mail = e.F.EmailProvider.Sent.First(m => m.To == "ceo@example.com");
        var url = Regex.Match(mail.Text, @"https://releaseos\.example\.com/api/v1/scheduled-reports/unsubscribe\?t=\S+").Value;
        Assert.NotEmpty(url);
        var anon = e.F.CreateClient();
        var path = url["https://releaseos.example.com".Length..];
        var page = await anon.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Unsubscribe from this scheduled report?", await page.Content.ReadAsStringAsync());
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportRecipients WHERE UnsubscribedAt IS NOT NULL"));   // opening the link changes nothing
        var token = Uri.UnescapeDataString(path[(path.IndexOf("t=", StringComparison.Ordinal) + 2)..]);
        var bad = await anon.PostAsync("/api/v1/scheduled-reports/unsubscribe", new FormUrlEncodedContent(new Dictionary<string, string> { ["t"] = token[..^3] + "xyz" }));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportRecipients WHERE UnsubscribedAt IS NOT NULL"));
        var done = await anon.PostAsync("/api/v1/scheduled-reports/unsubscribe", new FormUrlEncodedContent(new Dictionary<string, string> { ["t"] = token }));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM ScheduledReportRecipients WHERE UnsubscribedAt IS NOT NULL AND Address='ceo@example.com'"));
        Assert.Equal(1, Count(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScheduledReportRecipient' AND Action='Unsubscribed'"));
        var second = await Json(await Post(e.Rte, $"/api/v1/scheduled-reports/{id}:send"));
        Assert.Equal(1, second.GetProperty("recipientCount").GetInt32());   // the unsubscribed address is not mailed again
        var again = await Json(await e.Rte.PostAsJsonAsync($"/api/v1/scheduled-reports/{id}/recipients", new { address = "ceo@example.com" }));
        Assert.Equal("Unsubscribed", again.GetProperty("guard").GetString());
    }

    // ---- the executive digest is untouched ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_executive_digest_has_its_own_tables_and_a_scheduled_report_does_not_touch_them()
    {
        using var e = await Start();
        var (id, _) = await Make(e, Body(), "ceo@example.com");
        await Activate(e, id);
        Assert.Equal(0, Count(e.F, "SELECT COUNT(*) FROM ExecDigestSettings") + Count(e.F, "SELECT COUNT(*) FROM ExecDigestRecipients") + Count(e.F, "SELECT COUNT(*) FROM ExecDigestSends"));
        var digest = await e.Rte.GetAsync("/api/v1/exec-digest");
        Assert.Equal(HttpStatusCode.OK, digest.StatusCode);
        Assert.False((await Json(digest)).GetProperty("settings").GetProperty("configured").GetBoolean());
    }
}
