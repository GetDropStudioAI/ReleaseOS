using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Residency;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Provisioning;

/// <summary>REOS-221: <c>Provisioning:Enabled</c> (default false: a self-hosted install has one tenant and no endpoint answers). The operator of a SaaS stack switches it on.</summary>
public sealed record ProvisioningOptions(bool Enabled)
{
    public static ProvisioningOptions From(IConfiguration c) => new(c.GetValue("Provisioning:Enabled", false));
}

public static class ProvisioningGuards
{
    public const string Disabled = "ProvisioningDisabled", NotOperator = "NotOperator", InvalidInput = "InvalidInput", Region = "InvalidRegion", WrongStack = "WrongRegionStack", Taken = "SlugTaken", EmailTaken = "EmailTaken", Residency = "ResidencyViolation";
}

/// <summary>What a provisioned tenant looks like to its operator: the tenant, where it lives and the places its data, backups and logs resolve to (empty when residency is off).</summary>
public sealed record ProvisionedTenant(string Id, string Name, string Slug, string Region, string WorkspaceId, string AdminEmail, bool ResidencyEnforced, IReadOnlyDictionary<string, string> Places);

/// <summary>One tenant as the operator lists it. <see cref="ServedHere"/> is false when residency is on and the tenant's region is not this stack's (it must never be written here).</summary>
public sealed record TenantListing(string Id, string Name, string Slug, string Region, string Status, bool ServedHere);

