using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Ai;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-187 (D58): the explainable release risk score. All of it is behind <c>RequireModule("ai")</c>: with the AI module off these answer 404, as if the routes did not exist. The score is advisory: nothing here
/// changes a release or a status, and the only write is the explanation request, which records an AI action (audited, metered) and a score snapshot.
/// </summary>
public static class AiRiskEndpoints
{
    public static void MapAiRisk(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/ai/risk").RequireModule(ModuleKeys.Ai);

        // GET /ai/risk/releases/{id} -> ReleaseRiskView { level, score, levelRule, factors[{rule,label,applied,points,maxPoints,why,source,evidence[]}], historyNote, inputHash, rulesVersion, asOf, advisory } for any signed-in role.
        // A release that is Complete, Aborted or archived answers 200 with scored=false and a message.
        g.MapGet("/releases/{id}", async (string id, IReleaseRisk r, CancellationToken ct) => (await r.GetAsync(id, ct)).ToHttp()).RequireAuthorization(Policies.Read);

        // GET /ai/risk/releases/{id}/computation -> the exact inputs, their canonical text and the rules, so the score can be checked by hand. RTE, Release Manager and Governance Officer.
        g.MapGet("/releases/{id}/computation", async (string id, IReleaseRisk r, CancellationToken ct) => (await r.ComputationAsync(id, ct)).ToHttp()).RequireAuthorization(Policies.AuditRead);

        // POST /ai/risk/releases/{id}:explain -> { risk, explanation { actionId, actionVersion, outcome, detail, text, withheld, withheldReason, model, at } }. Asks the model to put the score in words; costs allowance; audited.
        g.MapPost("/releases/{id}:explain", async (string id, ClaimsPrincipal u, AiRiskExplainer e, CancellationToken ct) =>
        {
            var ws = u.FindFirstValue(WorkspaceResolution.Claim);
            var uid = u.FindFirstValue("uid");
            if (string.IsNullOrWhiteSpace(ws) || ws == WorkspaceResolution.Nowhere || string.IsNullOrWhiteSpace(uid)) return Results.Forbid();
            return (await e.ExplainAsync(new AiPrincipal(ws, uid, u.FindFirstValue(ClaimTypes.Role)), id, ct)).ToHttp();
        }).RequireAuthorization(Policies.AuditRead);

        // GET /ai/risk/accuracy -> RiskAccuracyReport: recorded scores against what happened, by level. The internal report; RTE, Release Manager and Governance Officer.
        g.MapGet("/accuracy", async (IReleaseRisk r, CancellationToken ct) => Results.Ok(await r.AccuracyAsync(ct))).RequireAuthorization(Policies.AuditRead);
    }
}
