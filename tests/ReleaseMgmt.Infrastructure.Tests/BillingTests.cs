using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Billing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Ai;
using ReleaseMgmt.Infrastructure.Billing;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Tests.Ai;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-203 (D57): plans, entitlements and billing on a migrated database with the frozen test clock and the in-process sandbox provider (no real provider is ever called). The default tenant holds users rte, rm, gov1 and gov2
/// (four builders: RTE, Release Manager, two Governance Officers) and dev (a Viewer); the Team plan includes 1 workspace and 5 builder seats. Prices in these tests are the provisional defaults (<see cref="BillingOptions.Default"/>).
/// The rules behind the tables are in tests/reference/test_schema.py (upgrade 035).
/// </summary>
public sealed class BillingTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private static readonly Actor Rte = new("rte");

    private sealed class Rig
    {
        public required OpsKit K { get; init; }
        public required BillingOptions Options { get; init; }
        public required SandboxBillingProvider Provider { get; init; }
        public required SubscriptionService Subs { get; init; }
        public required PlanLimits Limits { get; init; }
        public required WorkspaceMembersService Members { get; init; }
        public required ModuleService Modules { get; init; }
        public required AiAllowanceService Allowance { get; init; }

        public async Task<List<(string Entity, string Action)>> AuditAsync(string? tenant = null)
        {
            using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
            await using var db = K.Db.CreateDbContext();
            var rows = await db.Set<AuditEvents>().AsNoTracking().IgnoreQueryFilters().Where(a => tenant == null || a.TenantId == tenant).OrderBy(a => a.Id).Select(a => new { a.EntityType, a.Action }).ToListAsync();
            return [.. rows.Select(r => (r.EntityType, r.Action))];
        }

        /// <summary>The webhook: every event the provider has queued is posted to the service, as the endpoint would.</summary>
        public async Task<List<BillingWebhookResult>> DeliverAsync()
        {
            var results = new List<BillingWebhookResult>();
            foreach (var (h, b) in Provider.TakeEvents()) results.Add(await Subs.ApplyEventAsync(h, b));
            return results;
        }
    }

    private Rig Make(bool enabled = true, Action<BillingOptions>? configure = null)
    {
        var k = new OpsKit(fx);
        var o = BillingOptions.Default(); o.Enabled = enabled; configure?.Invoke(o);
        var provider = new SandboxBillingProvider(k.Time);
        var limits = new PlanLimits(o, k.Time);
        var ai = new AiOptions { Provider = "fake", RetryBaseDelayMilliseconds = 0 };
        ai.Allowance.IncludedCredits = 2;
        var aiOpts = new TestMonitor<AiOptions>(ai);
        var allowance = new AiAllowanceService(k.Db, k.Time, new ConfigAiAllowancePolicy(aiOpts), aiOpts, new CapturingNotifier(), new CapturingLogger<AiAllowanceService>());
        var users = new UserCreationService(k.Db, k.Time, null, limits);
        return new Rig
        {
            K = k, Options = o, Provider = provider, Limits = limits, Allowance = allowance,
            Subs = new SubscriptionService(k.Db, k.Time, o, provider, allowance),
            Members = new WorkspaceMembersService(k.Db, k.Time, users, null, limits),
            Modules = new ModuleService(k.Db, k.Time, new PlanModuleEntitlements(k.Db, o, k.Time)),
        };
    }

    private static string Fail<T>(ServiceResult<T> r) => r.IsOk ? "(ok)" : string.Join(" | ", r.Failures.Select(f => $"{f.Guard}: {f.Message}"));
    private static GuardFailure One<T>(ServiceResult<T> r) { Assert.Equal(ResultKind.GuardFailed, r.Kind); return r.Failures[0]; }

    private static void Sql(Rig r, string sql, params object[] p)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        using var db = r.K.Db.CreateDbContext();
        db.Database.ExecuteSqlRaw(TestDb.Sql(sql), p);
    }

    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "db", "schema.sql"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    // ---- prices are configuration -----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_price_list_in_appsettings_is_the_default_and_a_configuration_can_replace_it_without_code()
    {
        var shipped = BillingConfig.From(new ConfigurationBuilder().AddJsonFile(Path.Combine(Repo(), "src", "ReleaseMgmt.Api", "appsettings.json")).Build());
        Assert.Equal(JsonSerializer.Serialize(BillingOptions.Default()), JsonSerializer.Serialize(new BillingOptions
        { Enabled = false, Plans = shipped.Plans, AddOns = shipped.AddOns, CreditPacks = shipped.CreditPacks, TrialDays = shipped.TrialDays, GraceDays = shipped.GraceDays, Provider = shipped.Provider, Currency = shipped.Currency, TrialIncludesAddOns = shipped.TrialIncludesAddOns, FloorPlan = shipped.FloorPlan }));
        Assert.False(shipped.Enabled);   // off by default: a host that never sets Billing:Enabled behaves as before

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Billing:Enabled"] = "true", ["Billing:Plans:0:Key"] = "solo", ["Billing:Plans:0:Name"] = "Solo", ["Billing:Plans:0:Rank"] = "1", ["Billing:Plans:0:MaxWorkspaces"] = "2", ["Billing:Plans:0:IncludedBuilderSeats"] = "3",
            ["Billing:Plans:0:AnnualPriceCents"] = "123400", ["Billing:FloorPlan"] = "solo",
        }).Build();
        var custom = BillingConfig.From(cfg);
        Assert.Equal(["solo"], custom.Plans.Select(p => p.Key));   // the configured list REPLACES the default one
        Assert.Equal(123_400, custom.Plans[0].AnnualPriceCents);
        Assert.Equal(2, custom.AddOns.Count);                      // an absent list keeps the default
        Assert.True(custom.Enabled);
    }

    [Fact]
    public void A_configuration_that_cannot_work_stops_the_start_with_every_problem_named()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Billing:FloorPlan"] = "nope", ["Billing:TrialDays"] = "400", ["Billing:Currency"] = "usd" }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => BillingConfig.From(cfg));
        Assert.Contains("FloorPlan 'nope'", ex.Message); Assert.Contains("TrialDays", ex.Message); Assert.Contains("Currency", ex.Message);
    }

    [Fact]
    public async Task With_billing_off_nothing_is_limited_and_every_module_is_allowed_as_before()
    {
        var r = Make(enabled: false);
        Assert.Null(await r.Limits.CheckNewWorkspaceAsync(r.K.Db.CreateDbContext(), "default", default));
        Assert.True((await new PlanModuleEntitlements(r.K.Db, r.Options, r.K.Time).CheckAsync("default", ModuleKeys.Cab)).Allowed);
        Assert.Equal(BillingGuards.BillingOff, One(await r.Subs.StartTrialAsync("team", Rte)).Guard);
        for (var i = 0; i < 4; i++) Assert.True((await r.Members.AddMemberAsync($"b{i}@x.com", $"B{i}", Roles.RTE, Rte)).IsOk, "billing off: builders are not counted");
    }

    // ---- trial, entitlements, grace ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_module_needs_the_plan_and_follows_it_through_trial_end_and_back_with_every_change_audited()
    {
        var r = Make();
        var none = One(await r.Modules.EnableAsync(ModuleKeys.Cab, Rte, 0));
        Assert.Equal(ModuleGuards.NotEntitled, none.Guard);
        Assert.Contains("start a trial or choose a plan", none.Message);   // a clear message and the way forward

        var trial = await r.Subs.StartTrialAsync("team", Rte);
        Assert.True(trial.IsOk, Fail(trial));
        Assert.Equal("Trial", trial.Value!.Phase);
        Assert.Equal(r.K.Time.GetUtcNow().UtcDateTime.AddDays(14), trial.Value.Subscription!.TrialEndsAt);
        Assert.True((await r.Modules.EnableAsync(ModuleKeys.Cab, Rte, 0)).IsOk, "a trial includes the add-on modules so people can try them");
        Assert.Equal(BillingGuards.HasSubscription, One(await r.Subs.StartTrialAsync("business", Rte)).Guard);   // one live plan per tenant

        r.K.Time.Advance(TimeSpan.FromDays(15));   // the trial ends without a purchase
        var report = await r.Subs.RunMaintenanceAsync();
        Assert.Equal(1, report.ModulesSwitchedOff);
        var cab = (await r.Modules.ListAsync()).Single(m => m.Key == ModuleKeys.Cab);
        Assert.False(cab.Enabled); Assert.False(cab.Entitled);
        Assert.Contains("trial has ended", cab.EntitlementReason);
        var summary = await r.Subs.GetAsync();
        Assert.Equal("TrialEnded", summary.Phase);
        Assert.False(summary.CanStartTrial);   // one trial per tenant

        var sub = await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, summary.Subscription!.Version);
        Assert.True(sub.IsOk, Fail(sub));
        Assert.Equal("Active", sub.Value!.Phase);
        Assert.Equal(1, sub.Value.Invoices.Count(i => i.Kind == "Plan" && i.Status == "Paid" && i.AmountCents == 600_000));
        var audit = await r.AuditAsync();
        Assert.Contains((SubscriptionService.SubEntity, "StartTrial"), audit);
        Assert.Contains(("WorkspaceModule", "DisableByPlan"), audit);
        Assert.Contains((SubscriptionService.SubEntity, "Subscribe"), audit);

        Assert.True((await r.Subs.CancelSubscriptionAsync(Rte, null)).IsOk);
        Assert.Equal(BillingGuards.TrialUsed, One(await r.Subs.StartTrialAsync("team", Rte)).Guard);   // the free trial is once per tenant, even after a cancellation
    }

    [Fact]
    public async Task An_add_on_is_bought_charged_entitled_and_switched_off_everywhere_when_cancelled()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        var denied = One(await r.Modules.EnableAsync(ModuleKeys.Ai, Rte, 0));
        Assert.Equal(ModuleGuards.NotEntitled, denied.Guard);
        Assert.Contains("Add it under Billing", denied.Message);

        var added = await r.Subs.AddAddOnAsync(ModuleKeys.Ai, Rte);
        Assert.True(added.IsOk, Fail(added));
        Assert.Contains(added.Value!.Invoices, i => i.Kind == "AddOn" && i.ItemKey == "ai" && i.AmountCents == 120_000 && i.Status == "Paid");
        Assert.True((await r.Modules.EnableAsync(ModuleKeys.Ai, Rte, 0)).IsOk);
        Assert.True((await r.Subs.AddAddOnAsync(ModuleKeys.Ai, Rte)).IsOk);   // repeat: nothing recorded
        Assert.Single((await r.Subs.GetAsync()).Invoices, i => i.Kind == "AddOn");

        var cancelled = await r.Subs.CancelAddOnAsync(ModuleKeys.Ai, Rte);
        Assert.True(cancelled.IsOk, Fail(cancelled));
        Assert.False((await r.Modules.ListAsync()).Single(m => m.Key == ModuleKeys.Ai).Enabled, "module enablement follows the plan");
        var audit = await r.AuditAsync();
        Assert.Contains((SubscriptionService.AddOnEntity, "Add"), audit); Assert.Contains((SubscriptionService.AddOnEntity, "Cancel"), audit); Assert.Contains(("WorkspaceModule", "DisableByPlan"), audit);
        Assert.Equal(ResultKind.NotFound, (await r.Subs.CancelAddOnAsync(ModuleKeys.Ai, Rte)).Kind);
    }

    [Fact]
    public async Task A_plan_that_includes_a_module_needs_no_add_on_and_refuses_to_sell_it_twice()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        r.Options.Plan("team")!.IncludedModules.Add(ModuleKeys.Cab);   // configuration, not code
        Assert.True((await r.Modules.EnableAsync(ModuleKeys.Cab, Rte, 0)).IsOk);
        var again = One(await r.Subs.AddAddOnAsync(ModuleKeys.Cab, Rte));
        Assert.Equal(BillingGuards.AddOn, again.Guard); Assert.Contains("already part of the Team plan", again.Message);
    }

    [Fact]
    public async Task A_declined_payment_changes_nothing_and_says_so()
    {
        var r = Make();
        r.Provider.DeclineNextPayment();
        var refused = One(await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0));
        Assert.Equal(BillingGuards.PaymentFailed, refused.Guard);
        Assert.Contains("you were not charged", refused.Message);
        Assert.Equal("None", (await r.Subs.GetAsync()).Phase);
        Assert.DoesNotContain((SubscriptionService.SubEntity, "Subscribe"), await r.AuditAsync());
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk, "the next attempt works");
    }

    [Fact]
    public async Task A_failed_renewal_keeps_everything_working_through_the_grace_period_then_lapses_and_paying_restores_it()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        Assert.True((await r.Subs.AddAddOnAsync(ModuleKeys.Cab, Rte)).IsOk);
        Assert.True((await r.Modules.EnableAsync(ModuleKeys.Cab, Rte, 0)).IsOk);
        await r.DeliverAsync();   // the paid-invoice events of the purchases: recorded, nothing to change

        var renewal = r.Provider.CreateRenewalInvoice(await SubRef(r), 600_000);   // the next period is billed ...
        r.Provider.FailInvoice(renewal.Ref);                                       // ... and the card is declined
        var events = await r.DeliverAsync();
        Assert.All(events, e => Assert.Equal("Applied", e.Status));
        var grace = await r.Subs.GetAsync();
        Assert.Equal("Grace", grace.Phase);
        Assert.Equal(r.K.Time.GetUtcNow().UtcDateTime.AddDays(7), grace.Subscription!.GraceEndsAt);
        Assert.True((await r.Modules.ListAsync()).Single(m => m.Key == ModuleKeys.Cab).Enabled, "grace: everything still works");
        Assert.Equal(0, (await r.Subs.RunMaintenanceAsync()).ModulesSwitchedOff);

        r.K.Time.Advance(TimeSpan.FromDays(8));
        Assert.Equal("Lapsed", (await r.Subs.GetAsync()).Phase);
        Assert.Equal(1, (await r.Subs.RunMaintenanceAsync()).ModulesSwitchedOff);
        var lapsedCab = (await r.Modules.ListAsync()).Single(m => m.Key == ModuleKeys.Cab);
        Assert.False(lapsedCab.Enabled); Assert.Contains("grace period has ended", lapsedCab.EntitlementReason);
        Assert.Equal(BillingGuards.PlanChange, One(await r.Subs.ChangePlanAsync("business", Rte, null)).Guard);   // fix the payment first

        r.Provider.PayInvoice(renewal.Ref);
        await r.DeliverAsync();
        var back = await r.Subs.GetAsync();
        Assert.Equal("Active", back.Phase); Assert.Null(back.Subscription!.GraceEndsAt);
        Assert.True((await r.Modules.EnableAsync(ModuleKeys.Cab, Rte, lapsedCab.Version)).IsOk, "paying brings the module back");
        var audit = await r.AuditAsync();
        Assert.Contains((SubscriptionService.SubEntity, "PaymentFailed"), audit); Assert.Contains((SubscriptionService.SubEntity, "PaymentRecovered"), audit);
    }

    // ---- limits ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Builder_seats_are_counted_viewers_and_approvers_are_free_and_the_refusal_names_the_way_up()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        var s = await r.Subs.GetAsync();
        Assert.Equal(new UsageView(1, 1, 4, 5, 5, 0), s.Usage);   // rte, rm, gov1, gov2 are builders; dev is a Viewer and is not counted

        for (var i = 0; i < 20; i++) Assert.True((await r.Members.AddMemberAsync($"v{i}@x.com", $"Viewer {i}", Roles.Viewer, Rte)).IsOk, "viewers are free and unlimited");
        Assert.True((await r.Members.AddMemberAsync("b1@x.com", "Builder 1", Roles.ReleaseManager, Rte)).IsOk);   // the fifth seat

        var full = One(await r.Members.AddMemberAsync("b2@x.com", "Builder 2", Roles.GovernanceOfficer, Rte));
        Assert.Equal(BillingGuards.BuilderSeatLimit, full.Guard);
        Assert.Contains("includes 5 builder seats and 5 are in use", full.Message);
        Assert.Contains("buy extra builder seats", full.Message); Assert.Contains("upgrade to Business (25 builder seats)", full.Message); Assert.Contains("move someone to Viewer", full.Message);
        Assert.Contains("upgrade:business", full.Items!); Assert.Contains("buy-seats", full.Items!);
        Assert.DoesNotContain(await ListEmails(r), e => e == "b2@x.com");   // refused, and nothing half-created

        var promote = One(await r.Members.ChangeRoleAsync("dev", Roles.RTE, Rte, null));   // a free role to a builder role takes a seat too
        Assert.Equal(BillingGuards.BuilderSeatLimit, promote.Guard);

        var bought = await r.Subs.SetExtraSeatsAsync(2, Rte, (await r.Subs.GetAsync()).Subscription!.Version);
        Assert.True(bought.IsOk, Fail(bought));
        Assert.Equal(7, bought.Value!.Usage.BuilderSeatLimit);
        Assert.Contains(bought.Value.Invoices, i => i.Kind == "Seats" && i.AmountCents == 120_000);
        Assert.True((await r.Members.ChangeRoleAsync("dev", Roles.RTE, Rte, null)).IsOk);
        Assert.True((await r.Members.AddMemberAsync("b2@x.com", "Builder 2", Roles.GovernanceOfficer, Rte)).IsOk);

        var below = One(await r.Subs.SetExtraSeatsAsync(0, Rte, null));   // cannot sell back seats that are in use
        Assert.Contains("7 builder seats are in use", below.Message);
    }

    [Fact]
    public async Task A_person_who_is_already_a_builder_does_not_take_a_second_seat_in_another_workspace()
    {
        var r = Make(configure: o => o.Plan("team")!.IncludedBuilderSeats = 4);
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        Sql(r, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Second','second','2026-10-20T14:00:00Z')");
        Sql(r, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','RTE','2026-10-20T14:00:00Z')");
        Assert.Equal(4, (await r.Subs.GetAsync()).Usage.BuilderSeatsUsed);   // rte in two workspaces is one seat
        Assert.Null(await r.Limits.CheckBuilderSeatAsync(r.K.Db.CreateDbContext(), "default", "gov1", Roles.ReleaseManager, default));   // gov1 already holds a seat
        Assert.Equal(BillingGuards.BuilderSeatLimit, (await r.Limits.CheckBuilderSeatAsync(r.K.Db.CreateDbContext(), "default", "dev", Roles.ReleaseManager, default))!.Guard);   // dev is a viewer: a new seat
    }

    [Fact]
    public async Task The_workspace_limit_is_a_clear_message_with_the_upgrade_path_and_an_upgrade_lifts_it()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        var refused = One(await r.Members.CreateAsync("Second", "second", null, Rte));
        Assert.Equal(BillingGuards.WorkspaceLimit, refused.Guard);
        Assert.Contains("Your Team plan includes 1 workspace and 1 is in use", refused.Message);
        Assert.Contains("Upgrade to Business (5 workspaces)", refused.Message);
        Assert.Contains("upgrade:business", refused.Items!);

        var up = await r.Subs.ChangePlanAsync("business", Rte, (await r.Subs.GetAsync()).Subscription!.Version);
        Assert.True(up.IsOk, Fail(up));
        Assert.Equal("business", up.Value!.Subscription!.PlanKey);
        Assert.Contains(up.Value.Invoices, i => i.Kind == "Plan" && i.AmountCents == 2_000_000 - 600_000);   // the difference of the price list (Q-203e)
        Assert.True((await r.Members.CreateAsync("Second", "second", null, Rte)).IsOk);
        Assert.Contains((SubscriptionService.SubEntity, "Upgrade"), await r.AuditAsync());
    }

    [Fact]
    public async Task With_no_plan_the_floor_plans_limits_apply_and_nothing_existing_is_switched_off()
    {
        var r = Make();
        Assert.Equal(BillingGuards.WorkspaceLimit, One(await r.Members.CreateAsync("Second", "second", null, Rte)).Guard);   // no plan yet: the Team floor, one workspace
        var s = await r.Subs.GetAsync();
        Assert.Equal("None", s.Phase); Assert.Equal("team", s.EffectivePlan.Key);
        Assert.Equal(4, s.Usage.BuilderSeatsUsed);   // existing people are untouched
        Assert.Equal(BillingGuards.NoSubscription, One(await r.Subs.ChangePlanAsync("business", Rte, null)).Guard);
    }

    [Fact]
    public async Task Single_sign_on_and_scim_are_plan_features_with_a_message_that_names_the_plan_to_move_to()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        await using var db = r.K.Db.CreateDbContext();
        var sso = (await r.Limits.CheckFeatureAsync(db, "default", PlanFeatures.Sso, "Single sign-on", default))!;
        Assert.Equal(BillingGuards.FeatureNotInPlan, sso.Guard);
        Assert.Contains("Single sign-on is not part of your Team plan", sso.Message); Assert.Contains("part of Business and above", sso.Message);
        Assert.Contains("part of Enterprise", (await r.Limits.CheckFeatureAsync(db, "default", PlanFeatures.Scim, "SCIM provisioning", default))!.Message);
        Assert.True((await r.Subs.ChangePlanAsync("business", Rte, null)).IsOk);
        Assert.Null(await r.Limits.CheckFeatureAsync(db, "default", PlanFeatures.Sso, "Single sign-on", default));
    }

    // ---- upgrade and downgrade rules ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_downgrade_must_fit_what_is_in_use_then_waits_for_the_end_of_the_paid_period()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("business", "Annual", 0, Rte, 0)).IsOk);
        for (var i = 0; i < 6; i++) Assert.True((await r.Members.AddMemberAsync($"b{i}@x.com", $"B{i}", Roles.RTE, Rte)).IsOk);   // 10 builders: more than Team's 5
        var v = (await r.Subs.GetAsync()).Subscription!.Version;
        var blocked = One(await r.Subs.ChangePlanAsync("team", Rte, v));
        Assert.Equal(BillingGuards.PlanChange, blocked.Guard);
        Assert.Contains("Team includes 5 builder seats and 10 are in use: move 5 to Viewer, remove them, or buy extra seats first", blocked.Message);
        var option = (await r.Subs.GetAsync()).PlanOptions.Single(p => p.Plan.Key == "team");
        Assert.Equal("downgrade", option.Change); Assert.Contains("10 are in use", option.Blocked);   // the screen shows why before the person tries

        await MoveToViewer(r, "b1@x.com", "b2@x.com", "b3@x.com", "b4@x.com", "b5@x.com");   // 5 builders left: rte, rm, gov1, gov2 and b0
        var scheduled = await r.Subs.ChangePlanAsync("team", Rte, (await r.Subs.GetAsync()).Subscription!.Version);
        Assert.True(scheduled.IsOk, Fail(scheduled));
        Assert.Equal("business", scheduled.Value!.Subscription!.PlanKey);       // still Business until the paid period ends
        Assert.Equal("team", scheduled.Value.Subscription.PendingPlanKey);
        Assert.Equal(scheduled.Value.Subscription.PeriodEndsAt, scheduled.Value.Subscription.PendingChangeAt);

        Assert.Equal(0, (await r.Subs.RunMaintenanceAsync()).ScheduledChangesApplied);   // not yet
        r.K.Time.Advance(TimeSpan.FromDays(366));
        var applied = await r.Subs.RunMaintenanceAsync();
        Assert.Equal(1, applied.ScheduledChangesApplied);
        var after = await r.Subs.GetAsync();
        Assert.Equal("team", after.Subscription!.PlanKey); Assert.Null(after.Subscription.PendingPlanKey);
        Assert.Contains((SubscriptionService.SubEntity, "SchedulePlanChange"), await r.AuditAsync()); Assert.Contains((SubscriptionService.SubEntity, "ApplyScheduledChange"), await r.AuditAsync());
    }

    [Fact]
    public async Task A_pending_downgrade_can_be_cancelled_and_one_that_no_longer_fits_is_cancelled_audited_and_reported()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("business", "Annual", 0, Rte, 0)).IsOk);
        var s1 = await r.Subs.ChangePlanAsync("team", Rte, null);
        Assert.Equal("team", s1.Value!.Subscription!.PendingPlanKey);
        var s2 = await r.Subs.ChangePlanAsync("business", Rte, null);   // the same plan again clears the pending change
        Assert.Null(s2.Value!.Subscription!.PendingPlanKey);
        Assert.Contains((SubscriptionService.SubEntity, "CancelPlanChange"), await r.AuditAsync());

        Assert.True((await r.Subs.ChangePlanAsync("team", Rte, null)).IsOk);
        for (var i = 0; i < 3; i++) Assert.True((await r.Members.AddMemberAsync($"c{i}@x.com", $"C{i}", Roles.RTE, Rte)).IsOk);   // 7 builders after the downgrade was scheduled
        r.K.Time.Advance(TimeSpan.FromDays(366));
        var report = await r.Subs.RunMaintenanceAsync();
        Assert.Equal(0, report.ScheduledChangesApplied);
        Assert.Single(report.Blocked);
        Assert.Contains("the scheduled move to Team was cancelled and Business stays", report.Blocked[0]);
        var s = await r.Subs.GetAsync();
        Assert.Equal("business", s.Subscription!.PlanKey); Assert.Null(s.Subscription.PendingPlanKey);
        Assert.Contains((SubscriptionService.SubEntity, "ScheduledChangeBlocked"), await r.AuditAsync());
    }

    [Fact]
    public async Task Enterprise_is_quoted_not_bought_online_and_a_stale_version_is_a_conflict_with_the_current_row()
    {
        var r = Make();
        Assert.Equal(BillingGuards.SelfServiceOff, One(await r.Subs.SubscribeAsync("enterprise", "Annual", 0, Rte, 0)).Guard);
        Assert.Equal(BillingGuards.SelfServiceOff, One(await r.Subs.StartTrialAsync("enterprise", Rte)).Guard);
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        Assert.Equal(BillingGuards.SelfServiceOff, One(await r.Subs.ChangePlanAsync("enterprise", Rte, null)).Guard);
        var stale = await r.Subs.ChangePlanAsync("business", Rte, 99);
        Assert.Equal(ResultKind.Conflict, stale.Kind);
        Assert.IsType<SubscriptionView>(stale.Current);
        Assert.Equal(BillingGuards.PlanUnknown, One(await r.Subs.ChangePlanAsync("platinum", Rte, null)).Guard);
        Assert.Equal(BillingGuards.HasSubscription, One(await r.Subs.SubscribeAsync("business", "Annual", 0, Rte, null)).Guard);
    }

    [Fact]
    public async Task Cancelling_ends_the_subscription_for_good_switches_modules_off_and_a_new_one_can_be_started()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Monthly", 0, Rte, 0)).IsOk);
        Assert.True((await r.Subs.AddAddOnAsync(ModuleKeys.Cab, Rte)).IsOk);
        Assert.True((await r.Modules.EnableAsync(ModuleKeys.Cab, Rte, 0)).IsOk);
        var cancelled = await r.Subs.CancelSubscriptionAsync(Rte, null);
        Assert.True(cancelled.IsOk, Fail(cancelled));
        Assert.Equal("Canceled", cancelled.Value!.Phase);
        Assert.False((await r.Modules.ListAsync()).Single(m => m.Key == ModuleKeys.Cab).Enabled);
        Assert.Equal(BillingGuards.NoSubscription, One(await r.Subs.ChangePlanAsync("business", Rte, null)).Guard);
        var again = await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0);
        Assert.True(again.IsOk, Fail(again));
        Assert.Equal("Active", again.Value!.Phase);
        Assert.Equal(1, await CountAsync(r, "SELECT COUNT(*) FROM TenantSubscriptions WHERE Status <> 'Canceled'"));
        Assert.Equal(2, await CountAsync(r, "SELECT COUNT(*) FROM TenantSubscriptions"));   // the canceled one is kept for the record
    }

    // ---- the provider's events and reconciliation --------------------------------------------------------------------------------------

    [Fact]
    public async Task The_webhook_checks_the_signature_records_each_event_once_and_refuses_a_subscription_it_does_not_have()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        var subRef = (await SubRef(r));
        var invoice = (await r.Subs.GetAsync()).Invoices.Single().Reference;

        var forged = r.Provider.Sign("evt_x", BillingEventTypes.InvoicePaymentFailed, subRef, invoice, key: [1, 2, 3]);
        Assert.False((await r.Subs.ApplyEventAsync(forged.Headers, forged.Body)).Verified);          // signed with another key
        Assert.False((await r.Subs.ApplyEventAsync(new Dictionary<string, string>(), forged.Body)).Verified);   // unsigned
        var tampered = r.Provider.Sign("evt_y", BillingEventTypes.InvoicePaid, subRef, invoice);
        var body = tampered.Body.ToArray(); body[5] ^= 1;
        Assert.False((await r.Subs.ApplyEventAsync(tampered.Headers, body)).Verified);               // altered after signing
        Assert.Equal("Active", (await r.Subs.GetAsync()).Subscription!.Status);
        Assert.Equal(0, await CountAsync(r, "SELECT COUNT(*) FROM BillingEvents WHERE EventId IN ('evt_x','evt_y')"));

        var good = r.Provider.Sign("evt_1", BillingEventTypes.InvoicePaid, subRef, invoice);
        Assert.Equal("Applied", (await r.Subs.ApplyEventAsync(good.Headers, good.Body)).Status);
        var repeat = await r.Subs.ApplyEventAsync(good.Headers, good.Body);
        Assert.Equal("Ignored", repeat.Status); Assert.Contains("Duplicate", repeat.Outcome);
        Assert.Equal(1, await CountAsync(r, "SELECT COUNT(*) FROM BillingEvents WHERE EventId = 'evt_1'"));

        var stranger = r.Provider.Sign("evt_2", BillingEventTypes.InvoicePaid, "sub_sbx_9999", null);
        var unknown = await r.Subs.ApplyEventAsync(stranger.Headers, stranger.Body);
        Assert.True(unknown.Verified); Assert.True(unknown.UnknownSubscription);   // the endpoint answers 404 and raises the alert
        Assert.Equal(0, await CountAsync(r, "SELECT COUNT(*) FROM BillingEvents WHERE EventId = 'evt_2'"));

        var other = r.Provider.Sign("evt_3", "customer.updated", subRef, null);
        Assert.Equal("Ignored", (await r.Subs.ApplyEventAsync(other.Headers, other.Body)).Status);   // a type we do not act on is recorded, not acted on
    }

    [Fact]
    public async Task A_credit_pack_is_bought_for_a_workspace_paid_and_granted_once_and_needs_the_ai_module()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        var noAi = One(await r.Subs.BuyCreditPackAsync("pack-500", "default", Rte));
        Assert.Equal(BillingGuards.CreditPack, noAi.Guard); Assert.Contains("Add it under Billing", noAi.Message);
        Assert.True((await r.Subs.AddAddOnAsync(ModuleKeys.Ai, Rte)).IsOk);

        var bought = await r.Subs.BuyCreditPackAsync("pack-500", "default", Rte);
        Assert.True(bought.IsOk, Fail(bought));
        var inv = bought.Value!.Invoices.Single(i => i.Kind == "CreditPack");
        Assert.Equal(("pack-500", 5_000L, "Paid"), (inv.ItemKey, inv.AmountCents, inv.Status));
        var allowance = await r.Allowance.GetAsync("default");
        Assert.Equal(AiCredits.FromCredits(500), allowance.PackMicroUsd);
        await r.DeliverAsync();   // the provider's own invoice.paid event arrives afterwards: the same grant, not a second one
        Assert.Equal(AiCredits.FromCredits(500), (await r.Allowance.GetAsync("default")).PackMicroUsd);
        Assert.Equal(1, await CountAsync(r, "SELECT COUNT(*) FROM AiCreditPacks WHERE Source = 'Billing'"));
        Assert.Contains((SubscriptionService.InvoiceEntity, "CreditPackPurchased"), await r.AuditAsync());

        Assert.Equal(ResultKind.NotFound, (await r.Subs.BuyCreditPackAsync("pack-500", "no-such-workspace", Rte)).Kind);
        Assert.Equal(BillingGuards.CreditPack, One(await r.Subs.BuyCreditPackAsync("pack-nope", "default", Rte)).Guard);
        r.Provider.DeclineNextPayment();
        Assert.Equal(BillingGuards.PaymentFailed, One(await r.Subs.BuyCreditPackAsync("pack-2500", "default", Rte)).Guard);
        Assert.Equal(AiCredits.FromCredits(500), (await r.Allowance.GetAsync("default")).PackMicroUsd);   // declined: no credits
    }

    [Fact]
    public async Task Billing_events_reconcile_with_the_providers_sandbox_after_a_missed_webhook_exactly_once()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        Assert.True((await r.Subs.AddAddOnAsync(ModuleKeys.Ai, Rte)).IsOk);
        await r.DeliverAsync();

        r.Provider.LeaveNextInvoiceOpen();   // the card needs a second step: the pack invoice is issued, not yet paid
        var bought = await r.Subs.BuyCreditPackAsync("pack-2500", "default", Rte);
        Assert.True(bought.IsOk, Fail(bought));
        var pack = bought.Value!.Invoices.Single(i => i.Kind == "CreditPack");
        Assert.Equal("Open", pack.Status);
        Assert.Equal(0, (await r.Allowance.GetAsync("default")).PackMicroUsd);   // no credits before it is paid

        r.Provider.PayInvoice(pack.Reference);   // paid on the provider's side ...
        r.Provider.DropEvents();                 // ... and the webhook never arrived
        var report = await r.Subs.ReconcileAsync(Rte);
        Assert.True(report.IsOk, Fail(report));
        Assert.Equal(1, report.Value!.Repaired);
        Assert.Contains("paid", report.Value.Repairs[0]);
        Assert.Equal("Paid", (await r.Subs.GetAsync()).Invoices.Single(i => i.Kind == "CreditPack").Status);
        Assert.Equal(AiCredits.FromCredits(2_500), (await r.Allowance.GetAsync("default")).PackMicroUsd);

        var again = await r.Subs.ReconcileAsync(Rte);
        Assert.Equal(0, again.Value!.Repaired);   // idempotent
        Assert.Equal(1, await CountAsync(r, "SELECT COUNT(*) FROM AiCreditPacks WHERE Source = 'Billing'"));
        Assert.Contains((SubscriptionService.SubEntity, "Reconcile"), await r.AuditAsync());
    }

    [Fact]
    public async Task A_pack_paid_but_never_granted_is_granted_by_reconciliation_and_never_twice()
    {
        var r = Make();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);
        Assert.True((await r.Subs.AddAddOnAsync(ModuleKeys.Ai, Rte)).IsOk);
        var withoutAllowance = new SubscriptionService(r.K.Db, r.K.Time, r.Options, r.Provider, ai: null);   // the AI allowance was unavailable at the moment of the purchase
        var half = One(await withoutAllowance.BuyCreditPackAsync("pack-500", "default", Rte));
        Assert.Equal(BillingGuards.CreditPack, half.Guard); Assert.Contains("Reconcile", half.Message);
        Assert.Equal("Paid", (await r.Subs.GetAsync()).Invoices.Single(i => i.Kind == "CreditPack").Status);   // the payment is recorded: it is the grant that is missing
        Assert.Equal(0, (await r.Allowance.GetAsync("default")).PackMicroUsd);

        var report = await r.Subs.ReconcileAsync(Rte);
        Assert.Equal(1, report.Value!.Repaired); Assert.Contains("credits granted", report.Value.Repairs[0]);
        Assert.Equal(AiCredits.FromCredits(500), (await r.Allowance.GetAsync("default")).PackMicroUsd);
        Assert.Equal(0, (await r.Subs.ReconcileAsync(Rte)).Value!.Repaired);
        Assert.Equal(AiCredits.FromCredits(500), (await r.Allowance.GetAsync("default")).PackMicroUsd);
    }

    [Fact]
    public async Task Reconciliation_adopts_a_cancellation_and_a_failed_payment_the_provider_made_without_telling_us()
    {
        var r = Make();
        r.Provider.LeaveNextInvoiceOpen();
        Assert.True((await r.Subs.SubscribeAsync("team", "Annual", 0, Rte, 0)).IsOk);   // the first invoice is issued, not yet paid
        var planInvoice = (await r.Subs.GetAsync()).Invoices.Single().Reference;
        r.Provider.FailInvoice(planInvoice);
        r.Provider.DropEvents();
        var fixedFail = await r.Subs.ReconcileAsync(Rte);
        Assert.Equal(1, fixedFail.Value!.Repaired);
        Assert.Equal("Grace", (await r.Subs.GetAsync()).Phase);

        r.Provider.CancelFromProvider(await SubRef(r));
        r.Provider.DropEvents();
        var cancelled = await r.Subs.ReconcileAsync(Rte);
        Assert.Equal(1, cancelled.Value!.Repaired);
        Assert.Equal("Canceled", (await r.Subs.GetAsync()).Phase);
    }

    // ---- tenants ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task One_tenants_plan_is_invisible_to_another_and_each_tenant_has_its_own_limits_and_events()
    {
        var r = Make();
        Sql(r, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','2026-10-20T14:00:00Z')");
        Sql(r, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod','2026-10-20T14:00:00Z','acme')");
        Sql(r, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','ua@acme.example','Acme RTE','RTE','acme')");
        Sql(r, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('wa','ua','RTE','2026-10-20T14:00:00Z','acme')");

        Assert.True((await r.Subs.SubscribeAsync("business", "Annual", 0, Rte, 0)).IsOk);   // the default tenant buys Business
        using (TenantScope.Enter("acme"))
        using (WorkspaceScope.Enter("wa"))
        {
            var acme = await r.Subs.GetAsync();
            Assert.Equal("acme", acme.TenantId);
            Assert.Null(acme.Subscription);                           // sees nothing of the default tenant's plan
            Assert.Empty(acme.Invoices);
            Assert.Equal(new UsageView(1, 1, 1, 5, 5, 0), acme.Usage);   // its own usage against the floor
            var trial = await r.Subs.StartTrialAsync("team", new Actor("ua"));
            Assert.True(trial.IsOk, Fail(trial));
            Assert.Equal("acme", trial.Value!.TenantId);
        }
        using (TenantScope.Enter("default"))
            Assert.Equal("business", (await r.Subs.GetAsync()).Subscription!.PlanKey);

        // the provider's events find their tenant by the subscription they name, and the audit trail files each under its own tenant
        await r.DeliverAsync();
        Assert.Equal(1, await CountAsync(r, "SELECT COUNT(*) FROM BillingEvents WHERE TenantId = 'default'"));
        Assert.Equal(0, await CountAsync(r, "SELECT COUNT(*) FROM BillingEvents WHERE TenantId = 'acme'"));
        Assert.Contains((SubscriptionService.SubEntity, "StartTrial"), await r.AuditAsync("acme"));
        Assert.DoesNotContain((SubscriptionService.SubEntity, "Subscribe"), await r.AuditAsync("acme"));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------

    private static async Task<long> CountAsync(Rig r, string sql)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        await using var db = r.K.Db.CreateDbContext();
        var c = db.Database.GetDbConnection(); await c.OpenAsync();
        await using var cmd = c.CreateCommand(); cmd.CommandText = TestDb.Sql(sql);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<string> SubRef(Rig r)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        await using var db = r.K.Db.CreateDbContext();
        return await db.Set<TenantSubscriptions>().IgnoreQueryFilters().Where(s => s.Status != "Canceled").Select(s => s.ProviderSubscriptionRef!).FirstAsync();
    }

    private static async Task<List<string>> ListEmails(Rig r)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        await using var db = r.K.Db.CreateDbContext();
        return await db.Set<Users>().IgnoreQueryFilters().Select(u => u.Email).ToListAsync();
    }

    /// <summary>Moves people to Viewer through the members service, as an administrator would.</summary>
    private static async Task MoveToViewer(Rig r, params string[] emails)
    {
        foreach (var email in emails)
        {
            string id;
            using (TenantScope.HostWide())
            using (WorkspaceScope.HostWide())
            {
                await using var db = r.K.Db.CreateDbContext();
                id = await db.Set<Users>().IgnoreQueryFilters().Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
            }
            Assert.True((await r.Members.ChangeRoleAsync(id, Roles.Viewer, Rte, null)).IsOk, email);
        }
    }
}
