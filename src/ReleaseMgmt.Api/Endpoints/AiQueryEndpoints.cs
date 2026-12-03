using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Mcp;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Ai;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-190 (D58): the in-app natural-language query, behind <c>RequireModule("ai")</c> (off means 404). It reads only through the read-only tools (the same ones the MCP server offers), as the signed-in person; the answer
/// is AI-generated, labelled so, and cites the records it rests on. Nothing here changes a release or a status.
/// </summary>
public static class AiQueryEndpoints
{
    public sealed record AskBody(string? Question);

    public static void MapAiQuery(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/ai/query").RequireModule(ModuleKeys.Ai);

        // POST /ai/query { question } -> QueryAnswer { outcome, detail, text, withheld, withheldReason, aiGenerated, label, citations[{key,type,id,title}], read[...], toolsUsed[], actionId, model, at }
        // A refusal (no key, allowance used, rate limit, kill switch, opt-out) is 200 with the reason in words and no text; a question outside 3 to 500 characters is 400. Audited as the "chat" feature and counted against the allowance.
        g.MapPost("", async (AskBody b, ClaimsPrincipal u, AiReleaseQuery q, CancellationToken ct) =>
        {
            var ws = u.FindFirstValue(WorkspaceResolution.Claim);
            var uid = u.FindFirstValue("uid");
            if (string.IsNullOrWhiteSpace(ws) || ws == WorkspaceResolution.Nowhere || string.IsNullOrWhiteSpace(uid)) return Results.Forbid();
            return (await q.AskAsync(new AiPrincipal(ws, uid, u.FindFirstValue(ClaimTypes.Role)), b.Question, ct)).ToHttp();
        }).RequireAuthorization(Policies.Read);

        // GET /ai/query/tools -> [{ name, description, readOnly: true }]: what a question can read, for the screen's "what can I ask" line.
        g.MapGet("/tools", (ClaimsPrincipal u, IReadToolCatalog tools) =>
            Results.Ok(tools.Specs(u.FindFirstValue(ClaimTypes.Role)).Select(s => new { s.Name, s.Description, readOnly = true }))).RequireAuthorization(Policies.Read);
    }
}
