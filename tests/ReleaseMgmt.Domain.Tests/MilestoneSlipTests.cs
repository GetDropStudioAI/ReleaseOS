using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-216: the milestone status words, late dependencies, loops, the critical path and the timeline read from audit rows.</summary>
public class MilestoneSlipTests
{
    private static readonly IReadOnlySet<DateOnly> NoHolidays = new HashSet<DateOnly>();
    private static DateOnly D(int m, int d) => new(2026, m, d);
    private static MilestoneNode N(string id, string train, DateOnly due, bool done = false, DateOnly? doneOn = null) => new(id, train, id.ToUpperInvariant(), due, done, doneOn);
    private static MilestoneEdge E(string needer, string needed) => new($"{needer}>{needed}", needer, needed);
    private static Dictionary<string, MilestoneNode> Map(params MilestoneNode[] n) => n.ToDictionary(x => x.Id);

    [Theory]
    [InlineData(10, 19, false, null, "Late")]            // today is Tue 20 Oct: due yesterday, not done
    [InlineData(10, 20, false, null, "At risk")]         // due today: 0 business days
    [InlineData(10, 27, false, null, "At risk")]         // 5 business days
    [InlineData(10, 28, false, null, "On track")]        // 6 business days
    [InlineData(10, 21, true, 10, "Done")]               // done on 20 Oct, due 21 Oct
    [InlineData(10, 19, true, 19, "Done")]               // done on the due day is on time
    [InlineData(10, 19, true, 20, "Done late")]
    public void Status_follows_the_rule(int m, int d, bool done, int? doneDay, string expected)
    {
        var node = N("a", "t", D(m, d), done, doneDay is { } dd ? D(10, dd) : null);
        Assert.Equal(expected, MilestoneSlipRules.Status(node, D(10, 20), NoHolidays, hasLateDependency: false));
    }

    [Fact]
    public void A_late_dependency_makes_an_open_milestone_At_risk_however_far_off_it_is_but_never_a_done_one()
    {
        var far = N("a", "t", D(12, 15));
        Assert.Equal("On track", MilestoneSlipRules.Status(far, D(10, 20), NoHolidays, false));
        Assert.Equal("At risk", MilestoneSlipRules.Status(far, D(10, 20), NoHolidays, true));
        Assert.Equal("Done", MilestoneSlipRules.Status(far with { Done = true, DoneOn = D(10, 20) }, D(10, 20), NoHolidays, true));
        Assert.Equal("Late", MilestoneSlipRules.Status(N("a", "t", D(10, 1)), D(10, 20), NoHolidays, true));   // Late outranks At risk
    }

    [Fact]
    public void Holidays_do_not_count_toward_the_five_business_days()
    {
        var holidays = new HashSet<DateOnly> { D(10, 21), D(10, 22) };
        Assert.Equal("At risk", MilestoneSlipRules.Status(N("a", "t", D(10, 29)), D(10, 20), holidays, false));   // 29 Oct is 5 business days with two holidays
        Assert.Equal("On track", MilestoneSlipRules.Status(N("a", "t", D(10, 30)), D(10, 20), holidays, false));
    }

    [Fact]
    public void Slip_is_current_minus_original()
    {
        Assert.Equal(7, MilestoneSlipRules.SlipDays(D(10, 16), D(10, 23)));
        Assert.Equal(-3, MilestoneSlipRules.SlipDays(D(10, 16), D(10, 13)));
        Assert.Equal(0, MilestoneSlipRules.SlipDays(D(10, 16), D(10, 16)));
    }

    [Fact]
    public void A_dependency_is_late_when_it_finishes_after_the_milestone_is_due_by_its_done_day_when_done()
    {
        var need = N("need", "t", D(10, 20));
        var open = N("open", "u", D(10, 25));
        var doneEarly = N("early", "u", D(10, 25), true, D(10, 18));
        var doneLate = N("late", "u", D(10, 15), true, D(10, 22));
        var nodes = Map(need, open, doneEarly, doneLate);
        var edges = new[] { E("need", "open"), E("need", "early"), E("need", "late") };
        var late = MilestoneSlipRules.LateDependencies(need, edges, nodes);
        Assert.Equal(["late", "open"], late.Select(l => l.DependsOnId).Order());
        Assert.Equal(5, late.Single(l => l.DependsOnId == "open").Days);
        Assert.Equal(2, late.Single(l => l.DependsOnId == "late").Days);
        Assert.True(late.Single(l => l.DependsOnId == "late").FinishedAlready);
        Assert.Empty(MilestoneSlipRules.LateDependencies(need with { Done = true, DoneOn = D(10, 19) }, edges, nodes));
        Assert.Empty(MilestoneSlipRules.LateDependencies(need with { DueOn = D(10, 25) }, [E("need", "open")], nodes));   // finishing on the due day is not late
    }

    [Fact]
    public void A_loop_is_named_and_a_diamond_is_not_a_loop()
    {
        var edges = new[] { E("b", "a"), E("c", "b") };
        Assert.Equal(["a", "c", "b", "a"], MilestoneSlipRules.CycleThrough("a", "c", edges));
        Assert.Equal(["a", "a"], MilestoneSlipRules.CycleThrough("a", "a", edges));
        Assert.Null(MilestoneSlipRules.CycleThrough("d", "c", edges));
        Assert.Null(MilestoneSlipRules.CycleThrough("c", "a", edges));   // C already needs B needs A; C needing A as well is a diamond
        Assert.NotNull(MilestoneSlipRules.CycleThrough("a", "b", edges));
    }

