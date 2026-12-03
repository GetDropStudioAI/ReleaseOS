using ReleaseMgmt.Domain.Ai;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-189: the no-omission rule for AI wording of a readiness summary.</summary>
public class ReadinessNarrativeCheckTests
{
    private static SummaryClaim C(string id, string state) => new(id, "Gates", state, "text", new SummaryRef("Gate", "g", "/trains/t/gates/g"));
    private static readonly SummaryClaim[] Claims = [C("C1", "Ok"), C("C2", "Attention"), C("C3", "Attention"), C("C4", "Open")];

    [Fact] public void Citing_every_attention_claim_passes() => Assert.Null(ReadinessNarrativeCheck.Problem("Bad [C2] and worse [C3].", Claims));
    [Fact] public void Leaving_an_attention_claim_out_is_held_back_and_names_it() => Assert.Contains("C3", ReadinessNarrativeCheck.Problem("Only [C2].", Claims));
    [Fact] public void Citing_a_claim_that_does_not_exist_is_held_back() => Assert.Contains("C9", ReadinessNarrativeCheck.Problem("[C2] [C3] [C9]", Claims));
    [Fact] public void Empty_text_is_held_back() => Assert.NotNull(ReadinessNarrativeCheck.Problem("  ", Claims));
    [Fact] public void With_nothing_to_flag_any_text_with_real_citations_passes() => Assert.Null(ReadinessNarrativeCheck.Problem("All good [C1].", [C("C1", "Ok")]));
}