/// <summary>
/// REOS-221: tenant provisioning with a region (Q-204a, Q-204f). <c>POST /api/v1/tenants</c> (the operator: an administrator of the default tenant, <c>Provisioning:Enabled</c>) creates a tenant, its first workspace and its first
/// administrator in one transaction, with a region of <c>us</c> or <c>eu</c> that is stored on the row and never changes (trigger <c>trg_Tenant_RegionFixed</c>). With <c>Residency:Enabled</c> the stack refuses a tenant of another
/// region (<see cref="ResidencyPolicy.EnsureServedHere"/> after pinning), because this stack's database would then hold the other region's data; the operator creates it on the stack of that region. The tenant's data, backup and log
/// folders are created through <see cref="ResidencyPolicy.PathFor"/> only, so a path that leaves the region is refused before anything is written. Every step is audited in the new tenant.
/// </summary>
public sealed partial class TenantProvisioningService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ProvisioningOptions options, ResidencyPolicy residency, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    // Kept in fields of their own: ProvisionAsync builds a ReleaseTypeService and ListAsync opens a context (CS9107: the constructor parameters are also passed to the base).
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private readonly TimeProvider _time = time;
    private readonly IRealtimePublisher? _realtime = realtime;

    public static readonly string[] Regions = ["us", "eu"];
    public const int MaxNameLength = 100, MaxSlugLength = 40;

    // The slug is the tenant's folder name and the first workspace's URL segment: lower case letters, digits and hyphens, starting and ending with a letter or digit.
    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")] private static partial Regex SlugShape();
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")] private static partial Regex EmailShape();

    private static ServiceResult<T> Bad<T>(string guard, string message) => ServiceResult<T>.Fail(new GuardFailure(guard, message));

    /// <summary>The caller must have checked that the person is the operator (an administrator of the default tenant); the service checks the switch, the region and the stack.</summary>
    public async Task<ServiceResult<ProvisionedTenant>> ProvisionAsync(string? name, string? slug, string? region, string? adminEmail, string? adminName, Actor actor, CancellationToken ct = default)
    {
        if (!options.Enabled) return Bad<ProvisionedTenant>(ProvisioningGuards.Disabled, "Tenant provisioning is switched off on this host (Provisioning:Enabled)");
        name = (name ?? "").Trim(); slug = (slug ?? "").Trim().ToLowerInvariant(); region = (region ?? "").Trim().ToLowerInvariant();
        adminEmail = (adminEmail ?? "").Trim(); adminName = (adminName ?? "").Trim();
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl)) return Bad<ProvisionedTenant>(ProvisioningGuards.InvalidInput, $"Enter a name of at most {MaxNameLength} characters");
        if (slug.Length is 0 or > MaxSlugLength || !SlugShape().IsMatch(slug)) return Bad<ProvisionedTenant>(ProvisioningGuards.InvalidInput, $"A short name is lower case letters, digits and hyphens, at most {MaxSlugLength} characters, such as acme-eu");
        if (!Regions.Contains(region)) return Bad<ProvisionedTenant>(ProvisioningGuards.Region, "Choose a region: US or EU. It is fixed when the tenant is created");
        if (adminEmail.Length is 0 or > 200 || !EmailShape().IsMatch(adminEmail)) return Bad<ProvisionedTenant>(ProvisioningGuards.InvalidInput, "Enter the email address of the tenant's first administrator");
        if (adminName.Length is 0 or > 100 || adminName.Any(char.IsControl)) return Bad<ProvisionedTenant>(ProvisioningGuards.InvalidInput, "Enter the first administrator's name (at most 100 characters)");
        if (slug == TenantIds.Default || slug == WorkspaceIds.Default) return Bad<ProvisionedTenant>(ProvisioningGuards.Taken, $"The short name “{slug}” is reserved");

        // The residency guard first: this stack only ever creates tenants of its own region, and the message names where the other one is made.
        if (residency.Enabled && region != residency.StackRegion)
            return Bad<ProvisionedTenant>(ProvisioningGuards.WrongStack, $"This is the {residency.StackRegion.ToUpperInvariant()} stack. A {region.ToUpperInvariant()} tenant is created on the {region.ToUpperInvariant()} stack, so its data, backups and logs never leave {region.ToUpperInvariant()}");

        var tenantId = Ids.New(); var workspaceId = Ids.New(); var userId = Ids.New();
        Dictionary<string, string> places = [];
        if (residency.Enabled)
        {
            try
            {
                residency.Pin(tenantId, region);
                residency.EnsureServedHere(tenantId);
                // Resolve all three places before any row is written: a path that leaves the region throws here and nothing exists.
                foreach (var kind in new[] { ResidencyKind.Data, ResidencyKind.Backups, ResidencyKind.Logs }) places[kind.ToString()] = residency.PathFor(tenantId, kind);
            }
            catch (ResidencyViolationException ex) { return Bad<ProvisionedTenant>(ProvisioningGuards.Residency, ex.Message); }
        }

        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        var result = await RunAsync(async db =>
        {
            if (await db.Set<Tenants>().IgnoreQueryFilters().AnyAsync(t => t.Slug == slug || t.Id == slug, ct) || await db.Set<Workspaces>().IgnoreQueryFilters().AnyAsync(w => w.Slug == slug || w.Id == slug, ct))
                return Bad<ProvisionedTenant>(ProvisioningGuards.Taken, $"The short name “{slug}” is already used on this server. Choose another");
            if (await db.Set<Users>().IgnoreQueryFilters().AnyAsync(u => u.Email == adminEmail, ct))
                return Bad<ProvisionedTenant>(ProvisioningGuards.EmailTaken, "That email address already belongs to a person on this server. Use another address for the tenant's first administrator");
            var now = Now;
            db.Set<Tenants>().Add(new Tenants { Id = tenantId, Name = name, Slug = slug, Status = "Active", CreatedAt = now, Region = region });
            db.Set<Workspaces>().Add(new Workspaces { Id = workspaceId, Name = name, Slug = slug, Region = region.ToUpperInvariant(), CreatedAt = now, TenantId = tenantId });
            db.Set<Users>().Add(new Users { Id = userId, Email = adminEmail, DisplayName = adminName, Role = Roles.RTE, TenantId = tenantId });
            db.Set<WorkspaceMembers>().Add(new WorkspaceMembers { WorkspaceId = workspaceId, UserId = userId, Role = Roles.RTE, AddedAt = now, TenantId = tenantId });
            void Stamp(AuditEvents a) { a.WorkspaceId = workspaceId; a.TenantId = tenantId; }
            Stamp(Audit(db, actor, null, "Tenant", tenantId, "Provision", null, new { name, slug, region, workspaceId, residencyEnforced = residency.Enabled }));
            Stamp(Audit(db, actor, null, "Workspace", workspaceId, "Create", null, new { name, slug, region, tenantId }));
            Stamp(Audit(db, actor, null, "WorkspaceMember", userId, "Add", null, new { workspaceId, role = Roles.RTE, firstAdministrator = true }));
            await db.SaveChangesAsync(ct);
            // Folders last, inside the transaction's success path: a failure to create one rolls the rows back (the exception leaves RunAsync, which disposes the transaction).
            foreach (var dir in places.Values) Directory.CreateDirectory(dir);
            return ServiceResult<ProvisionedTenant>.Ok(new(tenantId, name, slug, region, workspaceId, adminEmail, residency.Enabled, places));
        }, ct);
        if (result.IsOk) await new ReleaseTypeService(_dbf, _time, _realtime).SeedAsync(workspaceId, ct);   // a new workspace starts with Beta, CERT, PenTest Cert and Production (REOS-116)
        return result;
    }

    /// <summary>Every tenant on this stack with its region. The operator's view; <c>ServedHere</c> is false for a tenant of another region (which the start-up guard and the audit refuse).</summary>
    public async Task<List<TenantListing>> ListAsync(CancellationToken ct = default)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var rows = await db.Set<Tenants>().IgnoreQueryFilters().AsNoTracking().OrderBy(t => t.Name).ToListAsync(ct);
        return rows.Select(t => new TenantListing(t.Id, t.Name, t.Slug, t.Region, t.Status, !residency.Enabled || t.Region == residency.StackRegion)).ToList();
    }

    /// <summary>The (id, region) of every tenant row: what <see cref="ResidencyPolicy.EnforceStoredTenants"/> and the configuration audit read.</summary>
    public static async Task<List<(string Id, string Region)>> StoredRegionsAsync(ReleaseDbContext db, CancellationToken ct = default)
        => (await db.Set<Tenants>().IgnoreQueryFilters().AsNoTracking().Select(t => new { t.Id, t.Region }).ToListAsync(ct)).Select(t => (t.Id, t.Region)).ToList();
}
