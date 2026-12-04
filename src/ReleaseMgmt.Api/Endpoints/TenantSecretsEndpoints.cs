using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Secrets;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-202 step 3: the operator surface of per-tenant secrets (docs/TENANT_SECRETS_DESIGN.md, "API and UI"). Everything is the Admin policy (RTE and Release Manager: the most restrictive role the app has for
/// host and tenant administration; Q-202s). The tenant is the signed-in person's own, from the session and never from the request, so nobody can name another tenant here. No response carries a wrapped key,
/// a data key or a secret: <see cref="TenantKeyInfo"/> has no such field and the access log holds names only. Status changes go through the key service (CLAUDE.md rule 2); the service checks first and the
/// triggers are the backstop (a RAISE becomes 422 DbRule in <see cref="DbRuleExceptionHandler"/>, as do the secret exceptions).
/// </summary>
public static class TenantSecretsEndpoints
{
    public sealed record ShredBody(string? ConfirmSlug, string? Reason);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    /// <summary>The signed-in person's tenant (the session's, set by WorkspaceResolution), never a request value.</summary>
    private static string? TenantOf(ClaimsPrincipal u) => u.FindFirstValue(WorkspaceResolution.TenantClaim) is { Length: > 0 } t && t != WorkspaceResolution.NoTenant ? t : null;

    private static IResult NoTenant() => Results.NotFound(new { guard = "NotFound", message = "Tenant not found" });

    public static void MapTenantSecrets(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/tenant-secrets").RequireAuthorization(Policies.Admin);

        // GET /tenant-secrets/keys -> { tenant{id, slug, name, status}, provider, keys[{id, tenantId, keyVersion, providerKind, kmsKeyRef, kekVersion, status, createdAt, rewrappedAt, retiredAt, destroyedAt, destroyReason, version}], asOf }
        //   Oldest version first. The wrapped key is never part of it.
        g.MapGet("/keys", async (ClaimsPrincipal u, TenantSecretsAdminService s, CancellationToken ct) =>
            TenantOf(u) is { } t ? (await s.GetStatusAsync(t, ct)).ToHttp() : NoTenant());

        // POST /tenant-secrets/keys:rotate (If-Match: the Active key's version) -> the new Active key. 409 with the current row, 422 TenantKeyDestroyed | KmsFailed.
        g.MapPost("/keys:rotate", async (ClaimsPrincipal u, HttpRequest r, ITenantKeyService s, CancellationToken ct) =>
            TenantOf(u) is { } t ? (await s.RotateDataKeyAsync(t, ActorOf(u), r.IfMatch(), ct)).ToHttp() : NoTenant());

        // POST /tenant-secrets/keys:rewrap -> { tenants, keysRewrapped, kekVersion }: a new KEK version, every live data key re-wrapped, no secret re-encrypted, no downtime.
        g.MapPost("/keys:rewrap", async (ClaimsPrincipal u, ITenantKeyService s, CancellationToken ct) =>
            TenantOf(u) is { } t ? (await s.RewrapAsync(t, ActorOf(u), ct)).ToHttp() : NoTenant());

        // POST /tenant-secrets/keys:sweep -> { tenantId, reencrypted }: secret files still under an older data key are re-sealed under the Active one.
        g.MapPost("/keys:sweep", async (ClaimsPrincipal u, TenantSecretsAdminService s, CancellationToken ct) =>
            TenantOf(u) is { } t ? (await s.SweepAsync(t, ActorOf(u), ct)).ToHttp() : NoTenant());

        // POST /tenant-secrets/keys:shred { confirmSlug, reason } -> { tenantId, keysDestroyed, destroyedAt }. IRREVERSIBLE crypto-shredding. 422 SlugMismatch | ReasonRequired | NothingToShred | KmsFailed.
        g.MapPost("/keys:shred", async (ShredBody b, ClaimsPrincipal u, ITenantKeyService s, CancellationToken ct) =>
            TenantOf(u) is { } t ? (await s.ShredAsync(t, b.ConfirmSlug ?? "", b.Reason ?? "", ActorOf(u), ct)).ToHttp() : NoTenant());

        // GET /tenant-secrets/access-log?limit=50 -> [{id, secretName, operation, outcome, actorUserId, actorName, occurredAt}] newest first, names only.
        g.MapGet("/access-log", async (ClaimsPrincipal u, HttpRequest r, TenantSecretsAdminService s, CancellationToken ct) =>
        {
            if (TenantOf(u) is not { } t) return NoTenant();
            var limit = TenantSecretsAdminService.DefaultLog;
            if (r.Query["limit"].ToString() is { Length: > 0 } l && (!int.TryParse(l, out limit) || limit < 1 || limit > TenantSecretsAdminService.MaxLog))
                return Results.Json(new { guard = "InvalidFilter", message = $"limit is a whole number from 1 to {TenantSecretsAdminService.MaxLog}" }, statusCode: StatusCodes.Status400BadRequest);
            return Results.Ok(await s.ListAccessAsync(t, limit, ct));
        });
    }
}
