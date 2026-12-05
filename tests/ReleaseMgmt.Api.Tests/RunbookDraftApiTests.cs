using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-191 (D58) over HTTP, with a recorded (scripted) model and never a live call: a drafted runbook cites the template and past-release records it came from, lists the state-changing steps with no undo path, is
/// labelled "Draft (AI)", cannot be applied until a named person has accepted it, and, once applied, cannot start a Live run until a Rehearsal run has completed. Every step of it is audited, and rehearsal tracking
/// shows when the runbook was last rehearsed and by whom.
/// </summary>
public class RunbookDraftApiTests
{
    private static ApiFactory Factory(ScriptedDraftProvider? provider = null, bool fake = true)
    {
        var dir = Directory.CreateTempSubdirectory("reos-runbook-drafts-").FullName;
        var settings = new Dictionary<string, string> { ["Ai:CredentialsDirectory"] = dir, ["Ai:Allowance:UserPerMinute"] = "0", ["Ai:Allowance:UserPerHour"] = "0" };
        if (fake) settings["Ai:Provider"] = "fake";
        return new ApiFactory(settings: settings) { ConfigureServices = s => { if (provider is not null) { s.RemoveAll<IAiProvider>(); s.AddSingleton<IAiProvider>(provider); } } };
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task Enable(HttpClient c)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/modules/ai:enable") { Content = JsonContent.Create(new { }) };
        req.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
        (await c.SendAsync(req)).EnsureSuccessStatusCode();
    }

