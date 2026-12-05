using ReleaseMgmt.Domain.Runbooks;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-191: the checks a reviewer would make of a drafted runbook, as pure functions of the plan text and the records the model was given.</summary>
public class RunbookDraftCheckerTests
{
    private static readonly IReadOnlyDictionary<string, string> Facts = new Dictionary<string, string> { ["Train:t1"] = "Release", ["TemplateStep:a"] = "Template step" };

    private static DraftStep S(string code, string section = "Deploy", bool changes = true, string? undo = null, string[]? deps = null, string[]? src = null, int dur = 10, bool review = false) =>
        new(code, section, "Title " + code, "", 0, dur, deps ?? [], changes, undo, null, src ?? ["Train:t1"], review);

    private static CheckedRunbook Check(params DraftStep[] steps) => RunbookDraftChecker.Check(new RunbookPlan(steps, null), Facts);
    private static string Codes(CheckedRunbook c, string step) => string.Join(",", c.Steps.First(s => s.Step.Code == step).Flags.Select(f => f.Code));

    [Fact]
    public void A_state_changing_step_needs_an_undo_step_in_the_Rollback_section_or_it_is_flagged_and_listed()
    {
        var c = Check(S("D1", undo: "RB1"), S("D2"), S("D3", undo: "V1"), S("V1", "Verify", changes: false), S("RB1", "Rollback"));
        Assert.Equal("", Codes(c, "D1"));
        Assert.Equal("NoUndoPath", Codes(c, "D2"));
        Assert.Equal("BadUndo", Codes(c, "D3"));            // the undo step exists but is not a rollback step
        Assert.Equal(["D2", "D3"], c.Unprotected.Select(u => u.Step.Code));
        Assert.Equal("", Codes(c, "RB1"));                  // a rollback step needs no undo of its own
    }

    [Fact]
    public void A_Deploy_step_counts_as_state_changing_whatever_the_model_said()
    {
        var c = Check(S("D1", changes: false), S("RB1", "Rollback"));
        Assert.Equal("NoUndoPath", Codes(c, "D1"));
        Assert.True(c.Steps[0].NeedsUndo);
    }

    [Fact]
    public void A_plan_that_changes_state_with_no_Rollback_section_at_all_is_flagged_at_plan_level()
    {
        var c = Check(S("D1"));
        Assert.Contains(c.PlanFlags, f => f.Code == RunbookFlagCodes.NoRollbackSection);
        Assert.False(c.HasHardFault);
    }

    [Fact]
    public void Every_step_must_cite_a_record_it_was_given_and_a_model_mark_for_review_is_kept()
    {
        var c = Check(S("P1", "PreCheck", false, src: []), S("P2", "PreCheck", false, src: ["Gate:nope"]), S("P3", "PreCheck", false, src: ["TemplateStep:a"], review: true), S("P4", "PreCheck", false));
        Assert.Equal("Uncited", Codes(c, "P1"));
        Assert.Equal("UnknownSource", Codes(c, "P2"));
        Assert.Equal("ModelUnsure", Codes(c, "P3"));
        Assert.Equal("", Codes(c, "P4"));
    }

    [Fact]
    public void Duplicate_codes_unknown_dependencies_loops_and_bad_values_are_hard_faults()
    {
        var c = Check(S("A", "PreCheck", false, deps: ["B"]), S("B", "PreCheck", false, deps: ["A"]), S("A", "PreCheck", false), S("C", "PreCheck", false, deps: ["ZZ"]), S("D", "Nowhere", false, dur: 0), S("E", "PreCheck", false, deps: ["E"]));
        Assert.True(c.HasHardFault);
        Assert.Contains("DuplicateCode", Codes(c, "A"));
        Assert.Contains("UnknownDependency", Codes(c, "C"));
        Assert.Contains("BadStep", Codes(c, "D"));
        Assert.Contains("DependencyCycle", Codes(c, "E"));   // depends on itself
        Assert.Contains(c.PlanFlags, f => f.Code == "DependencyCycle" && f.Message.Contains("->"));
    }

    [Fact]
    public void A_clean_plan_has_no_flags_a_plan_is_never_clean_by_assertion_though()
    {
        var c = Check(S("P1", "PreCheck", false), S("D1", undo: "RB1"), S("RB1", "Rollback"));
        Assert.Equal(0, c.FlaggedCount);
        Assert.Empty(c.Unprotected);
        Assert.False(c.HasHardFault);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("no json here", false)]
    [InlineData("{\"steps\": 3}", false)]
    [InlineData("{\"steps\":[1]}", false)]
    [InlineData("```json\n{\"steps\":[]}\n```", true)]
    [InlineData("Here you go: {\"steps\":[{\"code\":\"p1\",\"section\":\"PreCheck\",\"title\":\"T\",\"durationMin\":5,\"sources\":[\"Train:t1\"]}]} thanks", true)]
    public void The_parser_reads_one_object_around_prose_or_a_fence_and_names_what_is_wrong_otherwise(string text, bool readable)
    {
        var p = RunbookDraftParser.Parse(text);
        Assert.Equal(readable, p.Readable);
        if (!readable) Assert.False(string.IsNullOrWhiteSpace(p.ParseError));
    }

    [Fact]
    public void Codes_are_upper_cased_missing_fields_default_and_more_than_the_cap_is_refused()
    {
        var p = RunbookDraftParser.Parse("{\"steps\":[{\"code\":\"p1\",\"section\":\"PreCheck\",\"title\":\"T\",\"durationMin\":5,\"dependsOn\":[\"x\"],\"undoStep\":\"rb1\"}]}");
        var s = Assert.Single(p.Steps);
        Assert.Equal("P1", s.Code); Assert.Equal(["X"], s.DependsOn); Assert.Equal("RB1", s.UndoStep); Assert.False(s.ChangesState); Assert.Empty(s.Sources);
        var many = "{\"steps\":[" + string.Join(",", Enumerable.Range(0, RunbookDraftParser.MaxSteps + 1).Select(i => $"{{\"code\":\"S{i}\"}}")) + "]}";
        Assert.False(RunbookDraftParser.Parse(many).Readable);
    }
}
