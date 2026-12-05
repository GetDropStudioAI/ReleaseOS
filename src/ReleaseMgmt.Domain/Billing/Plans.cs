using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Billing;

/// <summary>
/// REOS-203 (D57): plans, entitlements and billing. Prices and plan numbers are PRODUCT DECISIONS that are still hypotheses (D57: customer interviews first), so every number here is a
/// provisional default behind the <c>Billing:*</c> configuration keys (appsettings.json carries the same values; <c>BillingOptions.Default()</c> is only the fallback when the section is
/// absent, and a test keeps the two equal). Nothing in code names a price. See <c>docs/PRICING.md</c> and QUESTIONS Q-203.
/// </summary>
public static class PlanKeys
{
    public const string Team = "team", Business = "business", Enterprise = "enterprise";
}

/// <summary>Named features a plan can include (D57: core governance is on every plan and never metered; these are the extras that tell the tiers apart).</summary>
public static class PlanFeatures
{
    public const string ExecutiveAnalytics = "executive-analytics", AuditExport = "audit-export", Sso = "sso", Scim = "scim", RegionalData = "regional-data", SiemStreaming = "siem-streaming", Sla = "sla";
}

/// <summary>One tier. <c>Rank</c> orders them: a move to a higher rank is an upgrade, to a lower rank a downgrade. A price of 0 on a plan means "quote" is not modelled: it is simply free (the floor plan).</summary>
public sealed class PlanDefinition
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public int Rank { get; set; }
    /// <summary>Workspaces the tenant may have (not archived).</summary>
    public int MaxWorkspaces { get; set; }
    /// <summary>Builder seats the plan includes. More can be bought at <see cref="ExtraSeatAnnualCents"/>. Approvers and viewers are never counted (D57).</summary>
    public int IncludedBuilderSeats { get; set; }
    public List<string> Features { get; set; } = [];
    /// <summary>Add-on modules the plan already includes (no purchase needed).</summary>
    public List<string> IncludedModules { get; set; } = [];
    public long AnnualPriceCents { get; set; }
    public long MonthlyPriceCents { get; set; }
    public long ExtraSeatAnnualCents { get; set; }
    public long ExtraSeatMonthlyCents { get; set; }
    /// <summary>False for a plan that is quoted, not bought online (Enterprise): the price list shows "talk to us" and the self-service buttons are off. The price fields are then a reference for the sandbox.</summary>
    public bool SelfService { get; set; } = true;
}

public sealed class AddOnDefinition
{
    public string ModuleKey { get; set; } = "";
    public long AnnualPriceCents { get; set; }
    public long MonthlyPriceCents { get; set; }
}

/// <summary>An AI credit pack (D57: AI has an included allowance, then packs). <c>Credits</c> are the app's own unit (<c>AiCredits</c>: 1 credit = one US cent of provider cost).</summary>
public sealed class CreditPackDefinition
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public long Credits { get; set; }
    public long PriceCents { get; set; }
}

public sealed class BillingOptions
{
    /// <summary>Off by default: a self-hosted install (and a SaaS tenant with no subscription while this is off) keeps today's behaviour: every module allowed, nothing limited.</summary>
    public bool Enabled { get; set; }
    /// <summary>Which provider adapter holds the other side. Only <c>sandbox</c> exists: no real provider is called anywhere in this build (REOS-203).</summary>
    public string Provider { get; set; } = "sandbox";
    public string Currency { get; set; } = "USD";
    public int TrialDays { get; set; } = 14;
    /// <summary>How long a failed payment keeps everything working before the plan lapses.</summary>
    public int GraceDays { get; set; } = 7;
    /// <summary>During a trial the add-on modules are available too, so people can try them.</summary>
    public bool TrialIncludesAddOns { get; set; } = true;
    /// <summary>The plan whose limits apply to a tenant with no live plan (never bought, trial ended, canceled, lapsed): the core product keeps working, with these limits, and nothing existing is switched off by a limit.</summary>
    public string FloorPlan { get; set; } = PlanKeys.Team;
    public List<PlanDefinition> Plans { get; set; } = [];
    public List<AddOnDefinition> AddOns { get; set; } = [];
    public List<CreditPackDefinition> CreditPacks { get; set; } = [];

