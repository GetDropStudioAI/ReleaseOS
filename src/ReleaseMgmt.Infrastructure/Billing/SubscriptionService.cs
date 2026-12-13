using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Billing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Ai;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Sso;

namespace ReleaseMgmt.Infrastructure.Billing;

public sealed record PlanView(string Key, string Name, string Summary, int Rank, int MaxWorkspaces, int IncludedBuilderSeats, IReadOnlyList<string> Features, IReadOnlyList<string> IncludedModules,
    long AnnualPriceCents, long MonthlyPriceCents, long ExtraSeatAnnualCents, long ExtraSeatMonthlyCents, bool SelfService);
public sealed record AddOnPriceView(string ModuleKey, string Name, string Summary, long AnnualPriceCents, long MonthlyPriceCents);
public sealed record CreditPackView(string Key, string Name, long Credits, long PriceCents);

/// <summary>The published price list: configuration, rendered. No sign-in is needed to read it (D57: prices are published).</summary>
public sealed record PriceList(string Currency, int TrialDays, int GraceDays, bool TrialIncludesAddOns, bool BillingEnabled, IReadOnlyList<PlanView> Plans, IReadOnlyList<AddOnPriceView> AddOns,
    IReadOnlyList<CreditPackView> CreditPacks, IReadOnlyList<string> Notes);

public sealed record SubscriptionView(string Id, string PlanKey, string PlanName, string Status, string Phase, string BillingInterval, int ExtraBuilderSeats, DateTime? TrialEndsAt, DateTime? PeriodEndsAt,
    DateTime? GraceEndsAt, string? PendingPlanKey, string? PendingPlanName, DateTime? PendingChangeAt, DateTime? CanceledAt, int Version);
public sealed record UsageView(int WorkspacesUsed, int WorkspaceLimit, int BuilderSeatsUsed, int BuilderSeatLimit, int IncludedBuilderSeats, int ExtraBuilderSeats);
public sealed record PlanOption(PlanView Plan, bool Current, string Change, string? Blocked);
public sealed record AddOnView(string ModuleKey, string Name, bool Active, bool IncludedByPlan, bool Entitled, string? Reason, long AnnualPriceCents, long MonthlyPriceCents, bool Purchasable);
public sealed record InvoiceView(string Id, string Reference, string Kind, string? ItemKey, string? WorkspaceName, string Description, long AmountCents, string Currency, string Status, DateTime IssuedAt, DateTime? PaidAt);
public sealed record WorkspaceRef(string Id, string Name);
public sealed record BillingSummary(bool BillingEnabled, string Provider, string Currency, string TenantId, string TenantName, SubscriptionView? Subscription, string Phase, PlanView EffectivePlan, UsageView Usage,
    IReadOnlyList<PlanOption> PlanOptions, IReadOnlyList<AddOnView> AddOns, IReadOnlyList<CreditPackView> CreditPacks, IReadOnlyList<InvoiceView> Invoices, IReadOnlyList<WorkspaceRef> Workspaces,
    bool CanStartTrial, int TrialDays, int GraceDays, string Now);

public sealed record BillingWebhookResult(bool Verified, string? Status, string? Outcome, string? TenantId = null, bool UnknownSubscription = false);
public sealed record ReconcileReport(int Checked, int Repaired, IReadOnlyList<string> Repairs);
public sealed record MaintenanceReport(int ScheduledChangesApplied, int ModulesSwitchedOff, IReadOnlyList<string> Blocked);