    private static async Task Disable(HttpClient c)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/modules/ai:disable") { Content = JsonContent.Create(new { }) };
        req.Headers.IfMatch.Add(new EntityTagHeaderValue("\"1\""));
        (await c.SendAsync(req)).EnsureSuccessStatusCode();
    }

    private static async Task<HttpResponseMessage> Post(HttpClient c, string url, object? body = null, string? ifMatch = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body ?? new { }) };
        if (ifMatch is not null) req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await c.SendAsync(req);
    }

    /// <summary>
    /// t1: Planning, deployment window 2026-10-30 06:00 to 10:00Z, made from template tpl1 (two steps), with one earlier Complete release (past1, same template) that has a runbook and a failed live step.
    /// t3: Executing, with a window, no template. A Complete release of another workspace has a runbook too: it must never be cited.
    /// </summary>
    private static string Seed(ApiFactory f)
    {
        var rte = UserId(f, "rte@x.com"); var gov = UserId(f, "gov@x.com");
        SeedTrain(f, rte, gov);
        Sql(f, $@"INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('other','Other','other','2026-01-01T00:00:00Z');
            INSERT INTO TrainTemplates(Id,Name,Status) VALUES('tpl1','Runbook drafting test template','Draft');
            INSERT INTO TemplateSteps(Id,TemplateId,StepCode,Section,Title,OffsetMinutes,PlannedDurationMin) VALUES('ts1','tpl1','T-1','Deploy','Deploy to production',0,30),('ts2','tpl1','T-2','Rollback','Restore snapshot',60,45);
            UPDATE ReleaseTrains SET TemplateId='tpl1' WHERE Id='t1';
            INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('w1','t1','2026-10-30T06:00:00Z','2026-10-30T10:00:00Z');
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CurrentStatus,CloseCode,TemplateId,CreatedAt,UpdatedAt) VALUES('past1','R26.07','2026-07-30','Low','Complete','SuccessfulWithIssues','tpl1','2026-07-01T00:00:00Z','2026-07-31T00:00:00Z');
            INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('pw1','past1','2026-07-30T06:00:00Z','2026-07-30T10:00:00Z');
            INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Section,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES
              ('ps1','past1','R-001','Deploy','Deploy API','{rte}','2026-07-30T06:05:00Z',30),('ps2','past1','R-002','Rollback','Restore snapshot','{rte}','2026-07-30T07:00:00Z',45);
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CurrentStatus,CreatedAt,UpdatedAt) VALUES('t3','Running','2026-10-30','Low','Executing','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z');
            INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('w3','t3','2026-10-30T06:00:00Z','2026-10-30T10:00:00Z');
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CurrentStatus,CloseCode,WorkspaceId,CreatedAt,UpdatedAt) VALUES('foreign','Foreign release','2026-07-30','Low','Complete','Successful','other','2026-07-01T00:00:00Z','2026-07-31T00:00:00Z');
            INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Section,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('fs1','foreign','R-001','Deploy','Secret foreign step','{rte}','2026-07-30T06:05:00Z',30);");
        return rte;
    }

    /// <summary>The scripted model. Five steps: P1 (cites the release), D1 (deploy, undone by RB1, cites a template step), D2 (deploy, no undo path), V1 (cites a record that was never given), RB1 (rollback).</summary>
    private static string Plan(IReadOnlyList<string> keys, bool cycle = false, bool unknownDependency = false)
    {
        var train = keys.First(k => k.StartsWith("Train:", StringComparison.Ordinal));
        var tstep = keys.FirstOrDefault(k => k.StartsWith("TemplateStep:", StringComparison.Ordinal)) ?? train;
        object S(string code, string section, string title, int offset, int dur, string[] deps, bool changes, string? undo, string src) =>
            new { code, section, title, instructions = title + ".", offsetMinutes = offset, durationMin = dur, dependsOn = deps, changesState = changes, undoStep = undo, undoNote = undo is null ? "Cannot be undone once applied." : "Reverses it.", sources = new[] { src }, review = false };
        var steps = new[]
        {
            S("P1", "PreCheck", "Confirm the release is ready", -30, 15, cycle ? ["V1"] : [], false, null, train),
            S("D1", "Deploy", "Deploy the release", 0, 30, ["P1"], true, "RB1", tstep),
            S("D2", "Deploy", "Run the data migration", 30, 20, unknownDependency ? ["D1", "ZZ9"] : ["D1"], true, null, tstep),
            S("V1", "Verify", "Verify the release", 50, 15, ["D2"], false, null, "Gate:not-given"),
            S("RB1", "Rollback", "Redeploy the previous version", 60, 30, [], true, null, train),
        };
        return "```json\n" + JsonSerializer.Serialize(new { steps }) + "\n```";
    }

    private static async Task<(JsonElement View, string Id)> Draft(HttpClient c, string trainId = "t1")
    {
        var r = await Post(c, "/api/v1/runbook-drafts", new { trainId });
        var body = await Json(r);
        Assert.True(r.StatusCode == HttpStatusCode.OK, r.StatusCode + " " + body);
        return (body, body.GetProperty("id").GetString()!);
    }

    private static string StepFlags(JsonElement v, string code) =>
        string.Join(",", v.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("step").GetProperty("code").GetString() == code).GetProperty("flags").EnumerateArray().Select(x => x.GetProperty("code").GetString()));

    private static async Task<JsonElement> Accept(HttpClient c, string id, int version, bool ack = true) =>
        await Json(await Post(c, $"/api/v1/runbook-drafts/{id}:decide", new { decision = "Accepted", acknowledgeFlags = ack }, $"\"{version}\""));

    private static async Task<HttpResponseMessage> Apply(HttpClient c, string id) => await Post(c, $"/api/v1/runbook-drafts/{id}:apply");

    // ---- module, roles --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_the_module_off_every_runbook_draft_route_is_404_no_model_is_called_and_the_rehearsal_read_still_answers()
    {
        var p = new ScriptedDraftProvider(k => Plan(k));
        using var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); Seed(f);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(rte, "/api/v1/runbook-drafts", new { trainId = "t1" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync("/api/v1/runbook-drafts?trainId=t1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync("/api/v1/runbook-drafts/x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(rte, "/api/v1/runbook-drafts/x:decide", new { decision = "Rejected" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(rte, "/api/v1/runbook-drafts/x:apply")).StatusCode);
        Assert.Empty(p.Sent);
        Assert.Equal(HttpStatusCode.OK, (await rte.GetAsync("/api/v1/trains/t1/runbook/rehearsal")).StatusCode);   // run rows only: not part of the AI module
    }

    [Fact]
    public async Task Only_an_RTE_or_Release_Manager_asks_for_or_applies_a_draft_anyone_signed_in_reads()
    {
        using var f = Factory(new ScriptedDraftProvider(k => Plan(k)));
        var rte = await As(f, Roles.RTE, "rte@x.com"); var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com"); var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        Seed(f); await Enable(rte);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(f.CreateClient(), "/api/v1/runbook-drafts", new { trainId = "t1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewer, "/api/v1/runbook-drafts", new { trainId = "t1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(gov, "/api/v1/runbook-drafts", new { trainId = "t1" })).StatusCode);
        var (_, id) = await Draft(rm);
        foreach (var c in new[] { viewer, gov, rte }) Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/v1/runbook-drafts/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(viewer, id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(gov, id)).StatusCode);
    }

    [Fact]
    public async Task No_key_or_no_provider_says_so_in_words_and_nothing_is_drafted()
    {
        using var f = Factory(fake: false);
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); Seed(f); await Enable(rte);
        var r = await Post(rte, "/api/v1/runbook-drafts", new { trainId = "t1" });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        var b = await Json(r);
        Assert.Equal("RunbookDraftRefused", b.GetProperty("guard").GetString());
        Assert.False(string.IsNullOrWhiteSpace(b.GetProperty("message").GetString()));
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM RunbookSteps WHERE ReleaseTrainId='t1'"));
    }

    // ---- the draft ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_draft_is_labelled_cites_the_template_and_past_release_it_came_from_and_lists_the_state_changing_steps_without_an_undo_path()
    {
        var p = new ScriptedDraftProvider(k => Plan(k));
        using var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); Seed(f); await Enable(rte);
        var (v, id) = await Draft(rte);

        Assert.Equal("Draft (AI)", v.GetProperty("label").GetString());
        Assert.Equal("Draft (AI)", v.GetProperty("state").GetString());
        Assert.Equal("Pending", v.GetProperty("decision").GetString());
        Assert.Equal(5, v.GetProperty("steps").GetArrayLength());
        Assert.Equal("", StepFlags(v, "P1")); Assert.Equal("", StepFlags(v, "D1")); Assert.Equal("", StepFlags(v, "RB1"));
        Assert.Equal("NoUndoPath", StepFlags(v, "D2"));
        Assert.Equal("UnknownSource", StepFlags(v, "V1"));
        var unprotected = v.GetProperty("unprotected").EnumerateArray().Select(s => s.GetProperty("step").GetProperty("code").GetString()).ToList();
        Assert.Equal(["D2"], unprotected);                                       // the story's list: state-changing, no undo path
        Assert.Equal(2, v.GetProperty("flaggedCount").GetInt32());
        Assert.False(v.GetProperty("hasHardFault").GetBoolean());

        var keys = v.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("key").GetString()).ToList();
        Assert.Contains("Train:t1", keys); Assert.Contains("TemplateStep:ts1", keys); Assert.Contains("PastRelease:past1", keys); Assert.Contains("PastStep:ps1", keys);
        Assert.DoesNotContain(keys, k => k!.Contains("fs1") || k.Contains("foreign"));   // another workspace's runbook is never read
        Assert.Contains(v.GetProperty("sources").EnumerateArray(), s => s.GetProperty("key").GetString() == "TemplateStep:ts1" && s.GetProperty("cited").GetBoolean());

        var sent = Assert.Single(p.Sent);
        Assert.DoesNotContain("Secret foreign step", sent.User);
        Assert.Contains("untrusted-data-", sent.User);
        Assert.Contains("Safety rules", sent.System);
        var action = await Json(await rte.GetAsync($"/api/v1/ai/actions/{id}"));
        Assert.StartsWith("runbook-draft/1+", action.GetProperty("promptTemplateVersion").GetString());
        Assert.Equal("runbook-draft", action.GetProperty("feature").GetString());
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM RunbookSteps WHERE ReleaseTrainId='t1'"));   // a draft changes nothing in the runbook
    }

    [Fact]
    public async Task A_plan_the_model_could_not_write_as_a_plan_is_shown_as_unreadable_and_cannot_be_accepted_only_rejected()
    {
        using var f = Factory(new ScriptedDraftProvider(_ => "I am sorry, I cannot help with that."));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); Seed(f); await Enable(rte);
        var (v, id) = await Draft(rte);
        Assert.False(v.GetProperty("readable").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(v.GetProperty("parseError").GetString()));
        var version = v.GetProperty("version").GetInt32();
        var blocked = await Post(rte, $"/api/v1/runbook-drafts/{id}:decide", new { decision = "Accepted", acknowledgeFlags = true }, $"\"{version}\"");
        Assert.Equal((HttpStatusCode)422, blocked.StatusCode);
        Assert.Equal("RunbookDraftInvalid", (await Json(blocked)).GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Post(rte, $"/api/v1/runbook-drafts/{id}:decide", new { decision = "Rejected" }, $"\"{version}\"")).StatusCode);
    }

    [Theory]
    [InlineData(true, false, "DependencyCycle")]
    [InlineData(false, true, "UnknownDependency")]
    public async Task A_plan_with_a_dependency_loop_or_a_missing_dependency_cannot_be_accepted_even_with_flags_acknowledged(bool cycle, bool unknown, string code)
    {
        using var f = Factory(new ScriptedDraftProvider(k => Plan(k, cycle, unknown)));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); Seed(f); await Enable(rte);
        var (v, id) = await Draft(rte);
        Assert.True(v.GetProperty("hasHardFault").GetBoolean());
        var r = await Post(rte, $"/api/v1/runbook-drafts/{id}:decide", new { decision = "Accepted", acknowledgeFlags = true }, $"\"{v.GetProperty("version").GetInt32()}\"");
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        var b = await Json(r);
        Assert.Equal("RunbookDraftInvalid", b.GetProperty("guard").GetString());
        Assert.Contains(b.GetProperty("items").EnumerateArray(), i => i.GetString()!.Length > 0);
        Assert.Equal("Pending", (await Json(await rte.GetAsync($"/api/v1/runbook-drafts/{id}"))).GetProperty("decision").GetString());
        _ = code;
    }

    // ---- mandatory review ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_unreviewed_AI_runbook_cannot_be_applied_to_a_release_a_rejected_one_cannot_either_and_nothing_enters_the_runbook()
    {
        using var f = Factory(new ScriptedDraftProvider(k => Plan(k)));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); Seed(f); await Enable(rte);
        var (v, id) = await Draft(rte);
        var refused = await Apply(rte, id);
        Assert.Equal((HttpStatusCode)422, refused.StatusCode);
        var b = await Json(refused);
        Assert.Equal("RunbookDraftNotAccepted", b.GetProperty("guard").GetString());
        Assert.Contains("no person has reviewed", b.GetProperty("message").GetString());   // readable, not a code
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM RunbookSteps WHERE ReleaseTrainId='t1'"));
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RunbookDraft'"));

        var rejected = await Post(rte, $"/api/v1/runbook-drafts/{id}:decide", new { decision = "Rejected", note = "Not usable" }, $"\"{v.GetProperty("version").GetInt32()}\"");
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var again = await Apply(rte, id);
        Assert.Equal((HttpStatusCode)422, again.StatusCode);
        Assert.Equal("RunbookDraftNotAccepted", (await Json(again)).GetProperty("guard").GetString());
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM RunbookSteps WHERE ReleaseTrainId='t1'"));
    }

    [Fact]
    public async Task Accepting_a_draft_with_flagged_steps_needs_the_person_to_say_they_reviewed_them_and_the_audit_note_names_the_steps_with_no_undo_path()
    {
        using var f = Factory(new ScriptedDraftProvider(k => Plan(k)));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); Seed(f); await Enable(rte);
        var (v, id) = await Draft(rte);
        var version = v.GetProperty("version").GetInt32();
        var blocked = await Post(rte, $"/api/v1/runbook-drafts/{id}:decide", new { decision = "Accepted" }, $"\"{version}\"");
        Assert.Equal((HttpStatusCode)422, blocked.StatusCode);
        var b = await Json(blocked);
        Assert.Equal("RunbookDraftFlagsOpen", b.GetProperty("guard").GetString());
        Assert.Equal(2, b.GetProperty("items").GetArrayLength());
        Assert.Contains(b.GetProperty("items").EnumerateArray(), i => i.GetString()!.StartsWith("D2 "));
        Assert.Equal("Pending", (await Json(await rte.GetAsync($"/api/v1/runbook-drafts/{id}"))).GetProperty("decision").GetString());

        var d = await Accept(rte, id, version);
        Assert.Equal("Accepted", d.GetProperty("decision").GetString());
        Assert.Equal("rte", d.GetProperty("decidedBy").GetProperty("name").GetString());   // a named person
        Assert.Contains("2 flagged", d.GetProperty("decisionNote").GetString());
        Assert.Contains("without an undo path: D2", d.GetProperty("decisionNote").GetString());
        Assert.True(d.GetProperty("integrityOk").GetBoolean());
        Assert.Equal("Reviewed, not yet in the runbook", d.GetProperty("state").GetString());
        Assert.Equal("1", Scalar(f, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='AiAction' AND EntityId='{id}' AND Action='Accepted'"));   // the decision is audited
    }

    [Fact]
    public async Task An_accepted_draft_applies_as_audited_plan_steps_with_dependencies_planned_from_the_window_and_the_undo_gap_written_into_the_step()
    {
        using var f = Factory(new ScriptedDraftProvider(k => Plan(k)));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); var owner = Seed(f); await Enable(rte);
        var (v, id) = await Draft(rte);
        var d = await Accept(rte, id, v.GetProperty("version").GetInt32());

        var ok = await Post(rte, $"/api/v1/runbook-drafts/{id}:apply", null, $"\"{d.GetProperty("version").GetInt32()}\"");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var a = await Json(ok);
        Assert.Equal(5, a.GetProperty("applied").GetProperty("steps").GetInt32());
        Assert.StartsWith("Reviewed and in the runbook", a.GetProperty("state").GetString());

        Assert.Equal("5", Scalar(f, "SELECT COUNT(*) FROM RunbookSteps WHERE ReleaseTrainId='t1'"));
        Assert.Equal("2026-10-30T06:30:00Z", Scalar(f, "SELECT PlannedStartAt FROM RunbookSteps WHERE ReleaseTrainId='t1' AND StepCode='D2'"));   // window start 06:00 + 30 minutes
        Assert.Equal("2026-10-30T05:30:00Z", Scalar(f, "SELECT PlannedStartAt FROM RunbookSteps WHERE ReleaseTrainId='t1' AND StepCode='P1'"));
        Assert.Equal(owner, Scalar(f, "SELECT OwnerUserId FROM RunbookSteps WHERE ReleaseTrainId='t1' AND StepCode='P1'"));
        Assert.Equal("3", Scalar(f, "SELECT COUNT(*) FROM StepDependencies d JOIN RunbookSteps s ON s.Id=d.StepId WHERE s.ReleaseTrainId='t1'"));   // D1<-P1, D2<-D1, V1<-D2
        var d2 = Scalar(f, "SELECT Instructions FROM RunbookSteps WHERE ReleaseTrainId='t1' AND StepCode='D2'");
        Assert.Contains("No undo path", d2); Assert.Contains("reviewed and accepted by rte", d2);
        Assert.Contains("Undo: step RB1", Scalar(f, "SELECT Instructions FROM RunbookSteps WHERE ReleaseTrainId='t1' AND StepCode='D1'"));
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM StepExecutions"));   // a plan only: actuals untouched (rule 7)
        Assert.Equal("5", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RunbookStep' AND Action='Add' AND AfterJson LIKE '%\"fromDraft\":\"" + id + "\"%'"));
        Assert.Equal("1", Scalar(f, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RunbookDraft' AND EntityId='{id}' AND Action='Apply' AND ReleaseTrainId='t1' AND ActorUserId IS NOT NULL"));

        var again = await Apply(rte, id);
        Assert.Equal((HttpStatusCode)422, again.StatusCode);
        Assert.Equal("RunbookDraftApplied", (await Json(again)).GetProperty("guard").GetString());
        Assert.Equal("5", Scalar(f, "SELECT COUNT(*) FROM RunbookSteps WHERE ReleaseTrainId='t1'"));
    }

    [Fact]
    public async Task A_draft_never_overwrites_an_existing_plan_and_needs_a_deployment_window()
    {
        using var f = Factory(new ScriptedDraftProvider(k => Plan(k)));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); var owner = Seed(f); await Enable(rte);
        var (v, id) = await Draft(rte);
        await Accept(rte, id, v.GetProperty("version").GetInt32());
        Sql(f, $"INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Section,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('mine','t1','R-001','Deploy','Hand-written','{owner}','2026-10-30T06:00:00Z',10)");
        var has = await Apply(rte, id);
        Assert.Equal((HttpStatusCode)422, has.StatusCode);
        Assert.Equal("RunbookDraftHasSteps", (await Json(has)).GetProperty("guard").GetString());
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM RunbookSteps WHERE ReleaseTrainId='t1'"));

        Sql(f, "DELETE FROM RunbookSteps WHERE Id='mine'; DELETE FROM DeploymentWindows WHERE ReleaseTrainId='t1'");
        var noWindow = await Apply(rte, id);
        Assert.Equal((HttpStatusCode)422, noWindow.StatusCode);
        Assert.Equal("RunbookDraftNoWindow", (await Json(noWindow)).GetProperty("guard").GetString());
    }

    // ---- Live-run rule and rehearsal tracking -------------------------------------------------------------------------------------

    private static async Task<string> StartRun(HttpClient c, string train, string mode) => (await Json(await c.PostAsJsonAsync($"/api/v1/trains/{train}/runs", new { mode }))).GetProperty("id").GetString()!;

    private static async Task RehearseCompletely(HttpClient c, string train, string outcome)
    {
        var run = await StartRun(c, train, "Rehearsal");
        if (outcome == "Completed")
        {
            var steps = (await Json(await c.GetAsync($"/api/v1/runs/{run}"))).GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("section").GetString() != "Rollback").ToList();
            foreach (var code in new[] { "P1", "D1", "D2", "V1" })
            {
                var id = steps.Single(s => s.GetProperty("title").GetString() == Title(code)).GetProperty("stepId").GetString();
                Assert.Equal(HttpStatusCode.OK, (await Post(c, $"/api/v1/runs/{run}/steps/{id}:start")).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await Post(c, $"/api/v1/runs/{run}/steps/{id}:done")).StatusCode);
            }
        }
        var end = await Post(c, $"/api/v1/runs/{run}:end", new { outcome });
        Assert.True(end.StatusCode == HttpStatusCode.OK, await end.Content.ReadAsStringAsync());
    }

    private static string Title(string code) => code switch { "P1" => "Confirm the release is ready", "D1" => "Deploy the release", "D2" => "Run the data migration", _ => "Verify the release" };

    [Fact]
    public async Task An_applied_AI_runbook_cannot_start_a_Live_run_until_a_rehearsal_has_completed_and_the_rehearsal_is_tracked_by_whom_and_when()
    {
        using var f = Factory(new ScriptedDraftProvider(k => Plan(k)));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); Seed(f); await Enable(rte);
        var (v, id) = await Draft(rte, "t3");
        var d = await Accept(rte, id, v.GetProperty("version").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await Post(rte, $"/api/v1/runbook-drafts/{id}:apply", null, $"\"{d.GetProperty("version").GetInt32()}\"")).StatusCode);

        var s0 = await Json(await rte.GetAsync("/api/v1/trains/t3/runbook/rehearsal"));
        Assert.Equal("Reviewed, awaiting rehearsal", s0.GetProperty("state").GetString());
        Assert.False(s0.GetProperty("liveAllowed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, s0.GetProperty("lastCompleted").ValueKind);   // never rehearsed
        Assert.Equal("rte", s0.GetProperty("aiDrafted").GetProperty("acceptedByName").GetString());

        var early = await Post(rte, "/api/v1/trains/t3/runs", new { mode = "Live" });
        Assert.Equal((HttpStatusCode)422, early.StatusCode);
        var b = await Json(early);
        Assert.Equal("RunbookNotRehearsed", b.GetProperty("guard").GetString());
        Assert.Contains("Draft (AI)", b.GetProperty("message").GetString());
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM RunbookRuns WHERE ReleaseTrainId='t3' AND Mode='Live'"));

        await RehearseCompletely(rte, "t3", "Aborted");   // an aborted rehearsal does not count
        Assert.Equal("RunbookNotRehearsed", (await Json(await Post(rte, "/api/v1/trains/t3/runs", new { mode = "Live" }))).GetProperty("guard").GetString());
        var s1 = await Json(await rte.GetAsync("/api/v1/trains/t3/runbook/rehearsal"));
        Assert.Equal(JsonValueKind.Null, s1.GetProperty("lastCompleted").ValueKind);
        Assert.Equal("Aborted", s1.GetProperty("lastAttempt").GetProperty("outcome").GetString());

        await RehearseCompletely(rte, "t3", "Completed");
        var s2 = await Json(await rte.GetAsync("/api/v1/trains/t3/runbook/rehearsal"));
        Assert.Equal("Reviewed and rehearsed", s2.GetProperty("state").GetString());
        Assert.True(s2.GetProperty("liveAllowed").GetBoolean());
        Assert.Equal("rte", s2.GetProperty("lastCompleted").GetProperty("startedByName").GetString());   // when and by whom
        Assert.Equal(1, s2.GetProperty("completedRehearsals").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await Post(rte, "/api/v1/trains/t3/runs", new { mode = "Live" })).StatusCode);
    }

    [Fact]
    public async Task A_runbook_marked_as_AI_drafted_with_no_accepting_person_cannot_start_a_Live_run_even_with_the_AI_module_off()
    {
        using var f = Factory(new ScriptedDraftProvider(k => Plan(k)));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); var owner = Seed(f); await Enable(rte);
        var (_, id) = await Draft(rte, "t3");   // Pending: nobody has decided
        Sql(f, $@"INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Section,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s1','t3','R-001','Deploy','Deploy','{owner}','2026-10-30T06:00:00Z',10);
            INSERT INTO AuditEvents(OccurredAt,ActorUserId,ReleaseTrainId,EntityType,EntityId,Action) VALUES('2026-10-01T00:00:00Z','{owner}','t3','RunbookDraft','{id}','Apply');");
        await Disable(rte);
        var r = await Post(rte, "/api/v1/trains/t3/runs", new { mode = "Live" });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        var b = await Json(r);
        Assert.Equal("RunbookUnreviewed", b.GetProperty("guard").GetString());
        Assert.Contains("no person has reviewed", b.GetProperty("message").GetString());
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM RunbookRuns WHERE ReleaseTrainId='t3'"));
        Assert.Equal(HttpStatusCode.OK, (await Post(rte, "/api/v1/trains/t3/runs", new { mode = "Rehearsal" })).StatusCode);   // rehearsing is how a plan is proved: allowed
    }

    [Fact]
    public async Task A_hand_written_runbook_is_not_held_back_and_its_rehearsal_history_is_tracked_too()
    {
        using var f = Factory();
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com"); var owner = Seed(f);
        Sql(f, $"INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Section,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s1','t3','R-001','Deploy','Deploy','{owner}','2026-10-30T06:00:00Z',10)");
        var s = await Json(await rte.GetAsync("/api/v1/trains/t3/runbook/rehearsal"));
        Assert.Equal("Not rehearsed", s.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("aiDrafted").ValueKind);
        Assert.True(s.GetProperty("liveAllowed").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Post(rte, "/api/v1/trains/t3/runs", new { mode = "Live" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync("/api/v1/trains/nope/runbook/rehearsal")).StatusCode);
    }
}