    public PlanDefinition? Plan(string? key) => Plans.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));
    public AddOnDefinition? AddOn(string? moduleKey) => AddOns.FirstOrDefault(a => string.Equals(a.ModuleKey, moduleKey, StringComparison.Ordinal));
    public CreditPackDefinition? Pack(string? key) => CreditPacks.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));
    public PlanDefinition Floor => Plan(FloorPlan) ?? Plans.OrderBy(p => p.Rank).First();

    /// <summary>The next plan up from <paramref name="current"/> that holds at least the asked number of workspaces / builder seats, or null. This is the "upgrade path" shown when a limit is reached.</summary>
    public PlanDefinition? UpgradeFor(PlanDefinition current, int workspaces, int builders) =>
        Plans.Where(p => p.Rank > current.Rank && p.MaxWorkspaces >= workspaces && p.IncludedBuilderSeats >= builders).OrderBy(p => p.Rank).FirstOrDefault()
        ?? Plans.Where(p => p.Rank > current.Rank).OrderBy(p => p.Rank).FirstOrDefault();

    /// <summary>The provisional defaults (D57's anchors: Team about $4k to $8k a year, Business about $12k to $30k, Enterprise quoted above about $40k; add-ons and packs are guesses). Say-if-wrong: Q-203a.</summary>
    public static BillingOptions Default() => new()
    {
        Plans =
        [
            new() { Key = PlanKeys.Team, Name = "Team", Rank = 1, MaxWorkspaces = 1, IncludedBuilderSeats = 5, AnnualPriceCents = 600_000, MonthlyPriceCents = 60_000, ExtraSeatAnnualCents = 60_000, ExtraSeatMonthlyCents = 6_000,
                Summary = "One team or programme: core governance, standard integrations and email.", Features = [] },
            new() { Key = PlanKeys.Business, Name = "Business", Rank = 2, MaxWorkspaces = 5, IncludedBuilderSeats = 25, AnnualPriceCents = 2_000_000, MonthlyPriceCents = 200_000, ExtraSeatAnnualCents = 48_000, ExtraSeatMonthlyCents = 4_800,
                Summary = "A multi-team programme: several workspaces, more builders, executive analytics and audit export.", Features = [PlanFeatures.ExecutiveAnalytics, PlanFeatures.AuditExport, PlanFeatures.Sso] },
            new() { Key = PlanKeys.Enterprise, Name = "Enterprise", Rank = 3, MaxWorkspaces = 50, IncludedBuilderSeats = 100, AnnualPriceCents = 6_000_000, MonthlyPriceCents = 600_000, ExtraSeatAnnualCents = 36_000, ExtraSeatMonthlyCents = 3_600,
                Summary = "The whole organisation: SSO and SCIM, regional data, SIEM streaming, an SLA and dedicated support. Quoted.", SelfService = false,
                Features = [PlanFeatures.ExecutiveAnalytics, PlanFeatures.AuditExport, PlanFeatures.Sso, PlanFeatures.Scim, PlanFeatures.RegionalData, PlanFeatures.SiemStreaming, PlanFeatures.Sla], IncludedModules = [ModuleKeys.Cab] },
        ],
        AddOns =
        [
            new() { ModuleKey = ModuleKeys.Cab, AnnualPriceCents = 240_000, MonthlyPriceCents = 24_000 },
            new() { ModuleKey = ModuleKeys.Ai, AnnualPriceCents = 120_000, MonthlyPriceCents = 12_000 },
        ],
        CreditPacks =
        [
            new() { Key = "pack-500", Name = "500 AI credits", Credits = 500, PriceCents = 5_000 },
            new() { Key = "pack-2500", Name = "2,500 AI credits", Credits = 2_500, PriceCents = 22_500 },
            new() { Key = "pack-10000", Name = "10,000 AI credits", Credits = 10_000, PriceCents = 80_000 },
        ],
    };

    /// <summary>A configuration that cannot work stops the start (fail fast, CLAUDE.md rule 8): no plans, a duplicate or badly-formed key, a plan that sells nothing, an unknown floor, a pack with no credits.</summary>
    public IReadOnlyList<string> Problems()
    {
        var p = new List<string>();
        static bool Key(string? k) => !string.IsNullOrEmpty(k) && k.Length <= 40 && k.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');
        if (Plans.Count == 0) p.Add("Billing:Plans has no plan");
        foreach (var x in Plans)
        {
            if (!Key(x.Key)) p.Add($"Billing:Plans: '{x.Key}' is not a key (lower case letters, digits, hyphens)");
            if (x.MaxWorkspaces < 1) p.Add($"Billing:Plans:{x.Key}: MaxWorkspaces must be at least 1");
            if (x.IncludedBuilderSeats < 1) p.Add($"Billing:Plans:{x.Key}: IncludedBuilderSeats must be at least 1");
            if (x.AnnualPriceCents < 0 || x.MonthlyPriceCents < 0 || x.ExtraSeatAnnualCents < 0 || x.ExtraSeatMonthlyCents < 0) p.Add($"Billing:Plans:{x.Key}: a price cannot be negative");
            if (string.IsNullOrWhiteSpace(x.Name)) p.Add($"Billing:Plans:{x.Key}: a name is needed (the price list shows it)");
            foreach (var m in x.IncludedModules) if (ModuleCatalog.Find(m) is null) p.Add($"Billing:Plans:{x.Key}: '{m}' is not a module");
        }
        if (Plans.Select(x => x.Key).Distinct().Count() != Plans.Count) p.Add("Billing:Plans has a plan key twice");
        if (Plans.Select(x => x.Rank).Distinct().Count() != Plans.Count) p.Add("Billing:Plans has two plans of the same Rank (the rank orders upgrades and downgrades)");
        if (Plan(FloorPlan) is null) p.Add($"Billing:FloorPlan '{FloorPlan}' is not a plan");
        foreach (var a in AddOns)
        {
            if (ModuleCatalog.Find(a.ModuleKey) is null) p.Add($"Billing:AddOns: '{a.ModuleKey}' is not a module");
            if (a.AnnualPriceCents < 0 || a.MonthlyPriceCents < 0) p.Add($"Billing:AddOns:{a.ModuleKey}: a price cannot be negative");
        }
        if (AddOns.Select(a => a.ModuleKey).Distinct().Count() != AddOns.Count) p.Add("Billing:AddOns names a module twice");
        foreach (var k in CreditPacks)
        {
            if (!Key(k.Key)) p.Add($"Billing:CreditPacks: '{k.Key}' is not a key");
            if (k.Credits < 1 || k.PriceCents < 1) p.Add($"Billing:CreditPacks:{k.Key}: credits and price must be positive");
        }
        if (CreditPacks.Select(k => k.Key).Distinct().Count() != CreditPacks.Count) p.Add("Billing:CreditPacks has a pack key twice");
        if (TrialDays < 0 || TrialDays > 90) p.Add("Billing:TrialDays must be 0 to 90");
        if (GraceDays < 0 || GraceDays > 60) p.Add("Billing:GraceDays must be 0 to 60");
        if (Currency.Length != 3 || Currency.Any(c => c is < 'A' or > 'Z')) p.Add("Billing:Currency is three capital letters");
        return p;
    }
}

