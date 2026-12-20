using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Sso;

public sealed record SsoUser(string UserId, string Email, string DisplayName, string Role, bool Created);

/// <summary>
/// Turns an identity a tenant's own provider vouched for into an account of that tenant, or refuses (REOS-200). The rules, each with a reason code the sign-in page shows:
/// <list type="bullet">
/// <item><b>The tenant is the connection's, never the identity's.</b> An account is found by issuer + subject inside the tenant; an email that belongs to an account of another tenant is refused (<c>identity-conflict</c>,
/// the same answer whoever holds it); the database refuses a bound identity of one tenant on an account of another as well (trg_Sso_Identity_Tenant*).</item>
/// <item><b>A role only from the tenant's group-to-role table.</b> The groups the provider sent, plus the groups it pushed over SCIM, are looked up in <c>TenantGroupRoleMappings</c>; no match is <c>no-role</c> and nothing is created.
/// There is no default role.</item>
/// <item><b>A removed person stays removed.</b> A person the provider deprovisioned (SCIM inactive), or an account an administrator deactivated, is refused (<c>deactivated</c>); sign-in never reactivates it.</item>
/// <item>An existing account with no identity bound yet is adopted only when the provider vouches for the address (a verified OIDC email, a SAML assertion from the tenant's own provider, or a SCIM-provisioned person).</item>
/// </list>
/// Every account change bumps Version and writes one audit row in the same transaction. Call inside <c>TenantScope.Enter(tenant)</c>.
/// </summary>
public sealed class SsoIdentityResolver(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private static ServiceResult<SsoUser> Refuse(string reason, string message) => ServiceResult<SsoUser>.Fail(new GuardFailure(reason, message));

    public Task<ServiceResult<SsoUser>> ResolveAsync(string tenantId, string? defaultWorkspaceId, ExternalIdentity id, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var tenant = await db.Set<Tenants>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == tenantId, ct);
            if (tenant is null || tenant.Status != "Active") return Refuse(SsoReasons.Unavailable, "The organisation's access is suspended");
            var ws = await SsoTenants.WorkspaceAsync(db, tenantId, defaultWorkspaceId, ct);
            if (ws is null) return Refuse(SsoReasons.Unavailable, "The organisation has no workspace to sign in to");
            var email = id.Email?.Trim();
            if (string.IsNullOrEmpty(email) || email.Length > 320 || !email.Contains('@')) return Refuse(SsoReasons.NoEmail, "The identity provider returned no email address");
            var now = Now;

            var user = await db.Set<Users>().SingleOrDefaultAsync(u => u.TenantId == tenantId && u.IdpIssuer == id.Issuer && u.IdpSubject == id.Subject, ct);
            var bind = false;
            if (user is null)
            {
                if (await CrossTenantLookup.EmailTakenAsync(_dbf, email, exceptTenant: tenantId, ct: ct))   // Email is COLLATE NOCASE
                    return Refuse(SsoReasons.IdentityConflict, "This email address belongs to another account");
                user = await db.Set<Users>().SingleOrDefaultAsync(u => u.TenantId == tenantId && u.Email == email, ct);
                if (user is not null)
                {
                    if (user.IdpSubject is not null) return Refuse(SsoReasons.IdentityConflict, "This email address belongs to another identity");
                    var provisioned = await db.Set<ScimUsers>().AnyAsync(s => s.UserId == user.Id, ct);
                    if (!id.EmailVerified && !provisioned) return Refuse(SsoReasons.EmailUnverified, "The identity provider does not confirm this email address");
                    bind = true;
                }
            }
            else if (!string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase) && await CrossTenantLookup.EmailTakenAsync(_dbf, email, exceptUserId: user.Id, ct: ct))
                return Refuse(SsoReasons.IdentityConflict, "Your email address at the identity provider belongs to another account");

            var scim = user is null ? null : await db.Set<ScimUsers>().SingleOrDefaultAsync(s => s.UserId == user.Id, ct);
            if (scim is { Active: false }) return Refuse(SsoReasons.Deactivated, "The identity provider has removed this person");
            if (user is { IsActive: false } && scim is null) return Refuse(SsoReasons.Deactivated, "This account is deactivated");

            var map = await TenantRoles.MapAsync(db, tenantId, ct);
            var keys = id.Groups.ToList();
            if (user is not null)
                keys.AddRange(await (from m in db.Set<ScimGroupMembers>() join g in db.Set<ScimGroups>() on m.GroupId equals g.Id where m.UserId == user.Id && g.TenantId == tenantId select g.DisplayName).ToListAsync(ct));
            if (user is not null)
                keys.AddRange(await (from m in db.Set<ScimGroupMembers>() join g in db.Set<ScimGroups>() on m.GroupId equals g.Id where m.UserId == user.Id && g.TenantId == tenantId && g.ExternalId != null select g.ExternalId!).ToListAsync(ct));
            var role = TenantRoles.Resolve(keys, map);
            if (role is null) return Refuse(SsoReasons.NoRole, "Your account has no role in this app: none of your groups is mapped to one");

            var name = string.IsNullOrWhiteSpace(id.Name) ? email : id.Name.Trim();
            if (name.Length > 200) name = name[..200];
            if (user is null)
            {
                user = new Users { Id = Ids.New(), Email = email, DisplayName = name, Role = role, TenantId = tenantId, IdpIssuer = id.Issuer, IdpSubject = id.Subject };
                db.Set<Users>().Add(user);
                WorkspaceService.Join(db, user, ws, role, now);
                ScimRoleSync.Audit(db, ws, "User", user.Id, "SsoProvision", null, new { user.Email, user.DisplayName, user.Role, issuer = id.Issuer }, now, "sso", user.Id);
                await db.SaveChangesAsync(ct);
                return ServiceResult<SsoUser>.Ok(new(user.Id, user.Email, user.DisplayName, role, true));
            }

            var before = new Dictionary<string, object?>(); var after = new Dictionary<string, object?>();
            if (bind) { user.IdpIssuer = id.Issuer; user.IdpSubject = id.Subject; after["IdentityBound"] = id.Issuer; }
            if (user.Role != role) { before["Role"] = user.Role; after["Role"] = role; user.Role = role; }
            if (user.DisplayName != name) { before["DisplayName"] = user.DisplayName; after["DisplayName"] = name; user.DisplayName = name; }
            if (!string.Equals(user.Email, email, StringComparison.Ordinal)) { before["Email"] = user.Email; after["Email"] = email; user.Email = email; }
            if (!user.IsActive) { before["IsActive"] = false; after["IsActive"] = true; user.IsActive = true; }   // a SCIM person who had no role yet, and now has one
            await ScimRoleSync.EnsureMembershipAsync(db, user, ws, role, now, ct);
            if (after.Count > 0)
            {
                user.Version++;
                ScimRoleSync.Audit(db, ws, "User", user.Id, "SsoSignInUpdate", before.Count > 0 ? before : null, after, now, "sso", user.Id);
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<SsoUser>.Ok(new(user.Id, user.Email, user.DisplayName, role, false));
        }, ct);
}
