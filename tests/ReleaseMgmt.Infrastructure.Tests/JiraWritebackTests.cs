using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Sync;
using static ReleaseMgmt.Infrastructure.Tests.SyncTestKit;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-168 acceptance against a recorded fake Jira (<see cref="RecordedJira"/>): a release change updates the linked issues once; a replay changes nothing; a revoked token raises an alert; and nothing is written to
/// Jira while the workspace's write setting is off (or approval is pending). Plus the rate-limit, refused-value, lost-response, token-refresh and API-token paths. Time is the fake clock; no test opens a socket.
/// The proof against a real Jira Cloud site is a human step (docs/JIRA_WRITEBACK_CHECKLIST.md).
/// </summary>
public sealed class JiraWritebackTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private static readonly Actor Rte = new("rte");
    private const string T0 = "2026-12-02T10:00:00Z";

    private sealed class Ctx
    {
        public required Env E { get; init; }
        public required RecordedJira Jira { get; init; }
        public required JiraWritebackService Svc { get; init; }
        public int Writes => Jira.Writes.Count();
        public long Count(string sql, params object?[] p) => E.Count(sql, p);
        public long Audit(string action) => E.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='JiraWriteback' AND Action=?", action);
        public string StatusOf(string issue, string kind) => (string)E.Query("SELECT Status FROM JiraWritebacks WHERE IssueKey=? AND Kind=?", issue, kind)[0][0]!;
        public Task<ServiceResult<JiraWritebackSettingsView>> Enable(bool requireApproval = true) => Svc.SaveSettingsAsync(true, requireApproval, null, null, null, Rte, null);
    }

    private Ctx New(string auth = JiraWritebackConfig.OAuth3LO, Dictionary<string, string?>? extra = null, bool credentials = true, bool linked = true)
    {
        var cfg = new Dictionary<string, string?>
        {
            [JiraWritebackConfig.ClientIdKey] = "client-1", [JiraWritebackConfig.ClientSecretKey] = "client-secret-xyz", [JiraWritebackConfig.AuthKey] = auth, ["Sync:TimeoutSeconds"] = "5",
        };
        if (extra is not null) foreach (var (k, v) in extra) cfg[k] = v;
        var e = NewEnv(fx, T0, cfg, serviceNow: false, jira: true);
        var jira = new RecordedJira();
        var http = new FakeHttpFactory(jira);
        var oauth = new JiraOAuth(http, e.Creds, e.Options, e.Time, e.Config, new TestEnv());
        var writers = new JiraWriterFactory(http, e.Creds, e.Options, e.Time, new TestEnv(), e.Config, oauth);
        var svc = new JiraWritebackService(e.Db, e.Time, writers, e.Creds, e.Alerts, e.Sink, e.Config, new PublicLinks("https://releaseos.example.com"), NullLogger<JiraWritebackService>.Instance, e.Realtime);
        if (credentials)
            e.Creds.Items[ExternalKeys.JiraWriteSlot] = auth == JiraWritebackConfig.OAuth3LO
                ? new ConnectorCredentials(ConnectorCredentials.OAuth, "cloud-1", JsonSerializer.Serialize(new JiraOAuthTokens("access-1", "refresh-1", DateTime.Parse("2026-12-02T11:00:00Z").ToUniversalTime())))
                : new ConnectorCredentials(ConnectorCredentials.ApiToken, "rae@example.com", Secret);
        e.Sql("INSERT INTO ReleaseVersions(Id,Name,CreatedAt) VALUES('v1','4.5.0',?)", T0);
        e.Sql("INSERT INTO ReleaseTypes(Id,Name) VALUES('ty1','CERT')");
        e.Sql("UPDATE ReleaseTrains SET ReleaseTypeId='ty1', ReleaseVersionId='v1' WHERE Id='t1'");
        if (linked) { e.AddJiraLink("l1", "PAY-12"); e.AddJiraLink("l2", "PAY-13", entityId: "p2"); }
        return new Ctx { E = e, Jira = jira, Svc = svc };
    }

    private static void ChangeRelease(Ctx c, string status)
    {
        c.E.Sql("UPDATE ReleaseTrains SET CurrentStatus=?, LastChangedAt=?, Version=Version+1 WHERE Id='t1'", status, T0);
    }

    // ---- nothing is written while write-back is off ----------------------------------------------------------------------------------

    [Fact]
    public async Task With_no_settings_nothing_is_queued_and_nothing_is_sent()
    {
        var c = New();
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(new ReconcileResult(0, 0, 0), r.Reconcile);
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks"));
        Assert.Empty(c.Jira.Calls);
        Assert.False((await c.Svc.GetSettingsAsync()).WriteEnabled);
    }

    [Fact]
    public async Task A_workspace_that_saved_the_settings_but_left_write_back_off_sends_nothing()
    {
        var c = New();
        Assert.True((await c.Svc.SaveSettingsAsync(null, false, null, null, null, Rte, null)).IsOk);   // approval off, write-back still off
        await c.Svc.RunOnceAsync();
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks"));
        Assert.Empty(c.Jira.Calls);
    }

    [Fact]
    public async Task An_approved_row_is_not_sent_while_write_back_is_off_and_the_database_refuses_to_mark_it_applied()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        await c.Svc.ReconcileAsync();
        Assert.Equal(6, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Status='Approved'"));
        await c.Svc.SaveSettingsAsync(false, null, null, null, null, Rte, null);   // switched off again before anything was sent
        var a = await c.Svc.ApplyDueAsync();
        Assert.Equal(new ApplyResult(0, 0, 0, null), a);
        Assert.Empty(c.Jira.Calls);
        // the trigger backstop: another writer cannot mark it applied either
        var ex = Assert.ThrowsAny<Exception>(() => c.E.Sql("UPDATE JiraWritebacks SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Status='Approved'", T0));
        Assert.Contains("switched off", ex.Message);
    }

    [Fact]
    public async Task The_host_kill_switch_stops_everything_whatever_the_workspace_says()
    {
        var c = New(extra: new() { [JiraWritebackConfig.EnabledKey] = "false" });
        var refused = await c.Svc.SaveSettingsAsync(true, false, null, null, null, Rte, null);   // an administrator cannot switch it on
        Assert.Equal(JiraWritebackGuards.WritebackOff, refused.Failures[0].Guard);
        // a row that says "on" (written by another tool, or before the host switch was thrown) changes nothing
        c.E.Sql("INSERT INTO JiraWritebackSettings(WorkspaceId,WriteEnabled,RequireApproval,EnabledAt,EnabledByUserId) VALUES('default',1,0,?,'rte')", T0);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(new ReconcileResult(0, 0, 0), r.Reconcile);   // nothing is queued or sent
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks"));
        Assert.Empty(c.Jira.Calls);
    }

    [Fact]
    public async Task Settings_and_the_queue_belong_to_one_workspace()
    {
        var c = New();
        c.E.Sql("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?)", T0);
        using (WorkspaceScope.Enter("default")) await c.Enable(requireApproval: false);
        using (WorkspaceScope.Enter("w2"))
        {
            Assert.False((await c.Svc.GetSettingsAsync()).WriteEnabled);   // the other workspace did not opt in
            var r = await c.Svc.RunOnceAsync();
            Assert.Equal(new ReconcileResult(0, 0, 0), r.Reconcile);
            Assert.Empty(await c.Svc.ListAsync(null, null));
        }
        using (WorkspaceScope.Enter("default"))
        {
            await c.Svc.RunOnceAsync();
            Assert.Equal(6, (await c.Svc.ListAsync(null, null)).Count);
        }
        using (WorkspaceScope.Enter("w2")) Assert.Empty(await c.Svc.ListAsync(null, null));
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE WorkspaceId <> 'default'"));
    }

    // ---- approval ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task By_default_a_write_waits_for_approval_and_nothing_is_sent_before_it()
    {
        var c = New();
        Assert.True((await c.Enable()).IsOk);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(6, r.Reconcile.Queued);   // status, fix version and comment for two issues
        Assert.Equal(6, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Status='Pending' AND ApprovedAt IS NULL"));
        Assert.Empty(c.Jira.Calls);
        Assert.Equal(6, c.Audit("Queued"));

        var ap = await c.Svc.ApproveAsync(null, null, Rte);
        Assert.Equal(6, ap.Value);
        Assert.Equal(6, c.Audit("Approved"));
        Assert.Empty(c.Jira.Calls);   // approving sends nothing by itself; the next pass does
    }

    [Fact]
    public async Task Approving_while_write_back_is_off_is_refused_with_a_reason()
    {
        var c = New();
        var r = await c.Svc.ApproveAsync(null, null, Rte);
        Assert.False(r.IsOk);
        Assert.Equal(JiraWritebackGuards.WritebackOff, r.Failures[0].Guard);
    }

    // ---- the acceptance: once, replay changes nothing --------------------------------------------------------------------------------

    [Fact]
    public async Task A_release_change_updates_the_linked_issues_once_and_a_replay_changes_nothing()
    {
        var c = New();
        await c.Enable();
        await c.Svc.RunOnceAsync();
        await c.Svc.ApproveAsync(null, null, Rte);

        var first = await c.Svc.RunOnceAsync();
        Assert.Equal(6, first.Apply.Applied);
        Assert.Equal(6, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Status='Applied' AND AppliedHash=DesiredHash"));
        foreach (var key in new[] { "PAY-12", "PAY-13" })
        {
            var issue = c.Jira.Issues[key];
            Assert.Contains("\"status\":\"Planning\"", issue.Properties[JiraWritebackRules.PropertyKey]);
            Assert.Equal(["4.5.0"], issue.FixVersions);
            var comment = Assert.Single(issue.Comments);
            Assert.Contains("is now Planning", comment.Text);
            Assert.Contains("https://releaseos.example.com/trains/t1", comment.Text);
            Assert.Contains("ReleaseOS ref t1-", comment.Text);
        }
        Assert.Equal(6, c.Audit("Applied"));   // one audit row per applied write
        Assert.True(c.Jira.Writes.All(w => w.Auth == "Bearer access-1"));

        var callsBefore = c.Jira.Calls.Count; var auditBefore = c.Count("SELECT COUNT(*) FROM AuditEvents");
        var replay = await c.Svc.RunOnceAsync();   // the same release, the same links: a replay
        Assert.Equal(new ReconcileResult(0, 0, 0), replay.Reconcile);
        Assert.Equal(new ApplyResult(0, 0, 0, null), replay.Apply);
        Assert.Equal(callsBefore, c.Jira.Calls.Count);   // not one request
        Assert.Equal(auditBefore, c.Count("SELECT COUNT(*) FROM AuditEvents"));   // not one audit row
    }

    [Fact]
    public async Task A_status_change_writes_the_new_status_and_one_new_comment_to_each_issue_and_the_fix_version_is_not_sent_again()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        await c.Svc.RunOnceAsync();
        Assert.Equal(6, c.Writes);

        ChangeRelease(c, "Aborted");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(4, r.Reconcile.Requeued);   // status and comment, two issues; the fix version has not changed
        Assert.Equal(4, r.Apply.Applied);
        Assert.Equal(10, c.Writes);
        foreach (var key in new[] { "PAY-12", "PAY-13" })
        {
            Assert.Contains("\"status\":\"Aborted\"", c.Jira.Issues[key].Properties[JiraWritebackRules.PropertyKey]);
            Assert.Equal(2, c.Jira.Issues[key].Comments.Count);
            Assert.Equal(["4.5.0"], c.Jira.Issues[key].FixVersions);
        }
        var again = await c.Svc.RunOnceAsync();
        Assert.Equal(10, c.Writes);   // still ten
        Assert.Equal(0, again.Apply.Applied);
    }

    [Fact]
    public async Task A_release_that_goes_back_to_what_jira_already_holds_sends_nothing()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        await c.Svc.RunOnceAsync();
        c.Jira.RateLimitNextWrite = 120;               // the next send is throttled, so the new comment is queued but not sent
        c.E.Sql("UPDATE ReleaseTrains SET Title='R26.10 renamed' WHERE Id='t1'");
        await c.Svc.RunOnceAsync();
        Assert.Equal(2, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Status='Approved'"));
        c.E.Sql("UPDATE ReleaseTrains SET Title='R26.10' WHERE Id='t1'");   // back before anything was sent
        var before = c.Writes;
        c.E.At("2026-12-02T10:10:00Z");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(0, r.Apply.Applied);
        Assert.Equal(before, c.Writes);
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Status <> 'Applied'"));
    }

    [Fact]
    public async Task Every_row_change_stamps_the_version_and_the_clock_and_has_its_audit_row()
    {
        var c = New();
        await c.Enable();
        await c.Svc.RunOnceAsync();
        await c.Svc.ApproveAsync(null, null, Rte);
        c.E.At("2026-12-02T10:05:00Z");
        await c.Svc.RunOnceAsync();
        var rows = c.E.Query("SELECT Version, LastChangedAt, ApprovedByUserId, AppliedAt FROM JiraWritebacks");
        Assert.All(rows, r => { Assert.Equal(3L, r[0]); Assert.Equal("2026-12-02T10:05:00Z", r[1]); Assert.Equal("rte", r[2]); Assert.Equal("2026-12-02T10:05:00Z", r[3]); });
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='JiraWritebackSettings' AND Action='Create'"));
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE BeforeJson LIKE '%access-1%' OR AfterJson LIKE '%access-1%' OR AfterJson LIKE '%client-secret%'"));   // no credential in any audit row
    }

    // ---- alerts: a revoked token, throttling, a refused value ------------------------------------------------------------------------

    [Fact]
    public async Task A_revoked_token_raises_an_alert_with_a_push_and_nothing_is_marked_applied()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        c.Jira.GoodAccessToken = "somebody-elses";   // the stored token no longer works...
        c.Jira.GrantRevoked = true;                  // ...and the grant is gone, so the refresh is refused too
        c.E.At("2026-12-02T11:30:00Z");              // the stored access token has also expired
        var r = await c.Svc.RunOnceAsync();

        Assert.Equal("Auth", r.Apply.StoppedBy);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
        var alert = c.E.Query("SELECT SourceSystem, ErrorMessage FROM SyncAlerts WHERE Kind='AuthFailed'")[0];
        Assert.Equal("Jira", alert[0]);
        Assert.Contains("connect Jira again", (string)alert[1]!);
        Assert.DoesNotContain("refresh-1", (string)alert[1]!);
        Assert.NotEmpty(c.E.Realtime.Alerts);   // the SignalR push
        Assert.Contains(c.E.Sink.Raised, x => x is { Source: "Jira", Kind: "AuthFailed" });
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Status='Applied'"));
        Assert.Empty(c.Jira.Writes);
        Assert.Empty(c.Jira.Issues);
    }

    [Fact]
    public async Task After_the_administrator_connects_again_the_held_writes_go_out_and_the_alert_resolves()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        c.Jira.GoodAccessToken = "somebody-elses"; c.Jira.GrantRevoked = true;
        c.E.At("2026-12-02T11:30:00Z");
        await c.Svc.RunOnceAsync();
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));

        c.Jira.GoodAccessToken = "access-9"; c.Jira.GrantRevoked = false;
        c.E.Creds.Items[ExternalKeys.JiraWriteSlot] = new ConnectorCredentials(ConnectorCredentials.OAuth, "cloud-1", JsonSerializer.Serialize(new JiraOAuthTokens("access-9", "refresh-9", DateTime.Parse("2026-12-02T13:00:00Z").ToUniversalTime())));
        var held = await c.Svc.RunOnceAsync();
        Assert.Equal("paused", held.Apply.StoppedBy);   // still inside the pause after the failure: it does not hammer Jira
        c.E.At("2026-12-02T11:50:00Z");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(6, r.Apply.Applied);
        Assert.Equal(0, c.E.OpenAlerts("AuthFailed"));
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM SyncAlerts WHERE Kind='AuthFailed' AND IsResolved=1"));   // kept as history
    }

    [Fact]
    public async Task A_429_alerts_holds_the_writes_until_Retry_After_and_then_sends_them()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        c.Jira.RateLimitNextWrite = 120;
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("RateLimited", r.Apply.StoppedBy);
        Assert.Equal(1, c.E.OpenAlerts("RateLimited"));
        Assert.NotEmpty(c.E.Realtime.Alerts);
        Assert.Equal(1, c.Writes);   // the throttled request only
        var next = (string)c.E.Query("SELECT NextAttemptAt FROM JiraWritebacks WHERE AttemptCount > 0")[0][0]!;
        Assert.Equal("2026-12-02T10:02:00Z", next);   // now + Retry-After

        c.E.At("2026-12-02T10:01:00Z");
        Assert.Equal("paused", (await c.Svc.RunOnceAsync()).Apply.StoppedBy);
        Assert.Equal(1, c.Writes);   // inside Retry-After: nothing is sent

        c.E.At("2026-12-02T10:02:30Z");
        var done = await c.Svc.RunOnceAsync();
        Assert.Equal(6, done.Apply.Applied);
        Assert.Equal(0, c.E.OpenAlerts("RateLimited"));
    }

    [Fact]
    public async Task A_fix_version_that_does_not_exist_fails_that_row_alerts_and_can_be_retried_after_the_cause_is_fixed()
    {
        var c = New();
        c.Jira.Versions.Clear();   // the project has no 4.5.0
        await c.Enable(requireApproval: false);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(4, r.Apply.Applied);   // status and comment for both issues still went out
        Assert.Equal(2, r.Apply.Failed);
        Assert.Equal("Failed", c.StatusOf("PAY-12", "FixVersion"));
        Assert.Equal(2, c.E.OpenAlerts("Mismatch"));
        Assert.Equal(2, c.Audit("Failed"));
        var msg = (string)c.E.Query("SELECT LastError FROM JiraWritebacks WHERE Kind='FixVersion'")[0][0]!;
        Assert.Contains("HTTP 400", msg);
        Assert.DoesNotContain("not valid", msg);   // the response body is never kept

        c.Jira.Versions.Add("4.5.0");
        var id = (string)c.E.Query("SELECT Id FROM JiraWritebacks WHERE IssueKey='PAY-12' AND Kind='FixVersion'")[0][0]!;
        Assert.True((await c.Svc.RetryAsync(id, Rte, null)).IsOk);
        var again = await c.Svc.RunOnceAsync();
        Assert.Equal(1, again.Apply.Applied);
        Assert.Equal(["4.5.0"], c.Jira.Issues["PAY-12"].FixVersions);
        Assert.Equal(1, c.E.OpenAlerts("Mismatch"));   // PAY-13's is still open
        Assert.False((await c.Svc.RetryAsync(id, Rte, null)).IsOk);   // only a failed row can be retried
    }

    [Fact]
    public async Task An_issue_jira_does_not_know_fails_its_rows_with_a_NotFound_alert()
    {
        var c = New(linked: false);
        c.E.AddJiraLink("l9", "GONE-1");
        await c.Enable(requireApproval: false);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(3, r.Apply.Failed);
        Assert.True(c.E.OpenAlerts("NotFound") >= 1);
    }

    // ---- idempotency of the calls themselves -----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_comment_whose_answer_was_lost_is_not_posted_twice()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        c.Jira.LoseNextCommentResponse = true;   // Jira stores the first comment but the answer never arrives
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(2, c.Jira.Issues.Values.Sum(i => i.Comments.Count));   // Jira has both comments...
        Assert.Equal(1, r.Apply.Deferred);                                  // ...but one answer was lost, so that row is held for a retry
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Kind='Comment' AND Status='Approved' AND AttemptCount=1"));

        c.E.At("2026-12-02T10:30:00Z");
        await c.Svc.RunOnceAsync();   // the retry finds the marker on the issue and records it instead of posting again
        Assert.Single(c.Jira.Issues["PAY-12"].Comments);
        Assert.Single(c.Jira.Issues["PAY-13"].Comments);
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Status <> 'Applied'"));
    }

    // ---- the credential: OAuth 3LO refresh, API token, wrong kind -----------------------------------------------------------------------

    [Fact]
    public async Task An_expired_access_token_is_renewed_once_the_rotated_tokens_are_stored_and_the_new_one_is_used()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        c.E.At("2026-12-02T11:30:00Z");   // past the stored token's expiry
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(6, r.Apply.Applied);
        Assert.Equal(1, c.Jira.Refreshes);
        Assert.True(c.Jira.Writes.All(w => w.Auth == "Bearer access-2"));
        var stored = JiraOAuth.Read(c.E.Creds.Items[ExternalKeys.JiraWriteSlot])!;
        Assert.Equal("access-2", stored.Access);
        Assert.Equal("refresh-2", stored.Refresh);   // Atlassian rotates the refresh token: the new one is kept
        Assert.Equal("cloud-1", c.E.Creds.Items[ExternalKeys.JiraWriteSlot].Username);
        Assert.Contains(c.Jira.Calls, x => x.Host == "api.atlassian.com" && x.Path.StartsWith("/ex/jira/cloud-1/rest/api/3/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_jira_refuses_mid_run_is_renewed_and_the_request_repeated_once()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        c.Jira.GoodAccessToken = "rotated-elsewhere";   // revoked on Atlassian's side although the stored one has not expired
        c.Jira.RenewedAccessToken = "rotated-elsewhere";
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(6, r.Apply.Applied);
        Assert.Equal(1, c.Jira.Refreshes);
    }

    [Fact]
    public async Task In_API_token_mode_writes_go_to_the_site_with_the_basic_credential()
    {
        var c = New(auth: JiraWritebackConfig.ApiToken);
        await c.Enable(requireApproval: false);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(6, r.Apply.Applied);
        Assert.All(c.Jira.Writes, w => { Assert.Equal("acme.atlassian.net", w.Host); Assert.StartsWith("Basic ", w.Auth); });
        Assert.Equal(0, c.Jira.Refreshes);
    }

    [Fact]
    public async Task A_credential_of_the_wrong_kind_for_the_configured_mode_is_an_AuthFailed_alert_not_a_silent_skip()
    {
        var c = New(auth: JiraWritebackConfig.OAuth3LO);
        c.E.Creds.Items[ExternalKeys.JiraWriteSlot] = new ConnectorCredentials(ConnectorCredentials.ApiToken, "rae@example.com", Secret);
        await c.Enable(requireApproval: false);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("Auth", r.Apply.StoppedBy);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
        Assert.Empty(c.Jira.Calls);
    }

    [Fact]
    public async Task No_write_credentials_is_an_AuthFailed_alert()
    {
        var c = New(credentials: false);
        await c.Enable(requireApproval: false);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("Auth", r.Apply.StoppedBy);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
        Assert.Empty(c.Jira.Calls);
    }

    [Fact]
    public async Task The_write_credentials_are_never_in_the_database_or_in_a_service_result()
    {
        var c = New(auth: JiraWritebackConfig.ApiToken, credentials: false);
        Assert.True((await c.Svc.SetApiTokenAsync("rae@example.com", "tok-very-secret-123", Rte)).IsOk);
        Assert.Equal(ConnectorCredentials.ApiToken, c.E.Creds.Items[ExternalKeys.JiraWriteSlot].Kind);
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE AfterJson LIKE '%tok-very-secret%' OR AfterJson LIKE '%rae@example.com%'"));
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ConnectorCredentials' AND EntityId='JiraWrite' AND Action='Set'"));
        var oauthMode = New();
        var refused = await oauthMode.Svc.SetApiTokenAsync("rae@example.com", "x", Rte);
        Assert.False(refused.IsOk);   // OAuth3LO is the configured mode: an API token is not accepted
    }

    // ---- what is in scope --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_removed_link_drops_its_unsent_rows_and_keeps_what_jira_already_holds()
    {
        var c = New();
        await c.Enable();
        await c.Svc.RunOnceAsync();                              // six Pending rows
        await c.Svc.ApproveAsync(null, null, Rte);
        await c.Svc.RunOnceAsync();                              // sent
        c.E.Sql("DELETE FROM ExternalLinks WHERE Id='l2'");
        ChangeRelease(c, "Aborted");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(2, r.Reconcile.Requeued);                   // PAY-12 only: its status and its comment
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE IssueKey='PAY-13' AND Status <> 'Applied'"));
        Assert.Equal(3, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE IssueKey='PAY-13'"));   // history stays
    }

    [Fact]
    public async Task Turning_a_kind_off_stops_new_writes_of_it()
    {
        var c = New();
        await c.Svc.SaveSettingsAsync(true, false, true, false, false, Rte, null);   // status only
        await c.Svc.RunOnceAsync();
        Assert.Equal(2, c.Writes);
        Assert.All(c.Jira.Issues.Values, i => { Assert.Empty(i.FixVersions); Assert.Empty(i.Comments); });
    }

    [Fact]
    public async Task A_release_without_a_product_version_has_no_fix_version_to_write_and_the_title_is_cleaned()
    {
        var c = New();
        c.E.Sql("UPDATE ReleaseTrains SET ReleaseVersionId=NULL, Title=? WHERE Id='t1'", "R26.10\u0007 ‮evil");
        await c.Enable(requireApproval: false);
        await c.Svc.RunOnceAsync();
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks WHERE Kind='FixVersion'"));
        var text = c.Jira.Issues["PAY-12"].Comments[0].Text;
        Assert.DoesNotContain('\u0007', text);
    }

    [Fact]
    public async Task Fix_version_links_and_other_systems_links_are_not_issues_and_are_left_alone()
    {
        var c = New(linked: false);
        c.E.AddJiraLink("lv", "PAY/4.5.0", "Train", "t1");
        c.E.AddSnLink("ls", "CHG0030001");
        await c.Enable(requireApproval: false);
        await c.Svc.RunOnceAsync();
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM JiraWritebacks"));
        Assert.Empty(c.Jira.Calls);
    }

    [Fact]
    public async Task A_stale_version_on_the_settings_is_a_conflict()
    {
        var c = New();
        await c.Enable();
        var stale = await c.Svc.SaveSettingsAsync(null, false, null, null, null, Rte, 99);
        Assert.Equal(ResultKind.Conflict, stale.Kind);
    }
}