public static class SubscriptionStatuses
{
    public const string Trialing = "Trialing", Active = "Active", PastDue = "PastDue", Canceled = "Canceled";
}

public static class BillingIntervals
{
    public const string Monthly = "Monthly", Annual = "Annual";
    public static bool IsValid(string? v) => v is Monthly or Annual;
}

/// <summary>What a subscription means right now, read from its stored state and the clock (never stored: time passing changes it without any write).</summary>
public enum PlanPhase
{
    /// <summary>Nothing bought and no trial: the floor plan's limits, no add-ons.</summary>
    None,
    /// <summary>A trial that has not ended: the plan's limits, and the add-ons if <c>TrialIncludesAddOns</c>.</summary>
    Trial,
    /// <summary>A trial that ended without a purchase: the floor plan's limits, no add-ons. Subscribing brings it back.</summary>
    TrialEnded,
    Active,
    /// <summary>A payment failed and the grace period has not ended: everything still works, and the screens say so with the date.</summary>
    Grace,
    /// <summary>The grace period ended with the payment still failed: the floor plan's limits, no add-ons. Paying brings it back.</summary>
    Lapsed,
    Canceled,
}

/// <summary>The stored subscription fields the rules need (no EF: the domain stays free of it).</summary>
public sealed record SubscriptionFacts(string PlanKey, string Status, DateTime? TrialEndsAt, DateTime? GraceEndsAt, DateTime? CurrentPeriodEnd, string? PendingPlanKey, DateTime? PendingChangeAt, int ExtraBuilderSeats, IReadOnlyCollection<string> ActiveAddOns);

