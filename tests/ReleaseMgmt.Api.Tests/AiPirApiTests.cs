using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-192 (D58) over HTTP. A review draft is written from a release's timeline, step actuals, rollbacks and alerts, cites those records, is checked sentence by sentence, is audited and decided by a person, and never
/// changes a status or the review itself; the recurring-cause clusters show only groups that enough reviews support, say how many, list the reviews and the shared words, and never reach across workspaces. The model is
/// a recorded fake (<see cref="ScriptedDraftProvider"/>): nothing here calls a live model.
/// </summary>
public class AiPirApiTests
{
    private const string Base = "/api/v1/ai/pir";

    private static ApiFactory Factory(ScriptedDraftProvider? provider = null, bool fake = true, string? minReviews = null)
    {
        var dir = Directory.CreateTempSubdirectory("reos-pir-").FullName;
        var settings = new Dictionary<string, string> { ["Ai:CredentialsDirectory"] = dir, ["Ai:Allowance:UserPerMinute"] = "0", ["Ai:Allowance:UserPerHour"] = "0" };
        if (fake) settings["Ai:Provider"] = "fake";
        if (minReviews is not null) settings["Pir:ClusterMinReviews"] = minReviews;
        return new ApiFactory(settings: settings) { ConfigureServices = s => { if (provider is not null) { s.RemoveAll<IAiProvider>(); s.AddSingleton<IAiProvider>(provider); } } };
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task Enable(HttpClient c)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/modules/ai:enable") { Content = JsonContent.Create(new { }) };
        req.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"0\""));
        (await c.SendAsync(req)).EnsureSuccessStatusCode();
    }

    private static async Task<HttpResponseMessage> Post(HttpClient c, string url, object body, string? ifMatch = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (ifMatch is not null) req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await c.SendAsync(req);
    }

    /// <summary>Release t1 with a review (Required, after a rollback), audit rows, a rolled-back rehearsal run (a Live run needs the release to be Executing) with one failed, one skipped and one overrunning step, and an alert.</summary>
    private static void SeedReview(ApiFactory f, string rte, string pirStatus = "Required")
    {
        Sql(f, $@"
            INSERT INTO PostImplementationReviews(Id,ReleaseTrainId,RequiredReason,Status) VALUES('p1','t1','RollbackPerformed','{pirStatus}');
            INSERT INTO PirActions(Id,PirId,Text,OwnerUserId,DueOn) VALUES('pa1','p1','Add a timeout alert to the gateway','{rte}','2026-11-20');
            INSERT INTO AuditEvents(OccurredAt,ActorUserId,ReleaseTrainId,EntityType,EntityId,Action,AfterJson,WorkspaceId,TenantId) VALUES
              ('2026-10-27T09:00:00Z','{rte}','t1','ReleaseTrain','t1','Advance','{{""status"":""Executing""}}','default','default'),
              ('2026-10-27T10:00:00Z','{rte}','t1','RunbookRun','r1','End','{{""outcome"":""RolledBack"",""mode"":""Rehearsal""}}','default','default');
            INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES
              ('s1','t1','DB-1','Migrate the payments schema','{rte}','2026-10-27T09:00:00Z',10),('s2','t1','APP-1','Roll out the gateway','{rte}','2026-10-27T09:10:00Z',10),('s3','t1','CACHE-1','Warm the cache','{rte}','2026-10-27T09:20:00Z',10);
            INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId,EndedAt,Outcome) VALUES('r1','t1','Rehearsal','2026-10-27T09:00:00Z','{rte}','2026-10-27T10:00:00Z','RolledBack');
            INSERT INTO StepExecutions(Id,RunId,StepId,Status,ActualStartAt,ActualEndAt,Note) VALUES
              ('e1','r1','s1','Done','2026-10-27T09:00:00Z','2026-10-27T09:40:00Z',NULL),
              ('e2','r1','s2','Failed','2026-10-27T09:40:00Z','2026-10-27T09:50:00Z','Gateway health check timed out'),
              ('e3','r1','s3','Skipped',NULL,NULL,'Cache not needed after the rollback');
            INSERT INTO SyncAlerts(Id,ReleaseTrainId,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al1','t1','Deployment','Stalled','fp-al1','Deployment hook stalled for the gateway','2026-10-27T09:45:00Z','2026-10-27T09:55:00Z');");
    }

    /// <summary>The recorded model: one correct cited sentence for each kind of record it was given, one sentence with no citation (a cause nobody recorded), one question citing the review.</summary>
    private static string Answer(IReadOnlyList<string> keys)
    {
        string K(string kind) => keys.First(k => k.StartsWith(kind + ":", StringComparison.Ordinal));
        var lines = new List<string> { "## Timeline" };
        lines.AddRange(keys.Where(k => k.StartsWith("Timeline:", StringComparison.Ordinal)).Select(k => $"- The release timeline records a change. [{k}]"));
        lines.Add("## Runs and rollbacks");
        lines.Add($"- The run was rolled back. [{K("Rollback")}]");
        lines.Add("## Failed and skipped steps");
        lines.Add($"- A step failed during the run. [{K("Step")}]");
        lines.Add($"- A step was skipped. [{K("StepSkip")}]");
        lines.Add("## Alerts");
        lines.Add($"- An alert was raised. [{K("Alert")}]");
        lines.Add("- The cause was a bad configuration change.");
        lines.Add("## Needs review");
        lines.Add($"- Was the gateway timeout the reason for the rollback? [{K("Pir")}] [REVIEW]");
        return string.Join("\n", lines);
    }

    private static async Task<(ApiFactory F, ScriptedDraftProvider P, HttpClient Rte, string RteId)> Ready(string pirStatus = "Required", bool seedPir = true)
    {
        var p = new ScriptedDraftProvider(Answer);
        var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var rteId = UserId(f, "rte@x.com");
        SeedTrain(f, rteId, UserId(f, "gov@x.com"));
        if (seedPir) SeedReview(f, rteId, pirStatus);
        await Enable(rte);
        return (f, p, rte, rteId);
    }

    [Fact]
    public async Task With_the_module_off_every_route_is_404_signed_out_is_401_and_no_model_is_called()
    {
        var p = new ScriptedDraftProvider(Answer);
        using var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        foreach (var (post, url) in new[] { (false, $"{Base}/clusters"), (true, $"{Base}/drafts"), (false, $"{Base}/drafts?trainId=t1"), (false, $"{Base}/drafts/x"), (true, $"{Base}/drafts/x:decide") })
        {
            Assert.Equal(HttpStatusCode.NotFound, (post ? await Post(rte, url, new { trainId = "t1", decision = "Rejected" }) : await rte.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (post ? await Post(f.CreateClient(), url, new { }) : await f.CreateClient().GetAsync(url)).StatusCode);
        }
        Assert.Empty(p.Sent);
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM AiActions"));
    }

    [Fact]
    public async Task A_draft_cites_the_timeline_actuals_rollback_and_alert_records_flags_what_it_cannot_support_and_is_audited()
    {
        var (f, p, rte, _) = await Ready();
        using var _f = f;
        var r = await Post(rte, $"{Base}/drafts", new { trainId = "t1" });
        var d = await Json(r);
        Assert.True(r.StatusCode == HttpStatusCode.OK, r.StatusCode + " " + d);
        Assert.Equal("pir", d.GetProperty("kind").GetString());
        Assert.Equal("Pending", d.GetProperty("decision").GetString());
        Assert.Contains("pir-draft/1", d.GetProperty("promptVersion").GetString());

        // The model was given the PIR-specific records, each by key, and nothing it was not given can be cited.
        var given = p.Sent.Single().User;
        foreach (var kind in new[] { "Timeline", "Rollback", "Step", "StepSkip", "StepActual", "Alert", "Pir", "PirAction", "Train", "Run" })
            Assert.Contains($"source=\"{kind}:", given);
        var sources = d.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("key").GetString()!).ToList();
        Assert.Contains(sources, k => k.StartsWith("Timeline:", StringComparison.Ordinal));
        Assert.Contains("took 40 minutes against 10 planned", d.GetProperty("sources").EnumerateArray().First(s => s.GetProperty("key").GetString()!.StartsWith("StepActual:", StringComparison.Ordinal)).GetProperty("text").GetString());

        // Sentence by sentence: cited ones are clean; the invented cause has no citation and is flagged; the model's own question is marked for review.
        var sentences = d.GetProperty("sentences").EnumerateArray().Where(s => !s.GetProperty("heading").GetBoolean()).ToList();
        var cause = sentences.Single(s => s.GetProperty("text").GetString()!.StartsWith("The cause was", StringComparison.Ordinal));
        Assert.Contains(cause.GetProperty("flags").EnumerateArray(), x => x.GetProperty("code").GetString() == "Uncited");
        Assert.All(sentences.Where(s => s.GetProperty("text").GetString()!.StartsWith("The release timeline", StringComparison.Ordinal)), s => Assert.Equal(0, s.GetProperty("flags").GetArrayLength()));
        Assert.Contains(sentences.Last().GetProperty("flags").EnumerateArray(), x => x.GetProperty("code").GetString() == "ModelUnsure");

        // One audit row for the call, with hashes and labelled inputs, never the facts; the review itself is untouched.
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM AiActions WHERE Feature='pir-draft' AND Decision='Pending' AND Outcome='Completed'"));
        Assert.Equal("Required", Scalar(f, "SELECT Status FROM PostImplementationReviews WHERE Id='p1'"));
        Assert.Equal("", Scalar(f, "SELECT COALESCE(Summary,'') FROM PostImplementationReviews WHERE Id='p1'"));
        Assert.Equal("Planning", Scalar(f, "SELECT CurrentStatus FROM ReleaseTrains WHERE Id='t1'"));

        // Listed under /ai/pir, not under the release drafts; and the release drafts routes cannot read it.
        Assert.Equal(1, (await Json(await rte.GetAsync($"{Base}/drafts?trainId=t1"))).GetArrayLength());
        Assert.Equal(0, (await Json(await rte.GetAsync("/api/v1/drafts?trainId=t1"))).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync($"/api/v1/drafts/{d.GetProperty("id").GetString()}")).StatusCode);
    }

    [Fact]
    public async Task Flagged_sentences_must_be_acknowledged_the_decision_is_recorded_once_and_a_status_never_moves()
    {
        var (f, _, rte, _) = await Ready();
        using var _f = f;
        var d = await Json(await Post(rte, $"{Base}/drafts", new { trainId = "t1" }));
        var id = d.GetProperty("id").GetString()!; var v = d.GetProperty("version").GetInt32();

        var blocked = await Post(rte, $"{Base}/drafts/{id}:decide", new { decision = "Accepted" }, $"\"{v}\"");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        Assert.Equal("DraftFlagsOpen", (await Json(blocked)).GetProperty("guard").GetString());

        var ok = await Post(rte, $"{Base}/drafts/{id}:decide", new { decision = "Accepted", acknowledgeFlags = true, note = "Checked against the run." }, $"\"{v}\"");
        var body = await Json(ok);
        Assert.True(ok.StatusCode == HttpStatusCode.OK, body.ToString());
        Assert.Equal("Accepted", body.GetProperty("decision").GetString());
        Assert.NotNull(body.GetProperty("cleanText").GetString());
        Assert.DoesNotContain("[Timeline:", body.GetProperty("cleanText").GetString());
        Assert.Equal("Accepted", Scalar(f, "SELECT Decision FROM AiActions WHERE Feature='pir-draft'"));
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='AiAction' AND EntityId IN (SELECT Id FROM AiActions WHERE Feature='pir-draft') AND Action='Accepted' AND ReleaseTrainId='t1'"));
        // Deciding on a draft writes nothing to the review: a person saves the text through the existing summary edit.
        Assert.Equal("Required", Scalar(f, "SELECT Status FROM PostImplementationReviews WHERE Id='p1'"));
        Assert.Equal("", Scalar(f, "SELECT COALESCE(Summary,'') FROM PostImplementationReviews WHERE Id='p1'"));
        // Once only.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(rte, $"{Base}/drafts/{id}:decide", new { decision = "Rejected" }, $"\"{body.GetProperty("version").GetInt32()}\"")).StatusCode);
    }

    [Fact]
    public async Task Only_the_audit_read_roles_draft_or_read_a_review_draft_and_a_missing_or_closed_review_is_refused_in_words()
    {
        var (f, p, rte, _) = await Ready();
        using var _f = f;
        var viewer = await As(f, Roles.Viewer, "viewer@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewer, $"{Base}/drafts", new { trainId = "t1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"{Base}/drafts?trainId=t1")).StatusCode);
        Assert.Empty(p.Sent);
        var d = await Json(await Post(gov, $"{Base}/drafts", new { trainId = "t1" }));
        Assert.Equal("pir", d.GetProperty("kind").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"{Base}/drafts/{d.GetProperty("id").GetString()}")).StatusCode);

        Sql(f, "UPDATE PostImplementationReviews SET Status='Closed'");
        var closed = await Post(rte, $"{Base}/drafts", new { trainId = "t1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, closed.StatusCode);
        Assert.Equal("PirDraftClosed", (await Json(closed)).GetProperty("guard").GetString());
        Sql(f, "DELETE FROM PirActions; DELETE FROM PostImplementationReviews");
        var none = await Post(rte, $"{Base}/drafts", new { trainId = "t1" });
        Assert.Equal("PirDraftNoPir", (await Json(none)).GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await Post(rte, $"{Base}/drafts", new { trainId = "nope" })).StatusCode);
        Assert.Single(p.Sent);   // only the Governance Officer's call reached the model
    }

    [Fact]
    public async Task With_no_provider_key_the_draft_is_refused_in_words_and_nothing_is_sent()
    {
        using var f = Factory(fake: false);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var rteId = UserId(f, "rte@x.com");
        SeedTrain(f, rteId, rteId);
        SeedReview(f, rteId);
        await Enable(rte);
        var r = await Post(rte, $"{Base}/drafts", new { trainId = "t1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        var b = await Json(r);
        Assert.Equal("DraftRefused", b.GetProperty("guard").GetString());
        Assert.False(string.IsNullOrWhiteSpace(b.GetProperty("message").GetString()));
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM AiActions WHERE Outcome='Completed'"));
    }

    // ---- clusters ----------------------------------------------------------------------------------------------------

    private static string Pir(string id, string status, string summary, string title = "") => $@"
        INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t-{id}','{(title.Length > 0 ? title : "Release " + id)}','2026-10-30','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z');
        INSERT INTO PostImplementationReviews(Id,ReleaseTrainId,RequiredReason,Status,Summary) VALUES('{id}','t-{id}','RollbackPerformed','{status}','{summary}');";

    [Fact]
    public async Task Clusters_show_only_groups_that_enough_reviews_support_with_the_reviews_and_the_words_and_hide_the_rest()
    {
        using var f = Factory();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "viewer@x.com");
        Sql(f, Pir("pa", "Held", "The database timeout stopped the payment migration.") + Pir("pb", "Closed", "Database timeouts again during the gateway rollout.") +
               Pir("pc", "Held", "A database timeout slowed the cutover. Certificate expired on the proxy.") +
               Pir("pd", "Closed", "Certificate expired before the window.") + Pir("pe", "Required", "Database timeout, review not yet held.") + Pir("pf", "Held", "Operator typo in the runbook."));
        await Enable(rte);

        var r = await Json(await rte.GetAsync($"{Base}/clusters"));
        Assert.Equal(5, r.GetProperty("reviews").GetInt32());   // pe is only Required: not reviewed yet
        Assert.Equal(3, r.GetProperty("minReviews").GetInt32());
        Assert.True(r.GetProperty("enough").GetBoolean());
        Assert.Contains("Advisory only", r.GetProperty("label").GetString());
        var clusters = r.GetProperty("clusters").EnumerateArray().ToList();
        var c = Assert.Single(clusters);
        Assert.Equal(3, c.GetProperty("reviews").GetInt32());
        var terms = c.GetProperty("sharedTerms").EnumerateArray().Select(t => t.GetString()).ToList();
        Assert.Contains("database", terms); Assert.Contains("timeout", terms);
        Assert.Contains("3 of 5 reviews", c.GetProperty("statement").GetString());
        var members = c.GetProperty("members").EnumerateArray().ToList();
        Assert.Equal(new[] { "pa", "pb", "pc" }, members.Select(m => m.GetProperty("pirId").GetString()).Order().ToArray());
        Assert.All(members, m => { Assert.True(m.GetProperty("evidence").GetArrayLength() > 0); Assert.StartsWith("/trains/", m.GetProperty("link").GetString()); });
        Assert.Contains(members.SelectMany(m => m.GetProperty("evidence").EnumerateArray()), e => e.GetProperty("field").GetString() == "Review summary" && e.GetProperty("excerpt").GetString()!.Contains("database", StringComparison.OrdinalIgnoreCase));
        // Two reviews share "certificate" (below the minimum): it is not shown anywhere in the answer.
        Assert.DoesNotContain("certificate", r.ToString(), StringComparison.OrdinalIgnoreCase);
        // Any signed-in role reads the same answer.
        Assert.Equal(r.GetProperty("clusters").ToString(), (await Json(await viewer.GetAsync($"{Base}/clusters"))).GetProperty("clusters").ToString());
        // Nothing was written and no model was called.
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM AiActions"));
    }

    [Fact]
    public async Task Below_the_minimum_number_of_reviews_nothing_is_shown_and_it_says_how_many_there_are()
    {
        using var f = Factory();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Sql(f, Pir("pa", "Held", "The database timeout stopped the migration.") + Pir("pb", "Closed", "Database timeout on the gateway."));
        await Enable(rte);
        var r = await Json(await rte.GetAsync($"{Base}/clusters"));
        Assert.False(r.GetProperty("enough").GetBoolean());
        Assert.Equal(0, r.GetProperty("clusters").GetArrayLength());
        Assert.Contains("Only 2 reviews", r.GetProperty("message").GetString());
        Assert.Contains("from 3", r.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_minimum_is_a_setting_a_raised_minimum_hides_a_group_and_a_bad_value_is_an_error()
    {
        using var f = Factory(minReviews: "4");
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Sql(f, Pir("pa", "Held", "Database timeout one.") + Pir("pb", "Held", "Database timeout two.") + Pir("pc", "Held", "Database timeout three.") + Pir("pd", "Held", "Something else entirely."));
        await Enable(rte);
        var r = await Json(await rte.GetAsync($"{Base}/clusters"));
        Assert.Equal(4, r.GetProperty("minReviews").GetInt32());
        Assert.Equal(0, r.GetProperty("clusters").GetArrayLength());
        Assert.Contains("No cause is shared by 4 or more", r.GetProperty("message").GetString());

        using var bad = Factory(minReviews: "1");
        var rte2 = await As(bad, Roles.RTE, "rte@x.com");
        await Enable(rte2);
        Assert.Equal(HttpStatusCode.InternalServerError, (await rte2.GetAsync($"{Base}/clusters")).StatusCode);   // a value outside 2 to 50 is never silently replaced
    }

    [Fact]
    public async Task A_person_only_sees_clusters_of_reviews_in_their_own_workspace()
    {
        using var f = Factory();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Sql(f, Pir("pa", "Held", "Queue backlog caused the delay.") + Pir("pb", "Held", "Queue backlog again.") + Pir("pc", "Held", "A queue backlog built up."));
        await Enable(rte);
        var inB = await WorkspaceIsolationTests.InB(f, Roles.RTE, "rte-b@x.com");
        const string wb = WorkspaceIsolationTests.B;
        Sql(f, $"INSERT INTO WorkspaceModules(WorkspaceId,ModuleKey,Enabled,EnabledByUserId,EnabledAt,Version) VALUES('{wb}','ai',1,'{UserId(f, "rte-b@x.com")}','2026-10-01T00:00:00Z',1)");
        Sql(f, $"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,WorkspaceId,CreatedAt,UpdatedAt) VALUES('tb1','B one','2026-10-30','{wb}','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z'),('tb2','B two','2026-10-30','{wb}','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z'),('tb3','B three','2026-10-30','{wb}','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z')");
        Sql(f, "INSERT INTO PostImplementationReviews(Id,ReleaseTrainId,RequiredReason,Status,Summary) VALUES('pb1','tb1','Manual','Held','Vendor outage during the cutover.'),('pb2','tb2','Manual','Held','Vendor outage again.'),('pb3','tb3','Manual','Closed','The vendor outage repeated.')");

        var a = await Json(await rte.GetAsync($"{Base}/clusters"));
        Assert.Equal(3, a.GetProperty("reviews").GetInt32());
        Assert.Contains("queue", a.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vendor", a.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("B one", a.ToString());

        var b = await Json(await inB.GetAsync($"{Base}/clusters"));
        Assert.Equal(3, b.GetProperty("reviews").GetInt32());
        Assert.Contains("vendor", b.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("queue", b.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Release pa", b.ToString());
    }
}
