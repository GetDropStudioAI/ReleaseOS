using System.Security.Claims;
using System.Text;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.Endpoints;
using ReleaseMgmt.Domain.Mcp;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Mcp;

namespace ReleaseMgmt.Api.PublicApi;

/// <summary>
/// REOS-190: <c>POST /api/public/v1/mcp</c>, the read-only MCP server. The gateway has already authenticated the API token, applied its <c>read</c> scope and the rate limits; the person the token acts as is the caller,
/// with their role and the token's workspace. Behind <c>RequireModule("ai")</c>: with the AI module off the route answers 404, as if it did not exist. JSON-RPC errors are answered 200 with the JSON-RPC error body
/// (the gateway rewrites 4xx bodies into problem details, which would hide them); a notification is 202.
/// </summary>
public static class McpEndpoint
{
    public const int MaxBodyBytes = 64 * 1024;

    /// <summary>For the OpenAPI document only: a JSON-RPC 2.0 request. The endpoint reads the raw body.</summary>
    public sealed record JsonRpcBody(string Jsonrpc, string Method, object? Id, object? Params);

    public static void Map(RouteGroupBuilder pub) =>
        pub.MapPost("/mcp", async (HttpRequest req, ClaimsPrincipal u, McpServer server, CancellationToken ct) =>
        {
            var ws = u.FindFirstValue(WorkspaceResolution.Claim);
            var uid = u.FindFirstValue("uid");
            var tokenId = u.FindFirstValue(PublicApiGateway.TokenClaim);
            if (string.IsNullOrWhiteSpace(ws) || ws == WorkspaceResolution.Nowhere || string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(tokenId)) return Results.Forbid();
            var name = u.FindFirstValue(PublicApiGateway.TokenNameClaim) ?? "API token";

            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = await req.Body.ReadAsync(buffer, ct)) > 0)
            {
                if (ms.Length + n > MaxBodyBytes) return Results.Json(new { guard = "PayloadTooLarge", message = $"An MCP message is at most {MaxBodyBytes / 1024} KB" }, statusCode: StatusCodes.Status413PayloadTooLarge);
                ms.Write(buffer, 0, n);
            }
            try
            {
                var reply = await server.HandleAsync(new ReadCaller(ws, uid, u.FindFirstValue(ClaimTypes.Role), "mcp:" + name), new McpClient(tokenId, name), Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), ct);
                return reply.Body is null ? Results.StatusCode(reply.Status) : Results.Json(reply.Body, statusCode: reply.Status);
            }
            catch (McpAuditFailedException)
            {
                return Results.Json(new { guard = "AuditUnavailable", message = "The request could not be recorded in the audit trail, so it was refused" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireAuthorization(Policies.Read).RequireModule(ModuleKeys.Ai);
}
