using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Sso;

public sealed record IdpView(string Id, string Protocol, string Status, string DisplayName, string? Issuer, string? ClientId, string? SsoUrl, string GroupClaim, bool EnforceSso, int ClockSkewSeconds,
    string? DefaultWorkspaceId, bool SecretSet, DateTime? SecretSetAt, int Version);
public sealed record CertView(string Id, string Thumbprint, string? Subject, DateTime NotBeforeAt, DateTime NotAfterAt, string Status, DateTime AddedAt, DateTime? RetiredAt, bool Expired, int Version);
public sealed record MappingView(string Id, string ExternalGroup, string Role, int Version);
public sealed record ScimTokenView(string Id, string Name, string Prefix, DateTime? ExpiresAt, string State, DateTime CreatedAt, DateTime? LastUsedAt, DateTime? RevokedAt, int Version);
public sealed record WorkspaceChoice(string Id, string Name, string Slug);
public sealed record SsoStateView(IdpView? Provider, IReadOnlyList<CertView> Certificates, IReadOnlyList<MappingView> Mappings, IReadOnlyList<ScimTokenView> ScimTokens, string TenantId, string TenantSlug,
    IReadOnlyList<WorkspaceChoice> Workspaces, int ScimUsers, int ScimGroups, int BoundPeople);
public sealed record SaveProviderRequest(string? Protocol, string? DisplayName, string? Issuer, string? ClientId, string? SsoUrl, string? GroupClaim, int? ClockSkewSeconds, string? DefaultWorkspaceId);
public sealed record CreatedScimToken(ScimTokenView Token, string Secret)
{
    public override string ToString() => $"CreatedScimToken {{ Token = {Token.Prefix}, Secret = *** }}";
}

