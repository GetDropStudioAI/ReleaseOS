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
/// REOS-169 acceptance against a recorded fake ServiceNow Change Management API (<see cref="RecordedServiceNow"/>): a person asks for a change request, it is created once (on the explicit change model and type) after approval,
/// kept current and closed; a replay changes nothing; a lost create answer does not make a second change request; failures raise alerts; nothing is written while the workspace's write setting is off; and a CAB approval read back
/// is evidence for a gate and never certifies it. Time is the fake clock; no test opens a socket. The proof against a real developer instance is a human step (docs/SERVICENOW_WRITEBACK_CHECKLIST.md).
/// </summary>
public sealed class ServiceNowWritebackTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private static readonly Actor Rte = new("rte");
    private const string T0 = "2026-12-03T10:00:00Z";
    private static readonly string Model = new('a', 32), Template = new('b', 32);

    private sealed class Ctx
    {
        public required Env E { get; init; }
        public required RecordedServiceNow Sn { get; init; }
        public required ServiceNowWritebackService Svc { get; init; }
        public int Writes => Sn.Writes.Count();
        public long Count(string sql, params object?[] p) => E.Count(sql, p);
        public long Audit(string action, string entity = "ServiceNowChange") => E.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType=? AND Action=?", entity, action);
        public string Status => (string)E.Query("SELECT Status FROM ServiceNowChanges WHERE ReleaseTrainId='t1'")[0][0]!;
        public Task<ServiceResult<ServiceNowWritebackSettingsView>> Enable(bool requireApproval = true, string type = "normal", string? gate = "Compliance Sign-off") =>
            Svc.SaveSettingsAsync(true, requireApproval, type, Model, type == "standard" ? Template : null, gate, Rte, null);
        /// <summary>The whole flow for release t1 up to a created change request.</summary>
        public async Task<string> Created()
        {
            await Enable(requireApproval: false);
            Assert.True((await Svc.RequestAsync("t1", Rte)).IsOk);
            await Svc.RunOnceAsync();
            return Sn.Changes.Values.Single().Number;
        }
    }

    private Ctx New(Dictionary<string, string?>? extra = null, bool credentials = true)
    {
        var cfg = new Dictionary<string, string?> { ["Sync:TimeoutSeconds"] = "5", [ServiceNowWritebackConfig.CabIntervalKey] = "300" };
        if (extra is not null) foreach (var (k, v) in extra) cfg[k] = v;
        var e = NewEnv(fx, T0, cfg, serviceNow: true);
        var sn = new RecordedServiceNow();
        var writers = new ServiceNowWriterFactory(new FakeHttpFactory(sn), e.Creds, e.Options, e.Time, new TestEnv(), e.Config);
        var svc = new ServiceNowWritebackService(e.Db, e.Time, writers, e.Creds, e.Alerts, e.Sink, e.Config, new PublicLinks("https://releaseos.example.com"), NullLogger<ServiceNowWritebackService>.Instance, e.Realtime);
        if (credentials) e.Creds.Items[ExternalKeys.ServiceNowWriteSlot] = new ConnectorCredentials(ConnectorCredentials.OAuth, "client-1", "client-secret-xyz");
        e.Sql("INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('dw1','t1','2026-10-30T02:00:00Z','2026-10-30T06:00:00Z')");
        return new Ctx { E = e, Sn = sn, Svc = svc };
    }

    private static void ChangeRelease(Ctx c, string status, string? closeCode = null)
    {
        // The lifecycle rules are not under test here (the trigger suite proves them): the release is put in the state the write-back reads.
        if (status == "Complete") c.E.Sql("DROP TRIGGER IF EXISTS trg_Train_Transition");
        c.E.Sql("UPDATE ReleaseTrains SET CurrentStatus=?, CloseCode=?, LastChangedAt=?, Version=Version+1 WHERE Id='t1'", status, closeCode, T0);
    }

    // ---- nothing is written while write-back is off ----------------------------------------------------------------------------------

    [Fact]
    public async Task With_no_settings_nothing_is_queued_sent_or_read()
    {
        var c = New();
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(new ServiceNowReconcileResult(0, 0, 0), r.Reconcile);
        Assert.Equal(0, r.CabObserved);
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM ServiceNowChanges"));
        Assert.Empty(c.Sn.Calls);
        Assert.False((await c.Svc.GetSettingsAsync()).WriteEnabled);
        var asked = await c.Svc.RequestAsync("t1", Rte);   // a person cannot even ask while it is off
        Assert.Equal(ServiceNowGuards.WritebackOff, asked.Failures[0].Guard);
        Assert.Empty(c.Sn.Calls);
    }

    [Fact]
    public async Task Switching_it_on_needs_an_explicit_change_type_and_model_and_never_picks_a_default()
    {
        var c = New();
        var none = await c.Svc.SaveSettingsAsync(true, null, null, null, null, null, Rte, null);
        Assert.Equal(ServiceNowGuards.ModelRequired, none.Failures[0].Guard);
        var half = await c.Svc.SaveSettingsAsync(true, null, "normal", null, null, null, Rte, null);
        Assert.Equal(ServiceNowGuards.ModelRequired, half.Failures[0].Guard);
        var bad = await c.Svc.SaveSettingsAsync(null, null, "normal", "not-a-sys-id", null, null, Rte, null);
        Assert.Equal(ServiceNowGuards.SettingsInvalid, bad.Failures[0].Guard);
        var standard = await c.Svc.SaveSettingsAsync(true, null, "standard", Model, null, null, Rte, null);
        Assert.Equal(ServiceNowGuards.ModelRequired, standard.Failures[0].Guard);   // a standard change needs its template
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM ServiceNowWritebackSettings WHERE WriteEnabled=1"));
        Assert.True((await c.Enable()).IsOk);
        var s = await c.Svc.GetSettingsAsync();
        Assert.True(s.WriteEnabled); Assert.True(s.RequireApproval); Assert.Equal("normal", s.ChangeType); Assert.Equal(Model, s.ChangeModel);
        Assert.Empty(c.Sn.Calls);   // saving settings sends nothing
    }

    [Fact]
    public async Task A_workspace_that_saved_the_settings_but_left_write_back_off_sends_nothing()
    {
        var c = New();
        Assert.True((await c.Svc.SaveSettingsAsync(null, false, "normal", Model, null, null, Rte, null)).IsOk);
        await c.Svc.RunOnceAsync();
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM ServiceNowChanges"));
        Assert.Empty(c.Sn.Calls);
    }

    [Fact]
    public async Task An_approved_row_is_not_sent_while_write_back_is_off_and_the_database_refuses_to_mark_it_applied()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        await c.Svc.RequestAsync("t1", Rte);
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM ServiceNowChanges WHERE Status='Approved'"));
        await c.Svc.SaveSettingsAsync(false, null, null, null, null, null, Rte, null);   // switched off again before anything was sent
        Assert.Equal(new ServiceNowApplyResult(0, 0, 0, null), await c.Svc.ApplyDueAsync());
        Assert.Equal(0, await c.Svc.ObserveCabAsync());
        Assert.Empty(c.Sn.Calls);
        var ex = Assert.ThrowsAny<Exception>(() => c.E.Sql("UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ChangeNumber='CHG0030001', SysId=? WHERE Status='Approved'", T0, new string('c', 32)));
        Assert.Contains("switched off", ex.Message);
    }

    [Fact]
    public async Task The_host_kill_switch_stops_everything_whatever_the_workspace_says()
    {
        var c = New(extra: new() { [ServiceNowWritebackConfig.EnabledKey] = "false" });
        var refused = await c.Svc.SaveSettingsAsync(true, false, "normal", Model, null, null, Rte, null);
        Assert.Equal(ServiceNowGuards.WritebackOff, refused.Failures[0].Guard);
        c.E.Sql("INSERT INTO ServiceNowWritebackSettings(WorkspaceId,WriteEnabled,RequireApproval,ChangeType,ChangeModel,EnabledAt,EnabledByUserId) VALUES('default',1,0,'normal',?,?,'rte')", Model, T0);
        c.E.Sql("INSERT INTO ServiceNowChanges(Id,ReleaseTrainId,ChangeType,ChangeModel,Operation,CorrelationId,DesiredValue,DesiredHash,Status,ApprovedAt,CreatedAt) VALUES('x1','t1','normal',?,'Create','releaseos:t1-xxxxx','{}',?,'Approved',?,?)", Model, new string('a', 64), T0, T0);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(new ServiceNowApplyResult(0, 0, 0, null), r.Apply);
        Assert.Equal(0, r.CabObserved);
        Assert.Empty(c.Sn.Calls);
    }

    [Fact]
    public async Task A_disabled_connector_writes_and_reads_nothing_and_the_queue_waits_until_it_is_enabled_again()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        Assert.True((await c.Svc.RequestAsync("t1", Rte)).IsOk);
        c.E.Sql("UPDATE ConnectorState SET IsEnabled=0 WHERE SourceSystem='ServiceNow'");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(new ServiceNowApplyResult(0, 0, 0, null), r.Apply);
        Assert.Equal(0, r.CabObserved);
        Assert.Empty(c.Sn.Calls);                       // not even a token request
        Assert.Equal("Approved", c.Status);
        c.E.Sql("UPDATE ConnectorState SET IsEnabled=1 WHERE SourceSystem='ServiceNow'");
        Assert.Equal(1, (await c.Svc.RunOnceAsync()).Apply.Applied);
        Assert.Single(c.Sn.Changes);
        c.E.Sql("UPDATE ConnectorState SET IsEnabled=0 WHERE SourceSystem='ServiceNow'");
        c.E.At("2026-12-03T10:10:00Z");
        Assert.Equal(0, (await c.Svc.ObserveCabAsync()));
    }

    [Fact]
    public async Task An_instance_url_the_policy_refuses_raises_an_Unreachable_alert_and_sends_nothing()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        Assert.True((await c.Svc.RequestAsync("t1", Rte)).IsOk);
        c.E.Sql("UPDATE ConnectorState SET BaseUrl='http://169.254.169.254/' WHERE SourceSystem='ServiceNow'");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("Network", r.Apply.StoppedBy);
        Assert.Equal(1, c.E.OpenAlerts("Unreachable"));
        Assert.Empty(c.Sn.Calls);
        Assert.Equal("Approved", c.Status);             // held, not lost
    }

    [Fact]
    public async Task Settings_and_the_queue_belong_to_one_workspace()
    {
        var c = New();
        c.E.Sql("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?)", T0);
        using (WorkspaceScope.Enter("default")) { await c.Enable(requireApproval: false); await c.Svc.RequestAsync("t1", Rte); }
        using (WorkspaceScope.Enter("w2"))
        {
            Assert.False((await c.Svc.GetSettingsAsync()).WriteEnabled);
            Assert.Empty(await c.Svc.ListAsync(null, null));
            Assert.Equal(new ServiceNowApplyResult(0, 0, 0, null), (await c.Svc.RunOnceAsync()).Apply);
        }
        Assert.Empty(c.Sn.Calls);
        using (WorkspaceScope.Enter("default")) Assert.Single(await c.Svc.ListAsync(null, null));
    }

    // ---- approval --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task By_default_a_change_request_waits_for_approval_and_nothing_is_sent_before_it()
    {
        var c = New();
        await c.Enable();
        var asked = await c.Svc.RequestAsync("t1", Rte);
        Assert.True(asked.IsOk);
        Assert.Equal("Pending", asked.Value!.Status);
        await c.Svc.RunOnceAsync();
        Assert.Empty(c.Sn.Calls);   // not even a token request
        Assert.Equal(1, c.Audit("Requested"));
        Assert.Equal(1, (await c.Svc.ApproveAsync(null, null, Rte)).Value);
        Assert.Equal(1, c.Audit("Approved"));
        Assert.Empty(c.Sn.Calls);   // approving sends nothing by itself; the next pass does
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.Apply.Applied);
        Assert.Single(c.Sn.Changes);
    }

    [Fact]
    public async Task Approving_while_write_back_is_off_is_refused_with_a_reason()
    {
        var c = New();
        var r = await c.Svc.ApproveAsync(null, null, Rte);
        Assert.Equal(ServiceNowGuards.WritebackOff, r.Failures[0].Guard);
    }

    [Fact]
    public async Task One_change_request_per_release_and_none_for_a_finished_release()
    {
        var c = New();
        await c.Enable();
        Assert.True((await c.Svc.RequestAsync("t1", Rte)).IsOk);
        Assert.Equal(ServiceNowGuards.AlreadyRequested, (await c.Svc.RequestAsync("t1", Rte)).Failures[0].Guard);
        Assert.Equal(ResultKind.NotFound, (await c.Svc.RequestAsync("nope", Rte)).Kind);
        c.E.Sql("DELETE FROM ServiceNowChanges");
        ChangeRelease(c, "Aborted");
        Assert.Equal(ServiceNowGuards.ChangeInvalid, (await c.Svc.RequestAsync("t1", Rte)).Failures[0].Guard);
    }

    // ---- the acceptance: create, update, close; once; replay changes nothing --------------------------------------------------------

    [Fact]
    public async Task A_release_gets_one_change_request_on_the_explicit_model_with_a_link_and_a_replay_changes_nothing()
    {
        var c = New();
        await c.Enable();
        await c.Svc.RequestAsync("t1", Rte);
        await c.Svc.ApproveAsync(null, null, Rte);
        var first = await c.Svc.RunOnceAsync();
        Assert.Equal(1, first.Apply.Applied);

        var change = c.Sn.Changes.Values.Single();
        Assert.Equal("normal", change.Type);
        Assert.Equal(Model, change.Fields["chg_model"]);                       // the model the administrator named
        Assert.Equal("releaseos:t1", change.Fields["correlation_id"]);
        Assert.StartsWith("ReleaseOS: ", change.Fields["short_description"]);
        Assert.Contains("https://releaseos.example.com/trains/t1", change.Fields["description"]);
        Assert.Equal("2026-10-30 02:00:00", change.Fields["start_date"]);      // the release's deployment window, in ServiceNow's UTC format
        Assert.False(change.Fields.ContainsKey("state"));                     // ReleaseOS never moves ServiceNow's workflow on create or update
        Assert.True(c.Sn.Creates.All(w => w.Auth!.StartsWith("Bearer token-")));
        Assert.Equal(change.Number, (string)c.E.Query("SELECT ChangeNumber FROM ServiceNowChanges")[0][0]!);
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM ExternalLinks WHERE SourceSystem='ServiceNow' AND ExternalKey=? AND EntityType='Train' AND EntityId='t1'", change.Number));   // the poller now reads its state
        Assert.Equal(1, c.Audit("Applied"));
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExternalLink' AND Action='Add'"));

        var writes = c.Writes; var applied = c.Audit("Applied"); var requeued = c.Audit("Requeued");
        c.E.At("2026-12-03T10:01:00Z");
        var replay = await c.Svc.RunOnceAsync();   // the same release, the same change request: a replay
        Assert.Equal(new ServiceNowReconcileResult(0, 0, 0), replay.Reconcile);
        Assert.Equal(new ServiceNowApplyResult(0, 0, 0, null), replay.Apply);
        Assert.Single(c.Sn.Changes);
        Assert.Equal(writes, c.Writes);                    // not one more write
        Assert.Equal(applied, c.Audit("Applied"));         // not one more audit row
        Assert.Equal(requeued, c.Audit("Requeued"));
    }

    [Fact]
    public async Task A_release_change_updates_the_text_without_moving_the_change_state_and_the_update_is_not_repeated()
    {
        var c = New();
        await c.Created();
        var number = c.Sn.Changes.Values.Single().Number;
        Assert.Equal(1, c.Writes);

        c.E.Sql("UPDATE ReleaseTrains SET Title='R26.10 renamed' WHERE Id='t1'");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.Reconcile.Requeued);
        Assert.Equal(1, r.Apply.Applied);
        var change = c.Sn.Changes.Values.Single();
        Assert.Contains("R26.10 renamed", change.Fields["short_description"]);
        Assert.Contains("is Planning in ReleaseOS", change.Fields["description"]);
        Assert.Equal("-5", change.State);                                       // ServiceNow's workflow (and its CAB) own the state
        Assert.Equal(2, c.Writes);
        var patch = c.Sn.Writes.Last();
        Assert.Equal("PATCH", patch.Method);
        Assert.DoesNotContain("\"state\"", patch.Body);
        Assert.DoesNotContain("chg_model", patch.Body);

        await c.Svc.RunOnceAsync();
        Assert.Equal(2, c.Writes);                                              // still two
        Assert.Equal(number, c.Sn.Changes.Values.Single().Number);
    }

    [Fact]
    public async Task A_completed_release_closes_the_change_request_once_and_a_closed_one_is_never_written_again()
    {
        var c = New();
        await c.Created();
        ChangeRelease(c, "Complete", "SuccessfulWithIssues");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.Reconcile.Queued);
        Assert.Equal(1, r.Apply.Applied);
        var change = c.Sn.Changes.Values.Single();
        Assert.Equal("3", change.State);
        Assert.Equal("successful_issues", change.Fields["close_code"]);
        Assert.Contains("ReleaseOS", change.Fields["close_notes"]);
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM ServiceNowChanges WHERE ClosedAt IS NOT NULL AND Operation='Close' AND Status='Applied'"));
        var writes = c.Writes;
        ChangeRelease(c, "Complete", "SuccessfulWithIssues");
        c.E.Sql("UPDATE ReleaseTrains SET Title='Renamed after close' WHERE Id='t1'");
        await c.Svc.RunOnceAsync();
        Assert.Equal(writes, c.Writes);
        Assert.Equal(0, await c.Svc.ObserveCabAsync());                         // a closed change request is not read any more
    }

    [Fact]
    public async Task An_aborted_release_closes_the_change_request_as_unsuccessful()
    {
        var c = New();
        await c.Created();
        ChangeRelease(c, "Aborted");
        await c.Svc.RunOnceAsync();
        Assert.Equal("unsuccessful", c.Sn.Changes.Values.Single().Fields["close_code"]);
    }

    [Fact]
    public async Task A_release_that_finishes_before_its_change_request_was_created_drops_the_queued_create()
    {
        var c = New();
        await c.Enable();
        await c.Svc.RequestAsync("t1", Rte);
        ChangeRelease(c, "Aborted");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.Reconcile.Dropped);
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM ServiceNowChanges"));
        Assert.Empty(c.Sn.Calls);
        Assert.Equal(1, c.Audit("Dropped"));
    }

    [Fact]
    public async Task Release_titles_are_cleaned_before_they_leave()
    {
        var c = New();
        c.E.Sql("UPDATE ReleaseTrains SET Title=? WHERE Id='t1'", "Pay\r\nments\u0007 rollout");
        await c.Created();
        var sd = c.Sn.Changes.Values.Single().Fields["short_description"];
        Assert.DoesNotContain("\n", sd, StringComparison.Ordinal); Assert.DoesNotContain("\u0007", sd, StringComparison.Ordinal); Assert.Contains("Payments rollout", sd);
    }

    [Fact]
    public async Task A_standard_change_is_created_from_the_template_on_its_own_endpoint()
    {
        var c = New();
        await c.Enable(requireApproval: false, type: "standard");
        await c.Svc.RequestAsync("t1", Rte);
        await c.Svc.RunOnceAsync();
        var post = c.Sn.Creates.Single();
        Assert.Equal($"/api/sn_chg_rest/change/standard/{Template}", post.Path);
        Assert.Equal(Template, c.Sn.Changes.Values.Single().Template);
    }

    // ---- idempotency: a lost answer, a replay after a crash --------------------------------------------------------------------------

    [Fact]
    public async Task A_create_whose_answer_was_lost_finds_its_change_request_and_does_not_make_a_second()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        await c.Svc.RequestAsync("t1", Rte);
        c.Sn.LoseNextCreateResponse = true;
        var lost = await c.Svc.RunOnceAsync();
        Assert.Equal(0, lost.Apply.Applied);
        Assert.Single(c.Sn.Changes);                                            // ServiceNow stored it
        Assert.Equal("Approved", c.Status);                                     // but ReleaseOS does not know its number: held for a retry
        c.E.At("2026-12-03T10:30:00Z");
        var again = await c.Svc.RunOnceAsync();
        Assert.Equal(1, again.Apply.Applied);
        Assert.Single(c.Sn.Changes);                                            // still one change request: it was found by its correlation id
        Assert.Single(c.Sn.Creates);
        Assert.Equal(c.Sn.Changes.Values.Single().Number, (string)c.E.Query("SELECT ChangeNumber FROM ServiceNowChanges")[0][0]!);
    }

    // ---- alerts: a refused client, throttling, a refused value -----------------------------------------------------------------------

    [Fact]
    public async Task A_refused_oauth_client_raises_AuthFailed_applies_nothing_and_resolves_when_it_works_again()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        await c.Svc.RequestAsync("t1", Rte);
        c.Sn.ClientRevoked = true;
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("Auth", r.Apply.StoppedBy);
        Assert.Equal(0, r.Apply.Applied);
        Assert.Equal("Approved", c.Status);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
        Assert.True(c.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='ServiceNow' AND Kind='AuthFailed'") == 1);
        Assert.Contains(c.E.Realtime.Alerts, _ => true);                        // pushed live as well
        Assert.DoesNotContain("client-secret-xyz", string.Join("|", c.E.Query("SELECT ErrorMessage FROM SyncAlerts").Select(x => x[0])));
        c.Sn.ClientRevoked = false;
        c.E.At("2026-12-03T10:20:00Z");
        Assert.Equal(1, (await c.Svc.RunOnceAsync()).Apply.Applied);
        Assert.Equal(0, c.E.OpenAlerts("AuthFailed"));
    }

    [Fact]
    public async Task No_write_credentials_is_an_alert_not_a_silent_skip()
    {
        var c = New(credentials: false);
        await c.Enable(requireApproval: false);
        await c.Svc.RequestAsync("t1", Rte);
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("Auth", r.Apply.StoppedBy);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
        Assert.Empty(c.Sn.Calls);
    }

    [Fact]
    public async Task A_token_that_expired_early_is_renewed_once_and_the_write_goes_through()
    {
        var c = New();
        c.Sn.ExpireTokenOnce = true;
        await c.Created();
        Assert.Single(c.Sn.Creates);
        Assert.True(c.Sn.Tokens >= 2);   // the stale one, and the renewed one
    }

    [Fact]
    public async Task Throttling_holds_the_write_until_retry_after_and_raises_RateLimited()
    {
        var c = New();
        await c.Enable(requireApproval: false);
        await c.Svc.RequestAsync("t1", Rte);
        c.Sn.RateLimitNextWrite = 120;
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal("RateLimited", r.Apply.StoppedBy);
        Assert.Equal(1, c.E.OpenAlerts("RateLimited"));
        Assert.Empty(c.Sn.Changes);
        c.E.At("2026-12-03T10:01:00Z");
        Assert.Equal("paused", (await c.Svc.RunOnceAsync()).Apply.StoppedBy);   // still inside Retry-After: nothing is sent
        Assert.Empty(c.Sn.Changes);
        c.E.At("2026-12-03T10:03:00Z");
        Assert.Equal(1, (await c.Svc.RunOnceAsync()).Apply.Applied);
        Assert.Equal(0, c.E.OpenAlerts("RateLimited"));
    }

    [Fact]
    public async Task A_value_servicenow_refuses_fails_the_row_for_good_with_a_Mismatch_alert_and_a_person_can_retry_it()
    {
        var c = New();
        await c.Created();
        c.Sn.RefuseFieldValue = "3";                                            // the close is refused: the change request is not in a state that can be closed
        ChangeRelease(c, "Complete", "Successful");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.Apply.Failed);
        Assert.Equal("Failed", c.Status);
        Assert.Equal(1, c.E.OpenAlerts("Mismatch"));
        Assert.Equal(1, c.Audit("Failed"));
        var err = (string)c.E.Query("SELECT LastError FROM ServiceNowChanges")[0][0]!;
        Assert.DoesNotContain("cannot be closed", err);                         // the status class only, never the response body
        Assert.Contains("HTTP 400", err);
        var writes = c.Writes;
        await c.Svc.RunOnceAsync();
        Assert.Equal(writes, c.Writes);                                         // a failed row is not retried by itself
        c.Sn.RefuseFieldValue = null;                                           // a person moved the change request to Review in ServiceNow
        var id = (string)c.E.Query("SELECT Id FROM ServiceNowChanges")[0][0]!;
        Assert.True((await c.Svc.RetryAsync(id, Rte, null)).IsOk);
        Assert.Equal(1, (await c.Svc.RunOnceAsync()).Apply.Applied);
        Assert.Equal(0, c.E.OpenAlerts("Mismatch"));
        Assert.Equal("3", c.Sn.Changes.Values.Single().State);
    }

    [Fact]
    public async Task Retrying_a_row_that_is_not_failed_is_refused()
    {
        var c = New();
        await c.Enable();
        var asked = await c.Svc.RequestAsync("t1", Rte);
        var r = await c.Svc.RetryAsync(asked.Value!.Id, Rte, null);
        Assert.Equal(ServiceNowGuards.ChangeState, r.Failures[0].Guard);
    }

    // ---- CAB approval: an input to a gate, never a certification ---------------------------------------------------------------------

    [Fact]
    public async Task A_cab_approval_is_stored_as_evidence_against_the_named_gate_and_never_certifies_it()
    {
        var c = New();
        await c.Created();
        var ch = c.Sn.Changes.Values.Single();
        var gateBefore = c.E.Query("SELECT Id, Status, CertifiedByUserId, Version FROM StageGates ORDER BY Id");
        var transitionsBefore = c.Count("SELECT COUNT(*) FROM GateTransitions");

        // the Create pass already read it once: not requested yet
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM ServiceNowCabObservations WHERE Approval='NotRequested'"));
        ch.Approval = "approved"; ch.State = "-2";
        c.E.At("2026-12-03T10:10:00Z");
        var r = await c.Svc.RunOnceAsync();
        Assert.Equal(1, r.CabObserved);
        var obs = c.E.Query("SELECT Approval, RawApproval, ChangeState, ChangeNumber, EvidenceHash, ObservedAt, StageGateId FROM ServiceNowCabObservations ORDER BY ObservedAt DESC, Id DESC")[0];
        Assert.Equal("Approved", obs[0]); Assert.Equal("approved", obs[1]); Assert.Equal(ch.Number, obs[3]);
        Assert.Equal(ServiceNowWritebackRules.EvidenceHash(ch.Number, ch.SysId, "approved", (string?)obs[2]), obs[4]);
        Assert.Equal("2026-12-03T10:10:00Z", obs[5]);
        var gateId = (string)c.E.Query("SELECT Id FROM StageGates WHERE GateName='Compliance Sign-off'")[0][0]!;
        Assert.Equal(gateId, obs[6]);                                           // shown against the gate the administrator named
        Assert.Equal(2, c.Audit("Observed", "ServiceNowCabObservation"));   // not requested, then approved

        // the gate is exactly as a person left it: an approval in ServiceNow is an input, not a certification
        Assert.Equal(gateBefore.Select(g => (g[0], g[1], g[2], g[3])), c.E.Query("SELECT Id, Status, CertifiedByUserId, Version FROM StageGates ORDER BY Id").Select(g => (g[0], g[1], g[2], g[3])));
        Assert.Equal(transitionsBefore, c.Count("SELECT COUNT(*) FROM GateTransitions"));
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='StageGate'"));

        var view = (await c.Svc.GetForTrainAsync("t1")).Value!;
        Assert.Equal("Approved", view.GateInput!.Approval);
        Assert.Equal("InProgress", view.GateInput.GateStatus);                  // whatever the person made it
        Assert.Equal(2, view.Observations.Count);
        Assert.True(view.WritebackOn);
    }

    [Fact]
    public async Task A_replay_stores_no_new_observation_and_a_changed_approval_stores_one()
    {
        var c = New();
        await c.Created();
        var ch = c.Sn.Changes.Values.Single();
        ch.Approval = "requested";
        c.E.At("2026-12-03T10:10:00Z");
        Assert.Equal(1, (await c.Svc.RunOnceAsync()).CabObserved);
        c.E.At("2026-12-03T10:20:00Z");
        Assert.Equal(0, (await c.Svc.RunOnceAsync()).CabObserved);              // same answer: nothing new
        ch.Approval = "rejected";
        c.E.At("2026-12-03T10:30:00Z");
        Assert.Equal(1, (await c.Svc.RunOnceAsync()).CabObserved);
        Assert.Equal(new[] { "NotRequested", "Requested", "Rejected" }, c.E.Query("SELECT Approval FROM ServiceNowCabObservations ORDER BY ObservedAt, Id").Select(x => (string)x[0]!));
        Assert.Equal(0, c.E.OpenAlerts());                                      // a rejection is information: a mismatch never blocks and raises no alert (D9)
    }

    [Fact]
    public async Task The_approval_is_read_at_most_once_per_interval()
    {
        var c = New();
        await c.Created();
        var reads = c.Sn.Reads.Count(x => !x.Path.Contains("correlation_id"));
        c.E.At("2026-12-03T10:02:00Z");
        await c.Svc.RunOnceAsync();
        Assert.Equal(reads, c.Sn.Reads.Count(x => !x.Path.Contains("correlation_id")));
        c.E.At("2026-12-03T10:06:00Z");
        await c.Svc.RunOnceAsync();
        Assert.Equal(reads + 1, c.Sn.Reads.Count(x => !x.Path.Contains("correlation_id")));
    }

    [Fact]
    public async Task An_approval_value_nobody_knows_is_a_ParseError_alert_and_is_not_recorded_as_an_approval()
    {
        var c = New();
        await c.Created();
        var before = c.Count("SELECT COUNT(*) FROM ServiceNowCabObservations");
        c.Sn.Changes.Values.Single().Approval = "waiting for the moon";
        c.E.At("2026-12-03T10:10:00Z");
        await c.Svc.RunOnceAsync();
        Assert.Equal(before, c.Count("SELECT COUNT(*) FROM ServiceNowCabObservations"));
        Assert.Equal(1, c.E.OpenAlerts("ParseError"));
        c.Sn.Changes.Values.Single().Approval = "approved";
        c.E.At("2026-12-03T10:20:00Z");
        await c.Svc.RunOnceAsync();
        Assert.Equal(0, c.E.OpenAlerts("ParseError"));                          // resolved once ServiceNow says something recognisable
    }

    [Fact]
    public async Task An_observation_is_evidence_that_cannot_be_edited_even_by_another_writer()
    {
        var c = New();
        await c.Created();
        var ex = Assert.ThrowsAny<Exception>(() => c.E.Sql("UPDATE ServiceNowCabObservations SET Approval='Approved'"));
        Assert.Contains("evidence", ex.Message);
    }

    [Fact]
    public async Task Cab_observations_without_a_named_gate_are_shown_against_the_release_only()
    {
        var c = New();
        await c.Enable(requireApproval: false, gate: null);
        await c.Svc.RequestAsync("t1", Rte);
        await c.Svc.RunOnceAsync();
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM ServiceNowCabObservations WHERE StageGateId IS NULL"));
        Assert.Null((await c.Svc.GetForTrainAsync("t1")).Value!.GateInput);
    }

    // ---- credentials and audit --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_client_secret_is_write_only_stored_in_the_credential_store_and_never_audited()
    {
        var c = New(credentials: false);
        Assert.False(await c.Svc.HasWriteCredentialsAsync());
        Assert.Equal(ServiceNowGuards.CredentialsInvalid, (await c.Svc.SetClientCredentialsAsync("", "x", Rte)).Failures[0].Guard);
        Assert.True((await c.Svc.SetClientCredentialsAsync("client-1", "s3cret-never-audited", Rte)).IsOk);
        Assert.True(await c.Svc.HasWriteCredentialsAsync());
        Assert.Equal(ConnectorCredentials.OAuth, c.E.Creds.Items[ExternalKeys.ServiceNowWriteSlot].Kind);
        Assert.Equal(ConnectorCredentials.Basic, c.E.Creds.Items["ServiceNow"].Kind);   // the read credentials are a different slot, untouched
        Assert.Equal(1, c.Audit("Set", "ConnectorCredentials"));
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE AfterJson LIKE '%s3cret%' OR BeforeJson LIKE '%s3cret%'"));
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM ServiceNowWritebackSettings"));   // and nothing is in SQLite
        Assert.True((await c.Svc.ClearWriteCredentialsAsync(Rte)).IsOk);
        Assert.False(await c.Svc.HasWriteCredentialsAsync());
    }

    [Fact]
    public async Task Every_row_change_stamps_the_version_and_the_clock_and_has_its_audit_row()
    {
        var c = New();
        await c.Enable();
        await c.Svc.RequestAsync("t1", Rte);
        await c.Svc.ApproveAsync(null, null, Rte);
        c.E.At("2026-12-03T10:05:00Z");
        await c.Svc.RunOnceAsync();
        var row = c.E.Query("SELECT Version, LastChangedAt, ApprovedByUserId, AppliedAt, RequestedByUserId FROM ServiceNowChanges")[0];
        Assert.Equal(3L, row[0]); Assert.Equal("2026-12-03T10:05:00Z", row[1]); Assert.Equal("rte", row[2]); Assert.Equal("2026-12-03T10:05:00Z", row[3]); Assert.Equal("rte", row[4]);
        Assert.Equal(1, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ServiceNowWritebackSettings' AND Action='Create'"));
        Assert.Equal(0, c.Count("SELECT COUNT(*) FROM AuditEvents WHERE AfterJson LIKE '%token-%' OR AfterJson LIKE '%client-secret%'"));
    }
}
