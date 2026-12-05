using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Drafts;
using ReleaseMgmt.Domain.Runbooks;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Runbooks;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-191 (D58): drafted runbook and rollback plans, for an RTE or Release Manager to review. The draft routes are behind <c>RequireModule("ai")</c>: with the module off they answer 404 as if they did not exist.
/// <c>POST /runbook-drafts</c> asks for a draft (one AI call through the governed client, audited, charged to the allowance); <c>GET</c> shows it step by step with citations, flags and the list of state-changing steps
/// that have no undo path; <c>:decide</c> records the named person's decision through the AI audit trail; <c>:apply</c> is the separate human act that puts an accepted draft into the release's runbook as ordinary
/// steps (422 <c>RunbookDraftNotAccepted</c> otherwise). The runbook then stays "Draft (AI)" for a Live run until a Rehearsal run has completed (422 <c>RunbookNotRehearsed</c> from <c>POST /trains/{id}/runs</c>);
/// <c>GET /trains/{id}/runbook/rehearsal</c> shows when it was last rehearsed and by whom, and is not module-gated: it reads run rows, and the Live-run rule holds with the module off.
/// </summary>
public static class RunbookDraftEndpoints
{
    public sealed record RunbookDraftBody(string? TrainId);
    public sealed record RunbookDecisionBody(string? Decision, string? FinalText, string? Note, bool? AcknowledgeFlags);

    private static string Ws(ClaimsPrincipal u) => u.FindFirstValue(WorkspaceResolution.Claim) is { } ws && ws != WorkspaceResolution.Nowhere ? ws : throw new InvalidOperationException("No current workspace");
    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
    private static AiPrincipal PrincipalOf(ClaimsPrincipal u) => new(Ws(u), u.FindFirstValue("uid") ?? "", Roles.All.FirstOrDefault(u.IsInRole));