/// <summary>
/// Administration of a tenant's single sign-on and SCIM settings (REOS-200). The tenant is the signed-in administrator's own (<see cref="TenantScope"/>, from the server's session, never the request). Every change is versioned
/// (If-Match) and writes one AuditEvents row in the same transaction (CLAUDE.md rule 3), filed in the tenant's sign-in workspace; no secret is ever written to a row, an audit entry, a log or an answer: the OIDC client secret is a
/// Data Protection file, a SCIM token is shown once and only its SHA-256 is kept, certificates are public. Turning a connection on is checked first (an OIDC issuer must answer discovery and publish keys; a SAML connection needs a
/// trusted certificate), and enforcing single sign-on is refused unless the administrator has themselves signed in through the connection, so enforcement cannot lock the tenant out.
/// </summary>
public sealed class TenantSsoService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ITenantSsoCredentials credentials, OidcTenantFlow oidc, ISessionEvictor? evictor = null, IRealtimePublisher? realtime = null, ReleaseMgmt.Infrastructure.Billing.IPlanLimits? limits = null)
    : ServiceBase(dbf, time, realtime)
{
    public const string ProviderEntity = "TenantIdp", CertEntity = "TenantIdpCertificate", MappingEntity = "TenantGroupRole", TokenEntity = "ScimToken", SecretEntity = "TenantIdpSecret";
    public const string ScimTokenPrefix = "scim_";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private static string Tenant => SsoTenants.Current;
    private static ServiceResult<T> Bad<T>(string guard, string message) => ServiceResult<T>.Fail(new GuardFailure(guard, message));

    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    // ---- views ------------------------------------------------------------------------------------------------------------------------

    private async Task<IdpView> ViewAsync(TenantIdentityProviders p, CancellationToken ct) =>
        new(p.Id, p.Protocol, p.Status, p.DisplayName, p.Issuer, p.ClientId, p.SsoUrl, p.GroupClaim, p.EnforceSso, p.ClockSkewSeconds, p.DefaultWorkspaceId, await credentials.ExistsAsync(p.TenantId, ct), p.SecretSetAt, p.Version);

    private CertView View(TenantIdpCertificates c) => new(c.Id, c.ThumbprintSha256, c.Subject, c.NotBeforeAt, c.NotAfterAt, c.Status, c.AddedAt, c.RetiredAt, c.NotAfterAt <= Now, c.Version);
    private static MappingView View(TenantGroupRoleMappings m) => new(m.Id, m.ExternalGroup, m.Role, m.Version);
    private ScimTokenView View(ScimTokens t) => new(t.Id, t.Name, t.TokenPrefix, t.ExpiresAt, t.RevokedAt is not null ? "Revoked" : t.ExpiresAt is { } e && e <= Now ? "Expired" : "Active", t.CreatedAt, t.LastUsedAt, t.RevokedAt, t.Version);

    public async Task<SsoStateView> GetStateAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var tenant = await db.Set<Tenants>().AsNoTracking().SingleAsync(t => t.Id == Tenant, ct);
        var p = await db.Set<TenantIdentityProviders>().AsNoTracking().SingleOrDefaultAsync(ct);
        var certs = p is null ? [] : await db.Set<TenantIdpCertificates>().AsNoTracking().Where(c => c.ProviderId == p.Id).OrderBy(c => c.Status).ThenByDescending(c => c.NotAfterAt).ToListAsync(ct);
        var maps = await db.Set<TenantGroupRoleMappings>().AsNoTracking().OrderBy(m => m.ExternalGroup).ToListAsync(ct);
        var tokens = await db.Set<ScimTokens>().AsNoTracking().OrderBy(t => t.RevokedAt != null).ThenByDescending(t => t.CreatedAt).ToListAsync(ct);
        var ws = await db.Set<Workspaces>().AsNoTracking().Where(w => w.ArchivedAt == null).OrderBy(w => w.Name).Select(w => new WorkspaceChoice(w.Id, w.Name, w.Slug)).ToListAsync(ct);
        var bound = p?.Issuer is null ? 0 : await db.Set<Users>().CountAsync(u => u.IdpIssuer == p.Issuer, ct);
        return new(p is null ? null : await ViewAsync(p, ct), [.. certs.Select(View)], [.. maps.Select(View)], [.. tokens.Select(View)], tenant.Id, tenant.Slug, ws,
            await db.Set<ScimUsers>().CountAsync(ct), await db.Set<ScimGroups>().CountAsync(ct), bound);
    }

    // ---- the connection ---------------------------------------------------------------------------------------------------------------

    public Task<ServiceResult<IdpView>> SaveProviderAsync(SaveProviderRequest r, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            if (limits is not null && await limits.CheckFeatureAsync(db, Tenant, ReleaseMgmt.Domain.Billing.PlanFeatures.Sso, "Single sign-on", ct) is { } noSso) return Bad<IdpView>(noSso.Guard, noSso.Message);   // REOS-203
            var protocol = r.Protocol?.Trim();
            if (protocol is not ("Oidc" or "Saml")) return Bad<IdpView>(SsoGuards.Invalid, "Choose OpenID Connect (Oidc) or SAML 2.0 (Saml)");
            var name = (r.DisplayName ?? "").Trim();
            if (name.Length is 0 or > 100) return Bad<IdpView>(SsoGuards.Invalid, "Give the connection a name of 1 to 100 characters, such as \"Acme Entra ID\"");
            var issuer = r.Issuer?.Trim();
            if (string.IsNullOrEmpty(issuer) || issuer.Length > 500) return Bad<IdpView>(SsoGuards.Invalid, protocol == "Oidc" ? "Enter the issuer address (https://...)" : "Enter the identity provider's entityID");
            string? clientId = null, ssoUrl = null;
            if (protocol == "Oidc")
            {
                if (!Uri.TryCreate(issuer, UriKind.Absolute, out var iu) || iu.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(iu.UserInfo)) return Bad<IdpView>(SsoGuards.Invalid, "The issuer must be an https address");
                clientId = r.ClientId?.Trim();
                if (string.IsNullOrEmpty(clientId) || clientId.Length > 300) return Bad<IdpView>(SsoGuards.Invalid, "Enter the client id (application id) the identity provider gave this app");
            }
            else
            {
                ssoUrl = r.SsoUrl?.Trim();
                if (string.IsNullOrEmpty(ssoUrl) || ssoUrl.Length > 1000 || !Uri.TryCreate(ssoUrl, UriKind.Absolute, out var su) || su.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(su.UserInfo))
                    return Bad<IdpView>(SsoGuards.Invalid, "Enter the identity provider's single sign-on address (https://...)");
            }
            var groupClaim = string.IsNullOrWhiteSpace(r.GroupClaim) ? "groups" : r.GroupClaim.Trim();
            if (groupClaim.Length > 200) return Bad<IdpView>(SsoGuards.Invalid, "The group claim name is at most 200 characters");
            var skew = r.ClockSkewSeconds ?? 120;
            if (skew is < 0 or > 300) return Bad<IdpView>(SsoGuards.Invalid, "The clock skew allowed is 0 to 300 seconds");
            if (r.DefaultWorkspaceId is { Length: > 0 } wid && !await db.Set<Workspaces>().AnyAsync(w => w.Id == wid && w.ArchivedAt == null, ct)) return Bad<IdpView>(SsoGuards.Invalid, "Choose one of this organisation's workspaces for people who sign in");
            if (await db.Set<TenantIdentityProviders>().IgnoreQueryFilters().AnyAsync(p => p.Issuer == issuer && p.TenantId != Tenant, ct))
                return Bad<IdpView>(SsoGuards.IssuerTaken, "That issuer is already used by another organisation's connection");

            var p = await db.Set<TenantIdentityProviders>().SingleOrDefaultAsync(ct);
            object? before = null; string action;
            if (p is null)
            {
                p = new TenantIdentityProviders { Protocol = protocol, DisplayName = name, Issuer = issuer, ClientId = clientId, SsoUrl = ssoUrl, GroupClaim = groupClaim, ClockSkewSeconds = skew, DefaultWorkspaceId = string.IsNullOrEmpty(r.DefaultWorkspaceId) ? null : r.DefaultWorkspaceId, CreatedByUserId = actor.UserId, CreatedAt = Now, TenantId = Tenant };
                db.Set<TenantIdentityProviders>().Add(p); action = "Create";
            }
            else
            {
                if (VersionMismatch(expectedVersion, p.Version)) return ServiceResult<IdpView>.Conflict(p.ToConflictBody());
                if (p.Status == "Active" && (p.Protocol != protocol || p.Issuer != issuer)) return Bad<IdpView>(SsoGuards.WrongState, "Turn the connection off before changing its protocol or issuer");
                if (p.Issuer != issuer && p.Issuer is not null && await db.Set<Users>().AnyAsync(u => u.IdpIssuer == p.Issuer, ct))
                    return Bad<IdpView>(SsoGuards.WrongState, "People have already signed in through the current issuer, and changing it would unlink them all");
                before = await ViewAsync(p, ct);
                p.Protocol = protocol; p.DisplayName = name; p.Issuer = issuer; p.ClientId = clientId; p.SsoUrl = ssoUrl; p.GroupClaim = groupClaim; p.ClockSkewSeconds = skew;
                p.DefaultWorkspaceId = string.IsNullOrEmpty(r.DefaultWorkspaceId) ? null : r.DefaultWorkspaceId; p.LastChangedByUserId = actor.UserId; p.LastChangedAt = Now; p.Version++; action = "Update";
            }
            await FileAuditAsync(db, p, actor, ProviderEntity, p.Id, action, before, await ViewAsync(p, ct), ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
        }, ct);

    /// <summary>Files the audit row in the tenant's sign-in workspace (the tenant has none of its own), so the tenant's auditors read it.</summary>
    private async Task FileAuditAsync(ReleaseDbContext db, TenantIdentityProviders? p, Actor actor, string entity, string id, string action, object? before, object? after, CancellationToken ct)
    {
        var row = Audit(db, actor, null, entity, id, action, before, after);
        row.WorkspaceId = await SsoTenants.WorkspaceAsync(db, Tenant, p?.DefaultWorkspaceId, ct);
    }

    public Task<ServiceResult<IdpView>> ImportSamlMetadataAsync(string? xml, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            if (string.IsNullOrWhiteSpace(xml) || xml.Length > 500_000) return Bad<IdpView>(SsoGuards.Invalid, "Paste the identity provider's metadata XML");
            SamlProtocol.IdpMetadata md;
            try { md = SamlProtocol.ReadIdpMetadata(xml); }
            catch (SsoException ex) { return Bad<IdpView>(SsoGuards.Invalid, ex.Message); }
            if (md.SsoUrl is null) return Bad<IdpView>(SsoGuards.Invalid, "The metadata has no https single sign-on address for the HTTP-Redirect binding");
            if (md.SigningCertificates.Count == 0) return Bad<IdpView>(SsoGuards.Invalid, "The metadata carries no signing certificate");
            if (await db.Set<TenantIdentityProviders>().IgnoreQueryFilters().AnyAsync(x => x.Issuer == md.EntityId && x.TenantId != Tenant, ct)) return Bad<IdpView>(SsoGuards.IssuerTaken, "That entityID is already used by another organisation's connection");
            var p = await db.Set<TenantIdentityProviders>().SingleOrDefaultAsync(ct);
            object? before = null; string action;
            if (p is null)
            {
                p = new TenantIdentityProviders { Protocol = "Saml", DisplayName = "SAML identity provider", Issuer = md.EntityId, SsoUrl = md.SsoUrl, CreatedByUserId = actor.UserId, CreatedAt = Now, TenantId = Tenant };
                db.Set<TenantIdentityProviders>().Add(p); action = "ImportMetadata";
            }
            else
            {
                if (p.Protocol != "Saml") return Bad<IdpView>(SsoGuards.WrongState, "This connection is OpenID Connect; metadata is for a SAML connection");
                if (p.Status == "Active" && p.Issuer != md.EntityId) return Bad<IdpView>(SsoGuards.WrongState, "Turn the connection off before changing its entityID");
                if (p.Issuer != md.EntityId && p.Issuer is not null && await db.Set<Users>().AnyAsync(u => u.IdpIssuer == p.Issuer, ct)) return Bad<IdpView>(SsoGuards.WrongState, "People have already signed in through the current entityID, and changing it would unlink them all");
                before = await ViewAsync(p, ct);
                p.Issuer = md.EntityId; p.SsoUrl = md.SsoUrl; p.LastChangedByUserId = actor.UserId; p.LastChangedAt = Now; p.Version++; action = "ImportMetadata";
            }
            var added = new List<string>();
            foreach (var c in md.SigningCertificates)
            {
                if (c.NotAfter.ToUniversalTime() <= Now) continue;
                var thumb = SamlProtocol.Thumbprint(c);
                if (await db.Set<TenantIdpCertificates>().AnyAsync(x => x.ProviderId == p.Id && x.ThumbprintSha256 == thumb, ct)) continue;
                if (!AddCert(db, p, c, actor, out var _)) continue;
                added.Add(thumb);
            }
            await FileAuditAsync(db, p, actor, ProviderEntity, p.Id, action, before, new { issuer = md.EntityId, certificatesAdded = added }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
        }, ct);

    private bool AddCert(ReleaseDbContext db, TenantIdentityProviders p, System.Security.Cryptography.X509Certificates.X509Certificate2 c, Actor actor, out TenantIdpCertificates row)
    {
        row = null!;
        using var rsa = c.GetRSAPublicKey();
        if (rsa is null || rsa.KeySize < 2048) return false;
        row = new TenantIdpCertificates
        {
            ProviderId = p.Id, ThumbprintSha256 = SamlProtocol.Thumbprint(c), CertificatePem = SamlProtocol.Pem(c), Subject = c.Subject.Length > 500 ? c.Subject[..500] : c.Subject,
            NotBeforeAt = Whole(c.NotBefore.ToUniversalTime()), NotAfterAt = Whole(c.NotAfter.ToUniversalTime()), AddedByUserId = actor.UserId, AddedAt = Now, TenantId = Tenant,
        };
        db.Set<TenantIdpCertificates>().Add(row);
        return true;
    }

    private static DateTime Whole(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    // ---- certificates (rotation: add the new one, then retire the old one) ----------------------------------------------------------------

    public Task<ServiceResult<CertView>> AddCertificateAsync(string? pem, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var p = await db.Set<TenantIdentityProviders>().SingleOrDefaultAsync(ct);
            if (p is null || p.Protocol != "Saml") return Bad<CertView>(SsoGuards.NotConfigured, "Set up a SAML connection first");
            if (string.IsNullOrWhiteSpace(pem) || pem.Length > 8000) return Bad<CertView>(SsoGuards.Invalid, "Paste the identity provider's signing certificate (PEM)");
            System.Security.Cryptography.X509Certificates.X509Certificate2 c;
            try { c = SamlProtocol.ParseCertificate(pem); }
            catch (SsoException ex) { return Bad<CertView>(SsoGuards.Invalid, ex.Message); }
            if (c.NotAfter.ToUniversalTime() <= Now) return Bad<CertView>(SsoGuards.Invalid, "That certificate has already expired");
            var thumb = SamlProtocol.Thumbprint(c);
            if (await db.Set<TenantIdpCertificates>().AnyAsync(x => x.ProviderId == p.Id && x.ThumbprintSha256 == thumb, ct)) return Bad<CertView>(SsoGuards.Invalid, "That certificate is already on the list");
            if (!AddCert(db, p, c, actor, out var row)) return Bad<CertView>(SsoGuards.Invalid, "The certificate must hold an RSA key of at least 2048 bits");
            await FileAuditAsync(db, p, actor, CertEntity, row.Id, "Add", null, new { thumbprint = thumb, row.Subject, notAfter = row.NotAfterAt }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<CertView>.Ok(View(row));
        }, ct);

    public Task<ServiceResult<CertView>> RetireCertificateAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var c = await db.Set<TenantIdpCertificates>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (c is null) return ServiceResult<CertView>.NotFound("Certificate");
            if (VersionMismatch(expectedVersion, c.Version)) return ServiceResult<CertView>.Conflict(c.ToConflictBody());
            if (c.Status == "Retired") return ServiceResult<CertView>.Ok(View(c));
            var p = await db.Set<TenantIdentityProviders>().SingleAsync(x => x.Id == c.ProviderId, ct);
            if (p.Status == "Active" && p.Protocol == "Saml" && !await db.Set<TenantIdpCertificates>().AnyAsync(x => x.ProviderId == p.Id && x.Status == "Active" && x.Id != c.Id, ct))
                return Bad<CertView>(SsoGuards.NoCertificate, "This is the only trusted certificate of an active connection: add the new certificate first, then retire this one");
            c.Status = "Retired"; c.RetiredAt = Now; c.RetiredByUserId = actor.UserId; c.Version++;
            await FileAuditAsync(db, p, actor, CertEntity, c.Id, "Retire", new { thumbprint = c.ThumbprintSha256 }, new { retired = true }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<CertView>.Ok(View(c));
        }, ct);

    // ---- the OIDC client secret (write-only) ------------------------------------------------------------------------------------------

    public Task<ServiceResult<IdpView>> SetOidcSecretAsync(string? secret, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var p = await db.Set<TenantIdentityProviders>().SingleOrDefaultAsync(ct);
            if (p is null || p.Protocol != "Oidc") return Bad<IdpView>(SsoGuards.NotConfigured, "Set up an OpenID Connect connection first");
            if (string.IsNullOrWhiteSpace(secret) || secret.Length > 2000) return Bad<IdpView>(SsoGuards.Invalid, "Paste the client secret the identity provider gave this app");
            await credentials.SetAsync(Tenant, secret.Trim(), ct);
            p.SecretSetAt = Now; p.LastChangedByUserId = actor.UserId; p.LastChangedAt = Now; p.Version++;
            await FileAuditAsync(db, p, actor, SecretEntity, p.Id, "Set", null, new { set = true }, ct);   // never the value
            await db.SaveChangesAsync(ct);
            return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
        }, ct);

    public Task<ServiceResult<IdpView>> ClearOidcSecretAsync(Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var p = await db.Set<TenantIdentityProviders>().SingleOrDefaultAsync(ct);
            if (p is null) return ServiceResult<IdpView>.NotFound("Connection");
            var had = await credentials.ClearAsync(Tenant, ct);
            p.SecretSetAt = null; p.LastChangedByUserId = actor.UserId; p.LastChangedAt = Now; p.Version++;
            await FileAuditAsync(db, p, actor, SecretEntity, p.Id, "Cleared", null, new { had }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
        }, ct);

    // ---- on, off, enforced ---------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<IdpView>> ActivateAsync(Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        string? issuer; string protocol;
        await using (var peek = await OpenAsync(ct))
        {
            var p0 = await peek.Set<TenantIdentityProviders>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (p0 is null) return Bad<IdpView>(SsoGuards.NotConfigured, "Set up the connection first");
            issuer = p0.Issuer; protocol = p0.Protocol;
        }
        if (protocol == "Oidc")   // fail fast, here and readable, not at the first person's sign-in
        {
            try { await oidc.CheckAsync(issuer!, ct); }
            catch (SsoException ex) { return Bad<IdpView>(SsoGuards.DiscoveryFailed, "The issuer did not answer as an OpenID Connect provider: " + ex.Message); }
        }
        return await RunAsync(async db =>
        {
            var p = await db.Set<TenantIdentityProviders>().SingleAsync(ct);
            if (VersionMismatch(expectedVersion, p.Version)) return ServiceResult<IdpView>.Conflict(p.ToConflictBody());
            if (p.Status == "Active") return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
            if (p.Protocol == "Saml" && !await db.Set<TenantIdpCertificates>().AnyAsync(c => c.ProviderId == p.Id && c.Status == "Active", ct))
                return Bad<IdpView>(SsoGuards.NoCertificate, "Add the identity provider's signing certificate (or import its metadata) first");
            var before = await ViewAsync(p, ct);
            p.Status = "Active"; p.LastChangedByUserId = actor.UserId; p.LastChangedAt = Now; p.Version++;
            await FileAuditAsync(db, p, actor, ProviderEntity, p.Id, "Activate", before, await ViewAsync(p, ct), ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
        }, ct);
    }

    public Task<ServiceResult<IdpView>> DisableAsync(Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var p = await db.Set<TenantIdentityProviders>().SingleOrDefaultAsync(ct);
            if (p is null) return ServiceResult<IdpView>.NotFound("Connection");
            if (VersionMismatch(expectedVersion, p.Version)) return ServiceResult<IdpView>.Conflict(p.ToConflictBody());
            if (p.Status != "Active") return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
            var before = await ViewAsync(p, ct);
            p.Status = "Disabled"; p.EnforceSso = false; p.LastChangedByUserId = actor.UserId; p.LastChangedAt = Now; p.Version++;   // enforcement needs an active connection: off with it, so nobody is locked out
            await FileAuditAsync(db, p, actor, ProviderEntity, p.Id, "Disable", before, await ViewAsync(p, ct), ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
        }, ct);

    public Task<ServiceResult<IdpView>> SetEnforceAsync(bool enforce, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var p = await db.Set<TenantIdentityProviders>().SingleOrDefaultAsync(ct);
            if (p is null) return ServiceResult<IdpView>.NotFound("Connection");
            if (VersionMismatch(expectedVersion, p.Version)) return ServiceResult<IdpView>.Conflict(p.ToConflictBody());
            if (p.EnforceSso == enforce) return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
            if (enforce)
            {
                if (p.Status != "Active") return Bad<IdpView>(SsoGuards.WrongState, "Turn the connection on before enforcing it");
                // Lockout guard: the person enforcing must already be signed in through this very connection, or enforcement could leave nobody able to sign in.
                if (!await db.Set<Users>().AnyAsync(u => u.Id == actor.UserId && u.IdpIssuer == p.Issuer && u.IsActive, ct))
                    return Bad<IdpView>(SsoGuards.LockoutRisk, "Sign in once through this connection yourself before enforcing it, so you cannot be locked out");
            }
            var before = await ViewAsync(p, ct);
            p.EnforceSso = enforce; p.LastChangedByUserId = actor.UserId; p.LastChangedAt = Now; p.Version++;
            await FileAuditAsync(db, p, actor, ProviderEntity, p.Id, enforce ? "Enforce" : "Unenforce", before, await ViewAsync(p, ct), ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<IdpView>.Ok(await ViewAsync(p, ct));
        }, ct);

    // ---- group to role ---------------------------------------------------------------------------------------------------------------

    public Task<ServiceResult<MappingView>> SetMappingAsync(string? group, string? role, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            group = group?.Trim();
            if (string.IsNullOrEmpty(group) || group.Length > 255) return Bad<MappingView>(SsoGuards.Invalid, "Enter the group exactly as the identity provider sends it (1 to 255 characters)");
            if (role is null || !Roles.All.Contains(role)) return Bad<MappingView>(SsoGuards.Invalid, "Choose a role: " + string.Join(", ", Roles.All));
            var m = await db.Set<TenantGroupRoleMappings>().SingleOrDefaultAsync(x => x.ExternalGroup == group, ct);
            object? before = null; string action;
            if (m is null) { m = new TenantGroupRoleMappings { ExternalGroup = group, Role = role, CreatedByUserId = actor.UserId, CreatedAt = Now, TenantId = Tenant }; db.Set<TenantGroupRoleMappings>().Add(m); action = "Add"; }
            else if (m.Role == role) return ServiceResult<MappingView>.Ok(View(m));
            else { before = View(m); m.Role = role; m.Version++; action = "Change"; }
            var p = await db.Set<TenantIdentityProviders>().AsNoTracking().SingleOrDefaultAsync(ct);
            await FileAuditAsync(db, p, actor, MappingEntity, m.Id, action, before, View(m), ct);
            await db.SaveChangesAsync(ct);
            await ResyncAsync(db, p, "mapping " + action.ToLowerInvariant(), ct);
            return ServiceResult<MappingView>.Ok(View(m));
        }, ct);

    public Task<ServiceResult<bool>> DeleteMappingAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var m = await db.Set<TenantGroupRoleMappings>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (m is null) return ServiceResult<bool>.NotFound("Mapping");
            if (VersionMismatch(expectedVersion, m.Version)) return ServiceResult<bool>.Conflict(m.ToConflictBody());
            var p = await db.Set<TenantIdentityProviders>().AsNoTracking().SingleOrDefaultAsync(ct);
            await FileAuditAsync(db, p, actor, MappingEntity, m.Id, "Remove", View(m), null, ct);
            db.Set<TenantGroupRoleMappings>().Remove(m);
            await db.SaveChangesAsync(ct);
            await ResyncAsync(db, p, "mapping remove", ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    /// <summary>A mapping changed: every provisioned person's access follows it, in this transaction and audited.</summary>
    private async Task ResyncAsync(ReleaseDbContext db, TenantIdentityProviders? p, string reason, CancellationToken ct)
    {
        var ws = await SsoTenants.WorkspaceAsync(db, Tenant, p?.DefaultWorkspaceId, ct);
        if (ws is null) return;
        var ids = await db.Set<ScimUsers>().Select(s => s.UserId).ToListAsync(ct);
        var ended = await ScimRoleSync.RecomputeAsync(db, Tenant, ws, ids, Now, reason, ct);
        await db.SaveChangesAsync(ct);
        foreach (var u in ended) evictor?.Evict(u, "access removed by a group-to-role change");
    }

    // ---- SCIM tokens -----------------------------------------------------------------------------------------------------------------------

    public Task<ServiceResult<CreatedScimToken>> CreateScimTokenAsync(string? name, DateTime? expiresAt, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            if (limits is not null && await limits.CheckFeatureAsync(db, Tenant, ReleaseMgmt.Domain.Billing.PlanFeatures.Scim, "SCIM provisioning", ct) is { } noScim) return Bad<CreatedScimToken>(noScim.Guard, noScim.Message);   // REOS-203
            name = (name ?? "").Trim();
            if (name.Length is 0 or > 100) return Bad<CreatedScimToken>(SsoGuards.Invalid, "Name the token (1 to 100 characters), such as \"Entra provisioning\"");
            if (expiresAt is { } e && e <= Now) return Bad<CreatedScimToken>(SsoGuards.Invalid, "The expiry must be in the future");
            var secret = ScimTokenPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var t = new ScimTokens { Name = name, TokenPrefix = secret[..8], TokenSha256 = HashToken(secret), ExpiresAt = expiresAt?.ToUniversalTime(), CreatedByUserId = actor.UserId, CreatedAt = Now, TenantId = Tenant };
            db.Set<ScimTokens>().Add(t);
            var p = await db.Set<TenantIdentityProviders>().AsNoTracking().SingleOrDefaultAsync(ct);
            await FileAuditAsync(db, p, actor, TokenEntity, t.Id, "Create", null, new { t.Name, t.TokenPrefix, expiresAt = t.ExpiresAt }, ct);   // never the token, never its hash
            await db.SaveChangesAsync(ct);
            return ServiceResult<CreatedScimToken>.Ok(new(View(t), secret));
        }, ct);

    public Task<ServiceResult<ScimTokenView>> RevokeScimTokenAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var t = await db.Set<ScimTokens>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (t is null) return ServiceResult<ScimTokenView>.NotFound("SCIM token");
            if (VersionMismatch(expectedVersion, t.Version)) return ServiceResult<ScimTokenView>.Conflict(t.ToConflictBody());
            if (t.RevokedAt is null)
            {
                t.RevokedAt = Now; t.RevokedByUserId = actor.UserId; t.Version++;
                var p = await db.Set<TenantIdentityProviders>().AsNoTracking().SingleOrDefaultAsync(ct);
                await FileAuditAsync(db, p, actor, TokenEntity, t.Id, "Revoke", new { t.Name, t.TokenPrefix }, new { revoked = true }, ct);
                await db.SaveChangesAsync(ct);
            }
            return ServiceResult<ScimTokenView>.Ok(View(t));
        }, ct);

    /// <summary>The provider of a tenant, host-wide (the sign-in entry points know the tenant by its slug before anyone is signed in).</summary>
    public async Task<(TenantIdentityProviders Provider, string? Secret)?> ActiveProviderAsync(string tenantId, CancellationToken ct = default)
    {
        using var _ = TenantScope.Enter(tenantId);
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var p = await db.Set<TenantIdentityProviders>().AsNoTracking().SingleOrDefaultAsync(x => x.Status == "Active", ct);
        return p is null ? null : (p, p.Protocol == "Oidc" ? await credentials.GetAsync(tenantId, ct) : null);
    }

    public async Task<List<System.Security.Cryptography.X509Certificates.X509Certificate2>> TrustedCertificatesAsync(string providerId, string tenantId, CancellationToken ct = default)
    {
        using var _ = TenantScope.Enter(tenantId);
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var rows = await db.Set<TenantIdpCertificates>().AsNoTracking().Where(c => c.ProviderId == providerId && c.Status == "Active").ToListAsync(ct);
        return [.. rows.Select(r => SamlProtocol.ParseCertificate(r.CertificatePem))];
    }

    /// <summary>True when the person belongs to a tenant whose single sign-in is enforced: every other way in is refused for them (dev sign-in, the host's shared OIDC).</summary>
    public async Task<bool> IsEnforcedForEmailAsync(string email, CancellationToken ct = default)
    {
        using var _ = TenantScope.HostWide();
        using var __ = WorkspaceScope.HostWide();
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await (from u in db.Set<Users>() join p in db.Set<TenantIdentityProviders>() on u.TenantId equals p.TenantId where u.Email == email && p.EnforceSso && p.Status == "Active" select 1).AnyAsync(ct);
    }
}

/// <summary>The current row as a 409 body: never a secret, never a hash.</summary>
internal static class SsoRows
{
    public static object ToConflictBody(this TenantIdentityProviders p) => new { p.Id, p.Protocol, p.Status, p.DisplayName, p.Issuer, p.EnforceSso, p.Version };
    public static object ToConflictBody(this TenantIdpCertificates c) => new { c.Id, thumbprint = c.ThumbprintSha256, c.Status, c.Version };
    public static object ToConflictBody(this TenantGroupRoleMappings m) => new { m.Id, m.ExternalGroup, m.Role, m.Version };
    public static object ToConflictBody(this ScimTokens t) => new { t.Id, t.Name, t.TokenPrefix, t.Version, revoked = t.RevokedAt is not null };
}
