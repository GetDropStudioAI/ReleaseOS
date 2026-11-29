using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Email;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;
using IcsCalendar = Ical.Net.Calendar;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-178 (D56, D63): CAB meeting scheduling over HTTP. A meeting with a chair and attendees, a weekly option from a fixed set, invitations through the inbox (and email, with a calendar file, when it is on), answers
/// Accepted, Declined or Tentative, the holiday calendar respected, and the meeting shown once, with a stable UID, in the calendar and the ICS feeds. Invitations and answers are audited. With the module off every route answers 404
/// and the calendar and feeds carry no meeting. No real mail: a fake provider.
/// </summary>
public class CabSchedulingTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-29T12:00:00Z");
    private const string Mon = "2026-12-07T15:00:00Z", MonEnd = "2026-12-07T16:00:00Z";
    private static readonly (string, string)[] EmailOn =
    [
        ("Notifications:Smtp:Enabled", "true"), ("Notifications:Email:From:Address", "releaseos@example.com"), ("Notifications:Email:Smtp:Host", "smtp.example.com"),
        ("Notifications:Email:BackoffBaseSeconds", "60"), ("Notifications:Email:MaxAttempts", "3"), ("Notifications:Email:DigestHourUtc", "7"), ("App:PublicBaseUrl", "https://releaseos.example.com"),
    ];

    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));
    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;
    private static int Ver(JsonElement e) => e.GetProperty("version").GetInt32();

    private static async Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string url, object? body = null, int? ifMatch = null)
    {
        using var req = new HttpRequestMessage(m, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (ifMatch is int v) req.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{v}\""));
        return await c.SendAsync(req);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<string> Refused(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("guard").GetString()!;
    }

    private sealed record World(ApiFactory F, FakeTimeProvider Clock, HttpClient Rte, HttpClient Rm, HttpClient Viewer, string RteId, string RmId, string ViewerId) : IDisposable
    {
        public void Dispose() => F.Dispose();
    }

    private static async Task<World> Start(bool enableModule = true, bool email = false)
    {
        var clock = new FakeTimeProvider(T0);
        var f = new ApiFactory(settings: email ? EmailOn.ToDictionary(s => s.Item1, s => s.Item2) : null) { Clock = clock };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        if (enableModule) (await Send(rte, HttpMethod.Post, "/api/v1/modules/cab:enable", new { }, 0)).EnsureSuccessStatusCode();
        return new World(f, clock, rte, rm, viewer, UserId(f, "rte@x.com"), UserId(f, "rm@x.com"), UserId(f, "v@x.com"));
    }

    private static Task<HttpResponseMessage> Create(HttpClient c, object body) => Send(c, HttpMethod.Post, "/api/v1/cab/meetings", body);

    private static object Body(string[] attendees, string? repeat = null, int? occurrences = null, string starts = Mon, string ends = MonEnd, string? chair = null, string title = "Weekly CAB") =>
        new { title, startsAt = starts, endsAt = ends, chairUserId = chair, location = "Room 4", attendeeUserIds = attendees, repeat, occurrences };

    private static async Task<string> Feed(ApiFactory f, string path)
    {
        using var c = f.CreateClient();
        var r = await c.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadAsStringAsync();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpClient, string> Tokens = new();

    /// <summary>One calendar link per person; the scope is the end of its address (all.ics, mine.ics, freezes.ics).</summary>
    private static async Task<string> FeedPath(HttpClient c, string scope)
    {
        if (!Tokens.TryGetValue(c, out var token))
        {
            token = (await Ok(await c.PostAsJsonAsync("/api/v1/me/ics-tokens", new { scope = "all" }))).GetProperty("token").GetString()!;
            Tokens.Add(c, token);
        }
        return $"/api/v1/ics/{token}/{scope}.ics";
    }

    private static string[] CabUids(string ics) => [.. IcsCalendar.Load(ics)!.Events.Where(e => e.Uid!.EndsWith("-cab@releasemgmt", StringComparison.Ordinal)).Select(e => e.Uid!).Order(StringComparer.Ordinal)];

    // ---- the module guard ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_the_module_off_the_new_routes_are_404_and_no_meeting_reaches_the_calendar_or_the_feeds()
    {
        using var w = await Start(enableModule: false);
        Sql(w.F, $"INSERT INTO CabMeetings(Id,Title,StartsAt,EndsAt,ChairUserId,CreatedByUserId,CreatedAt) VALUES('m1','Hidden','{Mon}','{MonEnd}','{w.RteId}','{w.RteId}','2026-11-29T00:00:00Z');" +
                       $"INSERT INTO CabAttendees(MeetingId,UserId) VALUES('m1','{w.RteId}');");
        foreach (var (m, url) in new[] { (HttpMethod.Get, "/api/v1/cab/meetings/proposals?startsAt=2026-12-07T15:00:00Z&endsAt=2026-12-07T16:00:00Z"), (HttpMethod.Post, "/api/v1/cab/meetings/m1:respond"), (HttpMethod.Post, "/api/v1/cab/meetings") })
        {
            var r = await Send(w.Rte, m, url, m == HttpMethod.Get ? null : new { response = "Accepted" });
            Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{m} {url}: {(int)r.StatusCode}");
            Assert.Equal("", await r.Content.ReadAsStringAsync());
        }
        var cal = await Ok(await w.Rte.GetAsync("/api/v1/calendar?from=2026-12-01&to=2026-12-31"));
        Assert.True(!cal.TryGetProperty("meetings", out var ms) || ms.ValueKind == JsonValueKind.Null, "no meetings in the calendar payload");
        Assert.Empty(CabUids(await Feed(w.F, await FeedPath(w.Rte, "all"))));
        Assert.Empty(CabUids(await Feed(w.F, await FeedPath(w.Rte, "mine"))));
    }

    // ---- creating, inviting, answering -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_meeting_invites_the_attendees_through_the_inbox_and_the_invitations_are_audited_and_the_writer_has_accepted()
    {
        using var w = await Start();
        var m = await Ok(await Create(w.Rte, Body([w.RmId, w.ViewerId, w.RteId])));
        Assert.Equal($"{Id(m)}-cab@releasemgmt", m.GetProperty("uid").GetString());
        var people = m.GetProperty("attendees").EnumerateArray().ToDictionary(a => a.GetProperty("person").GetProperty("id").GetString()!);
        Assert.Equal(3, people.Count);   // the chair (the writer, who is also listed once) and the two invited
        Assert.Equal("Accepted", people[w.RteId].GetProperty("response").GetString());   // the writer accepts their own meeting by making it
        Assert.Equal(JsonValueKind.Null, people[w.RteId].GetProperty("invitedAt").ValueKind);
        Assert.Equal("NoResponse", people[w.RmId].GetProperty("response").GetString());
        Assert.NotEqual(JsonValueKind.Null, people[w.RmId].GetProperty("invitedAt").ValueKind);
        Assert.Equal(2, Count(w.F, "SELECT COUNT(*) FROM Notifications WHERE Kind='CabInvitation'"));
        Assert.Equal(0, Count(w.F, $"SELECT COUNT(*) FROM Notifications WHERE Kind='CabInvitation' AND UserId='{w.RteId}'"));
        var note = Scalar(w.F, $"SELECT Message FROM Notifications WHERE Kind='CabInvitation' AND UserId='{w.RmId}'");
        Assert.Contains("Weekly CAB", note);
        Assert.Contains("2026-12-07 15:00 UTC", note);   // UTC first, with the local time beside it (D44)
        Assert.Contains("America/Chicago", note);
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='CabMeeting' AND EntityId='{Id(m)}' AND Action='Create'"));
        Assert.Equal(2, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='CabAttendee' AND Action='Invite' AND EntityId LIKE '{Id(m)}:%'"));
        // a later invitation is one more notice and one more audit row; being invited twice is refused
        var rte2 = await As(w.F, Roles.RTE, "rte2@x.com");
        var later = await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}/attendees", new { userId = UserId(w.F, "rte2@x.com") }, Ver(m)));
        Assert.Equal(3, Count(w.F, "SELECT COUNT(*) FROM Notifications WHERE Kind='CabInvitation'"));
        Assert.Equal("CabDuplicate", await Refused(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}/attendees", new { userId = UserId(w.F, "rte2@x.com") }, Ver(later))));
        _ = rte2;
    }

    [Fact]
    public async Task An_attendee_accepts_declines_or_marks_tentative_and_can_change_their_mind_and_each_answer_is_audited_and_tells_the_chair()
    {
        using var w = await Start();
        var m = await Ok(await Create(w.Rte, Body([w.RmId, w.ViewerId])));
        var url = $"/api/v1/cab/meetings/{Id(m)}:respond";
        var a = await Ok(await Send(w.Rm, HttpMethod.Post, url, new { response = "Accepted" }));
        Assert.Equal("Accepted", a.GetProperty("response").GetString());
        Assert.NotEqual(JsonValueKind.Null, a.GetProperty("respondedAt").ValueKind);
        var b = await Ok(await Send(w.Rm, HttpMethod.Post, url, new { response = "Tentative" }));
        Assert.Equal("Tentative", b.GetProperty("response").GetString());
        Assert.True(b.GetProperty("version").GetInt32() > a.GetProperty("version").GetInt32());
        var c = await Ok(await Send(w.Rm, HttpMethod.Post, url, new { response = "Declined" }));
        Assert.Equal("Declined", c.GetProperty("response").GetString());
        // a viewer who is invited may answer (answering is not planning)
        Assert.Equal("Accepted", (await Ok(await Send(w.Viewer, HttpMethod.Post, url, new { response = "Accepted" }))).GetProperty("response").GetString());
        Assert.Equal(4, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='CabAttendee' AND Action='Respond' AND EntityId LIKE '{Id(m)}:%'"));
        Assert.Equal(4, Count(w.F, $"SELECT COUNT(*) FROM Notifications WHERE Kind='CabResponse' AND UserId='{w.RteId}'"));   // the chair is told each time
        var shown = await Ok(await w.Rte.GetAsync($"/api/v1/cab/meetings/{Id(m)}"));
        var rm = shown.GetProperty("attendees").EnumerateArray().Single(x => x.GetProperty("person").GetProperty("id").GetString() == w.RmId);
        Assert.Equal("Declined", rm.GetProperty("response").GetString());
        // refusals: not an answer, not on the roll, a stale version
        Assert.Equal("CabResponseInvalid", await Refused(await Send(w.Rm, HttpMethod.Post, url, new { response = "NoResponse" })));
        Assert.Equal("CabResponseInvalid", await Refused(await Send(w.Rm, HttpMethod.Post, url, new { response = "Maybe" })));
        var outsider = await As(w.F, Roles.RTE, "out@x.com");
        Assert.Equal("CabNotInvited", await Refused(await Send(outsider, HttpMethod.Post, url, new { response = "Accepted" })));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(w.Rm, HttpMethod.Post, url, new { response = "Accepted" }, ifMatch: 1)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(w.Rm, HttpMethod.Post, "/api/v1/cab/meetings/nope:respond", new { response = "Accepted" })).StatusCode);
    }

    [Fact]
    public async Task A_meeting_that_is_over_takes_no_more_answers_and_a_cancellation_tells_the_people_invited()
    {
        using var w = await Start();
        var m = await Ok(await Create(w.Rte, Body([w.RmId])));
        var cancelled = await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}:cancel", new { }, Ver(m)));
        Assert.Equal("Cancelled", cancelled.GetProperty("status").GetString());
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM Notifications WHERE Kind='CabMeetingCancelled' AND UserId='{w.RmId}'"));
        Assert.Equal("CabMeetingClosed", await Refused(await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}:respond", new { response = "Accepted" })));
        // the database says the same if a writer goes round the service
        var ex = Assert.ThrowsAny<Exception>(() => Sql(w.F, $"UPDATE CabAttendees SET Response='Accepted', RespondedAt='2026-11-29T12:00:00Z' WHERE MeetingId='{Id(m)}' AND UserId='{w.RmId}'"));
        Assert.Contains("takes no more responses", ex.Message);
    }

    [Fact]
    public async Task Moving_a_meeting_tells_the_roll_and_keeps_its_uid_and_raises_its_sequence()
    {
        using var w = await Start();
        var m = await Ok(await Create(w.Rte, Body([w.RmId])));
        var all = await FeedPath(w.Rte, "all");
        var before = IcsCalendar.Load(await Feed(w.F, all))!.Events.Single(e => e.Uid == $"{Id(m)}-cab@releasemgmt");
        w.Clock.Advance(TimeSpan.FromHours(1));
        var moved = await Ok(await Send(w.Rte, HttpMethod.Patch, $"/api/v1/cab/meetings/{Id(m)}", new { startsAt = "2026-12-08T15:00:00Z", endsAt = "2026-12-08T16:00:00Z" }, Ver(m)));
        Assert.Equal(Id(m), Id(moved));
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM Notifications WHERE Kind='CabMeetingUpdated' AND UserId='{w.RmId}'"));
        var after = IcsCalendar.Load(await Feed(w.F, all))!.Events.Single(e => e.Uid == $"{Id(m)}-cab@releasemgmt");
        Assert.True(after.Sequence > before.Sequence, "SEQUENCE rises with the edit");
        Assert.Equal(new DateTime(2026, 12, 8, 15, 0, 0), after.DtStart!.Value);
        // a change that is only minutes does not tell anyone
        await Ok(await Send(w.Rte, HttpMethod.Patch, $"/api/v1/cab/meetings/{Id(moved)}", new { minutes = "Notes" }, Ver(moved)));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM Notifications WHERE Kind='CabMeetingUpdated'"));
    }

    // ---- series and holidays ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_weekly_series_makes_the_meetings_from_the_fixed_set_and_a_holiday_moves_one_and_the_proposal_agrees()
    {
        using var w = await Start();
        Sql(w.F, "INSERT OR IGNORE INTO Holidays(Day,Name) VALUES('2026-12-25','Christmas Day'),('2027-01-01','New Year''s Day')");   // the default calendar has them already
        var fri = "2026-12-18T15:00:00Z"; var friEnd = "2026-12-18T16:00:00Z";
        var proposal = await Ok(await Send(w.Rte, HttpMethod.Get, $"/api/v1/cab/meetings/proposals?startsAt={fri}&endsAt={friEnd}&repeat=Weekly&occurrences=4"));
        Assert.Equal(4, proposal.GetProperty("slots").GetArrayLength());
        Assert.Equal(["Christmas Day", "New Year's Day"], proposal.GetProperty("holidays").EnumerateArray().Select(h => h.GetProperty("name").GetString()!));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM CabMeetings"));   // a proposal writes nothing

        var first = await Ok(await Create(w.Rte, Body([w.RmId], "Weekly", 4, fri, friEnd)));
        var series = first.GetProperty("series");
        Assert.Equal("Weekly", series.GetProperty("pattern").GetString());
        Assert.Equal(4, Count(w.F, "SELECT COUNT(*) FROM CabMeetings WHERE SeriesId IS NOT NULL"));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM CabMeetingSeries"));
        var slots = series.GetProperty("meetings").EnumerateArray().ToList();
        Assert.Equal(proposal.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startsAt").GetString()), slots.Select(s => s.GetProperty("startsAt").GetString()));   // what was proposed is what was made
        Assert.Equal("2026-12-28T15:00:00Z", slots[1].GetProperty("startsAt").GetString());   // Christmas Day, a Friday, moved to Monday
        Assert.Equal("Christmas Day", slots[1].GetProperty("movedBecause").GetString());
        Assert.Equal("2026-12-25", slots[1].GetProperty("movedFrom").GetString());
        Assert.Equal("2027-01-04", slots[2].GetProperty("startsAt").GetString()![..10]);   // New Year's Day, also a Friday, moved the same way
        Assert.Equal("2027-01-08", slots[3].GetProperty("startsAt").GetString()![..10]);   // the fourth still counts from the first
        Assert.Equal([1, 2, 3, 4], slots.Select(s => s.GetProperty("index").GetInt32()));
        // one invitation per person for the whole series, and an audit row for the series and each meeting
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM Notifications WHERE Kind='CabInvitation' AND UserId='{w.RmId}'"));
        Assert.Equal("CabMeetingSeries", Scalar(w.F, $"SELECT EntityType FROM Notifications WHERE Kind='CabInvitation' AND UserId='{w.RmId}'"));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='CabMeetingSeries' AND Action='Create'"));
        Assert.Equal(4, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='CabMeeting' AND Action='Create'"));
        Assert.Equal(4, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='CabAttendee' AND Action='Invite' AND EntityId LIKE '%:{w.RmId}'"));
        // one answer for the series: this meeting and every later one
        var second = slots[1].GetProperty("meetingId").GetString()!;
        await Ok(await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/meetings/{second}:respond", new { response = "Declined", applyToSeries = true }));
        Assert.Equal(3, Count(w.F, $"SELECT COUNT(*) FROM CabAttendees WHERE UserId='{w.RmId}' AND Response='Declined'"));
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM CabAttendees WHERE UserId='{w.RmId}' AND Response='NoResponse'"));   // the one before it is untouched
    }

    [Fact]
    public async Task Only_the_fixed_repeat_patterns_and_counts_are_accepted_and_attendees_must_be_members()
    {
        using var w = await Start();
        Assert.Equal("CabMeetingInvalid", await Refused(await Create(w.Rte, Body([], "Daily"))));
        Assert.Equal("CabMeetingInvalid", await Refused(await Create(w.Rte, Body([], "Weekly", 7))));
        Assert.Equal("CabMeetingInvalid", await Refused(await Create(w.Rte, Body([], "Weekly", 8, Mon, "2026-12-09T15:00:00Z"))));   // longer than a day
        Assert.Equal("CabNotMember", await Refused(await Create(w.Rte, Body(["not-a-person"]))));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM CabMeetings"));   // nothing half-made
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM CabMeetingSeries"));
        var bad = await Send(w.Rte, HttpMethod.Get, "/api/v1/cab/meetings/proposals?startsAt=soon&endsAt=later");
        Assert.Equal("CabMeetingInvalid", await Refused(bad));
        // a single meeting is made exactly when it is told; the proposal offers the next business day
        Sql(w.F, "INSERT OR REPLACE INTO Holidays(Day,Name) VALUES('2026-12-07','A day off')");
        var one = await Ok(await Send(w.Rte, HttpMethod.Get, $"/api/v1/cab/meetings/proposals?startsAt={Mon}&endsAt={MonEnd}"));
        Assert.Equal("2026-12-08T15:00:00Z", one.GetProperty("slots")[0].GetProperty("startsAt").GetString());
        Assert.Equal("A day off", one.GetProperty("slots")[0].GetProperty("movedBecause").GetString());
        Assert.Equal(Mon, (await Ok(await Create(w.Rte, Body([])))).GetProperty("startsAt").GetString());
    }

    [Fact]
    public async Task A_viewer_cannot_schedule_a_meeting()
    {
        using var w = await Start();
        Assert.Equal(HttpStatusCode.Forbidden, (await Create(w.Viewer, Body([]))).StatusCode);
    }

    // ---- the calendar and the ICS feeds -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_calendar_and_the_feeds_show_each_meeting_once_with_its_stable_uid_and_a_declined_one_leaves_my_feed()
    {
        using var w = await Start();
        var m = await Ok(await Create(w.Rte, Body([w.RmId])));
        var uid = $"{Id(m)}-cab@releasemgmt";
        var cal = await Ok(await w.Rte.GetAsync("/api/v1/calendar?from=2026-12-01&to=2026-12-31"));
        var shown = cal.GetProperty("meetings").EnumerateArray().Where(x => x.GetProperty("id").GetString() == Id(m)).ToList();
        Assert.Single(shown);
        Assert.Equal(uid, shown[0].GetProperty("uid").GetString());
        Assert.Equal("Weekly CAB", shown[0].GetProperty("title").GetString());
        Assert.Empty((await Ok(await w.Rte.GetAsync("/api/v1/calendar?from=2026-01-01&to=2026-01-31"))).GetProperty("meetings").EnumerateArray());

        var allFeed = await Feed(w.F, await FeedPath(w.Rte, "all"));
        Assert.Equal([uid], CabUids(allFeed));
        Assert.Equal(allFeed, await Feed(w.F, await FeedPath(w.Rte, "all")));   // byte-identical while nothing changes
        Assert.Equal([uid], CabUids(await Feed(w.F, await FeedPath(w.Rm, "mine"))));
        Assert.Empty(CabUids(await Feed(w.F, await FeedPath(w.Viewer, "mine"))));   // not on the roll
        var ev = IcsCalendar.Load(allFeed)!.Events.Single(e => e.Uid == uid);
        Assert.Contains("Weekly CAB", ev.Summary);
        Assert.Equal("Room 4", ev.Location);
        Assert.Equal("CONFIRMED", ev.Status);
        // declining takes it out of that person's feed; the all-trains feed still has it once
        await Ok(await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}:respond", new { response = "Declined" }));
        Assert.Empty(CabUids(await Feed(w.F, await FeedPath(w.Rm, "mine"))));
        Assert.Equal([uid], CabUids(await Feed(w.F, await FeedPath(w.Rte, "all"))));
        // cancelled stays as one CANCELLED event, so a calendar that has it drops it
        await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}:cancel", new { }, Ver(await Ok(await w.Rte.GetAsync($"/api/v1/cab/meetings/{Id(m)}")))));
        var cancelledFeed = IcsCalendar.Load(await Feed(w.F, await FeedPath(w.Rte, "all")))!.Events.Single(e => e.Uid == uid);
        Assert.Equal("CANCELLED", cancelledFeed.Status);
        // the other feeds never carry meetings
        Assert.Empty(CabUids(await Feed(w.F, await FeedPath(w.Rte, "freezes"))));
    }

    // ---- email ------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_email_on_an_invitation_is_mailed_with_a_calendar_file_and_no_meeting_text_and_a_cancellation_removes_it()
    {
        using var w = await Start(email: true);
        var proc = w.F.Services.GetRequiredService<EmailDeliveryProcessor>();
        var m = await Ok(await Create(w.Rte, Body([w.RmId], title: "Secret board name")));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='CabInvitation'"));
        using (WorkspaceScope.Enter("default")) Assert.Equal(1, await proc.ProcessDueAsync());
        var sent = Assert.Single(w.F.EmailProvider.Sent);
        Assert.Equal("rm@x.com", sent.To);
        Assert.Contains("CAB meeting invitation", sent.Subject);
        Assert.DoesNotContain("Secret board name", sent.Subject + sent.Text + sent.Html);   // structure only (D12): the title stays out of the mail body
        Assert.Contains("2026-12-07 15:00 UTC", sent.Text);   // UTC, with the local time beside it
        Assert.Equal("REQUEST", sent.CalendarMethod);
        var file = IcsCalendar.Load(sent.CalendarText!)!;
        Assert.Equal("REQUEST", file.Method);
        var ev = Assert.Single(file.Events);
        Assert.Equal($"{Id(m)}-cab@releasemgmt", ev.Uid);   // the same UID the feed and the calendar use
        Assert.Contains("rm@x.com", ev.Attendees.Single().Value!.ToString());
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='EmailMessage' AND Action='Sent'"));
        // cancelling queues a second mail whose file cancels the same event
        await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}:cancel", new { }, Ver(m)));
        using (WorkspaceScope.Enter("default")) Assert.Equal(1, await proc.ProcessDueAsync());
        var cancel = w.F.EmailProvider.Sent[1];
        Assert.Contains("cancelled", cancel.Subject);
        Assert.Equal("CANCEL", cancel.CalendarMethod);
        var cf = IcsCalendar.Load(cancel.CalendarText!)!;
        Assert.Equal("CANCEL", cf.Method);
        Assert.Equal($"{Id(m)}-cab@releasemgmt", cf.Events.Single().Uid);
        Assert.Equal("CANCELLED", cf.Events.Single().Status);
        Assert.True(cf.Events.Single().Sequence > ev.Sequence);
    }

    [Fact]
    public async Task A_series_invitation_mails_one_file_with_every_meeting_each_with_its_own_uid()
    {
        using var w = await Start(email: true);
        var proc = w.F.Services.GetRequiredService<EmailDeliveryProcessor>();
        var first = await Ok(await Create(w.Rte, Body([w.RmId], "Every2Weeks", 4)));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM EmailOutbox WHERE Category='CabInvitation'"));   // one mail, not four
        using (WorkspaceScope.Enter("default")) await proc.ProcessDueAsync();
        var file = IcsCalendar.Load(Assert.Single(w.F.EmailProvider.Sent).CalendarText!)!;
        Assert.Equal(4, file.Events.Count);
        Assert.Equal(4, file.Events.Select(e => e.Uid).Distinct().Count());
        Assert.Equal(first.GetProperty("series").GetProperty("meetings").EnumerateArray().Select(x => $"{x.GetProperty("meetingId").GetString()}-cab@releasemgmt").Order(), file.Events.Select(e => e.Uid!).Order());
    }

    [Fact]
    public async Task With_email_off_the_invitation_is_in_the_inbox_only_and_nothing_is_queued()
    {
        using var w = await Start();
        await Ok(await Create(w.Rte, Body([w.RmId])));
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM Notifications WHERE Kind='CabInvitation' AND UserId='{w.RmId}'"));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM EmailOutbox"));
        Assert.Empty(w.F.EmailProvider.Attempts);
    }
}
