using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Microsoft365;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Sync;
using static ReleaseMgmt.Infrastructure.Tests.SyncTestKit;
using IcsCalendar = Ical.Net.Calendar;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-172 acceptance against a recorded fake Microsoft Graph and Entra token endpoint (<see cref="RecordedMicrosoftGraph"/>): nothing is written while write-back is off or consent is missing; once switched on and approved a release's target date,
/// deployment window, freezes and CAB meetings appear in the Outlook calendar exactly as the ICS feed carries them; a moved date updates the event once and a replay or a lost answer never makes a second; announcements and approval requests are posted to
/// the Teams channel once; throttling is waited out; a withdrawn consent marks consent Revoked, raises an alert and pauses every write; no secret reaches SQLite, an audit row or an alert; and a failure never touches a release. Time is the fake clock; no test
/// opens a socket. The proof against a real Microsoft 365 tenant is a human step (docs/MICROSOFT365.md).
/// </summary>
public sealed class Microsoft365Tests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private static readonly Actor Rte = new("rte");
    private const string T0 = "2026-12-04T10:00:00Z", Redirect = "https://releaseos.example.com/integrations", Team = "99999999-8888-4777-8666-555555555555", Channel = "19:abc123@thread.tacv2";
    private sealed class AlwaysOn : IModuleGate { public Task<bool> IsEnabledAsync(string workspaceId, string moduleKey, CancellationToken ct = default) => Task.FromResult(true); }

    private sealed class Ctx
    {
        public required Env E { get; init; }
        public required RecordedMicrosoftGraph G { get; init; }
        public required Microsoft365Service Svc { get; init; }
        public required Microsoft365OAuth OAuth { get; init; }
        public required Microsoft365Planner Planner { get; init; }
        public required IcsFeedService Ics { get; init; }
        public long Count(string sql, params object?[] p) => E.Count(sql, p);
        public long Audit(string action, string entity = "Microsoft365Item") => E.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType=? AND Action=?", entity, action);
        public string StatusOf(string subjectType, string subjectId) => (string)E.Query("SELECT Status FROM Microsoft365Items WHERE SubjectType=? AND SubjectId=?", subjectType, subjectId)[0][0]!;

        public Task<ServiceResult<Microsoft365SettingsView>> Save(Microsoft365SettingsInput i, int? v = null) => Svc.SaveSettingsAsync(i, Rte, v);
        public static Microsoft365SettingsInput Ids(bool outlook = true, bool teams = false) => new(null, null, outlook, teams, RecordedMicrosoftGraph.TenantId, RecordedMicrosoftGraph.ClientId, null, outlook ? "Release calendar" : null, teams ? Team : null, teams ? Channel : null, teams ? "Release management / General" : null);

        /// <summary>Saves the ids, stores the client secret, consents (the code exchange) and records it: everything an administrator does before switching write-back on.</summary>
        public async Task Connect(bool outlook = true, bool teams = false)
        {
            Assert.True((await Save(Ids(outlook, teams))).IsOk);
            Assert.True((await Svc.SetClientSecretAsync(RecordedMicrosoftGraph.ClientSecret, Rte)).IsOk);
            var granted = await OAuth.ExchangeAsync(RecordedMicrosoftGraph.TenantId, RecordedMicrosoftGraph.ClientId, RecordedMicrosoftGraph.GoodCode, Redirect, outlook, teams, default);
            Assert.True((await Svc.RecordConnectedAsync(granted, Rte)).IsOk);
        }
        public Task<ServiceResult<Microsoft365SettingsView>> SwitchOn(bool requireApproval = true) => Save(new(true, requireApproval, null, null, null, null, null, null, null, null, null));
        /// <summary>Connected, on, and one approved pass: the calendar holds everything the feed carries.</summary>
        public async Task<Microsoft365CycleResult> Published(bool outlook = true, bool teams = false)
        {
            await Connect(outlook, teams);
            Assert.True((await SwitchOn(requireApproval: false)).IsOk);
            return await Svc.RunOnceAsync();
        }
    }

    private Ctx New(Dictionary<string, string?>? extra = null, bool seed = true)
    {
        var cfg = new Dictionary<string, string?> { ["Sync:TimeoutSeconds"] = "5", [Microsoft365Config.BurstKey] = "1000", [Microsoft365Config.RequestsPerSecondKey] = "1000" };
        if (extra is not null) foreach (var (k, v) in extra) cfg[k] = v;
        var e = NewEnv(fx, T0, cfg, serviceNow: false);
        var g = new RecordedMicrosoftGraph();
        var http = new FakeHttpFactory(g);
        var oauth = new Microsoft365OAuth(http, e.Creds, e.Options, e.Time, e.Config, new TestEnv());
        var ics = new IcsFeedService(e.Db, e.Config, new AlwaysOn());
        var planner = new Microsoft365Planner(ics);
        var svc = new Microsoft365Service(e.Db, e.Time, new GraphClientFactory(oauth, e.Config, e.Time), e.Creds, planner, e.Alerts, e.Config, new PublicLinks("https://releaseos.example.com"), NullLogger<Microsoft365Service>.Instance, e.Realtime);
        if (seed)
        {
            e.Sql("INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('dw1','t1','2026-10-30T02:00:00Z','2026-10-30T06:00:00Z')");
            e.Sql("INSERT INTO FreezeWindows(Id,Name,Kind,StartsAt,EndsAt,CreatedByUserId) VALUES('fz1','Year end','Freeze','2026-12-20T00:00:00Z','2027-01-02T00:00:00Z','rte')");
            e.Sql("INSERT INTO CabMeetings(Id,Title,StartsAt,EndsAt,ChairUserId,CreatedByUserId,CreatedAt,Location) VALUES('cm1','Weekly CAB','2026-12-08T15:00:00Z','2026-12-08T16:00:00Z','rm','rm',?,'Room 4')", T0);
        }
        return new Ctx { E = e, G = g, Svc = svc, OAuth = oauth, Planner = planner, Ics = ics };
    }

    // ---- nothing is written while it is off ----------------------------------------------------------------------------------------

    [Fact]
    public async Task With_no_settings_nothing_is_queued_sent_or_asked()
    {
        var c = New();
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(new Microsoft365ReconcileResult(0, 0, 0), r.Reconcile);
        Assert.Equal(new Microsoft365ApplyResult(0, 0, 0, null), r.Apply);
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM Microsoft365Items"));
        Assert.Empty(c.G.Calls);
        Assert.False((await c.Svc.GetSettingsAsync()).WriteEnabled);
        var asked = await c.Svc.AnnounceAsync(null, "Freeze", "Code freeze starts Friday", Rte);
        Assert.Equal(Microsoft365Guards.WritebackOff, asked.Failures[0].Guard);
        Assert.Empty(c.G.Calls);
    }

    [Fact]
    public async Task Switching_it_on_needs_consent_the_ids_and_a_named_target_and_picks_no_default()
    {
        var c = New();
        var none = await c.Save(new(true, null, null, null, null, null, null, null, null, null, null));
        Assert.Equal(Microsoft365Guards.NotConnected, none.Failures[0].Guard);
        Assert.Equal(Microsoft365Guards.SettingsInvalid, (await c.Save(new(null, null, null, null, "not-a-guid", null, null, null, null, null, null))).Failures[0].Guard);
        Assert.Equal(Microsoft365Guards.SettingsInvalid, (await c.Save(new(null, null, null, null, null, null, null, null, null, "general", null))).Failures[0].Guard);
        await c.Connect(outlook: false, teams: false);
        Assert.Equal(Microsoft365Guards.SettingsInvalid, (await c.SwitchOn()).Failures[0].Guard);   // consented, but nothing chosen to write
        Assert.Equal(Microsoft365Guards.SettingsInvalid, (await c.Save(new(true, null, null, true, null, null, null, null, null, null, null))).Failures[0].Guard);   // posts need a named team and channel
        Assert.Equal(Microsoft365Guards.SettingsInvalid, (await c.Save(new(true, null, true, null, null, null, null, "", null, null, null))).Failures[0].Guard);   // the calendar needs its label
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM Microsoft365Settings WHERE WriteEnabled=1"));
        Assert.True((await c.Save(new(null, null, true, null, null, null, null, "Release calendar", null, null, null))).IsOk);
        Assert.True((await c.SwitchOn()).IsOk);
        var s = await c.Svc.GetSettingsAsync();
        Assert.True(s.WriteEnabled); Assert.True(s.RequireApproval); Assert.Equal("Granted", s.ConsentStatus);
        Assert.Empty(c.G.GraphCalls);   // saving settings sends nothing to Graph
        var changeTenant = await c.Save(new(null, null, null, null, "aaaaaaaa-0000-4000-8000-000000000000", null, null, null, null, null, null));
        Assert.Contains("Disconnect", changeTenant.Failures[0].Message);   // the sign-in belongs to the directory it was made in
    }

    [Fact]
    public async Task The_host_kill_switch_stops_everything_even_for_a_workspace_that_is_on()
    {
        var c = New();
        await c.Published();
        Assert.True(c.G.Calls.Count > 0);
        var off = New(new() { [Microsoft365Config.EnabledKey] = "false" });
        off.E.Sql("INSERT INTO Microsoft365Settings(WorkspaceId,WriteEnabled,OutlookEnabled,EntraTenantId,ClientId,CalendarLabel,ConsentStatus,ConsentedAt,EnabledAt,EnabledByUserId,RequireApproval) VALUES('default',1,1,?,?,'Cal','Granted',?,?,'rte',0)",
            RecordedMicrosoftGraph.TenantId, RecordedMicrosoftGraph.ClientId, T0, T0);
        var r = await off.Svc.RunOnceAsync();
        Assert.Equal(new Microsoft365ReconcileResult(0, 0, 0), r.Reconcile);
        Assert.Equal(0, off.Count("SELECT COUNT(*) FROM Microsoft365Items"));
        Assert.Empty(off.G.Calls);
        var turnOn = await off.Save(new(false, null, null, null, null, null, null, null, null, null, null));
        Assert.True(turnOn.IsOk);
        Assert.Equal(Microsoft365Guards.WritebackOff, (await off.Save(new(true, null, null, null, null, null, null, null, null, null, null))).Failures[0].Guard);
    }

    // ---- approval, creation, idempotency, ICS parity ----------------------------------------------------------------------------------

    [Fact]
    public async Task Events_wait_for_approval_then_are_created_once_with_the_ics_uid()
    {
        var c = New();
        await c.Connect();
        await c.SwitchOn();
        var first = await c.Svc.RunOnceAsync();
        Assert.Equal(4, first.Reconcile.Queued);   // the release's target date, its deployment window, the freeze and the CAB meeting
        Assert.Equal(4, c.Count("SELECT COUNT(*) FROM Microsoft365Items WHERE Status='Pending'"));
        Assert.Empty(c.G.GraphCalls);   // nothing is sent before a person approves
        Assert.Equal(new Microsoft365ApplyResult(0, 0, 0, null), first.Apply);
        var approved = await c.Svc.ApproveAsync(null, Microsoft365Targets.OutlookEvent, Rte);
        Assert.Equal(4, approved.Value);
        var second = await c.Svc.RunOnceAsync();
        Assert.Equal(4, second.Apply.Applied);
        Assert.Equal(4, c.G.Events.Count);
        Assert.Equal(4, c.G.Creates.Count());
        Assert.Equal(4, c.Count("SELECT COUNT(*) FROM Microsoft365Items WHERE Status='Applied' AND ExternalId IS NOT NULL"));
        Assert.Contains(c.G.Events.Values, e => e.Uid == "dw1-window@releasemgmt");
        Assert.Contains(c.G.Events.Values, e => e.Uid == "t1-target@releasemgmt");
        Assert.Contains(c.G.Events.Values, e => e.Uid == "fz1-freeze@releasemgmt");
        Assert.Contains(c.G.Events.Values, e => e.Uid == "cm1-cab@releasemgmt");
        Assert.All(c.G.Creates, w => Assert.Contains("transactionId", w.Body!));
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Microsoft365Item' AND Action='Approved' AND EntityId IN (SELECT Id FROM Microsoft365Items WHERE SubjectId='cm1')"));
    }

    [Fact]
    public async Task A_replay_changes_nothing()
    {
        var c = New();
        await c.Published();
        var calls = c.G.Calls.Count; var audits = c.Count("SELECT COUNT(*) FROM AuditEvents");
        for (var i = 0; i < 3; i++)
        {
            var r = await c.Svc.RunOnceAsync();
            Assert.Equal(new Microsoft365ReconcileResult(0, 0, 0), r.Reconcile);
            Assert.Equal(new Microsoft365ApplyResult(0, 0, 0, null), r.Apply);
        }
        Assert.Equal(calls, c.G.Calls.Count);   // not even a read: the ledger knows what Microsoft holds
        Assert.Equal(audits, c.Count("SELECT COUNT(*) FROM AuditEvents"));
        Assert.Equal(4, c.G.Events.Count);
    }

    [Fact]
    public async Task The_outlook_events_say_what_the_ics_feed_says()
    {
        var c = New();
        await c.Published();
        var ics = (await c.Ics.BuildAsync("all", null, "rte"))!;
        var feed = IcsCalendar.Load(ics)!.Events.ToDictionary(e => e.Uid!);
        Assert.Equal(4, c.G.Events.Count);
        foreach (var ev in c.G.Events.Values)
        {
            var f = feed[ev.Uid];   // the same UID is the same event
            var b = ev.Body;
            Assert.Equal(f.Summary, b.GetProperty("subject").GetString());
            Assert.Equal(f.Description ?? "", b.GetProperty("body").GetProperty("content").GetString());
            Assert.Equal(f.Location ?? "", b.GetProperty("location").GetProperty("displayName").GetString());
            Assert.Equal(f.DtStart!.HasTime ? f.DtStart.AsUtc.ToString("yyyy-MM-ddTHH:mm:ss") : f.DtStart.Value.ToString("yyyy-MM-dd") + "T00:00:00", b.GetProperty("start").GetProperty("dateTime").GetString());
            Assert.Equal(f.DtEnd!.HasTime ? f.DtEnd.AsUtc.ToString("yyyy-MM-ddTHH:mm:ss") : f.DtEnd.Value.ToString("yyyy-MM-dd") + "T00:00:00", b.GetProperty("end").GetProperty("dateTime").GetString());
            Assert.Equal(!f.DtStart.HasTime, b.GetProperty("isAllDay").GetBoolean());
            Assert.Equal("UTC", b.GetProperty("start").GetProperty("timeZone").GetString());
            Assert.Equal((f.Categories ?? []).OrderBy(x => x, StringComparer.Ordinal), b.GetProperty("categories").EnumerateArray().Select(x => x.GetString()!).OrderBy(x => x, StringComparer.Ordinal));
            Assert.False(b.TryGetProperty("attendees", out _));   // no attendees: Outlook mails nobody
        }
        Assert.Equal("Room 4", c.G.Events.Values.Single(e => e.Uid == "cm1-cab@releasemgmt").Body.GetProperty("location").GetProperty("displayName").GetString());
        var ids = c.G.Events.Keys.ToList();
        Assert.Equal(feed.Keys.Where(k => Microsoft365Rules.SubjectOfUid(k) is not null).OrderBy(x => x), c.G.Events.Values.Select(e => e.Uid).OrderBy(x => x));   // exactly the four kinds, nothing else from the feed
        Assert.Equal(4, ids.Count);
    }

    [Fact]
    public async Task A_moved_date_updates_the_event_once_and_never_makes_a_second()
    {
        var c = New();
        await c.Published();
        var id = c.G.Events.Single(e => e.Value.Uid == "t1-target@releasemgmt").Key;
        var before = c.G.Events[id].Body.GetProperty("start").GetProperty("dateTime").GetString();
        c.E.At("2026-12-04T11:00:00Z");
        c.E.Sql("UPDATE ReleaseTrains SET TargetReleaseDate='2026-11-05', UpdatedAt=?, Version=Version+1 WHERE Id='t1'", "2026-12-04T11:00:00Z");
        c.E.Sql("UPDATE DeploymentWindows SET StartsAt='2026-11-05T02:00:00Z', EndsAt='2026-11-05T06:00:00Z', Version=Version+1 WHERE Id='dw1'");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(0, r.Reconcile.Queued);
        Assert.True(r.Reconcile.Requeued >= 2);
        Assert.Equal(r.Reconcile.Requeued, r.Apply.Applied);   // approval is off in this scenario: the Updates go out in the same pass, and only the moved events were requeued
        var after = c.G.Events[id].Body.GetProperty("start").GetProperty("dateTime").GetString();
        Assert.NotEqual(before, after);
        Assert.Equal("2026-11-05T00:00:00", after);
        Assert.Equal(4, c.G.Events.Count);                              // updated, not duplicated
        Assert.Equal(4, c.G.Creates.Count());                           // no second create
        Assert.Equal(1, c.G.Writes.Count(w => w.Method == "PATCH" && w.Path.Contains(Uri.EscapeDataString(id))));   // once
        var calls = c.G.Calls.Count;
        await c.Svc.RunOnceAsync(); await c.Svc.RunOnceAsync();
        Assert.Equal(calls, c.G.Calls.Count);                            // and the replay sends nothing
    }

    [Fact]
    public async Task With_approval_required_a_moved_date_waits_for_a_person_again()
    {
        var c = New();
        await c.Connect(); await c.SwitchOn(requireApproval: true);
        await c.Svc.RunOnceAsync(); await c.Svc.ApproveAsync(null, null, Rte); await c.Svc.RunOnceAsync();
        Assert.Equal(4, c.G.Events.Count);
        c.E.Sql("UPDATE ReleaseTrains SET TargetReleaseDate='2026-11-05', UpdatedAt=?, Version=Version+1 WHERE Id='t1'", T0);
        await c.Svc.RunOnceAsync();
        Assert.Equal("Pending", c.StatusOf("ReleaseTargetDate", "t1"));
        var patches = c.G.Writes.Count(w => w.Method == "PATCH");
        await c.Svc.RunOnceAsync();
        Assert.Equal(patches, c.G.Writes.Count(w => w.Method == "PATCH"));   // not sent until approved
        await c.Svc.ApproveAsync(null, null, Rte); await c.Svc.RunOnceAsync();
        Assert.Equal(patches + 1, c.G.Writes.Count(w => w.Method == "PATCH"));
        Assert.Equal("Applied", c.StatusOf("ReleaseTargetDate", "t1"));
    }

    [Fact]
    public async Task A_create_whose_answer_was_lost_finds_its_event_by_uid_and_makes_no_second()
    {
        var c = New();
        await c.Connect(); await c.SwitchOn(requireApproval: false);
        c.G.LoseNextCreateResponse = true;
        var r = await c.Svc.RunOnceAsync();
        Assert.True(r.Apply.Failed + r.Apply.Deferred >= 1);   // a 500 on the first create
        c.E.At("2026-12-04T10:30:00Z");
        var again = await c.Svc.RunOnceAsync();
        Assert.True(again.Apply.Applied >= 1);
        Assert.Equal(4, c.G.Events.Count);
        Assert.Equal(c.G.Events.Values.Select(e => e.Uid).Distinct().Count(), c.G.Events.Count);   // one event per UID
    }

    [Fact]
    public async Task A_removed_freeze_and_a_cancelled_meeting_are_deleted_from_outlook_and_never_made_again()
    {
        var c = New();
        await c.Published();
        c.E.Sql("DELETE FROM FreezeWindows WHERE Id='fz1'");
        c.E.Sql("UPDATE CabMeetings SET Status='Cancelled', Version=Version+1, LastChangedAt=? WHERE Id='cm1'", T0);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(2, r.Reconcile.Queued);
        await c.Svc.RunOnceAsync();
        Assert.Equal(2, c.G.Events.Count);
        Assert.DoesNotContain(c.G.Events.Values, e => e.Uid is "fz1-freeze@releasemgmt" or "cm1-cab@releasemgmt");
        Assert.Equal(2, c.Count("SELECT COUNT(*) FROM Microsoft365Items WHERE Operation='Delete' AND Status='Applied' AND ClosedAt IS NOT NULL"));
        var calls = c.G.Calls.Count;
        await c.Svc.RunOnceAsync();
        Assert.Equal(calls, c.G.Calls.Count);
        Assert.Equal(4, c.G.Creates.Count());
    }

    [Fact]
    public async Task A_subject_that_vanishes_before_its_event_was_made_is_dropped_without_a_call()
    {
        var c = New();
        await c.Connect(); await c.SwitchOn(requireApproval: true);
        await c.Svc.RunOnceAsync();
        c.E.Sql("DELETE FROM FreezeWindows WHERE Id='fz1'");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.Reconcile.Dropped);
        Assert.Equal(3, c.Count("SELECT COUNT(*) FROM Microsoft365Items"));
        Assert.Empty(c.G.GraphCalls);
    }

    // ---- throttling, consent, failures --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Throttling_is_waited_out_with_one_alert_and_the_next_clean_pass_resolves_it()
    {
        var c = New();
        await c.Connect(); await c.SwitchOn(requireApproval: false);
        c.G.RateLimitNextWrite = 120;
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("RateLimited", r.Apply.StoppedBy);
        Assert.Equal(1, c.E.OpenAlerts("RateLimited"));
        Assert.Single(c.G.Writes);   // the pass stopped at the first 429
        var held = (string)c.E.Query("SELECT NextAttemptAt FROM Microsoft365Items WHERE NextAttemptAt IS NOT NULL")[0][0]!;
        Assert.True(DateTime.Parse(held).ToUniversalTime() >= DateTime.Parse(T0).ToUniversalTime().AddSeconds(120));   // at least Retry-After
        Assert.Equal("paused", (await c.Svc.RunOnceAsync()).Apply.StoppedBy);
        Assert.Single(c.G.Writes);
        c.E.At("2026-12-04T10:05:00Z");
        var ok = await c.Svc.RunOnceAsync();
        Assert.Equal(4, ok.Apply.Applied);
        Assert.Equal(0, c.E.OpenAlerts());
        Assert.Equal(4, c.G.Events.Count);
    }

    [Fact]
    public async Task A_withdrawn_consent_raises_an_alert_marks_consent_revoked_and_pauses_every_write_until_it_is_connected_again()
    {
        var c = New();
        await c.Published();
        c.E.Sql("UPDATE FreezeWindows SET Name='Year end (extended)', Version=Version+1 WHERE Id='fz1'");
        c.G.ConsentRevoked = true;
        c.E.At("2026-12-04T12:00:00Z");   // the access token has expired: it must be renewed, and Microsoft refuses
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("ConsentRevoked", r.Apply.StoppedBy);
        Assert.Equal("Revoked", (await c.Svc.GetSettingsAsync()).ConsentStatus);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='AuthFailed' AND ErrorMessage LIKE '%consent%'"));
        Assert.NotEmpty(c.E.Realtime.Alerts);   // and the live push
        Assert.Equal(1, c.Audit("ConsentRevoked", "Microsoft365Settings"));
        var writes = c.G.Writes.Count();
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM Microsoft365Items WHERE Status='Approved'"));   // the moved freeze keeps its place
        var again = await c.Svc.RunOnceAsync();
        Assert.Equal(writes, c.G.Writes.Count());   // nothing is written while revoked
        Assert.Equal(new Microsoft365ReconcileResult(0, 0, 0), again.Reconcile);
        // the database backs it up: even a writer that ignores the service cannot mark an item applied
        var ex = Record.Exception(() => c.E.Sql("UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ClosedAt=NULL WHERE Status='Approved'", T0));
        Assert.Contains("consent is not granted", ex!.Message);
        // connected again: consent is Granted, the alert is resolved, writes resume
        c.G.ConsentRevoked = false;
        var granted = await c.OAuth.ExchangeAsync(RecordedMicrosoftGraph.TenantId, RecordedMicrosoftGraph.ClientId, RecordedMicrosoftGraph.GoodCode, Redirect, true, false, default);
        Assert.True((await c.Svc.RecordConnectedAsync(granted, Rte)).IsOk);
        Assert.Equal(0, c.E.OpenAlerts("AuthFailed"));
        var resumed = await c.Svc.RunOnceAsync();
        Assert.Equal(1, resumed.Apply.Applied);
        Assert.Equal("Year end (extended)", c.G.Events.Values.Single(e => e.Uid == "fz1-freeze@releasemgmt").Body.GetProperty("subject").GetString()!.Split(" · ")[1].Replace("Freeze: ", ""));
    }

    [Fact]
    public async Task An_expired_access_token_is_renewed_and_the_rotated_refresh_token_is_stored_before_it_is_used()
    {
        var c = New();
        await c.Connect(); await c.SwitchOn(requireApproval: false);
        Assert.Equal(1, c.G.Tokens);
        c.E.At("2026-12-04T11:30:00Z");   // the 3599 s access token is out of date
        await c.Svc.RunOnceAsync();
        Assert.Equal(1, c.G.Refreshes);
        var stored = ConnectorTokens(c);
        Assert.Equal(c.G.RefreshToken, stored.Refresh);   // the rotated one, which is the only one Microsoft still honours
        Assert.Equal(c.G.AccessToken, stored.Access);
        Assert.All(c.G.GraphCalls, g => Assert.Equal("Bearer " + c.G.AccessToken, g.Auth));
    }

    [Fact]
    public async Task A_token_that_goes_stale_early_is_renewed_once_and_the_request_repeated()
    {
        var c = New();
        await c.Connect(); await c.SwitchOn(requireApproval: false);
        c.G.ExpireTokenOnce = true;
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(4, r.Apply.Applied);
        Assert.Equal(1, c.G.Refreshes);
        Assert.Equal(0, c.E.OpenAlerts());
    }

    [Fact]
    public async Task A_consent_that_grants_more_than_was_asked_for_is_refused_and_nothing_is_stored()
    {
        var c = New();
        Assert.True((await c.Save(Ctx.Ids())).IsOk);
        await c.Svc.SetClientSecretAsync(RecordedMicrosoftGraph.ClientSecret, Rte);
        c.G.GrantedScopes = "Calendars.ReadWrite ChannelMessage.Send Mail.Read offline_access openid";
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => c.OAuth.ExchangeAsync(RecordedMicrosoftGraph.TenantId, RecordedMicrosoftGraph.ClientId, RecordedMicrosoftGraph.GoodCode, Redirect, true, true, default));
        Assert.Contains("Mail.Read", ex.Message);
        Assert.False(await c.Svc.HasSignInAsync());
        c.G.GrantedScopes = "Calendars.ReadWrite offline_access openid";
        var missing = await Assert.ThrowsAsync<ConnectorException>(() => c.OAuth.ExchangeAsync(RecordedMicrosoftGraph.TenantId, RecordedMicrosoftGraph.ClientId, RecordedMicrosoftGraph.GoodCode, Redirect, true, true, default));
        Assert.Contains("ChannelMessage.Send", missing.Message);
        Assert.False(await c.Svc.HasSignInAsync());
        Assert.Equal("NotConnected", (await c.Svc.GetSettingsAsync()).ConsentStatus);
    }

    [Fact]
    public async Task A_refused_value_fails_the_item_for_good_with_a_mismatch_alert_and_a_person_can_retry_it()
    {
        var c = New();
        await c.Connect(teams: true);
        await c.Save(new(true, false, null, null, null, null, null, null, null, null, null));
        c.G.TeamsRefuses = true;
        var made = await c.Svc.AnnounceAsync("t1", "Freeze", "Code freeze starts Friday", Rte);
        Assert.True(made.IsOk);
        var r = await c.Svc.RunOnceAsync();
        Assert.True(r.Apply.Failed >= 1);
        var item = (await c.Svc.ListAsync("Failed", null)).Single(i => i.SubjectType == "ReleaseAnnouncement");
        Assert.Equal(1, c.E.OpenAlerts("Mismatch"));
        Assert.Empty(c.G.Messages);
        c.G.TeamsRefuses = false;
        Assert.True((await c.Svc.RetryAsync(item.Id, Rte, item.Version)).IsOk);
        await c.Svc.RunOnceAsync();
        Assert.Single(c.G.Messages);
        Assert.Equal(0, c.E.OpenAlerts("Mismatch"));
        // a release is never touched by any of it (D9: Microsoft 365 is a destination, a mismatch blocks nothing)
        Assert.Equal(1, c.Count("SELECT Version FROM ReleaseTrains WHERE Id='t1'"));
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType IN ('Train','Gate') AND EntityId IN ('t1','g1','g2') AND Action NOT IN ('Create')"));
    }

    // ---- Teams posts ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_announcement_is_posted_once_with_a_deep_link_after_approval_and_its_text_is_encoded()
    {
        var c = New(seed: false);
        await c.Connect(outlook: false, teams: true);
        await c.SwitchOn(requireApproval: true);
        var made = await c.Svc.AnnounceAsync("t1", "R26.10 <b>moves</b>", "New date: 5 Nov.\nSee <script>alert(1)</script>", Rte);
        Assert.True(made.IsOk);
        Assert.Equal("Pending", made.Value!.Status);
        Assert.Contains("Release management / General", made.Value.Audience);   // who gets it, for the confirmation
        await c.Svc.RunOnceAsync();
        Assert.Empty(c.G.Messages);   // not before a person approves
        Assert.Equal(1, (await c.Svc.ApproveAsync([made.Value.Id], null, Rte)).Value);
        await c.Svc.RunOnceAsync();
        var m = Assert.Single(c.G.Messages);
        Assert.Equal(Team, m.TeamId); Assert.Equal(Channel, m.ChannelId);
        Assert.Contains("&lt;b&gt;moves&lt;/b&gt;", m.Html);
        Assert.DoesNotContain("<script>", m.Html);
        Assert.Contains("href=\"https://releaseos.example.com/", m.Html);
        Assert.Equal("Applied", c.StatusOf("ReleaseAnnouncement", made.Value.SubjectId));
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM Microsoft365Items WHERE ClosedAt IS NOT NULL"));
        await c.Svc.RunOnceAsync(); await c.Svc.RunOnceAsync();
        Assert.Single(c.G.Messages);   // a replay never posts again
        Assert.Equal(1, c.Audit("Sending")); Assert.Equal(1, c.Audit("Applied"));
    }

    [Fact]
    public async Task A_post_whose_answer_was_lost_is_not_sent_again_by_itself()
    {
        var c = New(seed: false);
        await c.Connect(outlook: false, teams: true);
        await c.SwitchOn(requireApproval: false);
        await c.Svc.AnnounceAsync(null, "Freeze", "Code freeze starts Friday", Rte);
        c.G.TeamsAnswers500 = true;   // Teams made the post, then the answer was a 500
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.Apply.Failed);
        Assert.Single(c.G.Messages);
        var item = (await c.Svc.ListAsync("Failed", null)).Single();
        Assert.Contains("may have been made", item.LastError!);
        Assert.Equal(1, c.E.OpenAlerts("Stalled"));
        c.E.At("2026-12-04T11:00:00Z");
        await c.Svc.RunOnceAsync();
        Assert.Single(c.G.Messages);   // no automatic second post
    }

    [Fact]
    public async Task A_post_left_sending_by_a_crash_is_taken_to_be_lost_not_resent()
    {
        var c = New(seed: false);
        await c.Connect(outlook: false, teams: true);
        await c.SwitchOn(requireApproval: false);
        var made = (await c.Svc.AnnounceAsync(null, "Freeze", "Code freeze starts Friday", Rte)).Value!;
        c.E.Sql("UPDATE Microsoft365Items SET Status='Sending', LastChangedAt=? WHERE Id=?", T0, made.Id);   // the process died after marking it
        await c.Svc.RunOnceAsync();
        Assert.Equal("Sending", (string)c.E.Query("SELECT Status FROM Microsoft365Items WHERE Id=?", made.Id)[0][0]!);   // inside the grace period: left alone
        c.E.At("2026-12-04T10:20:00Z");
        await c.Svc.RunOnceAsync();
        Assert.Equal("Failed", (string)c.E.Query("SELECT Status FROM Microsoft365Items WHERE Id=?", made.Id)[0][0]!);
        Assert.Empty(c.G.Messages);
        Assert.Equal(1, c.E.OpenAlerts("Stalled"));
        Assert.Contains("Look in the channel", (string)c.E.Query("SELECT LastError FROM Microsoft365Items WHERE Id=?", made.Id)[0][0]!);
    }

    [Fact]
    public async Task An_approval_request_is_posted_only_for_requests_made_since_write_back_was_switched_on()
    {
        var c = New(seed: false);
        c.E.Sql("INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('env1','Production','Production',?)", T0);
        c.E.Sql("INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('env2','Staging','Staging',?)", T0);
        c.E.Sql("INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,Status,Round,RequestedByUserId,RequestedAt,DueAt) VALUES('ap0','t1','env2','Pending',1,'rte','2026-12-01T09:00:00Z','2026-12-02T09:00:00Z')");
        await c.Connect(outlook: false, teams: true);
        await c.SwitchOn(requireApproval: false);
        c.E.At("2026-12-04T10:10:00Z");
        c.E.Sql("INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,Status,Round,RequestedByUserId,RequestedAt,DueAt) VALUES('ap1','t1','env1','Pending',1,'rte',?,'2026-12-05T09:00:00Z')", "2026-12-04T10:05:00Z");
        await c.Svc.RunOnceAsync();
        var m = Assert.Single(c.G.Messages);
        Assert.StartsWith("Approval requested:", m.Subject);
        Assert.Contains("Decide in ReleaseOS", m.Html);   // it is decided there, never in Teams
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM Microsoft365Items WHERE SubjectId='ap0'"));   // the older request is not posted
        await c.Svc.RunOnceAsync();
        Assert.Single(c.G.Messages);
    }

    [Fact]
    public async Task A_request_decided_before_it_was_posted_is_dropped()
    {
        var c = New(seed: false);
        c.E.Sql("INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('env1','Production','Production',?)", T0);
        await c.Connect(outlook: false, teams: true);
        await c.SwitchOn(requireApproval: true);
        c.E.Sql("INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,Status,Round,RequestedByUserId,RequestedAt,DueAt) VALUES('ap1','t1','env1','Pending',1,'rte',?,'2026-12-05T09:00:00Z')", T0);
        await c.Svc.RunOnceAsync();
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM Microsoft365Items WHERE SubjectId='ap1'"));
        c.E.Sql("UPDATE Approvals SET Status='Cancelled' WHERE Id='ap1'");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.Reconcile.Dropped);
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM Microsoft365Items"));
        Assert.Empty(c.G.Messages);
    }

    [Fact]
    public async Task A_target_switched_off_is_never_written_to_whatever_is_queued_for_it()
    {
        var c = New();
        await c.Connect(outlook: true, teams: true);
        await c.SwitchOn(requireApproval: false);
        await c.Svc.AnnounceAsync(null, "Hello", "Teams is on", Rte);
        await c.Save(new(null, null, null, false, null, null, null, null, null, null, null));   // posts switched off again before anything was sent
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(4, r.Apply.Applied);
        Assert.Empty(c.G.Messages);
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM Microsoft365Items WHERE Target='TeamsPost' AND Status='Approved'"));
    }

    // ---- secrets and the queue ---------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("reads the SQLite database file's bytes to prove no secret is in it")]
    public async Task No_secret_reaches_the_database_an_audit_row_or_an_alert()
    {
        var c = New();
        await c.Published();
        c.G.ConsentRevoked = true;
        c.E.At("2026-12-04T12:30:00Z");
        c.E.Sql("UPDATE FreezeWindows SET Name='Changed', Version=Version+1 WHERE Id='fz1'");
        await c.Svc.RunOnceAsync();   // alert raised too
        var canaries = new[] { RecordedMicrosoftGraph.ClientSecret, "refresh-1", "access-1", "access-2", c.G.RefreshToken, c.G.AccessToken };
        var bytes = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(c.E.Path));
        foreach (var k in canaries.Where(k => k.Length > 0)) Assert.DoesNotContain(k, bytes);
        foreach (var table in new[] { "AuditEvents", "SyncAlerts", "Microsoft365Items", "Microsoft365Settings" })
            foreach (var row in c.E.Query($"SELECT * FROM {table}"))
                foreach (var k in canaries.Where(k => k.Length > 0)) Assert.DoesNotContain(k, string.Join("|", row));
        var view = JsonSerializer.Serialize(await c.Svc.GetSettingsAsync()) + JsonSerializer.Serialize(await c.Svc.ListAsync(null, null));
        foreach (var k in canaries.Where(k => k.Length > 0)) Assert.DoesNotContain(k, view);
        Assert.True(await c.Svc.HasClientSecretAsync());   // it is in the secrets store, not nowhere
    }

    [Fact]
    public async Task Disconnecting_removes_the_secrets_and_switches_write_back_off()
    {
        var c = New();
        await c.Published();
        Assert.True((await c.Svc.DisconnectAsync(Rte)).IsOk);
        Assert.False(await c.Svc.HasClientSecretAsync());
        Assert.False(await c.Svc.HasSignInAsync());
        var s = await c.Svc.GetSettingsAsync();
        Assert.False(s.WriteEnabled); Assert.Equal("NotConnected", s.ConsentStatus);
        var calls = c.G.Calls.Count;
        await c.Svc.RunOnceAsync();
        Assert.Equal(calls, c.G.Calls.Count);
        Assert.Equal(1, c.Audit("Disconnected", "Microsoft365Settings"));
    }

    [Fact]
    public async Task On_the_queue_the_same_pass_runs_as_a_job_and_nothing_is_scheduled_when_it_is_off()
    {
        var off = New();
        Assert.Empty(new Microsoft365PassHandler(new Microsoft365Pass(off.Svc, off.E.Db, NullLogger<Microsoft365Pass>.Instance), off.E.Config).Schedules());
        var c = New(new() { [Microsoft365Config.QueueKey] = "true" });
        var handler = new Microsoft365PassHandler(new Microsoft365Pass(c.Svc, c.E.Db, NullLogger<Microsoft365Pass>.Instance), c.E.Config);
        var spec = Assert.Single(handler.Schedules());
        Assert.Equal("m365.pass", spec.Type); Assert.Equal(TenantIds.Default, spec.TenantId);
        await c.Connect(); await c.SwitchOn(requireApproval: false);
        await handler.RunAsync(new("j1", TenantIds.Default, "m365.pass", JsonDocument.Parse("{}").RootElement, 1, 5), default);
        Assert.Equal(4, c.G.Events.Count);
        await handler.RunAsync(new("j2", TenantIds.Default, "m365.pass", JsonDocument.Parse("{}").RootElement, 1, 5), default);   // at-least-once is harmless: the pass is idempotent
        Assert.Equal(4, c.G.Events.Count); Assert.Equal(4, c.G.Creates.Count());
    }

    [Fact]
    public async Task Another_workspaces_items_are_invisible_and_its_settings_are_its_own()
    {
        var c = New();
        await c.Published();
        c.E.Sql("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?)", T0);
        using (WorkspaceScope.Enter("w2"))
        {
            Assert.Empty(await c.Svc.ListAsync(null, null));
            Assert.False((await c.Svc.GetSettingsAsync()).WriteEnabled);
            Assert.Equal(new Microsoft365ReconcileResult(0, 0, 0), (await c.Svc.RunOnceAsync()).Reconcile);
        }
        Assert.Equal(4, (await c.Svc.ListAsync(null, null)).Count);
    }

    private static Microsoft365Tokens ConnectorTokens(Ctx c) => Microsoft365OAuth.Read(c.E.Creds.Items[ExternalKeys.Microsoft365TokenSlot])!;
}