    [Fact]
    public void The_critical_path_is_the_longest_chain_ending_in_the_release_and_ties_break_the_same_way_every_time()
    {
        // t: x <- y <- z (z in t); other chain into t: p <- z. Longest chain ending in t is x > y > z.
        var nodes = Map(N("x", "u", D(10, 1)), N("y", "u", D(10, 8)), N("z", "t", D(10, 20)), N("p", "u", D(10, 2)), N("solo", "t", D(10, 5)));
        var edges = new[] { E("y", "x"), E("z", "y"), E("z", "p") };
        var path = MilestoneSlipRules.CriticalPathOf("t", nodes, edges)!;
        Assert.Equal(["x", "y", "z"], path.Ids);
        Assert.Equal(19, path.SpanDays);
        Assert.Equal(path.Ids, MilestoneSlipRules.CriticalPathOf("t", nodes, edges.Reverse())!.Ids);   // the order the rows are stored in does not matter
        Assert.Null(MilestoneSlipRules.CriticalPathOf("u-none", nodes, edges));
        Assert.Null(MilestoneSlipRules.CriticalPathOf("t", Map(N("solo", "t", D(10, 5))), []));   // one milestone is not a path
        // a tie on length goes to the wider span: p > z (span 18) beats q > z (span 2) when only those exist
        var tie = Map(N("p", "u", D(10, 2)), N("q", "u", D(10, 18)), N("z", "t", D(10, 20)));
        Assert.Equal(["p", "z"], MilestoneSlipRules.CriticalPathOf("t", tie, [E("z", "p")])!.Ids);
        Assert.Equal(["p", "z"], MilestoneSlipRules.CriticalPathOf("t", tie, [E("z", "q"), E("z", "p")])!.Ids);
    }

    [Fact]
    public void A_stored_loop_does_not_hang_the_critical_path()
    {
        var nodes = Map(N("a", "t", D(10, 1)), N("b", "t", D(10, 2)));
        var path = MilestoneSlipRules.CriticalPathOf("t", nodes, [E("a", "b"), E("b", "a")]);
        Assert.NotNull(path);   // some answer, in finite time
    }

    [Fact]
    public void The_timeline_is_read_from_the_audit_rows_in_order_whatever_order_they_arrive_in()
    {
        var rows = new[]
        {
            new MilestoneAuditRow(3, new(2026, 10, 3, 0, 0, 0, DateTimeKind.Utc), "u2", "MovedWithTarget", "{\"dueOn\":\"2026-10-19\"}", "{\"dueOn\":\"2026-10-26\"}"),
            new MilestoneAuditRow(1, new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), "u1", "Add", null, "{\"dueOn\":\"2026-10-16\",\"name\":\"X\"}"),
            new MilestoneAuditRow(2, new(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc), "u2", "Update", "{\"dueOn\":\"2026-10-16\"}", "{\"dueOn\":\"2026-10-19\",\"reason\":\"Vendor\"}"),
            new MilestoneAuditRow(4, new(2026, 10, 4, 0, 0, 0, DateTimeKind.Utc), "u2", "Update", "{\"dueOn\":\"2026-10-26\",\"name\":\"X\"}", "{\"dueOn\":\"2026-10-26\",\"name\":\"Y\"}"),   // a rename is not a move
            new MilestoneAuditRow(5, new(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc), "u2", "Done", null, "{\"done\":true}"),
        };
        var t = MilestoneSlipRules.TimelineOf(rows, new DateOnly(2026, 10, 26));
        Assert.Equal(new DateOnly(2026, 10, 16), t.Original);
        Assert.True(t.OriginalFromAdd);
        Assert.Equal(2, t.Moves.Count);
        Assert.Equal("Edited", t.Moves[0].Kind); Assert.Equal("Vendor", t.Moves[0].Reason);
        Assert.Equal("Moved with the release", t.Moves[1].Kind); Assert.Null(t.Moves[1].Reason);
        Assert.Equal(MilestoneSlipRules.SlipDays(t.Original, new DateOnly(2026, 10, 26)), t.Moves.Sum(m => m.Days));
    }

    [Fact]
    public void Without_an_Add_row_the_original_is_the_date_before_the_first_move_and_with_no_move_the_current_date()
    {
        var moved = MilestoneSlipRules.TimelineOf([new(2, new(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc), "u", "Update", "{\"dueOn\":\"2026-10-05\"}", "{\"dueOn\":\"2026-10-09\"}")], new DateOnly(2026, 10, 9));
        Assert.Equal(new DateOnly(2026, 10, 5), moved.Original); Assert.False(moved.OriginalFromAdd);
        var still = MilestoneSlipRules.TimelineOf([], new DateOnly(2026, 10, 9));
        Assert.Equal(new DateOnly(2026, 10, 9), still.Original); Assert.Empty(still.Moves);
        var junk = MilestoneSlipRules.TimelineOf([new(1, DateTime.UtcNow, "u", "Add", null, "not json"), new(2, DateTime.UtcNow, "u", "Update", "{}", "{\"dueOn\":\"later\"}")], new DateOnly(2026, 10, 9));
        Assert.Equal(new DateOnly(2026, 10, 9), junk.Original);   // rows that are not our JSON say nothing about a date
    }

    [Fact]
    public void A_reason_is_trimmed_and_limited()
    {
        Assert.Null(MilestoneSlipRules.NormaliseReason("   "));
        Assert.Equal("Vendor", MilestoneSlipRules.NormaliseReason("  Vendor "));
        Assert.Null(MilestoneSlipRules.ValidateReason(new string('x', MilestoneSlipRules.MaxReason)));
        Assert.NotNull(MilestoneSlipRules.ValidateReason(new string('x', MilestoneSlipRules.MaxReason + 1)));
    }
}
