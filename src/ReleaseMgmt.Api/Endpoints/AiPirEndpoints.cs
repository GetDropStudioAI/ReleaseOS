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
/// REOS-192 (D58): AI help with post-implementation reviews. Every route is behind <c>RequireModule("ai")</c>: off means 404. Two things, both advisory and neither changes a status:
/// (1) a drafted review summary, written from the release's timeline, step actuals, rollbacks and alerts, with every sentence citing its record; the review owner edits it and a person decides (Accepted, Edited or Rejected,
/// through the AI audit trail) and then saves the text into the review's summary through the existing, audited PATCH. (2) recurring causes across the workspace's held and closed reviews, found by matching words, shown only
/// when enough reviews support them, each with the reviews and the words behind it. Drafts need the audit-read roles (their facts include the audit timeline); the patterns are readable by any role that can read a review.
/// </summary>
public static class AiPirEndpoints
{
    public sealed record PirDraftBody(string? TrainId);
    public sealed record PirDraftDecisionBody(string? Decision, string? FinalText, string? Note, bool? AcknowledgeFlags);

    private static string Ws(ClaimsPrincipal u) => u.FindFirstValue(WorkspaceResolution.Claim) is { } ws && ws != WorkspaceResolution.Nowhere ? ws : throw new InvalidOperationException("No current workspace");
    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
    private static AiPrincipal PrincipalOf(ClaimsPrincipal u) => new(Ws(u), u.FindFirstValue("uid") ?? "", Roles.All.FirstOrDefault(u.IsInRole));

    public static void MapAiPir(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/ai/pir").RequireModule(ModuleKeys.Ai);

        // GET /ai/pir/clusters -> { asOf, reviews, minReviews, enough, message, label, method, clusters[{id, reviews, sharedTerms[], moreTerms, sharedFields[], commonReason, statement, members[{pirId, trainId, trainTitle, status, requiredReason, link, evidence[{term, field, excerpt}]}]}] }.
        // Any signed-in role (the same reviews they can read); only the workspace's own held and closed reviews; groups below the minimum are not returned.
        g.MapGet("/clusters", async (ClaimsPrincipal u, PirClusterService s, CancellationToken ct) =>
            u.FindFirstValue(WorkspaceResolution.Claim) is { } ws && ws != WorkspaceResolution.Nowhere ? Results.Ok(await s.GetAsync(ws, ct)) : Results.Forbid()).RequireAuthorization(Policies.Read);

        // POST /ai/pir/drafts { trainId } -> DraftView (kind "pir"). RTE, Release Manager and Governance Officer. 422 PirDraftNoPir / PirDraftClosed / DraftRefused (no key, allowance used, kill switch) in words.
        g.MapPost("/drafts", (PirDraftBody b, ClaimsPrincipal u, ReleaseDraftService s, CancellationToken ct) =>
            s.GenerateAsync(PrincipalOf(u), b.TrainId?.Trim() ?? "", DraftKinds.Pir, null, ct).ToHttpAsync()).RequireAuthorization(Policies.AuditRead);

        // GET /ai/pir/drafts?trainId= -> [AiActionSummary] of the release's review drafts, newest first (no texts).
        g.MapGet("/drafts", async (string? trainId, ReleaseDraftService s, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(trainId) ? Results.UnprocessableEntity(new { guard = DraftGuards.DraftTrain, message = "Say which release (trainId)" }) : Results.Ok(await s.ListAsync(trainId.Trim(), ct, pir: true))).RequireAuthorization(Policies.AuditRead);

        // GET /ai/pir/drafts/{id} -> DraftView: sentences with citations and flags, sources, the human edit and the decision.
        g.MapGet("/drafts/{id}", async (string id, ClaimsPrincipal u, ReleaseDraftService s, CancellationToken ct) =>
            await s.GetPirAsync(Ws(u), id, ct) is { } d ? Results.Ok(d) : Results.NotFound(new { message = "draft not found" })).RequireAuthorization(Policies.AuditRead);

        // POST /ai/pir/drafts/{id}:decide { decision, finalText?, note?, acknowledgeFlags? } with If-Match -> DraftView. The person who asked, or an administrator, once. Same guards as /drafts/{id}:decide.
        g.MapPost("/drafts/{id}:decide", async (string id, PirDraftDecisionBody b, ClaimsPrincipal u, HttpRequest r, IAuthorizationService auth, ReleaseDraftService s, CancellationToken ct) =>
        {
            var isAdmin = (await auth.AuthorizeAsync(u, Policies.Admin)).Succeeded;
            return await s.DecideAsync(Ws(u), id, b.Decision ?? "", b.FinalText, b.Note, b.AcknowledgeFlags == true, ActorOf(u), isAdmin, r.IfMatch(), ct, pir: true).ToHttpAsync();
        }).RequireAuthorization(Policies.AuditRead);
    }
}