/// <summary>
/// REOS-203 (D57): the tenant's subscription: start a trial, subscribe, change plan (upgrade now, downgrade at the end of the paid period and only if what is in use fits), buy builder seats, add or cancel an add-on module,
/// buy an AI credit pack, cancel; apply the provider's events; reconcile with the provider; and keep the modules each workspace has switched on in line with what the plan allows. The provider is behind
/// <see cref="IBillingProvider"/> (sandbox only in this build). Every change is one transaction with an audit row (CLAUDE.md rule 3) and a Version bump (If-Match); the tenant is the signed-in person's own
/// (<see cref="TenantScope"/>), never named by the request. Money is integer cents. A provider failure is a readable 422, never swallowed and never half-applied: the provider is called first and the rows are written only
/// when it said yes, so a declined card leaves nothing behind. A limit only ever stops an ADDITION; nothing already in use is switched off by it (Q-203d).
/// </summary>
public sealed class SubscriptionService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, BillingOptions options, IBillingProvider provider, AiAllowanceService? ai = null, IRealtimePublisher? realtime = null)
    : ServiceBase(dbf, time, realtime)
{
    public const string SubEntity = "Subscription", AddOnEntity = "SubscriptionAddOn", InvoiceEntity = "BillingInvoice", EventEntity = "BillingEvent";
    private static readonly string[] Builder = [Roles.RTE, Roles.ReleaseManager, Roles.GovernanceOfficer];
    private readonly IRealtimePublisher? _realtime = realtime;

    private static ServiceResult<T> Bad<T>(string guard, string message) => ServiceResult<T>.Fail(new GuardFailure(guard, message));
    private static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static int Cents(long c) => checked((int)c);

    public static bool IsBuilderRole(string role) => Builder.Contains(role);
    public static IReadOnlyList<string> BuilderRoles => Builder;

    // ---- tenant and state -------------------------------------------------------------------------------------------------------------

    private async Task<string> TenantAsync(CancellationToken ct)
    {
        if (TenantScope.Current is { } t) return t;
        await using var db = await OpenAsync(ct);
        var ws = Memberships.WorkspaceOf(db);
        return await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.Id == ws).Select(w => w.TenantId).SingleOrDefaultAsync(ct) ?? TenantIds.Default;
    }

    private static SubscriptionFacts Facts(TenantSubscriptions s, IEnumerable<TenantAddOns> addOns) =>
        new(s.PlanKey, s.Status, s.TrialEndsAt, s.GraceEndsAt, s.PeriodEndsAt, s.PendingPlanKey, s.PendingChangeAt, s.ExtraBuilderSeats, [.. addOns.Where(a => a.Status == "Active").Select(a => a.ModuleKey)]);

    private async Task<(TenantSubscriptions? Sub, List<TenantAddOns> AddOns)> LiveAsync(ReleaseDbContext db, string tenant, CancellationToken ct)
    {
        var sub = await db.Set<TenantSubscriptions>().SingleOrDefaultAsync(s => s.TenantId == tenant && s.Status != SubscriptionStatuses.Canceled, ct);
        var addOns = sub is null ? [] : await db.Set<TenantAddOns>().Where(a => a.SubscriptionId == sub.Id && a.Status == "Active").ToListAsync(ct);
        return (sub, addOns);
    }

    /// <summary>The facts of the tenant's live subscription, for the entitlement check and the limits. Null: none. Reads with no query filter on purpose (the tenant is named).</summary>
    public async Task<SubscriptionFacts?> FactsOfTenantAsync(string tenantId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var sub = await db.Set<TenantSubscriptions>().IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Status != SubscriptionStatuses.Canceled, ct)
            ?? await db.Set<TenantSubscriptions>().IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId).OrderByDescending(s => s.CreatedAt).FirstOrDefaultAsync(ct);   // a canceled one still says "canceled"
        if (sub is null) return null;
        var addOns = await db.Set<TenantAddOns>().IgnoreQueryFilters().AsNoTracking().Where(a => a.SubscriptionId == sub.Id && a.Status == "Active").ToListAsync(ct);
        return Facts(sub, addOns);
    }

    public static async Task<(int Workspaces, int Builders)> UsageOfAsync(ReleaseDbContext db, string tenantId, CancellationToken ct)
    {
        var ws = await db.Set<Workspaces>().IgnoreQueryFilters().CountAsync(w => w.TenantId == tenantId && w.ArchivedAt == null, ct);
        var builders = await CountBuildersAsync(db, tenantId, ct);
        return (ws, builders);
    }

    /// <summary>Builder seats in use: people (active accounts) who are an RTE, Release Manager or Governance Officer in at least one workspace of the tenant. Approvers and viewers are free (D57).</summary>
    public static Task<int> CountBuildersAsync(ReleaseDbContext db, string tenantId, CancellationToken ct) =>
        (from m in db.Set<WorkspaceMembers>().IgnoreQueryFilters()
         join u in db.Set<Users>().IgnoreQueryFilters() on m.UserId equals u.Id
         join w in db.Set<Workspaces>().IgnoreQueryFilters() on m.WorkspaceId equals w.Id
         where w.TenantId == tenantId && w.ArchivedAt == null && u.IsActive && Builder.Contains(m.Role)
         select m.UserId).Distinct().CountAsync(ct);

    private async Task FileAuditAsync(ReleaseDbContext db, string tenant, Actor? actor, string entity, string id, string action, object? before, object? after, CancellationToken ct)
    {
        var row = Audit(db, actor, null, entity, id, action, before, after);
        row.WorkspaceId = await SsoTenants.WorkspaceAsync(db, tenant, null, ct);
        row.TenantId = tenant;
    }

    // ---- views ------------------------------------------------------------------------------------------------------------------------

    private static PlanView View(PlanDefinition p) => new(p.Key, p.Name, p.Summary, p.Rank, p.MaxWorkspaces, p.IncludedBuilderSeats, p.Features, p.IncludedModules, p.AnnualPriceCents, p.MonthlyPriceCents,
        p.ExtraSeatAnnualCents, p.ExtraSeatMonthlyCents, p.SelfService);

    private SubscriptionView? View(TenantSubscriptions? s, DateTime now) => s is null ? null : new(s.Id, s.PlanKey, options.Plan(s.PlanKey)?.Name ?? s.PlanKey, s.Status, PlanRules.PhaseOf(Facts(s, []), now).ToString(), s.BillingInterval,
        s.ExtraBuilderSeats, s.TrialEndsAt, s.PeriodEndsAt, s.GraceEndsAt, s.PendingPlanKey, s.PendingPlanKey is null ? null : options.Plan(s.PendingPlanKey)?.Name ?? s.PendingPlanKey, s.PendingChangeAt, s.CanceledAt, s.Version);

    /// <summary>The published price list (no tenant, no sign-in).</summary>
    public PriceList PriceList() => new(options.Currency, options.TrialDays, options.GraceDays, options.TrialIncludesAddOns, options.Enabled,
        [.. options.Plans.OrderBy(p => p.Rank).Select(View)],
        [.. options.AddOns.Select(a => new AddOnPriceView(a.ModuleKey, ModuleCatalog.Find(a.ModuleKey)?.Name ?? a.ModuleKey, ModuleCatalog.Find(a.ModuleKey)?.Summary ?? "", a.AnnualPriceCents, a.MonthlyPriceCents))],
        [.. options.CreditPacks.Select(k => new CreditPackView(k.Key, k.Name, k.Credits, k.PriceCents))],
        ["Approvers and viewers are always free. Only release managers, RTEs and governance officers use a builder seat.",
         "Core release governance is on every plan and is never metered. AI is the one metered feature: an included allowance, then credit packs.",
         "Prices are annual unless marked monthly, in " + options.Currency + ", and exclude tax. They are provisional and may change before general availability."]);

    public async Task<BillingSummary> GetAsync(CancellationToken ct = default)
    {
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        await using var db = await OpenAsync(ct);
        var now = Now;
        var (sub, addOns) = await LiveAsync(db, tenant, ct);
        var last = sub ?? await db.Set<TenantSubscriptions>().AsNoTracking().Where(s => s.TenantId == tenant).OrderByDescending(s => s.CreatedAt).FirstOrDefaultAsync(ct);
        var facts = last is null ? null : Facts(last, last.Id == sub?.Id ? addOns : []);
        var phase = PlanRules.PhaseOf(facts, now);
        var plan = PlanRules.Effective(options, facts, now);
        var (wsUsed, builders) = await UsageOfAsync(db, tenant, ct);
        var usage = new UsageView(wsUsed, PlanRules.WorkspaceLimit(options, facts, now), builders, PlanRules.BuilderSeatLimit(options, facts, now), plan.IncludedBuilderSeats, PlanRules.HoldsPlan(phase) ? facts!.ExtraBuilderSeats : 0);
        var held = PlanRules.HoldsPlan(phase) ? options.Plan(last!.PlanKey) : null;
        var planOptions = options.Plans.OrderBy(p => p.Rank).Select(p => new PlanOption(View(p), held?.Key == p.Key, ChangeKind(held, p), BlockedReason(held, p, wsUsed, builders, facts))).ToList();
        var addOnViews = options.AddOns.Select(a =>
        {
            var def = ModuleCatalog.Find(a.ModuleKey);
            var ent = PlanRules.Module(options, facts, now, a.ModuleKey);
            return new AddOnView(a.ModuleKey, def?.Name ?? a.ModuleKey, facts?.ActiveAddOns.Contains(a.ModuleKey) == true, held?.IncludedModules.Contains(a.ModuleKey) == true, ent.Allowed, ent.Allowed ? null : ent.Reason, a.AnnualPriceCents, a.MonthlyPriceCents,
                phase is PlanPhase.Trial or PlanPhase.Active && held?.IncludedModules.Contains(a.ModuleKey) != true);
        }).ToList();
        var invoices = last is null ? [] : await (from i in db.Set<BillingInvoices>().AsNoTracking() where i.SubscriptionId == last.Id orderby i.IssuedAt descending, i.Id select i).Take(25).ToListAsync(ct);
        var wsNames = await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.TenantId == tenant).ToDictionaryAsync(w => w.Id, w => w.Name, ct);
        var tenantName = await db.Set<Tenants>().AsNoTracking().Where(t => t.Id == tenant).Select(t => t.Name).SingleOrDefaultAsync(ct) ?? tenant;
        var everTrialed = await db.Set<TenantSubscriptions>().AsNoTracking().AnyAsync(s => s.TenantId == tenant && s.TrialStartedAt != null, ct);
        return new BillingSummary(options.Enabled, provider.Key, options.Currency, tenant, tenantName, View(sub ?? last, now), phase.ToString(), View(plan), usage, planOptions, addOnViews, [.. options.CreditPacks.Select(k => new CreditPackView(k.Key, k.Name, k.Credits, k.PriceCents))],
            [.. invoices.Select(i => new InvoiceView(i.Id, i.ProviderInvoiceRef, i.Kind, i.ItemKey, i.TargetWorkspaceId is { } w ? wsNames.GetValueOrDefault(w, w) : null, i.Description, i.AmountCents, i.Currency, i.Status, i.IssuedAt, i.PaidAt))],
            [.. wsNames.Select(w => new WorkspaceRef(w.Key, w.Value)).OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)],
            options.Enabled && options.TrialDays > 0 && !everTrialed && sub is null, options.TrialDays, options.GraceDays, Iso(now));
    }

    private static string ChangeKind(PlanDefinition? held, PlanDefinition target) => held is null ? "subscribe" : held.Key == target.Key ? "current" : target.Rank > held.Rank ? "upgrade" : "downgrade";

    private string? BlockedReason(PlanDefinition? held, PlanDefinition target, int workspaces, int builders, SubscriptionFacts? facts)
    {
        if (!target.SelfService) return $"{target.Name} is quoted: ask for a quote";
        if (held is not null && target.Rank < held.Rank) return DowngradeBlockers(target, workspaces, builders, facts?.ExtraBuilderSeats ?? 0) is { Count: > 0 } b ? string.Join(" ", b) : null;
        return null;
    }

    /// <summary>What stops a move to a smaller plan: what is in use must fit. The person is told exactly what to remove (never a silent failure, never something switched off for them).</summary>
    private static List<string> DowngradeBlockers(PlanDefinition target, int workspaces, int builders, int extraSeats)
    {
        var why = new List<string>();
        if (workspaces > target.MaxWorkspaces) why.Add($"{target.Name} includes {target.MaxWorkspaces} workspace{(target.MaxWorkspaces == 1 ? "" : "s")} and you have {workspaces}: archive {workspaces - target.MaxWorkspaces} first.");
        var seats = target.IncludedBuilderSeats + extraSeats;
        if (builders > seats) why.Add($"{target.Name} includes {target.IncludedBuilderSeats} builder seats{(extraSeats > 0 ? $" (and you bought {extraSeats} more)" : "")} and {builders} are in use: move {builders - seats} to Viewer, remove them, or buy extra seats first.");
        return why;
    }

    // ---- trial, subscribe, change ----------------------------------------------------------------------------------------------------

    private ServiceResult<T>? Gate<T>()
    {
        if (!options.Enabled) return Bad<T>(BillingGuards.BillingOff, "Billing is not switched on for this installation (Billing:Enabled), so there is nothing to buy: every module is available.");
        return null;
    }

    private long Price(PlanDefinition p, string interval) => interval == BillingIntervals.Monthly ? p.MonthlyPriceCents : p.AnnualPriceCents;
    private static long SeatPrice(PlanDefinition p, string interval) => interval == BillingIntervals.Monthly ? p.ExtraSeatMonthlyCents : p.ExtraSeatAnnualCents;
    private static long AddOnPrice(AddOnDefinition a, string interval) => interval == BillingIntervals.Monthly ? a.MonthlyPriceCents : a.AnnualPriceCents;

    public async Task<ServiceResult<BillingSummary>> StartTrialAsync(string? planKey, Actor actor, CancellationToken ct = default)
    {
        if (Gate<BillingSummary>() is { } off) return off;
        var plan = options.Plan(planKey);
        if (plan is null) return Bad<BillingSummary>(BillingGuards.PlanUnknown, "Choose one of the plans on the price list");
        if (!plan.SelfService) return Bad<BillingSummary>(BillingGuards.SelfServiceOff, $"{plan.Name} is quoted, not bought online: ask for a quote");
        if (options.TrialDays <= 0) return Bad<BillingSummary>(BillingGuards.Invalid, "Trials are not offered on this installation");
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        var result = await RunAsync<bool>(async db =>
        {
            var (live, _) = await LiveAsync(db, tenant, ct);
            if (live is not null) return Bad<bool>(BillingGuards.HasSubscription, "Your organisation already has a plan. Change it under Billing");
            if (await db.Set<TenantSubscriptions>().AnyAsync(s => s.TenantId == tenant && s.TrialStartedAt != null, ct))
                return Bad<bool>(BillingGuards.TrialUsed, "Your organisation has already had its free trial. Choose a plan under Billing");
            var now = Now; var ends = now.AddDays(options.TrialDays);
            ProviderSubscription ps;
            try
            {
                var name = await db.Set<Tenants>().Where(t => t.Id == tenant).Select(t => t.Name).SingleAsync(ct);
                var cust = await provider.EnsureCustomerAsync(tenant, name, ct);
                ps = await provider.CreateSubscriptionAsync(new(cust.Ref, plan.Key, BillingIntervals.Annual, 0, [], ends, 0, options.Currency), ct);
            }
            catch (BillingProviderException ex) { return Bad<bool>(BillingGuards.Provider, $"The billing provider could not start the trial: {ex.Message}. Nothing was changed"); }
            var s = new TenantSubscriptions
            {
                PlanKey = plan.Key, Status = SubscriptionStatuses.Trialing, BillingInterval = BillingIntervals.Annual, TrialStartedAt = now, TrialEndsAt = ends, PeriodStartedAt = now, PeriodEndsAt = ends, ProviderKey = provider.Key,
                ProviderCustomerRef = ps.CustomerRef, ProviderSubscriptionRef = ps.Ref, CreatedByUserId = actor.UserId, CreatedAt = now, LastChangedByUserId = actor.UserId, LastChangedAt = now, TenantId = tenant,
            };
            db.Set<TenantSubscriptions>().Add(s);
            await FileAuditAsync(db, tenant, actor, SubEntity, s.Id, "StartTrial", null, new { s.PlanKey, s.Status, trialEndsAt = Iso(ends), s.Version }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return result.IsOk ? ServiceResult<BillingSummary>.Ok(await GetAsync(ct)) : result.Failed<BillingSummary>();
    }

    public async Task<ServiceResult<BillingSummary>> SubscribeAsync(string? planKey, string? interval, int extraSeats, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        if (Gate<BillingSummary>() is { } off) return off;
        interval ??= BillingIntervals.Annual;
        var plan = options.Plan(planKey);
        if (plan is null) return Bad<BillingSummary>(BillingGuards.PlanUnknown, "Choose one of the plans on the price list");
        if (!plan.SelfService) return Bad<BillingSummary>(BillingGuards.SelfServiceOff, $"{plan.Name} is quoted, not bought online: ask for a quote");
        if (!BillingIntervals.IsValid(interval)) return Bad<BillingSummary>(BillingGuards.Invalid, "Billing is Monthly or Annual");
        if (extraSeats is < 0 or > 1000) return Bad<BillingSummary>(BillingGuards.Invalid, "Extra builder seats are 0 to 1000");
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        var result = await RunAsync<bool>(async db =>
        {
            var (sub, addOns) = await LiveAsync(db, tenant, ct);
            if (VersionMismatch(expectedVersion, sub?.Version ?? 0)) return ServiceResult<bool>.Conflict(View(sub, Now)!);
            var now = Now;
            if (sub is not null && PlanRules.PhaseOf(Facts(sub, addOns), now) is PlanPhase.Active) return Bad<bool>(BillingGuards.HasSubscription, "Your organisation already has a paid plan. Use Change plan");
            if (sub is not null && sub.Status == SubscriptionStatuses.PastDue) return Bad<bool>(BillingGuards.PlanChange, "The last payment failed. Update the payment under Billing before choosing a plan");
            var (wsUsed, builders) = await UsageOfAsync(db, tenant, ct);
            if (DowngradeBlockers(plan, wsUsed, builders, extraSeats) is { Count: > 0 } blockers) return Bad<bool>(BillingGuards.PlanChange, $"{plan.Name} does not fit what is in use. {string.Join(" ", blockers)}");
            var amount = Price(plan, interval) + extraSeats * SeatPrice(plan, interval) + addOns.Sum(a => options.AddOn(a.ModuleKey) is { } d ? AddOnPrice(d, interval) : 0);
            var before = sub is null ? null : new { sub.PlanKey, sub.Status, sub.BillingInterval, sub.ExtraBuilderSeats, sub.Version };
            ProviderSubscription ps;
            try
            {
                var req = (string cust) => new ProviderSubscriptionRequest(cust, plan.Key, interval, extraSeats, [.. addOns.Select(a => a.ModuleKey)], null, amount, options.Currency);
                if (sub?.ProviderSubscriptionRef is { } sref) ps = await provider.UpdateSubscriptionAsync(sref, req(sub.ProviderCustomerRef!), ct);
                else
                {
                    var name = await db.Set<Tenants>().Where(t => t.Id == tenant).Select(t => t.Name).SingleAsync(ct);
                    var cust = await provider.EnsureCustomerAsync(tenant, name, ct);
                    ps = await provider.CreateSubscriptionAsync(req(cust.Ref), ct);
                }
            }
            catch (ProviderPaymentDeclinedException ex) { return Bad<bool>(BillingGuards.PaymentFailed, $"{ex.Message}. Your plan was not changed and you were not charged. Update the payment method and try again"); }
            catch (BillingProviderException ex) { return Bad<bool>(BillingGuards.Provider, $"The billing provider could not complete this: {ex.Message}. Nothing was changed"); }
            if (sub is null)
            {
                sub = new TenantSubscriptions { CreatedByUserId = actor.UserId, CreatedAt = now, ProviderKey = provider.Key, TenantId = tenant };
                db.Set<TenantSubscriptions>().Add(sub);
            }
            else sub.Version++;
            sub.PlanKey = plan.Key; sub.Status = SubscriptionStatuses.Active; sub.BillingInterval = interval; sub.ExtraBuilderSeats = extraSeats; sub.GraceEndsAt = null; sub.PendingPlanKey = null; sub.PendingChangeAt = null;
            sub.PeriodStartedAt = ps.CurrentPeriodStart ?? now; sub.PeriodEndsAt = ps.CurrentPeriodEnd ?? (interval == BillingIntervals.Monthly ? now.AddMonths(1) : now.AddYears(1));
            sub.ProviderCustomerRef = ps.CustomerRef; sub.ProviderSubscriptionRef = ps.Ref; sub.LastChangedByUserId = actor.UserId; sub.LastChangedAt = now;
            if (ps.FirstInvoice is { } inv) await UpsertInvoiceAsync(db, sub, tenant, inv, ct);
            await FileAuditAsync(db, tenant, actor, SubEntity, sub.Id, "Subscribe", before, new { sub.PlanKey, sub.Status, sub.BillingInterval, sub.ExtraBuilderSeats, amountCents = amount, sub.Version }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return result.IsOk ? ServiceResult<BillingSummary>.Ok(await GetAsync(ct)) : result.Failed<BillingSummary>();
    }

    public async Task<ServiceResult<BillingSummary>> ChangePlanAsync(string? planKey, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        if (Gate<BillingSummary>() is { } off) return off;
        var target = options.Plan(planKey);
        if (target is null) return Bad<BillingSummary>(BillingGuards.PlanUnknown, "Choose one of the plans on the price list");
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        string? modulesIn = null;
        var result = await RunAsync<bool>(async db =>
        {
            var (sub, addOns) = await LiveAsync(db, tenant, ct);
            if (sub is null) return Bad<bool>(BillingGuards.NoSubscription, "Your organisation has no plan yet: start a trial or subscribe");
            if (VersionMismatch(expectedVersion, sub.Version)) return ServiceResult<bool>.Conflict(View(sub, Now)!);
            var now = Now; var facts = Facts(sub, addOns); var phase = PlanRules.PhaseOf(facts, now);
            if (phase is PlanPhase.Grace or PlanPhase.Lapsed) return Bad<bool>(BillingGuards.PlanChange, "The last payment failed. Update the payment under Billing before changing the plan");
            if (phase == PlanPhase.TrialEnded) return Bad<bool>(BillingGuards.PlanChange, "Your trial has ended. Subscribe to a plan to continue");
            var current = options.Plan(sub.PlanKey) ?? options.Floor;
            if (target.Key == sub.PlanKey)
            {
                if (sub.PendingPlanKey is null) return ServiceResult<bool>.Ok(true);   // already on it, nothing pending: nothing to record
                var beforeP = new { sub.PendingPlanKey, sub.PendingChangeAt, sub.Version };
                sub.PendingPlanKey = null; sub.PendingChangeAt = null; sub.Version++; sub.LastChangedByUserId = actor.UserId; sub.LastChangedAt = now;
                await FileAuditAsync(db, tenant, actor, SubEntity, sub.Id, "CancelPlanChange", beforeP, new { sub.PlanKey, sub.Version }, ct);
                await db.SaveChangesAsync(ct);
                return ServiceResult<bool>.Ok(true);
            }
            if (!target.SelfService) return Bad<bool>(BillingGuards.SelfServiceOff, $"{target.Name} is quoted, not bought online: ask for a quote");
            var (wsUsed, builders) = await UsageOfAsync(db, tenant, ct);
            var before = new { sub.PlanKey, sub.PendingPlanKey, sub.PendingChangeAt, sub.Version };
            if (target.Rank > current.Rank)
            {
                // Upgrade: now, charged the difference of the price list (Q-203e: not prorated by days), the provider first.
                var charge = phase == PlanPhase.Trial ? 0 : Math.Max(0, Price(target, sub.BillingInterval) - Price(current, sub.BillingInterval) + sub.ExtraBuilderSeats * (SeatPrice(target, sub.BillingInterval) - SeatPrice(current, sub.BillingInterval)));
                try
                {
                    var ps = await provider.UpdateSubscriptionAsync(sub.ProviderSubscriptionRef!, new(sub.ProviderCustomerRef!, target.Key, sub.BillingInterval, sub.ExtraBuilderSeats, [.. addOns.Select(a => a.ModuleKey)], phase == PlanPhase.Trial ? sub.TrialEndsAt : null, charge, options.Currency), ct);
                    if (ps.FirstInvoice is { } inv) await UpsertInvoiceAsync(db, sub, tenant, inv, ct);
                }
                catch (ProviderPaymentDeclinedException ex) { return Bad<bool>(BillingGuards.PaymentFailed, $"{ex.Message}. Your plan was not changed and you were not charged. Update the payment method and try again"); }
                catch (BillingProviderException ex) { return Bad<bool>(BillingGuards.Provider, $"The billing provider could not complete this: {ex.Message}. Nothing was changed"); }
                sub.PlanKey = target.Key; sub.PendingPlanKey = null; sub.PendingChangeAt = null;
                sub.Version++; sub.LastChangedByUserId = actor.UserId; sub.LastChangedAt = now;
                await FileAuditAsync(db, tenant, actor, SubEntity, sub.Id, "Upgrade", before, new { sub.PlanKey, chargeCents = charge, sub.Version }, ct);
            }
            else
            {
                if (DowngradeBlockers(target, wsUsed, builders, sub.ExtraBuilderSeats) is { Count: > 0 } blockers) return Bad<bool>(BillingGuards.PlanChange, $"Moving to {target.Name} is not possible yet. {string.Join(" ", blockers)}");
                if (phase == PlanPhase.Trial)
                {
                    try { await provider.UpdateSubscriptionAsync(sub.ProviderSubscriptionRef!, new(sub.ProviderCustomerRef!, target.Key, sub.BillingInterval, sub.ExtraBuilderSeats, [.. addOns.Select(a => a.ModuleKey)], sub.TrialEndsAt, 0, options.Currency), ct); }
                    catch (BillingProviderException ex) { return Bad<bool>(BillingGuards.Provider, $"The billing provider could not complete this: {ex.Message}. Nothing was changed"); }
                    sub.PlanKey = target.Key; sub.Version++; sub.LastChangedByUserId = actor.UserId; sub.LastChangedAt = now;
                    await FileAuditAsync(db, tenant, actor, SubEntity, sub.Id, "Downgrade", before, new { sub.PlanKey, sub.Version }, ct);
                }
                else
                {
                    sub.PendingPlanKey = target.Key; sub.PendingChangeAt = sub.PeriodEndsAt ?? now;
                    sub.Version++; sub.LastChangedByUserId = actor.UserId; sub.LastChangedAt = now;
                    await FileAuditAsync(db, tenant, actor, SubEntity, sub.Id, "SchedulePlanChange", before, new { sub.PlanKey, sub.PendingPlanKey, pendingChangeAt = Iso(sub.PendingChangeAt.Value), sub.Version }, ct);
                }
            }
            modulesIn = tenant;
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (result.IsOk && modulesIn is not null) await SwitchOffUnentitledModulesAsync(tenant, null, ct);
        return result.IsOk ? ServiceResult<BillingSummary>.Ok(await GetAsync(ct)) : result.Failed<BillingSummary>();
    }

    public async Task<ServiceResult<BillingSummary>> SetExtraSeatsAsync(int extraSeats, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        if (Gate<BillingSummary>() is { } off) return off;
        if (extraSeats is < 0 or > 1000) return Bad<BillingSummary>(BillingGuards.Invalid, "Extra builder seats are 0 to 1000");
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        var result = await RunAsync<bool>(async db =>
        {
            var (sub, addOns) = await LiveAsync(db, tenant, ct);
            if (sub is null) return Bad<bool>(BillingGuards.NoSubscription, "Your organisation has no plan yet: start a trial or subscribe");
            if (VersionMismatch(expectedVersion, sub.Version)) return ServiceResult<bool>.Conflict(View(sub, Now)!);
            var now = Now; var phase = PlanRules.PhaseOf(Facts(sub, addOns), now);
            if (phase is not (PlanPhase.Trial or PlanPhase.Active)) return Bad<bool>(BillingGuards.PlanChange, "Builder seats can be bought on a trial or a paid plan that is in good standing");
            if (extraSeats == sub.ExtraBuilderSeats) return ServiceResult<bool>.Ok(true);
            var plan = options.Plan(sub.PlanKey) ?? options.Floor;
            var (_, builders) = await UsageOfAsync(db, tenant, ct);
            if (builders > plan.IncludedBuilderSeats + extraSeats) return Bad<bool>(BillingGuards.PlanChange, $"{builders} builder seats are in use, so you cannot go below {Math.Max(0, builders - plan.IncludedBuilderSeats)} extra seats. Move people to Viewer or remove them first");
            var delta = extraSeats - sub.ExtraBuilderSeats;
            var before = new { sub.ExtraBuilderSeats, sub.Version };
            if (delta > 0 && phase == PlanPhase.Active)
            {
                try { await ChargeAsync(db, sub, tenant, "Seats", null, null, $"{delta} extra builder seat{(delta == 1 ? "" : "s")}, {plan.Name}", delta * SeatPrice(plan, sub.BillingInterval), ct); }
                catch (ProviderPaymentDeclinedException ex) { return Bad<bool>(BillingGuards.PaymentFailed, $"{ex.Message}. No seats were added and you were not charged"); }
                catch (BillingProviderException ex) { return Bad<bool>(BillingGuards.Provider, $"The billing provider could not complete this: {ex.Message}. Nothing was changed"); }
            }
            sub.ExtraBuilderSeats = extraSeats; sub.Version++; sub.LastChangedByUserId = actor.UserId; sub.LastChangedAt = now;
            await FileAuditAsync(db, tenant, actor, SubEntity, sub.Id, "SetExtraSeats", before, new { sub.ExtraBuilderSeats, sub.Version }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return result.IsOk ? ServiceResult<BillingSummary>.Ok(await GetAsync(ct)) : result.Failed<BillingSummary>();
    }

    public async Task<ServiceResult<BillingSummary>> CancelSubscriptionAsync(Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        if (Gate<BillingSummary>() is { } off) return off;
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        var result = await RunAsync<bool>(async db =>
        {
            var (sub, addOns) = await LiveAsync(db, tenant, ct);
            if (sub is null) return Bad<bool>(BillingGuards.NoSubscription, "Your organisation has no plan to cancel");
            if (VersionMismatch(expectedVersion, sub.Version)) return ServiceResult<bool>.Conflict(View(sub, Now)!);
            try { if (sub.ProviderSubscriptionRef is { } r) await provider.CancelSubscriptionAsync(r, ct); }
            catch (BillingProviderException ex) { return Bad<bool>(BillingGuards.Provider, $"The billing provider could not cancel: {ex.Message}. Nothing was changed"); }
            CancelLocally(db, sub, addOns, actor.UserId, Now);
            await FileAuditAsync(db, tenant, actor, SubEntity, sub.Id, "Cancel", new { sub.PlanKey, Version = sub.Version - 1 }, new { sub.Status, sub.Version }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (result.IsOk) await SwitchOffUnentitledModulesAsync(tenant, actor, ct);
        return result.IsOk ? ServiceResult<BillingSummary>.Ok(await GetAsync(ct)) : result.Failed<BillingSummary>();
    }

    private static void CancelLocally(ReleaseDbContext db, TenantSubscriptions sub, List<TenantAddOns> addOns, string? by, DateTime now)
    {
        sub.Status = SubscriptionStatuses.Canceled; sub.CanceledAt = now; sub.PendingPlanKey = null; sub.PendingChangeAt = null; sub.GraceEndsAt = null;
        sub.Version++; sub.LastChangedByUserId = by; sub.LastChangedAt = now;
        foreach (var a in addOns) { a.Status = "Canceled"; a.CanceledAt = now; a.Version++; a.LastChangedByUserId = by; a.LastChangedAt = now; }
    }

    // ---- add-ons and credit packs -----------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<BillingSummary>> AddAddOnAsync(string? moduleKey, Actor actor, CancellationToken ct = default)
    {
        if (Gate<BillingSummary>() is { } off) return off;
        var price = options.AddOn(moduleKey);
        if (price is null || ModuleCatalog.Find(moduleKey) is not { } def) return Bad<BillingSummary>(BillingGuards.AddOn, "That is not an add-on module on the price list");
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        var result = await RunAsync<bool>(async db =>
        {
            var (sub, addOns) = await LiveAsync(db, tenant, ct);
            if (sub is null) return Bad<bool>(BillingGuards.NoSubscription, "Your organisation has no plan yet: start a trial or subscribe, then add the module");
            var now = Now; var phase = PlanRules.PhaseOf(Facts(sub, addOns), now);
            if (phase is not (PlanPhase.Trial or PlanPhase.Active)) return Bad<bool>(BillingGuards.AddOn, "Add-ons can be added to a trial or a paid plan that is in good standing. Fix the plan under Billing first");
            var plan = options.Plan(sub.PlanKey) ?? options.Floor;
            if (plan.IncludedModules.Contains(def.Key)) return Bad<bool>(BillingGuards.AddOn, $"The {def.Name} is already part of the {plan.Name} plan");
            if (addOns.Any(a => a.ModuleKey == def.Key)) return ServiceResult<bool>.Ok(true);   // already added: nothing to record
            if (phase == PlanPhase.Active)
            {
                try { await ChargeAsync(db, sub, tenant, "AddOn", def.Key, null, $"{def.Name}, {sub.BillingInterval.ToLowerInvariant()}", AddOnPrice(price, sub.BillingInterval), ct); }
                catch (ProviderPaymentDeclinedException ex) { return Bad<bool>(BillingGuards.PaymentFailed, $"{ex.Message}. The {def.Name} was not added and you were not charged"); }
                catch (BillingProviderException ex) { return Bad<bool>(BillingGuards.Provider, $"The billing provider could not complete this: {ex.Message}. Nothing was changed"); }
            }
            var a = new TenantAddOns { SubscriptionId = sub.Id, ModuleKey = def.Key, AddedByUserId = actor.UserId, AddedAt = now, LastChangedByUserId = actor.UserId, LastChangedAt = now, TenantId = tenant };
            db.Set<TenantAddOns>().Add(a);
            await FileAuditAsync(db, tenant, actor, AddOnEntity, a.Id, "Add", null, new { moduleKey = def.Key, phase = phase.ToString(), priceCents = phase == PlanPhase.Active ? AddOnPrice(price, sub.BillingInterval) : 0 }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return result.IsOk ? ServiceResult<BillingSummary>.Ok(await GetAsync(ct)) : result.Failed<BillingSummary>();
    }

    public async Task<ServiceResult<BillingSummary>> CancelAddOnAsync(string? moduleKey, Actor actor, CancellationToken ct = default)
    {
        if (Gate<BillingSummary>() is { } off) return off;
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        var result = await RunAsync<bool>(async db =>
        {
            var (sub, addOns) = await LiveAsync(db, tenant, ct);
            var a = addOns.SingleOrDefault(x => x.ModuleKey == moduleKey);
            if (sub is null || a is null) return ServiceResult<bool>.NotFound("add-on");
            var now = Now;
            a.Status = "Canceled"; a.CanceledAt = now; a.Version++; a.LastChangedByUserId = actor.UserId; a.LastChangedAt = now;
            await FileAuditAsync(db, tenant, actor, AddOnEntity, a.Id, "Cancel", new { moduleKey = a.ModuleKey, status = "Active" }, new { a.Status }, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (result.IsOk) await SwitchOffUnentitledModulesAsync(tenant, actor, ct);
        return result.IsOk ? ServiceResult<BillingSummary>.Ok(await GetAsync(ct)) : result.Failed<BillingSummary>();
    }

    public async Task<ServiceResult<BillingSummary>> BuyCreditPackAsync(string? packKey, string? workspaceId, Actor actor, CancellationToken ct = default)
    {
        if (Gate<BillingSummary>() is { } off) return off;
        var pack = options.Pack(packKey);
        if (pack is null) return Bad<BillingSummary>(BillingGuards.CreditPack, "That is not a credit pack on the price list");
        if (string.IsNullOrWhiteSpace(workspaceId)) return Bad<BillingSummary>(BillingGuards.CreditPack, "Choose the workspace the credits are for (AI credits are per workspace)");
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        string? grantRef = null;
        var result = await RunAsync<bool>(async db =>
        {
            var (sub, addOns) = await LiveAsync(db, tenant, ct);
            if (sub is null) return Bad<bool>(BillingGuards.NoSubscription, "Your organisation has no plan yet: subscribe, add the AI module, then buy credits");
            var now = Now; var facts = Facts(sub, addOns);
            if (PlanRules.PhaseOf(facts, now) is not PlanPhase.Active) return Bad<bool>(BillingGuards.CreditPack, "Credit packs can be bought on a paid plan that is in good standing. Fix the plan under Billing first");
            var ent = PlanRules.Module(options, facts, now, ModuleKeys.Ai);
            if (!ent.Allowed) return Bad<bool>(BillingGuards.CreditPack, ent.Reason ?? "The AI module is not part of your plan: add it under Billing first");
            if (!await db.Set<Workspaces>().IgnoreQueryFilters().AnyAsync(w => w.Id == workspaceId && w.TenantId == tenant && w.ArchivedAt == null, ct)) return ServiceResult<bool>.NotFound("workspace");
            ProviderInvoice inv;
            try { inv = await provider.CreateInvoiceAsync(new(sub.ProviderSubscriptionRef!, "CreditPack", pack.Key, pack.Name, pack.PriceCents, options.Currency), ct); }
            catch (ProviderPaymentDeclinedException ex) { return Bad<bool>(BillingGuards.PaymentFailed, $"{ex.Message}. The credits were not added and you were not charged"); }
            catch (BillingProviderException ex) { return Bad<bool>(BillingGuards.Provider, $"The billing provider could not complete this: {ex.Message}. Nothing was changed"); }
            var row = await UpsertInvoiceAsync(db, sub, tenant, inv with { ItemKey = pack.Key }, ct, workspaceId);
            if (inv.Status == ProviderInvoiceStatuses.Failed) { await db.SaveChangesAsync(ct); return Bad<bool>(BillingGuards.PaymentFailed, "The payment for the credit pack failed, so no credits were added. Update the payment method and try again"); }
            await FileAuditAsync(db, tenant, actor, InvoiceEntity, row.Id, "CreditPackPurchased", null, new { pack = pack.Key, credits = pack.Credits, workspaceId, row.Status, priceCents = pack.PriceCents }, ct);
            await db.SaveChangesAsync(ct);
            if (row.Status == "Paid") grantRef = row.ProviderInvoiceRef;
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!result.IsOk) return result.Failed<BillingSummary>();
        if (grantRef is not null)
        {
            var granted = await GrantCreditsAsync(grantRef, ct);
            if (!granted.IsOk) return granted.Failed<BillingSummary>();   // the invoice is paid and recorded; reconciliation grants it (idempotent on the invoice reference) and the message says so
        }
        return ServiceResult<BillingSummary>.Ok(await GetAsync(ct));
    }

    /// <summary>Grants the AI credits of a Paid credit-pack invoice, once: <c>AiCreditPacks(Source Billing, Reference = the invoice reference)</c> is unique per workspace, so a repeat is the same grant. The value is true when this call granted them.</summary>
    private async Task<ServiceResult<bool>> GrantCreditsAsync(string invoiceRef, CancellationToken ct)
    {
        if (ai is null) return Bad<bool>(BillingGuards.CreditPack, "The AI allowance is not available on this host, so the credits could not be added yet. They are added when it is available (Billing, Reconcile)");
        await using var db = await OpenAsync(ct);
        var inv = await db.Set<BillingInvoices>().AsNoTracking().SingleAsync(i => i.ProviderInvoiceRef == invoiceRef && i.Kind == "CreditPack", ct);
        var pack = options.Pack(inv.ItemKey);
        if (inv.Status != "Paid" || pack is null || inv.TargetWorkspaceId is null) return ServiceResult<bool>.Ok(false);
        var had = await db.Set<AiCreditPacks>().IgnoreQueryFilters().AnyAsync(k => k.WorkspaceId == inv.TargetWorkspaceId && k.Source == "Billing" && k.Reference == inv.ProviderInvoiceRef, ct);
        var r = await ai.GrantPackAsync(inv.TargetWorkspaceId, AiCredits.FromCredits(pack.Credits), "Billing", inv.ProviderInvoiceRef, pack.Name, null, ct);
        return r.IsOk ? ServiceResult<bool>.Ok(!had) : r.Failed<bool>();
    }

    private async Task ChargeAsync(ReleaseDbContext db, TenantSubscriptions sub, string tenant, string kind, string? item, string? workspaceId, string description, long cents, CancellationToken ct)
    {
        var inv = await provider.CreateInvoiceAsync(new(sub.ProviderSubscriptionRef!, kind, item, description, cents, options.Currency), ct);
        await UpsertInvoiceAsync(db, sub, tenant, inv, ct, workspaceId);
        if (inv.Status == ProviderInvoiceStatuses.Failed) throw new ProviderPaymentDeclinedException("The payment failed");
    }

    private static async Task<BillingInvoices> UpsertInvoiceAsync(ReleaseDbContext db, TenantSubscriptions sub, string tenant, ProviderInvoice p, CancellationToken ct, string? workspaceId = null)
    {
        var kind = p.Kind is "Plan" or "AddOn" or "Seats" or "CreditPack" ? p.Kind : "Plan";
        var row = await db.Set<BillingInvoices>().SingleOrDefaultAsync(i => i.SubscriptionId == sub.Id && i.ProviderInvoiceRef == p.Ref, ct);
        var status = p.Status is "Open" or "Paid" or "Failed" or "Void" ? p.Status : "Open";
        if (row is null)
        {
            row = new BillingInvoices { SubscriptionId = sub.Id, ProviderInvoiceRef = p.Ref, Kind = kind, ItemKey = p.ItemKey, TargetWorkspaceId = kind == "CreditPack" ? workspaceId : null, Description = p.Description, AmountCents = Cents(p.AmountCents), Currency = p.Currency, Status = status,
                IssuedAt = new DateTime(p.IssuedAt.Ticks - p.IssuedAt.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc), PaidAt = status == "Paid" ? Whole(p.PaidAt ?? p.IssuedAt) : null, TenantId = tenant };
            db.Set<BillingInvoices>().Add(row);
        }
        else if (row.Status != status && row.Status != "Paid")
        {
            row.Status = status; row.PaidAt = status == "Paid" ? Whole(p.PaidAt ?? p.IssuedAt) : null; row.Version++;
        }
        return row;
    }

    private static DateTime Whole(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    // ---- provider events and reconciliation -------------------------------------------------------------------------------------------

    /// <summary>
    /// The provider's webhook. The signature is checked first (a wrong one records nothing). The tenant is found from the subscription reference the event names, never from the request; an event for a subscription we do
    /// not have is refused and reported to the caller (who raises the alert), not guessed at. Recorded once per (provider, event id): a repeat changes nothing.
    /// </summary>
    public async Task<BillingWebhookResult> ApplyEventAsync(IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> body, CancellationToken ct = default)
    {
        var env = provider.Verify(headers, body);
        if (env is null) return new(false, null, null);
        string? tenant = null;
        if (env.SubscriptionRef is { } sref)
        {
            using var _t = TenantScope.HostWide(); using var _w = WorkspaceScope.HostWide();
            await using var lookup = await OpenAsync(ct);
            tenant = await lookup.Set<TenantSubscriptions>().IgnoreQueryFilters().AsNoTracking().Where(s => s.ProviderKey == provider.Key && s.ProviderSubscriptionRef == sref).Select(s => s.TenantId).SingleOrDefaultAsync(ct);
        }
        if (tenant is null) return new(true, "Refused", $"The event {env.Id} names a subscription this host does not have", null, true);
        using var _ = TenantScope.Enter(tenant);
        var applied = await ApplyEnvelopeAsync(tenant, env, ct);
        return new(true, applied.Status, applied.Outcome, tenant);
    }

    private async Task<(string Status, string Outcome)> ApplyEnvelopeAsync(string tenant, BillingEventEnvelope env, CancellationToken ct)
    {
        (string, string) outcome = ("Ignored", "");
        string? grantRef = null; var modules = false;
        var result = await RunAsync<bool>(async db =>
        {
            if (await db.Set<BillingEvents>().AnyAsync(e => e.ProviderKey == provider.Key && e.EventId == env.Id, ct)) { outcome = ("Ignored", "Duplicate: already recorded"); return ServiceResult<bool>.Ok(true); }
            var sub = await db.Set<TenantSubscriptions>().SingleOrDefaultAsync(s => s.ProviderKey == provider.Key && s.ProviderSubscriptionRef == env.SubscriptionRef, ct);
            if (sub is null) { outcome = ("Refused", "No such subscription for this tenant"); }
            else
            {
                var addOns = await db.Set<TenantAddOns>().Where(a => a.SubscriptionId == sub.Id && a.Status == "Active").ToListAsync(ct);
                var now = Now;
                var inv = env.InvoiceRef is null ? null : (await provider.ListInvoicesAsync(sub.ProviderSubscriptionRef!, ct)).FirstOrDefault(i => i.Ref == env.InvoiceRef);
                switch (env.Type)
                {
                    case BillingEventTypes.InvoicePaid when inv is not null:
                    {
                        var row = await UpsertInvoiceAsync(db, sub, tenant, inv, ct);
                        if (row.Kind == "CreditPack" && row.Status == "Paid") grantRef = row.ProviderInvoiceRef;
                        var text = $"Invoice {inv.Ref} paid";
                        if (sub.Status == SubscriptionStatuses.PastDue)
                        {
                            var before = new { sub.Status, graceEndsAt = sub.GraceEndsAt is { } g ? Iso(g) : null, sub.Version };
                            sub.Status = SubscriptionStatuses.Active; sub.GraceEndsAt = null; sub.Version++; sub.LastChangedByUserId = null; sub.LastChangedAt = now;
                            if (await provider.GetSubscriptionAsync(sub.ProviderSubscriptionRef!, ct) is { } ps) { sub.PeriodStartedAt = ps.CurrentPeriodStart ?? sub.PeriodStartedAt; sub.PeriodEndsAt = ps.CurrentPeriodEnd ?? sub.PeriodEndsAt; }
                            await FileAuditAsync(db, tenant, null, SubEntity, sub.Id, "PaymentRecovered", before, new { sub.Status, sub.Version, eventId = env.Id }, ct);
                            text += "; the subscription is Active again"; modules = false;
                        }
                        outcome = ("Applied", text);
                        break;
                    }
                    case BillingEventTypes.InvoicePaymentFailed when inv is not null:
                    {
                        await UpsertInvoiceAsync(db, sub, tenant, inv, ct);
                        var text = $"Invoice {inv.Ref} failed";
                        if (sub.Status == SubscriptionStatuses.Active)
                        {
                            var before = new { sub.Status, sub.Version };
                            sub.Status = SubscriptionStatuses.PastDue; sub.GraceEndsAt = now.AddDays(options.GraceDays); sub.Version++; sub.LastChangedByUserId = null; sub.LastChangedAt = now;
                            await FileAuditAsync(db, tenant, null, SubEntity, sub.Id, "PaymentFailed", before, new { sub.Status, graceEndsAt = Iso(sub.GraceEndsAt.Value), sub.Version, eventId = env.Id }, ct);
                            text += $"; grace until {Iso(sub.GraceEndsAt.Value)}";
                        }
                        outcome = ("Applied", text);
                        break;
                    }
                    case BillingEventTypes.SubscriptionCanceled:
                        if (sub.Status == SubscriptionStatuses.Canceled) { outcome = ("Ignored", "Already canceled"); break; }
                        CancelLocally(db, sub, addOns, null, now);
                        await FileAuditAsync(db, tenant, null, SubEntity, sub.Id, "CanceledByProvider", null, new { sub.Status, sub.Version, eventId = env.Id }, ct);
                        outcome = ("Applied", "The provider canceled the subscription"); modules = true;
                        break;
                    case BillingEventTypes.SubscriptionRenewed:
                        if (await provider.GetSubscriptionAsync(sub.ProviderSubscriptionRef!, ct) is { } renewed && renewed.CurrentPeriodEnd is { } end && end != sub.PeriodEndsAt)
                        {
                            sub.PeriodStartedAt = renewed.CurrentPeriodStart; sub.PeriodEndsAt = end; sub.Version++; sub.LastChangedAt = now;
                            outcome = ("Applied", $"Renewed to {Iso(end)}");
                        }
                        else outcome = ("Ignored", "Nothing to renew");
                        break;
                    default:
                        outcome = ("Ignored", $"{env.Type} needs no action");
                        break;
                }
            }
            db.Set<BillingEvents>().Add(new BillingEvents { SubscriptionId = sub?.Id, ProviderKey = provider.Key, EventId = env.Id, EventType = env.Type, BodySha256 = env.BodySha256, Status = outcome.Item1, Outcome = outcome.Item2 is { Length: > 500 } o ? o[..500] : outcome.Item2, ReceivedAt = Now, TenantId = tenant });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) == true) { outcome = ("Ignored", "Duplicate: recorded by another request"); return ServiceResult<bool>.Ok(false); }   // a race: the other request holds the record
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!result.IsOk) return ("Refused", result.Failures.FirstOrDefault()?.Message ?? "Refused");
        if (grantRef is not null) { var g = await GrantCreditsAsync(grantRef, ct); if (!g.IsOk) return ("Applied", outcome.Item2 + $"; credits not granted yet: {g.Failures.FirstOrDefault()?.Message}"); }
        if (modules) await SwitchOffUnentitledModulesAsync(tenant, null, ct);
        return outcome;
    }

    /// <summary>
    /// Brings ReleaseOS in line with the provider after a missed event: every provider invoice we do not have, or have in another state, is applied exactly as its event would have been (same code, same audit), a Paid credit pack
    /// is granted if its credits are missing, and a subscription the provider canceled is canceled here. Idempotent: running it again changes nothing.
    /// </summary>
    public async Task<ServiceResult<ReconcileReport>> ReconcileAsync(Actor? actor, CancellationToken ct = default)
    {
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        TenantSubscriptions? sub; Dictionary<string, BillingInvoices> mine;
        await using (var db = await OpenAsync(ct))
        {
            sub = await db.Set<TenantSubscriptions>().AsNoTracking().Where(s => s.TenantId == tenant && s.ProviderSubscriptionRef != null).OrderByDescending(s => s.CreatedAt).FirstOrDefaultAsync(ct);
            if (sub is null) return Bad<ReconcileReport>(BillingGuards.NoSubscription, "Your organisation has no subscription to reconcile");
            mine = await db.Set<BillingInvoices>().AsNoTracking().Where(i => i.SubscriptionId == sub.Id).ToDictionaryAsync(i => i.ProviderInvoiceRef, ct);
        }
        var repairs = new List<string>(); var checkedCount = 0;
        IReadOnlyList<ProviderInvoice> theirs;
        try { theirs = await provider.ListInvoicesAsync(sub.ProviderSubscriptionRef!, ct); }
        catch (BillingProviderException ex) { return Bad<ReconcileReport>(BillingGuards.Provider, $"The billing provider could not be read: {ex.Message}. Nothing was changed"); }
        foreach (var inv in theirs)
        {
            checkedCount++;
            if (mine.TryGetValue(inv.Ref, out var local) && local.Status == inv.Status)
            {
                if (inv.Kind == "CreditPack" && inv.Status == "Paid")
                {
                    var g = await GrantCreditsAsync(inv.Ref, ct);   // a paid pack whose credits were never granted (the grant failed after the payment was recorded)
                    if (!g.IsOk) repairs.Add($"{inv.Ref}: credits could not be granted: {g.Failures[0].Message}");
                    else if (g.Value) repairs.Add($"{inv.Ref}: credits granted");
                }
                continue;
            }
            var type = inv.Status == "Paid" ? BillingEventTypes.InvoicePaid : inv.Status == "Failed" ? BillingEventTypes.InvoicePaymentFailed : null;
            if (type is null) continue;
            var env = new BillingEventEnvelope($"reconcile:{inv.Ref}:{inv.Status}", type, sub.ProviderSubscriptionRef, inv.Ref, Now, new string('0', 64));
            var res = await ApplyEnvelopeAsync(tenant, env, ct);
            if (res.Status == "Applied") repairs.Add($"{inv.Ref}: {res.Outcome}");
        }
        if (await provider.GetSubscriptionAsync(sub.ProviderSubscriptionRef!, ct) is { Status: "canceled" } && sub.Status != SubscriptionStatuses.Canceled)
        {
            var res = await ApplyEnvelopeAsync(tenant, new($"reconcile:{sub.ProviderSubscriptionRef}:canceled", BillingEventTypes.SubscriptionCanceled, sub.ProviderSubscriptionRef, null, Now, new string('0', 64)), ct);
            if (res.Status == "Applied") repairs.Add($"{sub.ProviderSubscriptionRef}: {res.Outcome}");
        }
        if (repairs.Count > 0)
        {
            var audited = await RunAsync<bool>(async db =>
            {
                await FileAuditAsync(db, tenant, actor, SubEntity, sub.Id, "Reconcile", null, new { checkedCount, repairs }, ct);
                await db.SaveChangesAsync(ct);
                return ServiceResult<bool>.Ok(true);
            }, ct);
            if (!audited.IsOk) return audited.Failed<ReconcileReport>();
        }
        return ServiceResult<ReconcileReport>.Ok(new(checkedCount, repairs.Count, repairs));
    }

    // ---- modules follow the plan; scheduled changes -----------------------------------------------------------------------------------

    /// <summary>
    /// Module enablement follows the plan: every workspace of the tenant whose module is on but no longer entitled (an add-on canceled, a plan lapsed or canceled, a downgrade) has it switched off, audited as the plan's doing.
    /// Its data is kept. A tenant that has NEVER had a subscription is left alone (turning <c>Billing:Enabled</c> on must not switch off what an install already uses, Q-203f). Returns how many were switched off.
    /// </summary>
    public async Task<int> SwitchOffUnentitledModulesAsync(string tenant, Actor? actor, CancellationToken ct = default)
    {
        if (!options.Enabled) return 0;
        using var _ = TenantScope.Enter(tenant);
        var facts = await FactsOfTenantAsync(tenant, ct);
        if (facts is null) return 0;
        var changedWorkspaces = new HashSet<string>(); var count = 0;
        var result = await RunAsync<bool>(async db =>
        {
            var now = Now;
            var rows = await (from m in db.Set<WorkspaceModules>().IgnoreQueryFilters()
                              join w in db.Set<Workspaces>().IgnoreQueryFilters() on m.WorkspaceId equals w.Id
                              where w.TenantId == tenant && m.Enabled select m).ToListAsync(ct);
            foreach (var m in rows)
            {
                var ent = PlanRules.Module(options, facts, now, m.ModuleKey);
                if (ent.Allowed) continue;
                var before = new { enabled = true, planSource = m.PlanSource, version = m.Version };
                m.Enabled = false; m.Version++; m.LastChangedByUserId = actor?.UserId; m.LastChangedAt = now;
                var a = Audit(db, actor, null, "WorkspaceModule", m.ModuleKey, "DisableByPlan", before, new { enabled = false, version = m.Version, reason = ent.Reason });
                a.WorkspaceId = m.WorkspaceId; a.TenantId = tenant;
                changedWorkspaces.Add(m.WorkspaceId); count++;
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!result.IsOk) throw new InvalidOperationException("Could not switch off the modules the plan no longer includes: " + result.Failures.FirstOrDefault()?.Message);
        if (_realtime is not null) foreach (var w in changedWorkspaces) await _realtime.ModulesChangedAsync(w, ct);
        return count;
    }

    /// <summary>
    /// The housekeeping pass (the worker runs it every <c>Billing:MaintenanceMinutes</c>): applies the downgrades whose paid period has ended (re-checking that what is in use still fits; if it does not the change is cancelled,
    /// audited and reported so the person is told, and the larger plan stays) and switches off the modules a plan no longer includes, including those whose trial or grace period ended with time passing.
    /// </summary>
    public async Task<MaintenanceReport> RunMaintenanceAsync(CancellationToken ct = default)
    {
        if (!options.Enabled) return new(0, 0, []);
        List<string> tenants;
        using (TenantScope.HostWide())
        using (WorkspaceScope.HostWide())
        {
            await using var db = await OpenAsync(ct);
            tenants = await db.Set<TenantSubscriptions>().IgnoreQueryFilters().AsNoTracking().Select(s => s.TenantId).Distinct().ToListAsync(ct);
        }
        int applied = 0, switched = 0; var blocked = new List<string>();
        foreach (var tenant in tenants)
        {
            using var _ = TenantScope.Enter(tenant);
            var one = await ApplyDueChangeAsync(tenant, ct);
            if (one.Applied) applied++;
            if (one.Blocked is not null) blocked.Add(one.Blocked);
            switched += await SwitchOffUnentitledModulesAsync(tenant, null, ct);
        }
        return new(applied, switched, blocked);
    }

    private async Task<(bool Applied, string? Blocked)> ApplyDueChangeAsync(string tenant, CancellationToken ct)
    {
        bool applied = false; string? blocked = null;
        await RunAsync<bool>(async db =>
        {
            var (sub, addOns) = await LiveAsync(db, tenant, ct);
            var now = Now;
            if (sub?.PendingPlanKey is not { } key || sub.PendingChangeAt is not { } at || at > now) return ServiceResult<bool>.Ok(false);
            var target = options.Plan(key);
            var (ws, builders) = await UsageOfAsync(db, tenant, ct);
            var why = target is null ? [$"the plan {key} is no longer on the price list"] : DowngradeBlockers(target, ws, builders, sub.ExtraBuilderSeats);
            var before = new { sub.PlanKey, sub.PendingPlanKey, sub.Version };
            if (why.Count > 0)
            {
                sub.PendingPlanKey = null; sub.PendingChangeAt = null; sub.Version++; sub.LastChangedAt = now;
                await FileAuditAsync(db, tenant, null, SubEntity, sub.Id, "ScheduledChangeBlocked", before, new { stayed = sub.PlanKey, why, sub.Version }, ct);
                blocked = $"Tenant {tenant}: the scheduled move to {target?.Name ?? key} was cancelled and {options.Plan(sub.PlanKey)?.Name ?? sub.PlanKey} stays: {string.Join(" ", why)}";
            }
            else
            {
                try { await provider.UpdateSubscriptionAsync(sub.ProviderSubscriptionRef!, new(sub.ProviderCustomerRef!, key, sub.BillingInterval, sub.ExtraBuilderSeats, [.. addOns.Select(a => a.ModuleKey)], null, 0, options.Currency), ct); }
                catch (BillingProviderException ex) { blocked = $"Tenant {tenant}: the provider refused the scheduled move to {target!.Name}: {ex.Message}"; return ServiceResult<bool>.Ok(false); }   // kept pending: tried again next pass, and reported
                sub.PlanKey = key; sub.PendingPlanKey = null; sub.PendingChangeAt = null; sub.Version++; sub.LastChangedAt = now;
                await FileAuditAsync(db, tenant, null, SubEntity, sub.Id, "ApplyScheduledChange", before, new { sub.PlanKey, sub.Version }, ct);
                applied = true;
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return (applied, blocked);
    }
}
