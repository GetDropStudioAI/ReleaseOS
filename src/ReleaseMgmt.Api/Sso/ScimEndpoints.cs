using System.Text.Json;
using System.Text.Json.Nodes;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Sso;

namespace ReleaseMgmt.Api.Sso;

/// <summary>
/// SCIM 2.0 over <c>/scim/v2</c> (REOS-200; RFC 7644): Users and Groups, plus ServiceProviderConfig, ResourceTypes and Schemas. Authenticated only by a tenant's SCIM bearer token (shown once, stored as a SHA-256): the cookie, an API token
/// and an ingest key open nothing here, and the token's tenant is the whole world of the request (the tenant is entered from the token, never from the address or the body). A refused token answers 401; a revoked or expired token also raises a
/// SyncAlerts row, because the identity provider is probably still using it. A body ReleaseOS cannot read, or a failure it did not expect, becomes a SCIM error and a SyncAlerts row too: provisioning never fails silently (rule 8).
/// </summary>
public static class ScimEndpoints
{
    private const string ContentType = "application/scim+json";
    private static readonly JsonSerializerOptions Out = new() { WriteIndented = false };

    private static IResult Scim(JsonNode body, int status = 200) => Results.Content(body.ToJsonString(Out), ContentType, System.Text.Encoding.UTF8, status);

    public static IResult Error(int status, string detail, string? scimType = null)
    {
        var e = new JsonObject { ["schemas"] = new JsonArray(ScimService.ErrorSchema), ["status"] = status.ToString(), ["detail"] = detail };
        if (scimType is not null) e["scimType"] = scimType;
        return Scim(e, status);
    }

    private static IResult Map(GuardFailure f) => f.Guard switch
    {
        "uniqueness" => Error(409, f.Message, "uniqueness"),
        "invalidFilter" or "invalidValue" or "invalidSyntax" or "noTarget" or "mutability" or "invalidPath" or "tooMany" => Error(400, f.Message, f.Guard),
        _ => Error(422, f.Message, "invalidValue"),
    };

    private static IResult ToScim<T>(ServiceResult<T> r, Func<T, IResult> ok) => r.Kind switch
    {
        ResultKind.Ok => ok(r.Value!),
        ResultKind.GuardFailed => Map(r.Failures[0]),
        ResultKind.Conflict => Error(409, "The resource changed", "uniqueness"),
        _ => Error(404, $"{r.Missing} not found"),
    };

    private static string BaseUrl(HttpContext http) => SsoAddresses.BaseUrl(http.Request, http.RequestServices.GetRequiredService<IConfiguration>()) + "/scim/v2";

    private static async Task<JsonObject?> Body(HttpContext http)
    {
        try
        {
            var node = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return node as JsonObject;
        }
        catch (JsonException) { return null; }
    }