public static class PlanRules
{
    public static PlanPhase PhaseOf(SubscriptionFacts? s, DateTime now) => s is null ? PlanPhase.None : s.Status switch
    {
        SubscriptionStatuses.Trialing => s.TrialEndsAt is { } t && now < t ? PlanPhase.Trial : PlanPhase.TrialEnded,
        SubscriptionStatuses.Active => PlanPhase.Active,
        SubscriptionStatuses.PastDue => s.GraceEndsAt is { } g && now < g ? PlanPhase.Grace : PlanPhase.Lapsed,
        _ => PlanPhase.Canceled,
    };

    /// <summary>The plan whose limits and features apply now: the subscribed plan while the phase holds it, else the floor.</summary>
    public static PlanDefinition Effective(BillingOptions o, SubscriptionFacts? s, DateTime now) =>
        PhaseOf(s, now) is PlanPhase.Trial or PlanPhase.Active or PlanPhase.Grace && o.Plan(s!.PlanKey) is { } p ? p : o.Floor;

    public static bool HoldsPlan(PlanPhase phase) => phase is PlanPhase.Trial or PlanPhase.Active or PlanPhase.Grace;

    /// <summary>Builder seats allowed now: the effective plan's included seats, plus the bought extras while the plan is held.</summary>
    public static int BuilderSeatLimit(BillingOptions o, SubscriptionFacts? s, DateTime now) =>
        Effective(o, s, now).IncludedBuilderSeats + (HoldsPlan(PhaseOf(s, now)) ? s!.ExtraBuilderSeats : 0);

    /// <summary>Does the plan in force include the feature? (SSO and SCIM are enforced; the other features are listed on the price list and gated as the features they name are built, Q-203g.)</summary>
    public static bool HasFeature(BillingOptions o, SubscriptionFacts? s, DateTime now, string feature) => Effective(o, s, now).Features.Contains(feature);

    public static int WorkspaceLimit(BillingOptions o, SubscriptionFacts? s, DateTime now) => Effective(o, s, now).MaxWorkspaces;

    /// <summary>Is the module entitled? By the plan's own inclusion, by an active add-on while the plan is held, or, in a trial, by the trial.</summary>
    public static ModuleEntitlement Module(BillingOptions o, SubscriptionFacts? s, DateTime now, string moduleKey)
    {
        var def = ModuleCatalog.Find(moduleKey);
        var name = def?.Name ?? moduleKey;
        var phase = PhaseOf(s, now);
        var floorHas = o.Floor.IncludedModules.Contains(moduleKey);
        if (!HoldsPlan(phase))
        {
            if (floorHas) return new(true, PlanSources.Plan);
            return new(false, PlanSources.Plan, phase switch
            {
                PlanPhase.None => $"The {name} is part of a paid plan. Your organisation has not chosen one yet: start a trial or choose a plan under Billing",
                PlanPhase.TrialEnded => $"Your trial has ended, so the {name} is off. Choose a plan under Billing to bring it back",
                PlanPhase.Lapsed => $"Your last payment failed and the grace period has ended, so the {name} is off. Update the payment under Billing to bring it back",
                _ => $"Your subscription is canceled, so the {name} is off. Choose a plan under Billing to bring it back",
            });
        }
        var plan = Effective(o, s, now);
        if (plan.IncludedModules.Contains(moduleKey)) return new(true, PlanSources.Plan);
        if (phase == PlanPhase.Trial && o.TrialIncludesAddOns) return new(true, PlanSources.Plan);
        if (s!.ActiveAddOns.Contains(moduleKey)) return new(true, PlanSources.Plan);
        return new(false, PlanSources.Plan, $"The {plan.Name} plan does not include the {name}. Add it under Billing{(o.AddOn(moduleKey) is { } a ? $" ({Money(a.AnnualPriceCents, o.Currency)} a year)" : "")}");
    }

