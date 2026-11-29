using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-187: the release risk rules are a pure function of the stored inputs, every factor is listed with its weight and words, and the explanation may not contradict the score.</summary>
public class ReleaseRiskRulesTests
{
    private static readonly ReleaseRiskOptions O = new();
    private static readonly DateOnly Today = new(2026, 11, 30);

    private static ReleaseRiskInput Quiet() => new("t1", "R26.12 Card portal", "Planning", "Moderate", Today, new(2026, 12, 20), null, "Gated", [], [], [], null, null, [], true, new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), [], null, new("Moderate", 0, 0));

    private static ReleaseRiskAssessment Assess(ReleaseRiskInput i) => ReleaseRiskRules.Assess(i, O);
    private static RiskFactorView F(ReleaseRiskAssessment a, string rule) => a.Factors.Single(f => f.Rule == rule);

    [Fact]
    public void A_quiet_release_is_Low_and_all_eight_rules_are_listed_with_words()
    {
        var a = Assess(Quiet());
        Assert.Equal((ChangeRiskLevels.Low, 0), (a.Level, a.Score));
        Assert.Equal(["Blockers", "GateSlip", "OpenWaivers", "FreezeProximity", "RollbackNotRehearsed", "PriorFailures", "VersionChain", "History"], a.Factors.Select(f => f.Rule));
        Assert.All(a.Factors, f => { Assert.False(f.Applied); Assert.False(string.IsNullOrWhiteSpace(f.Why)); Assert.False(string.IsNullOrWhiteSpace(f.Source)); });
        Assert.Equal(a.Score, a.Factors.Sum(f => f.Points));
    }

    [Theory]
    [InlineData(0, 0)] [InlineData(1, 1)] [InlineData(2, 1)] [InlineData(3, 2)] [InlineData(5, 2)] [InlineData(6, 3)] [InlineData(9, 3)]
    public void Readiness_blockers_add_one_to_three_points(int blockers, int points)
    {
        var i = Quiet() with { Blockers = [.. Enumerable.Range(1, blockers).Select(n => new RiskBlockerInput("Gated", "GatesNotCertified", $"Gate {n} is not certified"))] };
        var f = F(Assess(i), ReleaseRiskRules.Blockers);
        Assert.Equal(points, f.Points);
        if (blockers > 0) Assert.Contains("Gate 1 is not certified", f.Why);
    }

    [Fact]
    public void A_gate_one_day_late_adds_one_two_late_gates_add_two_and_a_moved_baseline_date_adds_one_more()
    {
        RiskGateInput G(string id, string state, int dueOffset, int? baseOffset = null) => new(id, "Gate " + id, state, Today.AddDays(dueOffset), baseOffset is { } b ? Today.AddDays(b) : null);
        Assert.Equal(1, F(Assess(Quiet() with { Gates = [G("a", "Pending", -1)] }), ReleaseRiskRules.GateSlip).Points);
        Assert.Equal(2, F(Assess(Quiet() with { Gates = [G("a", "InProgress", -1), G("b", "Pending", -2)] }), ReleaseRiskRules.GateSlip).Points);
        Assert.Equal(2, F(Assess(Quiet() with { Gates = [G("a", "Failed", -4)] }), ReleaseRiskRules.GateSlip).Points);
        Assert.Equal(0, F(Assess(Quiet() with { Gates = [G("a", "Certified", -9), G("b", "Waived", -9), G("c", "Pending", 3)] }), ReleaseRiskRules.GateSlip).Points);   // finished or not yet due
        var both = F(Assess(Quiet() with { Gates = [G("a", "Pending", -1, -5)], BaselineTarget = new(2026, 12, 1) }), ReleaseRiskRules.GateSlip);
        Assert.Equal(2, both.Points);   // 1 late + 1 moved (the gate and the target moved, still one point)
        Assert.Contains("moved", both.Why);
        Assert.Equal(3, F(Assess(Quiet() with { Gates = [G("a", "Pending", -5), G("b", "Pending", -6, -9)] }), ReleaseRiskRules.GateSlip).Points);   // capped at 3
        Assert.All(both.Evidence, e => Assert.Contains(e.Type, new[] { "Gate", "Train" }));
    }

    [Fact]
    public void Pending_waiver_requests_and_waived_gates_each_add_a_point_up_to_three()
    {
        var w = new[] { new RiskWaiverInput("w1", "g1", "Security review", "Pending"), new RiskWaiverInput("w2", "g2", "Load test", "Approved") };
        var f = F(Assess(Quiet() with { Waivers = w }), ReleaseRiskRules.OpenWaivers);
        Assert.Equal(2, f.Points);
        Assert.Contains("Security review", f.Why);
        Assert.Contains("Load test", f.Why);
        Assert.Equal(3, F(Assess(Quiet() with { Waivers = [.. w, .. w] }), ReleaseRiskRules.OpenWaivers).Points);
    }

    [Fact]
    public void Freeze_proximity_counts_the_worst_window_once()
    {
        var s = new DateTime(2026, 12, 10, 6, 0, 0, DateTimeKind.Utc); var e = s.AddHours(4);
        ReleaseRiskInput With(params RiskFreezeInput[] f) => Quiet() with { WindowStartsAt = s, WindowEndsAt = e, Freezes = f };
        Assert.Equal(3, F(Assess(With(new RiskFreezeInput("f1", "Year-end freeze", "Freeze", s.AddHours(-1), e.AddHours(1)))), ReleaseRiskRules.FreezeProximity).Points);
        Assert.Equal(2, F(Assess(With(new RiskFreezeInput("f2", "Chill", "Chill", s.AddHours(1), e.AddHours(9)))), ReleaseRiskRules.FreezeProximity).Points);
        Assert.Equal(1, F(Assess(With(new RiskFreezeInput("f3", "Soon", "Freeze", e.AddHours(10), e.AddHours(30)))), ReleaseRiskRules.FreezeProximity).Points);   // within 48 h, not overlapping
        Assert.Equal(3, F(Assess(With(new RiskFreezeInput("f2", "Chill", "Chill", s, e), new RiskFreezeInput("f1", "Freeze", "Freeze", s, e))), ReleaseRiskRules.FreezeProximity).Points);
        Assert.Equal(0, F(Assess(With()), ReleaseRiskRules.FreezeProximity).Points);
        var noWindow = F(Assess(Quiet()), ReleaseRiskRules.FreezeProximity);
        Assert.Equal(0, noWindow.Points);
        Assert.Contains("no deployment window", noWindow.Why);
    }

    [Theory]
    [InlineData("Low", 0)] [InlineData("Moderate", 1)] [InlineData("High", 2)] [InlineData("VeryHigh", 2)]
    public void A_missing_rollback_rehearsal_weighs_more_for_higher_tiers(string tier, int points)
    {
        var f = F(Assess(Quiet() with { RiskTier = tier, RollbackRehearsed = false, RollbackRehearsedAt = null, History = new(tier, 0, 0) }), ReleaseRiskRules.RollbackNotRehearsed);
        Assert.Equal(points, f.Points);
    }

    [Fact]
    public void A_prior_failure_on_a_shared_service_and_a_tight_version_chain_add_their_points()
    {
        var failure = new RiskPriorFailureInput("t0", "R26.10 Ledger", "Ledger", "Unsuccessful", new(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc));
        var f = F(Assess(Quiet() with { PriorFailures = [failure] }), ReleaseRiskRules.PriorFailures);
        Assert.Equal(2, f.Points);
        Assert.Contains("Ledger", f.Why);
        Assert.Equal("t0", Assert.Single(f.Evidence).Id);
        Assert.Equal(1, F(Assess(Quiet() with { Chain = new("t0", "CERT is 1 day too soon", 1) }), ReleaseRiskRules.VersionChain).Points);
        Assert.Equal(2, F(Assess(Quiet() with { Chain = new("t0", "CERT is 3 days too soon", 3) }), ReleaseRiskRules.VersionChain).Points);
    }

    [Fact]
    public void History_is_a_cold_start_below_the_minimum_and_says_so()
    {
        var cold = Assess(Quiet() with { History = new("Moderate", 4, 4) });
        var f = F(cold, ReleaseRiskRules.History);
        Assert.Equal(0, f.Points);
        Assert.Contains("Cold start", f.Why);
        Assert.False(cold.HistoryUsed);
        Assert.Contains("rules only", cold.HistoryNote);

        var warm = Assess(Quiet() with { History = new("Moderate", 10, 4) });
        Assert.Equal(2, F(warm, ReleaseRiskRules.History).Points);   // 40%
        Assert.True(warm.HistoryUsed);
        Assert.Equal(1, F(Assess(Quiet() with { History = new("Moderate", 10, 2) }), ReleaseRiskRules.History).Points);   // 20%
        Assert.Equal(0, F(Assess(Quiet() with { History = new("Moderate", 10, 1) }), ReleaseRiskRules.History).Points);
    }

    [Theory]
    [InlineData(0, "Low")] [InlineData(1, "Medium")] [InlineData(2, "Medium")] [InlineData(3, "High")] [InlineData(5, "High")] [InlineData(6, "Critical")] [InlineData(20, "Critical")]
    public void The_level_comes_only_from_the_score(int score, string level) => Assert.Equal(level, ReleaseRiskRules.LevelFor(score));

    [Fact]
    public void The_level_is_the_sum_of_the_listed_points_so_the_list_always_explains_it()
    {
        var i = Quiet() with
        {
            Blockers = [new("Gated", "G", "x"), new("Gated", "G", "y"), new("Gated", "G", "z")], RollbackRehearsed = false, RollbackRehearsedAt = null, RiskTier = "High", History = new("High", 0, 0),
            Waivers = [new("w", "g", "Security", "Pending")],
        };
        var a = Assess(i);
        Assert.Equal(2 + 2 + 1, a.Score);
        Assert.Equal("High", a.Level);
        Assert.Equal(a.Score, a.Factors.Where(f => f.Applied).Sum(f => f.Points));
    }

    [Fact]
    public void The_score_is_reproducible_from_the_stored_inputs_and_the_hash_changes_with_them()
    {
        var i = Quiet() with { Blockers = [new("Gated", "G", "Gate 1 is not certified")] };
        var again = Quiet() with { Blockers = [new("Gated", "G", "Gate 1 is not certified")] };
        Assert.Equal(Assess(i).Score, Assess(again).Score);
        Assert.Equal(ReleaseRiskRules.Hash(i, O), ReleaseRiskRules.Hash(again, O));
        Assert.Equal(64, ReleaseRiskRules.Hash(i, O).Length);
        Assert.NotEqual(ReleaseRiskRules.Hash(i, O), ReleaseRiskRules.Hash(i with { Today = Today.AddDays(1) }, O));
        Assert.NotEqual(ReleaseRiskRules.Hash(i, O), ReleaseRiskRules.Hash(i, O with { NearFreezeHours = 24 }));
        // the same canonical text is what a person can recompute by hand
        Assert.Equal(ReleaseRiskRules.Canonicalise(i), ReleaseRiskRules.Canonicalise(again));
    }

    [Fact]
    public void The_catalogue_lists_every_rule_the_assessment_uses()
    {
        var c = ReleaseRiskRules.Catalogue(O);
        Assert.Equal(Assess(Quiet()).Factors.Select(f => f.Rule), c.Rules.Select(r => r.Rule));
        Assert.Equal(Assess(Quiet()).Factors.Select(f => f.MaxPoints), c.Rules.Select(r => r.MaxPoints));
        Assert.Equal(ReleaseRiskRules.LevelRuleText, c.LevelRule);
    }

    [Theory]
    [InlineData("This is a high risk release because three gates are open.", "High", 5, null)]
    [InlineData("The risk is High, driven by the waiver.", "High", 5, null)]
    [InlineData("Risk level: critical.", "High", 5, "critical")]
    [InlineData("It is a low risk change.", "High", 5, "low")]
    [InlineData("The release has a score of 7.", "High", 5, "score of 7")]
    [InlineData("A high risk tier release with a score of 5.", "Medium", 5, null)]   // "risk tier" is the tier, not the level
    [InlineData("", "High", 5, null)]
    public void The_explanation_may_not_contradict_the_computed_level_or_score(string text, string level, int score, string? mentions)
    {
        var reason = RiskExplanationCheck.Contradiction(text, level, score);
        if (mentions is null) Assert.Null(reason); else Assert.Contains(mentions, reason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Accuracy_compares_the_last_score_before_closing_with_the_outcome_by_level()
    {
        DateTime D(int day) => new(2026, 11, day, 0, 0, 0, DateTimeKind.Utc);
        var snaps = new[]
        {
            new RiskSnapshotPoint("a", D(1), "Low", 0, "risk-rules/1"), new RiskSnapshotPoint("a", D(5), "High", 4, "risk-rules/1"),   // last before closing counts
            new RiskSnapshotPoint("b", D(2), "High", 4, "risk-rules/1"), new RiskSnapshotPoint("c", D(3), "Low", 0, "risk-rules/1"),
            new RiskSnapshotPoint("d", D(20), "Critical", 8, "risk-rules/1"),   // scored after it closed: not counted
        };
        var outcomes = new[]
        {
            new RiskOutcome("a", "A", D(10), "Unsuccessful"), new RiskOutcome("b", "B", D(10), "Aborted"), new RiskOutcome("c", "C", D(10), "SuccessfulWithIssues"),
            new RiskOutcome("d", "D", D(10), "Successful"), new RiskOutcome("e", "E", D(10), "Successful"),
        };
        var r = RiskAccuracy.Build(snaps, outcomes, D(28));
        Assert.Equal((5, 3), (r.ClosedReleases, r.Tracked));
        var high = r.Bands.Single(b => b.Level == "High");
        Assert.Equal((2, 2, 100.0), (high.Releases, high.Failed, high.FailureRatePercent));
        var low = r.Bands.Single(b => b.Level == "Low");
        Assert.Equal((1, 0, 1, 0.0), (low.Releases, low.Failed, low.WithIssues, low.FailureRatePercent));
        Assert.Null(r.Bands.Single(b => b.Level == "Critical").FailureRatePercent);
        Assert.Contains("Higher levels failed at least as often", r.Summary);
    }

    [Fact]
    public void Accuracy_says_what_is_missing_when_nothing_can_be_compared()
    {
        Assert.Contains("No release has closed", RiskAccuracy.Build([], [], DateTime.UtcNow).Summary);
        var r = RiskAccuracy.Build([], [new RiskOutcome("a", "A", DateTime.UtcNow, "Successful")], DateTime.UtcNow);
        Assert.Equal(0, r.Tracked);
        Assert.Contains("no recorded score", r.Summary);
    }
}
