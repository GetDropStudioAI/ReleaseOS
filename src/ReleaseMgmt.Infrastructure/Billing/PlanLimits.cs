using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Billing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Billing;

/// <summary>
/// REOS-203: the plan's limits, asked by the services that ADD something (a workspace, a builder) inside their own transaction. A refusal is a 422 with the limit, what is used and the way up (an upgrade, or buying seats),
/// never a silent failure; a limit never switches off something already in use (Q-203d). With <c>Billing:Enabled</c> off (the default) nothing is limited.
/// </summary>
public interface IPlanLimits
{
    Task<GuardFailure?> CheckNewWorkspaceAsync(ReleaseDbContext db, string tenantId, CancellationToken ct);
    /// <summary>May <paramref name="userId"/> (null: a person who does not exist yet) hold <paramref name="newRole"/> in a workspace of the tenant? A role that is not a builder role is always free.</summary>
    /// <summary>Is the feature (<see cref="PlanFeatures"/>) part of the tenant's plan? <paramref name="what"/> names it for the message ("Single sign-on").</summary>
    Task<GuardFailure?> CheckFeatureAsync(ReleaseDbContext db, string tenantId, string feature, string what, CancellationToken ct);
    Task<GuardFailure?> CheckBuilderSeatAsync(ReleaseDbContext db, string tenantId, string? userId, string newRole, CancellationToken ct);
}

public sealed class PlanLimits(BillingOptions options, TimeProvider time) : IPlanLimits
{
    private async Task<SubscriptionFacts?> FactsAsync(ReleaseDbContext db, string tenantId, CancellationToken ct)
    {
        var sub = await db.Set<TenantSubscriptions>().IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId).OrderBy(s => s.Status == "Canceled").ThenByDescending(s => s.CreatedAt).FirstOrDefaultAsync(ct);
        if (sub is null) return null;
        var addOns = await db.Set<TenantAddOns>().IgnoreQueryFilters().AsNoTracking().Where(a => a.SubscriptionId == sub.Id && a.Status == "Active").Select(a => a.ModuleKey).ToListAsync(ct);
        return new(sub.PlanKey, sub.Status, sub.TrialEndsAt, sub.GraceEndsAt, sub.PeriodEndsAt, sub.PendingPlanKey, sub.PendingChangeAt, sub.ExtraBuilderSeats, addOns);
    }

    public async Task<GuardFailure?> CheckNewWorkspaceAsync(ReleaseDbContext db, string tenantId, CancellationToken ct)
    {
        if (!options.Enabled) return null;
        var now = time.GetUtcNow().UtcDateTime;
        var facts = await FactsAsync(db, tenantId, ct);
        var limit = PlanRules.WorkspaceLimit(options, facts, now);
        var used = await db.Set<Workspaces>().IgnoreQueryFilters().CountAsync(w => w.TenantId == tenantId && w.ArchivedAt == null, ct);
        return used < limit ? null : LimitMessages.Workspaces(options, PlanRules.Effective(options, facts, now), used, limit, true);
    }

    public async Task<GuardFailure?> CheckFeatureAsync(ReleaseDbContext db, string tenantId, string feature, string what, CancellationToken ct)
    {
        if (!options.Enabled) return null;
        var now = time.GetUtcNow().UtcDateTime;
        var facts = await FactsAsync(db, tenantId, ct);
        return PlanRules.HasFeature(options, facts, now, feature) ? null : LimitMessages.Feature(options, PlanRules.Effective(options, facts, now), feature, what);
    }

    public async Task<GuardFailure?> CheckBuilderSeatAsync(ReleaseDbContext db, string tenantId, string? userId, string newRole, CancellationToken ct)
    {
        if (!options.Enabled || !SubscriptionService.IsBuilderRole(newRole)) return null;
        var now = time.GetUtcNow().UtcDateTime;
        var facts = await FactsAsync(db, tenantId, ct);
        var limit = PlanRules.BuilderSeatLimit(options, facts, now);
        var used = await SubscriptionService.CountBuildersAsync(db, tenantId, ct);
        if (userId is not null)
        {
            // someone who already holds a builder role in the tenant already has a seat: a second workspace does not cost a second seat
            var has = await (from m in db.Set<WorkspaceMembers>().IgnoreQueryFilters()
                             join w in db.Set<Workspaces>().IgnoreQueryFilters() on m.WorkspaceId equals w.Id
                             join u in db.Set<Users>().IgnoreQueryFilters() on m.UserId equals u.Id
                             where m.UserId == userId && w.TenantId == tenantId && w.ArchivedAt == null && u.IsActive && SubscriptionService.BuilderRoles.Contains(m.Role) select 1).AnyAsync(ct);
            if (has) return null;
        }
        if (used < limit) return null;
        var plan = PlanRules.Effective(options, facts, now);
        var canBuy = PlanRules.HoldsPlan(PlanRules.PhaseOf(facts, now)) && plan.ExtraSeatAnnualCents > 0;
        return LimitMessages.Seats(options, plan, used, limit, canBuy);
    }
}

/// <summary>The module entitlements service reads the plan (D57): with billing off, every module is allowed as before; with it on, the tenant's subscription decides (<see cref="PlanRules.Module"/>).</summary>
public sealed class PlanModuleEntitlements(IDbContextFactory<ReleaseDbContext> dbf, BillingOptions options, TimeProvider time) : IModuleEntitlements
{
    public async Task<ModuleEntitlement> CheckAsync(string workspaceId, string moduleKey, CancellationToken ct = default)
    {
        if (!options.Enabled) return new(true, PlanSources.Default);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var tenant = await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.TenantId).SingleOrDefaultAsync(ct);
        if (tenant is null) return new(false, PlanSources.Plan, "That workspace does not exist");
        var sub = await db.Set<TenantSubscriptions>().IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenant).OrderBy(s => s.Status == "Canceled").ThenByDescending(s => s.CreatedAt).FirstOrDefaultAsync(ct);
        SubscriptionFacts? facts = null;
        if (sub is not null)
        {
            var addOns = await db.Set<TenantAddOns>().IgnoreQueryFilters().AsNoTracking().Where(a => a.SubscriptionId == sub.Id && a.Status == "Active").Select(a => a.ModuleKey).ToListAsync(ct);
            facts = new(sub.PlanKey, sub.Status, sub.TrialEndsAt, sub.GraceEndsAt, sub.PeriodEndsAt, sub.PendingPlanKey, sub.PendingChangeAt, sub.ExtraBuilderSeats, addOns);
        }
        return PlanRules.Module(options, facts, time.GetUtcNow().UtcDateTime, moduleKey);
    }
}

/// <summary>Reads <c>Billing:*</c>. A list the configuration gives replaces the default list (never appends to it); a missing section means the provisional defaults. A configuration that cannot work stops the start.</summary>
public static class BillingConfig
{
    public static BillingOptions From(IConfiguration config)
    {
        var section = config.GetSection("Billing");
        var o = new BillingOptions();
        section.Bind(o);                                         // scalars, and the lists as written (Bind appends to a list that has items, so the lists start empty)
        var d = BillingOptions.Default();
        if (o.Plans.Count == 0) o.Plans = d.Plans;
        if (!section.GetSection("AddOns").Exists()) o.AddOns = d.AddOns;
        if (!section.GetSection("CreditPacks").Exists()) o.CreditPacks = d.CreditPacks;
        var problems = o.Problems();
        if (problems.Count > 0) throw new InvalidOperationException("Billing configuration is not usable: " + string.Join("; ", problems));
        return o;
    }
}