    public static void MapScim(this WebApplication app)
    {
        var g = app.MapGroup("/scim/v2").AllowAnonymous().AddEndpointFilter(Authenticate);

        g.MapGet("/ServiceProviderConfig", () => Scim(new JsonObject
        {
            ["schemas"] = new JsonArray("urn:ietf:params:scim:schemas:core:2.0:ServiceProviderConfig"),
            ["patch"] = new JsonObject { ["supported"] = true }, ["bulk"] = new JsonObject { ["supported"] = false, ["maxOperations"] = 0, ["maxPayloadSize"] = 0 },
            ["filter"] = new JsonObject { ["supported"] = true, ["maxResults"] = ScimService.MaxCount }, ["changePassword"] = new JsonObject { ["supported"] = false },
            ["sort"] = new JsonObject { ["supported"] = false }, ["etag"] = new JsonObject { ["supported"] = false },
            ["authenticationSchemes"] = new JsonArray(new JsonObject { ["type"] = "oauthbearertoken", ["name"] = "Bearer token", ["description"] = "A tenant SCIM token from Admin > Single sign-on", ["primary"] = true }),
        }));
        g.MapGet("/ResourceTypes", () => Scim(new JsonObject
        {
            ["schemas"] = new JsonArray(ScimService.ListSchema), ["totalResults"] = 2,
            ["Resources"] = new JsonArray(
                new JsonObject { ["id"] = "User", ["name"] = "User", ["endpoint"] = "/Users", ["schema"] = ScimService.UserSchema },
                new JsonObject { ["id"] = "Group", ["name"] = "Group", ["endpoint"] = "/Groups", ["schema"] = ScimService.GroupSchema }),
        }));
        g.MapGet("/Schemas", () => Scim(new JsonObject
        {
            ["schemas"] = new JsonArray(ScimService.ListSchema), ["totalResults"] = 2,
            ["Resources"] = new JsonArray(new JsonObject { ["id"] = ScimService.UserSchema, ["name"] = "User" }, new JsonObject { ["id"] = ScimService.GroupSchema, ["name"] = "Group" }),
        }));

        g.MapGet("/Users", async (string? filter, int? startIndex, int? count, HttpContext http, ScimService s) =>
            ToScim(await s.ListUsersAsync(filter, startIndex ?? 1, count ?? 100, BaseUrl(http), http.RequestAborted), x => List(x.Total, startIndex ?? 1, x.Page)));
        g.MapGet("/Users/{id}", async (string id, HttpContext http, ScimService s) => ToScim(await s.GetUserAsync(id, BaseUrl(http), http.RequestAborted), u => Scim(u)));
        g.MapPost("/Users", async (HttpContext http, ScimService s) => await Body(http) is { } b ? ToScim(await s.CreateUserAsync(b, BaseUrl(http), http.RequestAborted), u => Scim(u, 201)) : await Unreadable(http));
        g.MapPut("/Users/{id}", async (string id, HttpContext http, ScimService s) => await Body(http) is { } b ? ToScim(await s.ReplaceUserAsync(id, b, BaseUrl(http), http.RequestAborted), u => Scim(u)) : await Unreadable(http));
        g.MapPatch("/Users/{id}", async (string id, HttpContext http, ScimService s) => await Body(http) is { } b ? ToScim(await s.PatchUserAsync(id, b, BaseUrl(http), http.RequestAborted), u => Scim(u)) : await Unreadable(http));
        g.MapDelete("/Users/{id}", async (string id, HttpContext http, ScimService s) => ToScim(await s.DeleteUserAsync(id, http.RequestAborted), _ => Results.NoContent()));

        g.MapGet("/Groups", async (string? filter, int? startIndex, int? count, HttpContext http, ScimService s) =>
            ToScim(await s.ListGroupsAsync(filter, startIndex ?? 1, count ?? 100, BaseUrl(http), http.RequestAborted), x => List(x.Total, startIndex ?? 1, x.Page)));
        g.MapGet("/Groups/{id}", async (string id, HttpContext http, ScimService s) => ToScim(await s.GetGroupAsync(id, BaseUrl(http), http.RequestAborted), x => Scim(x)));
        g.MapPost("/Groups", async (HttpContext http, ScimService s) => await Body(http) is { } b ? ToScim(await s.CreateGroupAsync(b, BaseUrl(http), http.RequestAborted), x => Scim(x, 201)) : await Unreadable(http));
        g.MapPut("/Groups/{id}", async (string id, HttpContext http, ScimService s) => await Body(http) is { } b ? ToScim(await s.ReplaceGroupAsync(id, b, BaseUrl(http), http.RequestAborted), x => Scim(x)) : await Unreadable(http));
        g.MapPatch("/Groups/{id}", async (string id, HttpContext http, ScimService s) => await Body(http) is { } b ? ToScim(await s.PatchGroupAsync(id, b, BaseUrl(http), http.RequestAborted), x => Scim(x)) : await Unreadable(http));
        g.MapDelete("/Groups/{id}", async (string id, HttpContext http, ScimService s) => ToScim(await s.DeleteGroupAsync(id, http.RequestAborted), _ => Results.NoContent()));
    }

    private static IResult List(int total, int start, List<JsonObject> page) => Scim(new JsonObject
    {
        ["schemas"] = new JsonArray(ScimService.ListSchema), ["totalResults"] = total, ["startIndex"] = Math.Max(1, start), ["itemsPerPage"] = page.Count,
        ["Resources"] = new JsonArray([.. page.Select(p => (JsonNode)p)]),
    });

    private static async Task<IResult> Unreadable(HttpContext http)
    {
        await Alert(http, "ParseError", "scim:parse", "A SCIM request body could not be read as a JSON object");
        return Error(400, "The request body is not a JSON object", "invalidSyntax");
    }

    private static async Task Alert(HttpContext http, string kind, string key, string message)
    {
        if (http.Items[TenantItem] is string tenant) await http.RequestServices.GetRequiredService<SsoAlerts>().RaiseAsync(tenant, kind, key, message, http.RequestAborted);
    }

    private const string TenantItem = "reos.scim.tenant";

    /// <summary>The bearer token decides the tenant for the whole request. Anything else is 401 with the same body.</summary>
    private static async ValueTask<object?> Authenticate(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var log = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("ReleaseMgmt.Scim");
        var header = http.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        var auth = await http.RequestServices.GetRequiredService<ScimService>().AuthenticateAsync(token, http.RequestAborted);
        if (auth.TenantId is null || auth.Denial != ScimDenial.None)
        {
            log.LogWarning("SCIM request refused ({Denial}) for {Method} {Path}", auth.Denial, http.Request.Method, http.Request.Path.Value);
            if (auth.TenantId is not null && auth.Denial is ScimDenial.Revoked or ScimDenial.Expired)
            {
                http.Items[TenantItem] = auth.TenantId;
                await Alert(http, "AuthFailed", "scim:token", $"The identity provider is using a SCIM token that is {auth.Denial.ToString().ToLowerInvariant()} (\"{auth.TokenName}\"). Create a new token under Admin > Single sign-on and give it to the identity provider.");
            }
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return Error(401, "A valid SCIM bearer token is required");
        }
        http.Items[TenantItem] = auth.TenantId;
        using var scope = TenantScope.Enter(auth.TenantId);
        try { return await next(ctx); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "SCIM {Method} {Path} failed in tenant {Tenant}", http.Request.Method, http.Request.Path.Value, auth.TenantId);
            await Alert(http, "Mismatch", "scim:error", $"A provisioning request failed: {ex.GetType().Name}. See the server log.");
            return Error(500, "The request could not be completed");
        }
    }
}
