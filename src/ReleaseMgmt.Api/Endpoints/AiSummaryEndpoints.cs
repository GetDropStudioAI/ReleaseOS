using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Ai;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-189 (D58): the readiness and gate-evidence summary for Governance Officers. All of it is behind <c>RequireModule("ai")</c>: off means 404. The facts page is built from stored rows by rules; the AI wording is optional,
/// advisory, cites its claims, is audited like every AI call and is held back if it leaves out anything that failed. Nothing here changes a release or a status.
/// </summary>
public static class AiSummaryEndpoints
{
    public static void MapAiSummary(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/ai/summary").RequireModule(ModuleKeys.Ai);

        // GET /ai/summary/releases/{id} -> ReadinessSummaryFacts { summarised, message, target, ready, asOf, inputHash, label, counts[], claims[{id,section,state,text,ref{type,id,link}}] } for any signed-in role. No model is called.
        g.MapGet("/releases/{id}", async (string id, IReadinessSummary s, CancellationToken ct) => (await s.GetAsync(id, ct)).ToHttp()).RequireAuthorization(Policies.Read);

        // POST /ai/summary/releases/{id}:narrate -> { facts, narrative { actionId, actionVersion, outcome, detail, text, withheld, withheldReason, model, at, fromCache } }. RTE, Release Manager and Governance Officer. Costs allowance unless the inputs are unchanged.
        g.MapPost("/releases/{id}:narrate", async (string id, ClaimsPrincipal u, AiReadinessSummarizer s, CancellationToken ct) =>
        {
            var ws = u.FindFirstValue(WorkspaceResolution.Claim);
            var uid = u.FindFirstValue("uid");
            if (string.IsNullOrWhiteSpace(ws) || ws == WorkspaceResolution.Nowhere || string.IsNullOrWhiteSpace(uid)) return Results.Forbid();
            return (await s.SummariseAsync(new AiPrincipal(ws, uid, u.FindFirstValue(ClaimTypes.Role)), id, ct)).ToHttp();
        }).RequireAuthorization(Policies.AuditRead);

        // POST /ai/summary:batch -> { at, releases, cached, asked, items[] }. The scheduled path: every open release in one batch call with a cached system prompt; unchanged releases are answered from the cache.
        api.MapPost("/ai/summary:batch", async (ClaimsPrincipal u, AiReadinessSummarizer s, CancellationToken ct) =>
        {
            var ws = u.FindFirstValue(WorkspaceResolution.Claim);
            if (string.IsNullOrWhiteSpace(ws) || ws == WorkspaceResolution.Nowhere) return Results.Forbid();
            return Results.Ok(await s.RunBatchAsync(ws, ct));
        }).RequireAuthorization(Policies.AuditRead).RequireModule(ModuleKeys.Ai);
    }
}
