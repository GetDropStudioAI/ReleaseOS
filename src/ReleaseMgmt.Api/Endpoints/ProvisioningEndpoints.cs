using System.Security.Claims;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Provisioning;

namespace ReleaseMgmt.Api.Endpoints;

public sealed record ProvisionTenantRequest(string? Name, string? Slug, string? Region, string? AdminEmail, string? AdminName);

/// <summary>
/// REOS-221: provisioning a tenant with a region. The operator's only: an administrator (RTE or Release Manager) of the default tenant, 403 <c>NotOperator</c> for anyone else (the same convention as the legal holds, REOS-205), and the host
/// must have <c>Provisioning:Enabled</c> (422 <c>ProvisioningDisabled</c> otherwise). No endpoint changes a tenant's region: the database refuses it too. 422 with <c>{guard, message}</c> when refused.
/// </summary>
public static class ProvisioningEndpoints
{
    private static Actor Who(ClaimsPrincipal u) => new(u.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim"));
    private static bool IsOperator => TenantScope.Current == TenantIds.Default;
    private static IResult NotOperator() => Results.Json(new { guard = ProvisioningGuards.NotOperator, message = "Tenants are created by the operator of this installation only" }, statusCode: StatusCodes.Status403Forbidden);

    public static void MapProvisioning(this RouteGroupBuilder api)
    {
        // GET /tenants/regions -> { enabled, regions: [{id,label}], stackRegion?, operator } : what the create form needs; any administrator may ask, only the operator sees enabled = true
        api.MapGet("/tenants/regions", (ProvisioningOptions o, ReleaseMgmt.Infrastructure.Residency.ResidencyPolicy r) => Results.Ok(new
        {
            enabled = o.Enabled && IsOperator,
            regions = TenantProvisioningService.Regions.Select(x => new { id = x, label = x.ToUpperInvariant() }),
            stackRegion = r.Enabled ? r.StackRegion : null,
        })).RequireAuthorization(Policies.Admin);
        api.MapGet("/tenants", async (TenantProvisioningService s, CancellationToken ct) => IsOperator ? Results.Ok(await s.ListAsync(ct)) : NotOperator()).RequireAuthorization(Policies.Admin);
        api.MapPost("/tenants", async (ProvisionTenantRequest r, ClaimsPrincipal u, TenantProvisioningService s, CancellationToken ct) =>
            !IsOperator ? NotOperator() : (await s.ProvisionAsync(r.Name, r.Slug, r.Region, r.AdminEmail, r.AdminName, Who(u), ct)).ToHttp()).RequireAuthorization(Policies.Admin);
    }
}
