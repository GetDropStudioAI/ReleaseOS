using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>A provider that answers from a function of the source keys it was shown, and keeps what it was sent. No network, no key.</summary>
public sealed class ScriptedDraftProvider(Func<IReadOnlyList<string>, string> answer) : IAiProvider
{
    public List<AiProviderRequest> Sent { get; } = [];
    public string Name => "fake";
    public bool RequiresKey => false;
    public Task<AiProviderResponse> CompleteAsync(AiProviderRequest request, CancellationToken ct)
    {
        Sent.Add(request);
        var keys = Regex.Matches(request.User, "source=\"(?<k>[A-Za-z]+:[^\"]+)\"").Select(m => m.Groups["k"].Value).ToList();
        var text = answer(keys);
        return Task.FromResult(new AiProviderResponse(text, (request.System.Length + request.User.Length) / 4, text.Length / 4, ServedModel: request.Model));
    }
    public Task<IReadOnlyList<AiProviderResponse?>> CompleteBatchAsync(IReadOnlyList<AiProviderRequest> requests, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>
/// REOS-188 (D58, D12) over HTTP, against a release with known facts: every sentence of a draft cites a record it was given or is flagged, flags are shown and must be acknowledged, a person's decision (the draft and the
/// human edit both kept) goes through the AI audit trail, the allowance ledger is charged, the module off means 404, and nothing the AI produced changes a status.
/// </summary>
public class ReleaseDraftApiTests
{
    private static ApiFactory Factory(ScriptedDraftProvider? provider = null, bool fake = true)
    {
        var dir = Directory.CreateTempSubdirectory("reos-drafts-").FullName;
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

    private static async Task<HttpResponseMessage> Post(HttpClient c, string url, object body, string? ifMatch = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (ifMatch is not null) req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await c.SendAsync(req);
    }

    /// <summary>Release t1 (Planning): g1 certified (its task done), g2 in progress, one open blocker whose title carries an e-mail address, a Jira link, a known issue and a message template.</summary>
    private static (string Rte, string Gov) Seed(ApiFactory f, HttpClient rteClient)
    {
        var rte = UserId(f, "rte@x.com"); var gov = UserId(f, "gov@x.com");
        SeedTrain(f, rte, gov);
        Sql(f, $@"UPDATE ChecklistTasks SET IsCompleted=1, CompletedAt='2026-10-19T10:00:00Z', CompletedByUserId='{rte}' WHERE Id='k1';
            UPDATE StageGates SET Status='InProgress' WHERE Id='g1';
            UPDATE StageGates SET Status='Certified', CertifiedByUserId='{gov}', CertifiedAt='2026-10-20T10:00:00Z' WHERE Id='g1';
            INSERT INTO Blockers(Id,ReleaseTrainId,Title,Severity,RaisedAt) VALUES('b1','t1','Payment timeout, ask ops@corp.example.com','High','2026-10-25T09:00:00Z');
            INSERT INTO KnownIssues(Id,ReleaseTrainId,Title,Severity,Status,RaisedAt) VALUES('k9','t1','Slow export','Low','Open','2026-10-26T09:00:00Z');
            INSERT INTO ExternalLinks(Id,ReleaseTrainId,EntityType,EntityId,SourceSystem,ExternalKey,SyncState) VALUES('l1','t1','Gate','g1','Jira','PAY-123','InSync');
            INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('c1','t1','Status','Executives','R26.10 status','Hello. The release is on track.');");
        return (rte, gov);
    }

    /// <summary>The scripted model: two correct cited sentences, one uncited, one citing a record it was not given, one with an invented figure, one it marks for review.</summary>
    private static string Answer(IReadOnlyList<string> keys) =>
        "## Summary\n" +
        "- The release R26.10 is in planning, with 1 of 2 gates certified or waived. [Train:t1]\n" +
        "- The Code Freeze gate is certified. [Gate:g1]\n" +
        "- All customers are already on the new version.\n" +
        "- The payment fix is verified. [Gate:not-given]\n" +
        "- 7 blockers are open. [Blocker:b1]\n" +
        "- The slow export may be worked around. [KnownIssue:k9] [REVIEW]";

    private static async Task<(JsonElement View, string Id)> Draft(HttpClient c, string kind = "release-notes", string? templateId = null)
    {
        var r = await Post(c, "/api/v1/drafts", new { trainId = "t1", kind, templateId });
        var body = await Json(r);
        Assert.True(r.StatusCode == HttpStatusCode.OK, r.StatusCode + " " + body);
        return (body, body.GetProperty("id").GetString()!);
    }

    [Fact]
    public async Task With_the_module_off_every_drafts_route_is_404_and_no_model_is_called()
    {
        var p = new ScriptedDraftProvider(Answer);
        using var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Assert.Equal(HttpStatusCode.NotFound, (await Post(rte, "/api/v1/drafts", new { trainId = "t1", kind = "release-notes" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync("/api/v1/drafts?trainId=t1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync("/api/v1/drafts/x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(rte, "/api/v1/drafts/x:decide", new { decision = "Rejected" })).StatusCode);
        Assert.Empty(p.Sent);
    }

    [Fact]
    public async Task Only_an_RTE_or_Release_Manager_asks_for_a_draft_anyone_signed_in_reads()
    {
        using var f = Factory(new ScriptedDraftProvider(Answer));
        var rte = await As(f, Roles.RTE, "rte@x.com"); var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com"); var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        Seed(f, rte); await Enable(rte);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(f.CreateClient(), "/api/v1/drafts", new { trainId = "t1", kind = "release-notes" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewer, "/api/v1/drafts", new { trainId = "t1", kind = "release-notes" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(gov, "/api/v1/drafts", new { trainId = "t1", kind = "release-notes" })).StatusCode);
        var (_, id) = await Draft(rm);
        foreach (var c in new[] { viewer, gov, rte }) Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/v1/drafts/{id}")).StatusCode);
    }

    [Fact]
    public async Task Every_sentence_of_a_draft_cites_a_record_it_was_given_or_is_flagged_and_the_flags_say_why()
    {
        var p = new ScriptedDraftProvider(Answer);
        using var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        var (v, _) = await Draft(rte);
        var sentences = v.GetProperty("sentences").EnumerateArray().ToList();
        Assert.Equal(7, sentences.Count);
        foreach (var s in sentences.Where(s => !s.GetProperty("heading").GetBoolean()))
        {
            var cited = s.GetProperty("citations").EnumerateArray().Any(c => c.GetProperty("known").GetBoolean());
            var flagged = s.GetProperty("flags").GetArrayLength() > 0;
            Assert.True(cited || flagged, "uncited and unflagged: " + s.GetProperty("text"));
        }
        string Codes(int i) => string.Join(",", sentences[i].GetProperty("flags").EnumerateArray().Select(x => x.GetProperty("code").GetString()));
        Assert.Equal("", Codes(1)); Assert.Equal("", Codes(2));                 // the two correct, cited sentences are clean
        Assert.Equal("Uncited", Codes(3));
        Assert.Equal("UnknownSource", Codes(4));
        Assert.Equal("FigureNotInSource", Codes(5));                           // 7 is not in the blocker record
        Assert.Equal("ModelUnsure", Codes(6));
        Assert.Equal(4, v.GetProperty("flaggedCount").GetInt32());
        Assert.Equal(1, v.GetProperty("uncitedCount").GetInt32());
        Assert.False(v.GetProperty("manifestConnected").GetBoolean());
        Assert.Contains(v.GetProperty("sources").EnumerateArray(), s => s.GetProperty("key").GetString() == "Gate:g1" && s.GetProperty("cited").GetBoolean());
        Assert.Equal("Pending", v.GetProperty("decision").GetString());
    }

    [Fact]
    public async Task What_leaves_the_platform_is_the_records_as_fenced_data_with_the_email_redacted_no_ticket_text_and_the_trail_keeps_labels_and_hashes_never_the_text()
    {
        var p = new ScriptedDraftProvider(Answer);
        using var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        var (v, id) = await Draft(rte);
        var sent = Assert.Single(p.Sent);
        Assert.DoesNotContain("ops@corp.example.com", sent.User);   // D12 and the redactor: an e-mail address never leaves
        Assert.Contains("[redacted]", sent.User);
        Assert.Contains("PAY-123", sent.User);                      // the ticket key only
        Assert.Contains("untrusted-data-", sent.User);              // what people wrote is fenced as data
        Assert.Contains("Safety rules", sent.System);
        var action = await Json(await rte.GetAsync($"/api/v1/ai/actions/{id}"));
        var inputs = action.GetProperty("inputs").EnumerateArray().ToList();
        Assert.Contains(inputs, i => i.GetProperty("label").GetString() == "Gate:g1");
        Assert.All(inputs, i => { Assert.Equal(64, i.GetProperty("sha256").GetString()!.Length); Assert.False(i.TryGetProperty("text", out _)); });
        Assert.StartsWith("release-notes/1+", action.GetProperty("promptTemplateVersion").GetString());
        Assert.Equal("Train", action.GetProperty("subjectType").GetString());
        Assert.Equal("t1", action.GetProperty("subjectId").GetString());
    }

    [Fact]
    public async Task A_draft_with_flagged_sentences_cannot_be_accepted_until_the_person_says_they_reviewed_them_and_the_audit_note_says_what_was_flagged()
    {
        using var f = Factory(new ScriptedDraftProvider(Answer));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        var (v, id) = await Draft(rte);
        var version = v.GetProperty("version").GetInt32();
        var blocked = await Post(rte, $"/api/v1/drafts/{id}:decide", new { decision = "Accepted" }, $"\"{version}\"");
        Assert.Equal((HttpStatusCode)422, blocked.StatusCode);
        var b = await Json(blocked);
        Assert.Equal("DraftFlagsOpen", b.GetProperty("guard").GetString());
        Assert.Equal(4, b.GetProperty("items").GetArrayLength());
        Assert.Equal("Pending", (await Json(await rte.GetAsync($"/api/v1/drafts/{id}"))).GetProperty("decision").GetString());   // nothing was recorded

        var ok = await Post(rte, $"/api/v1/drafts/{id}:decide", new { decision = "Accepted", acknowledgeFlags = true, note = "Checked with ops." }, $"\"{version}\"");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var d = await Json(ok);
        Assert.Equal("Accepted", d.GetProperty("decision").GetString());
        Assert.Contains("4 flagged", d.GetProperty("decisionNote").GetString());
        Assert.Contains("Checked with ops.", d.GetProperty("decisionNote").GetString());
        Assert.DoesNotContain("[Gate:", d.GetProperty("cleanText").GetString());   // approved text for a message has no citation tags
        Assert.True(d.GetProperty("integrityOk").GetBoolean());
        Assert.Equal((HttpStatusCode)422, (await Post(rte, $"/api/v1/drafts/{id}:decide", new { decision = "Rejected" }, $"\"{d.GetProperty("version").GetInt32()}\"")).StatusCode);   // final
    }

    [Fact]
    public async Task An_edit_keeps_the_draft_and_the_human_edit_apart_in_the_audit_trail_and_a_clean_edit_needs_no_acknowledgement()
    {
        using var f = Factory(new ScriptedDraftProvider(Answer));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        var (v, id) = await Draft(rte);
        var edit = "## Summary\n- The release R26.10 is in planning. [Train:t1]\n- The Code Freeze gate is certified. [Gate:g1]";
        var r = await Post(rte, $"/api/v1/drafts/{id}:decide", new { decision = "Edited", finalText = edit }, $"\"{v.GetProperty("version").GetInt32()}\"");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var d = await Json(r);
        Assert.Equal(edit, d.GetProperty("finalText").GetString());
        Assert.Contains("The payment fix is verified", d.GetProperty("draftText").GetString());   // the draft is still there
        Assert.Equal(0, d.GetProperty("finalFlaggedCount").GetInt32());
        Assert.Contains("0 flagged", d.GetProperty("decisionNote").GetString());
        // the Audit history: one row for the draft (with the model's text), one for the decision (before: the draft, after: the edit)
        var rows = await Json(await rte.GetAsync($"/api/v1/audit?entityType=AiAction&entityId={id}"));
        var text = rows.GetRawText();
        Assert.Contains("Generated", text); Assert.Contains("Edited", text);
        Assert.Contains("The payment fix is verified", text);
        Assert.Contains("The Code Freeze gate is certified. [Gate:g1]", text);
    }

    [Fact]
    public async Task Accepting_or_editing_a_draft_changes_no_status_and_rejecting_is_always_allowed()
    {
        using var f = Factory(new ScriptedDraftProvider(Answer));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        string Statuses() => Scalar(f, "SELECT (SELECT CurrentStatus FROM ReleaseTrains WHERE Id='t1') || ',' || (SELECT group_concat(Status) FROM StageGates) || ',' || (SELECT Version FROM ReleaseTrains WHERE Id='t1')");
        var before = Statuses();
        var (v, id) = await Draft(rte);
        Assert.Equal(before, Statuses());
        Assert.Equal(HttpStatusCode.OK, (await Post(rte, $"/api/v1/drafts/{id}:decide", new { decision = "Rejected", note = "Not useful" }, $"\"{v.GetProperty("version").GetInt32()}\"")).StatusCode);
        var (v2, id2) = await Draft(rte);
        Assert.Equal(HttpStatusCode.OK, (await Post(rte, $"/api/v1/drafts/{id2}:decide", new { decision = "Accepted", acknowledgeFlags = true }, $"\"{v2.GetProperty("version").GetInt32()}\"")).StatusCode);
        Assert.Equal(before, Statuses());
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM CommDispatches"));   // nothing was dispatched
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM CommTemplates WHERE MarkdownBody LIKE '%payment fix%'"));   // and no message was written
    }

    [Fact]
    public async Task A_draft_of_release_data_that_has_since_moved_is_stale_and_cannot_be_accepted_but_can_be_rejected()
    {
        using var f = Factory(new ScriptedDraftProvider(Answer));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        var (v, id) = await Draft(rte);
        Assert.False(v.GetProperty("stale").GetBoolean());
        Sql(f, "UPDATE Blockers SET ResolvedAt='2026-10-27T00:00:00Z' WHERE Id='b1'");
        var now = await Json(await rte.GetAsync($"/api/v1/drafts/{id}"));
        Assert.True(now.GetProperty("stale").GetBoolean());
        var r = await Post(rte, $"/api/v1/drafts/{id}:decide", new { decision = "Accepted", acknowledgeFlags = true }, $"\"{now.GetProperty("version").GetInt32()}\"");
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        Assert.Equal("DraftStale", (await Json(r)).GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Post(rte, $"/api/v1/drafts/{id}:decide", new { decision = "Rejected" }, $"\"{now.GetProperty("version").GetInt32()}\"")).StatusCode);
    }

    [Fact]
    public async Task The_call_is_charged_to_the_allowance_ledger_and_recorded_in_the_trail_as_a_release_notes_draft()
    {
        using var f = Factory(new ScriptedDraftProvider(Answer));
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        var (_, id) = await Draft(rte);
        var ledger = (await Json(await rte.GetAsync("/api/v1/ai/usage/ledger"))).EnumerateArray().ToList();
        var entry = Assert.Single(ledger, e => e.GetProperty("feature").GetString() == AiFeatures.ReleaseNotes);
        Assert.Equal("Settled", entry.GetProperty("state").GetString());
        Assert.Equal(id, entry.GetProperty("aiActionId").GetString());
        Assert.True(entry.GetProperty("costMicroUsd").GetInt64() > 0);
        var list = (await Json(await rte.GetAsync("/api/v1/drafts?trainId=t1"))).EnumerateArray().ToList();
        Assert.Contains(list, s => s.GetProperty("id").GetString() == id && s.GetProperty("decision").GetString() == "Pending");
    }

    [Fact]
    public async Task With_no_provider_key_the_draft_is_refused_in_words_and_the_refusal_is_in_the_trail()
    {
        using var f = Factory(fake: false);   // the default provider, which has no key here
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        var r = await Post(rte, "/api/v1/drafts", new { trainId = "t1", kind = "release-notes" });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        var b = await Json(r);
        Assert.Equal("DraftRefused", b.GetProperty("guard").GetString());
        Assert.Contains("key", b.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        var trail = (await Json(await rte.GetAsync("/api/v1/ai/actions?feature=release-notes-draft"))).EnumerateArray().ToList();
        Assert.Contains(trail, a => a.GetProperty("outcome").GetString() == "NoKey");
    }

    [Fact]
    public async Task A_stakeholder_draft_starts_from_one_of_the_releases_message_templates_and_never_writes_to_it()
    {
        var p = new ScriptedDraftProvider(Answer);
        using var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com"); await As(f, Roles.GovernanceOfficer, "gov@x.com");
        Seed(f, rte); await Enable(rte);
        Sql(f, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt) VALUES('t2','Other','2026-10-30','Low','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z'); INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('c2','t2','Status','Others','x','y');");
        Assert.Equal((HttpStatusCode)422, (await Post(rte, "/api/v1/drafts", new { trainId = "t1", kind = "comms" })).StatusCode);                          // needs a template
        Assert.Equal((HttpStatusCode)422, (await Post(rte, "/api/v1/drafts", new { trainId = "t1", kind = "release-notes", templateId = "c1" })).StatusCode); // release notes take none
        Assert.Equal(HttpStatusCode.NotFound, (await Post(rte, "/api/v1/drafts", new { trainId = "t1", kind = "comms", templateId = "c2" })).StatusCode);      // another release's template
        Assert.Equal((HttpStatusCode)422, (await Post(rte, "/api/v1/drafts", new { trainId = "t1", kind = "poem" })).StatusCode);
        var before = Scalar(f, "SELECT MarkdownBody || Version FROM CommTemplates WHERE Id='c1'");
        var (v, id) = await Draft(rte, "comms", "c1");
        Assert.Equal("comms", v.GetProperty("kind").GetString());
        Assert.Equal("c1", v.GetProperty("templateId").GetString());
        Assert.Contains("Template:c1", v.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("key").GetString()));
        Assert.Contains("stakeholder-message/1", v.GetProperty("promptVersion").GetString());
        Assert.Equal(before, Scalar(f, "SELECT MarkdownBody || Version FROM CommTemplates WHERE Id='c1'"));
        Assert.Contains("comms-draft", (await Json(await rte.GetAsync($"/api/v1/ai/actions/{id}"))).GetProperty("feature").GetString());
    }

    [Fact]
    public async Task A_release_that_does_not_exist_is_404_and_calls_no_model()
    {
        var p = new ScriptedDraftProvider(Answer);
        using var f = Factory(p);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        await Enable(rte);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(rte, "/api/v1/drafts", new { trainId = "nope", kind = "release-notes" })).StatusCode);
        Assert.Empty(p.Sent);
    }
}