    public static void MapRunbookDrafts(this RouteGroupBuilder api)
    {
        // GET /trains/{id}/runbook/rehearsal -> RehearsalStatus: last completed rehearsal and who ran it, any rehearsal in progress, the AI-draft provenance, and whether a Live run is allowed now (with the reason in words).
        api.MapGet("/trains/{id}/runbook/rehearsal", async (string id, RunbookAssurance a, CancellationToken ct) =>
            await a.GetAsync(id, ct) is { } s ? Results.Ok(s) : Results.NotFound(new { message = "Train not found" })).RequireAuthorization(Policies.Read);

        var drafts = api.MapGroup("").RequireModule(ModuleKeys.Ai);

        // POST /runbook-drafts { trainId } -> RunbookDraftView. RTE and Release Manager. 422 RunbookDraftRefused carries the reason in words (no key, allowance used, kill switch, module off).
        drafts.MapPost("/runbook-drafts", (RunbookDraftBody b, ClaimsPrincipal u, RunbookDraftService s, CancellationToken ct) =>
            s.GenerateAsync(PrincipalOf(u), b.TrainId?.Trim() ?? "", ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);

        // GET /runbook-drafts?trainId= -> [AiActionSummary] of the release's runbook drafts, newest first (no texts).
        drafts.MapGet("/runbook-drafts", async (string? trainId, RunbookDraftService s, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(trainId) ? Results.UnprocessableEntity(new { guard = RunbookDraftGuards.RunbookDraftTrain, message = "Say which release (trainId)" }) : Results.Ok(await s.ListAsync(trainId.Trim(), ct))).RequireAuthorization(Policies.Read);

        drafts.MapGet("/runbook-drafts/{id}", async (string id, ClaimsPrincipal u, RunbookDraftService s, CancellationToken ct) =>
            await s.GetAsync(Ws(u), id, ct) is { } d ? Results.Ok(d) : Results.NotFound(new { message = "runbook draft not found" })).RequireAuthorization(Policies.Read);

        // POST /runbook-drafts/{id}:decide { decision: Accepted|Edited|Rejected, finalText? (the edited plan, as JSON), note?, acknowledgeFlags? } with If-Match -> RunbookDraftView. The person who asked, or an administrator, once.
        // 422 RunbookDraftInvalid, RunbookDraftFlagsOpen, RunbookDraftStale, and the platform's AiActionDecision, AiActionDecided, AiActionRole.
        drafts.MapPost("/runbook-drafts/{id}:decide", async (string id, RunbookDecisionBody b, ClaimsPrincipal u, HttpRequest r, IAuthorizationService auth, RunbookDraftService s, CancellationToken ct) =>
        {
            var isAdmin = (await auth.AuthorizeAsync(u, Policies.Admin)).Succeeded;
            return await s.DecideAsync(Ws(u), id, b.Decision ?? "", b.FinalText, b.Note, b.AcknowledgeFlags == true, ActorOf(u), isAdmin, r.IfMatch(), ct).ToHttpAsync();
        }).RequireAuthorization(Policies.Read);

        // POST /runbook-drafts/{id}:apply with If-Match -> RunbookDraftView. RTE and Release Manager. Puts the accepted plan into the release's (empty) runbook as steps, owned by the caller, audited.
        // 422 RunbookDraftNotAccepted (nobody has accepted it), RunbookDraftApplied, RunbookDraftHasSteps, RunbookDraftNoWindow, RunbookDraftInvalid, TrainClosed.
        drafts.MapPost("/runbook-drafts/{id}:apply", (string id, ClaimsPrincipal u, HttpRequest r, RunbookDraftApplyService s, CancellationToken ct) =>
            s.ApplyAsync(Ws(u), id, ActorOf(u), r.IfMatch(), ct).ToHttpAsync()).RequireAuthorization(Policies.Plan);
    }

    /// <summary>Development-only test support: records a runbook draft for a release exactly as the governed client records one (labelled inputs, one audit row), with no model call and no key, so the review screen can be
    /// driven end to end in Playwright. The plan cites real records of the release; one deploy step has no undo path (flagged) and one cites a record that was never given.</summary>
    public static void MapRunbookDraftsDev(this RouteGroupBuilder api) =>
        api.MapPost("/dev/runbook-drafts/seed", async (string? trainId, ClaimsPrincipal u, RunbookDraftFactReader reader, IAiActionLog log, TimeProvider time, CancellationToken ct) =>
        {
            var ws = Ws(u);
            var sheet = trainId is null ? null : await reader.LoadAsync(ws, trainId, ct);
            if (sheet is null) return Results.NotFound(new { message = "release not found" });
            var train = sheet.Facts.First(f => f.Kind == "Train").Key;
            object Step(string code, string section, string title, int offset, int dur, string[] deps, bool changes, string? undo, string[] sources) =>
                new { code, section, title, instructions = $"{title}.", offsetMinutes = offset, durationMin = dur, dependsOn = deps, changesState = changes, undoStep = undo, undoNote = undo is null ? null : "Reverses this step.", sources, review = false };
            var plan = new
            {
                steps = new[]
                {
                    Step("P1", "PreCheck", "Confirm the release is ready to deploy", -30, 15, [], false, null, [train]),
                    Step("D1", "Deploy", "Deploy the release", 0, 30, ["P1"], true, "RB1", [train]),
                    Step("D2", "Deploy", "Run the data migration", 30, 20, ["D1"], true, null, [train]),
                    Step("V1", "Verify", "Verify the release", 50, 15, ["D2"], false, null, ["Gate:not-a-record-of-this-release"]),
                    Step("RB1", "Rollback", "Redeploy the previous version", 60, 30, [], true, null, [train]),
                },
            };
            var text = JsonSerializer.Serialize(plan, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var inputs = new List<AiInputRef> { new(FactSheet.SnapshotPrefix + sheet.Digest, nameof(AiDataClass.ReleaseData), AiHash.Sha256(sheet.Digest), sheet.Digest.Length) };
            inputs.AddRange(sheet.Facts.Select(f => new AiInputRef(f.Key, nameof(AiDataClass.FreeText), AiHash.Sha256(f.Text), f.Text.Length)));
            var request = new AiRequest(ws, AiFeatures.RunbookDraft, "dev", "dev", null, 512, false, new AiCallMeta(u.FindFirstValue("uid"), "Train", sheet.TrainId, sheet.TrainId, RunbookDraftPrompts.Version + "+dev"));
            var result = new AiResult(AiOutcome.Completed, AiFeatures.RunbookDraft, ws, time.GetUtcNow().UtcDateTime, Text: text, Model: "dev-sample-model", Usage: new AiUsage(AiFeatures.RunbookDraft, "dev-sample-model", 100, 50, 0, 0, false), Attempts: 1,
                ProviderCalled: true, Provider: "fake", ServedModel: "dev-sample-model", Inputs: inputs, InputHash: AiHash.Sha256("dev-runbook " + sheet.Digest), PromptHash: AiHash.Sha256("dev"));
            return Results.Ok(new { id = await log.RecordAsync(request, result, ct), version = 1 });
        });
}
