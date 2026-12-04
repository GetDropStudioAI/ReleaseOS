using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.Sso;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Sso;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-200: a tenant's single sign-on and SCIM settings (Admin: RTE or Release Manager of the tenant, D14/D32). The tenant is the signed-in person's own (the server's session; no header, query value or cookie names one).
/// Nothing returned or logged is a secret: the OIDC client secret is write-only (the screen can only say that one is set), a SCIM token is returned once at creation and never again, certificates are public. Every change is
/// versioned (If-Match) and audited. The actions are buttons: turning a connection on or off, enforcing it and revoking a token are separate calls the screen confirms first.
/// </summary>
public static class SsoAdminEndpoints
{
    public sealed record SecretBody(string? Secret);
    public sealed record MetadataBody(string? Xml);
    public sealed record CertificateBody(string? Pem);
    public sealed record MappingBody(string? Group, string? Role);
    public sealed record TokenBody(string? Name, DateTime? ExpiresAt);

    private static Actor ActorOf(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));

    public static void MapSsoAdmin(this RouteGroupBuilder api)
    {
        api.MapGet("/sso", async (HttpRequest r, IConfiguration config, TenantSsoService s, CancellationToken ct) =>
        {
            var state = await s.GetStateAsync(ct);
            var b = SsoAddresses.BaseUrl(r, config);
            return Results.Ok(new
            {
                state.Provider, state.Certificates, state.Mappings, state.ScimTokens, state.TenantId, state.TenantSlug, state.Workspaces, state.ScimUsers, state.ScimGroups, state.BoundPeople,
                roles = ReleaseMgmt.Domain.Common.Roles.All,
                urls = new
                {
                    login = SsoAddresses.Login(b, state.TenantSlug), acs = SsoAddresses.Acs(b, state.TenantSlug), metadata = SsoAddresses.Metadata(b, state.TenantSlug),
                    oidcRedirect = SsoAddresses.OidcCallback(b, state.TenantSlug), entityId = SsoAddresses.EntityId(b, state.TenantSlug), scim = b + "/scim/v2",
                },
                deprovisioning = new { sessionRecheckSeconds = config.GetValue("Auth:SessionRecheckSeconds", 10), absoluteSessionHours = config.GetValue("Auth:Session:AbsoluteHours", 12.0) },
            });
        }).RequireAuthorization(Policies.Admin);

        // If-Match is required to change an existing connection (Q-004); the first save has nothing to match.
        api.MapPut("/sso/provider", async (SaveProviderRequest b, ClaimsPrincipal u, HttpRequest r, TenantSsoService s, CancellationToken ct) =>
        {
            var exists = (await s.GetStateAsync(ct)).Provider is not null;
            return (await s.SaveProviderAsync(b, ActorOf(u), exists ? r.IfMatch() : null, ct)).ToHttp();
        }).RequireAuthorization(Policies.Admin);
        api.MapPost("/sso/provider:import-metadata", async (MetadataBody b, ClaimsPrincipal u, TenantSsoService s, CancellationToken ct) => (await s.ImportSamlMetadataAsync(b.Xml, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/sso/provider:activate", async (ClaimsPrincipal u, HttpRequest r, TenantSsoService s, CancellationToken ct) => (await s.ActivateAsync(ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/sso/provider:disable", async (ClaimsPrincipal u, HttpRequest r, TenantSsoService s, CancellationToken ct) => (await s.DisableAsync(ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/sso/provider:enforce", async (ClaimsPrincipal u, HttpRequest r, TenantSsoService s, CancellationToken ct) => (await s.SetEnforceAsync(true, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/sso/provider:unenforce", async (ClaimsPrincipal u, HttpRequest r, TenantSsoService s, CancellationToken ct) => (await s.SetEnforceAsync(false, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapPut("/sso/oidc-secret", async (SecretBody b, ClaimsPrincipal u, TenantSsoService s, CancellationToken ct) => (await s.SetOidcSecretAsync(b.Secret, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/sso/oidc-secret", async (ClaimsPrincipal u, TenantSsoService s, CancellationToken ct) => (await s.ClearOidcSecretAsync(ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapPost("/sso/certificates", async (CertificateBody b, ClaimsPrincipal u, TenantSsoService s, CancellationToken ct) => (await s.AddCertificateAsync(b.Pem, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapPost("/sso/certificates/{id}:retire", async (string id, ClaimsPrincipal u, HttpRequest r, TenantSsoService s, CancellationToken ct) => (await s.RetireCertificateAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapPut("/sso/mappings", async (MappingBody b, ClaimsPrincipal u, TenantSsoService s, CancellationToken ct) => (await s.SetMappingAsync(b.Group, b.Role, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/sso/mappings/{id}", async (string id, ClaimsPrincipal u, HttpRequest r, TenantSsoService s, CancellationToken ct) => (await s.DeleteMappingAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);

        api.MapPost("/sso/scim-tokens", async (TokenBody b, ClaimsPrincipal u, TenantSsoService s, CancellationToken ct) => (await s.CreateScimTokenAsync(b.Name, b.ExpiresAt, ActorOf(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
        api.MapDelete("/sso/scim-tokens/{id}", async (string id, ClaimsPrincipal u, HttpRequest r, TenantSsoService s, CancellationToken ct) => (await s.RevokeScimTokenAsync(id, ActorOf(u), r.IfMatch(), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
    }
}