    public static string Money(long cents, string currency) => $"{currency} {cents / 100:N0}{(cents % 100 == 0 ? "" : "." + (cents % 100).ToString("00"))}";
}

/// <summary>Stable guard names of the billing area (422 <c>{guard, message}</c>).</summary>
public static class BillingGuards
{
    public const string WorkspaceLimit = "PlanWorkspaceLimit", BuilderSeatLimit = "PlanBuilderSeatLimit", NoSubscription = "NoSubscription", HasSubscription = "HasSubscription", TrialUsed = "TrialUsed",
        PlanChange = "PlanChangeRefused", PlanUnknown = "PlanUnknown", SelfServiceOff = "PlanNotSelfService", PaymentFailed = "BillingPaymentFailed", Provider = "BillingProviderError",
        Invalid = "BillingInvalid", FeatureNotInPlan = "PlanFeatureMissing", BillingOff = "BillingOff", AddOn = "AddOnRefused", CreditPack = "CreditPackRefused", Event = "BillingEventRefused";
}

/// <summary>
/// The refusal the person sees when a plan limit would be exceeded: what the limit is, what is used, and the way up (the next plan that fits, or buying seats). Never a silent failure and never a status 500:
/// it is a 422 with <c>guard</c> <see cref="BillingGuards.WorkspaceLimit"/> or <see cref="BillingGuards.BuilderSeatLimit"/> and the upgrade path in <c>items</c>.
/// </summary>
public static class LimitMessages
{
    public static GuardFailure Feature(BillingOptions o, PlanDefinition plan, string feature, string what)
    {
        var next = o.Plans.Where(p => p.Rank > plan.Rank && p.Features.Contains(feature)).OrderBy(p => p.Rank).FirstOrDefault();
        var way = next is null ? "No plan includes it yet: ask for a quote under Billing" : $"It is part of {next.Name} and above: upgrade under Billing{(next.SelfService ? "" : " or ask for a quote")}";
        return new(BillingGuards.FeatureNotInPlan, $"{what} is not part of your {plan.Name} plan. {way}.", next is null ? [] : [$"upgrade:{next.Key}"]);
    }

    public static GuardFailure Workspaces(BillingOptions o, PlanDefinition plan, int used, int limit, bool selfServiceUpgrade)
    {
        var next = o.UpgradeFor(plan, used + 1, 0);
        var way = next is null ? "This is the largest plan: ask for a quote under Billing to raise the limit" : $"Upgrade to {next.Name} ({next.MaxWorkspaces} workspaces) under Billing{(next.SelfService || !selfServiceUpgrade ? "" : " or ask for a quote")}";
        return new(BillingGuards.WorkspaceLimit, $"Your {plan.Name} plan includes {limit} workspace{(limit == 1 ? "" : "s")} and {used} {(used == 1 ? "is" : "are")} in use, so another cannot be created. {way}.",
            next is null ? [] : [$"upgrade:{next.Key}"]);
    }

    public static GuardFailure Seats(BillingOptions o, PlanDefinition plan, int used, int limit, bool canBuySeats)
    {
        var next = o.UpgradeFor(plan, 0, used + 1);
        var parts = new List<string>();
        if (canBuySeats) parts.Add("buy extra builder seats");
        if (next is not null) parts.Add($"upgrade to {next.Name} ({next.IncludedBuilderSeats} builder seats)");
        var way = parts.Count == 0 ? "Remove a builder or ask for a quote under Billing" : $"Under Billing you can {string.Join(" or ", parts)}";
        return new(BillingGuards.BuilderSeatLimit,
            $"Your {plan.Name} plan includes {limit} builder seat{(limit == 1 ? "" : "s")} and {used} {(used == 1 ? "is" : "are")} in use. Release managers, RTEs and governance officers use a seat; approvers and viewers are free. {way}, or move someone to Viewer.",
            [.. (canBuySeats ? new[] { "buy-seats" } : []), .. (next is null ? [] : new[] { $"upgrade:{next.Key}" })]);
    }
}
