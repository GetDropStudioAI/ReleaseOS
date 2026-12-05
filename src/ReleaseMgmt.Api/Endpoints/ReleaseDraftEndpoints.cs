using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Drafts;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Drafts;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-188 (D58): drafted release notes and stakeholder messages, for an RTE or Release Manager to review. Every route is behind <c>RequireModule("ai")</c>: with the module off they answer 404 as if they did not exist.
/// Nothing here sends, publishes or changes a status: <c>POST /drafts</c> asks for a draft (one AI call through the governed client, audited, charged to the allowance), <c>GET</c> shows it with each sentence's citations
/// and flags, and <c>:decide</c> records the person's decision (Accepted, Edited or Rejected) through the AI audit trail. Using an approved message is a separate human act through the existing message-template
/// endpoint, and dispatch keeps its own rules. What was drafted and decided stays readable through <c>/ai/actions</c> after the module is switched off.
/// </summary>
public static class ReleaseDraftEndpoints
{
    public sealed record DraftBody(string? TrainId, string? Kind, string? TemplateId);
    public sealed record DraftDecisionBody(string? Decision, string? FinalText, string? Note, bool? AcknowledgeFlags);

    private static string Ws(ClaimsPrincipal u) => u.FindFirstValue(WorkspaceResolution.Claim) is { } ws && ws != WorkspaceResolution.Nowhere ? ws : throw new InvalidOperationException("No current workspace");
    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
    private static AiPrincipal PrincipalOf(ClaimsPrincipal u) => new(Ws(u), u.FindFirstValue("uid") ?? "", Roles.All.FirstOrDefault(u.IsInRole));

    public static void MapReleaseDrafts(this RouteGroupBuilder api)
    {
        var drafts = api.MapGroup("").RequireModule(ModuleKeys.Ai);

        // POST /drafts { trainId, kind: release-notes|comms, templateId? (comms) } -> DraftView. RTE and Release Manager. 422 DraftRefused carries the reason in words (no key, allowance used, kill switch, module off).
        drafts.MapPost("/drafts", (DraftBody b, ClaimsPrincipal u, ReleaseDraftService s, CancellationToken ct) =>
            s.GenerateAsync(PrincipalOf(u), b.TrainId?.Trim() ?? "", b.Kind?.Trim() ?? "", string.IsNullOrWhiteSpace(b.TemplateId) ? null : b.TemplateId.Trim(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);

        // GET /drafts?trainId= -> [AiActionSummary] of the release's drafts, newest first (no texts).
        drafts.MapGet("/drafts", async (string? trainId, ReleaseDraftService s, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(trainId) ? Results.UnprocessableEntity(new { guard = DraftGuards.DraftTrain, message = "Say which release (trainId)" }) : Results.Ok(await s.ListAsync(trainId.Trim(), ct))).RequireAuthorization(Policies.Read);

        // GET /drafts/{id} -> DraftView: sentences with citations and flags, sources, the human edit and the decision.
        drafts.MapGet("/drafts/{id}", async (string id, ClaimsPrincipal u, ReleaseDraftService s, CancellationToken ct) =>
            await s.GetAsync(Ws(u), id, ct) is { } d ? Results.Ok(d) : Results.NotFound(new { message = "draft not found" })).RequireAuthorization(Policies.Read);

        // POST /drafts/{id}:decide { decision: Accepted|Edited|Rejected, finalText?, note?, acknowledgeFlags? } with If-Match -> DraftView. The person who asked, or an administrator, once.
        // 422 DraftFlagsOpen (flagged sentences not acknowledged), DraftStale (release data moved: draft again), and the platform's AiActionDecision, AiActionDecided, AiActionRole.
        drafts.MapPost("/drafts/{id}:decide", async (string id, DraftDecisionBody b, ClaimsPrincipal u, HttpRequest r, IAuthorizationService auth, ReleaseDraftService s, CancellationToken ct) =>
        {
            var isAdmin = (await auth.AuthorizeAsync(u, Policies.Admin)).Succeeded;
            return await s.DecideAsync(Ws(u), id, b.Decision ?? "", b.FinalText, b.Note, b.AcknowledgeFlags == true, ActorOf(u), isAdmin, r.IfMatch(), ct).ToHttpAsync();
        }).RequireAuthorization(Policies.Read);
    }

    /// <summary>Development-only test support, like <c>/dev/ai/draft</c>: records a draft for a release exactly as the governed client records one (labelled inputs, one audit row), with no model call and no key, so the review
    /// screen can be driven end to end in Playwright. The text cites real records of the release, plus one sentence with no citation and one citing a record that was never given, so the flags show.</summary>
    public static void MapReleaseDraftsDev(this RouteGroupBuilder api) =>
        api.MapPost("/dev/drafts/seed", async (string? trainId, string? kind, ClaimsPrincipal u, DraftFactReader reader, PirFactReader pirReader, IAiActionLog log, TimeProvider time, CancellationToken ct) =>
        {
            var ws = Ws(u);
            var k = DraftKinds.IsKnown(kind) || kind == DraftKinds.Pir ? kind! : DraftKinds.ReleaseNotes;   // REOS-192: kind=pir seeds a review draft
            var sheet = trainId is null ? null : k == DraftKinds.Pir ? (await pirReader.LoadAsync(ws, trainId, ct))?.Sheet : await reader.LoadAsync(ws, trainId, null, ct);
            if (sheet is null) return Results.NotFound(new { message = "release not found" });
            var train = sheet.Facts.First(f => f.Kind == "Train");
            var gate = sheet.Facts.FirstOrDefault(f => f.Kind == "Gate");
            var text = "## Summary\n" +
                       $"- The release is described by its release record. [{train.Key}]\n" +
                       (gate is null ? "" : $"- A gate is recorded for this release. [{gate.Key}]\n") +
                       "- All customers will see the change on Friday.\n" +
                       "- The change is fully tested. [Gate:not-a-record-of-this-release]\n";
            var feature = DraftKinds.Feature(k);
            var inputs = new List<AiInputRef> { new(FactSheet.SnapshotPrefix + sheet.Digest, nameof(AiDataClass.ReleaseData), AiHash.Sha256(sheet.Digest), sheet.Digest.Length) };
            inputs.AddRange(sheet.Facts.Select(f => new AiInputRef(f.Key, nameof(AiDataClass.FreeText), AiHash.Sha256(f.Text), f.Text.Length)));
            var request = new AiRequest(ws, feature, "dev", "dev", null, 512, false, new AiCallMeta(u.FindFirstValue("uid"), "Train", sheet.TrainId, sheet.TrainId, DraftPrompts.Version(k) + "+dev"));
            var result = new AiResult(AiOutcome.Completed, feature, ws, time.GetUtcNow().UtcDateTime, Text: text, Model: "dev-sample-model", Usage: new AiUsage(feature, "dev-sample-model", 100, 50, 0, 0, false), Attempts: 1,
                ProviderCalled: true, Provider: "fake", ServedModel: "dev-sample-model", Inputs: inputs, InputHash: AiHash.Sha256("dev-draft " + sheet.Digest), PromptHash: AiHash.Sha256("dev"));
            return Results.Ok(new { id = await log.RecordAsync(request, result, ct), version = 1 });
        });
}
