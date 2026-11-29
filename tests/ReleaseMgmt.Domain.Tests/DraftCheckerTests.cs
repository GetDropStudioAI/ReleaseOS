using ReleaseMgmt.Domain.Drafts;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-188: the citation check. A draft sentence is clean only with a known citation whose record contains every figure the sentence states.</summary>
public class DraftCheckerTests
{
    private static readonly Dictionary<string, string> Facts = new(StringComparer.Ordinal)
    {
        ["Train:t1"] = "Release \"R26.12\" (key R26-12). Status: Gated. Target release date: 2026-12-01. Gates certified or waived: 2 of 3.",
        ["Gate:g1"] = "Gate 1 \"Code Freeze\" (Standard): status Certified, due 2026-11-20, certified 2026-11-19 10:00 UTC.",
        ["Blocker:b1"] = "Open blocker (High): \"Payment timeout\". Raised 2026-11-25 09:00 UTC.",
    };

    private static CheckedDraft Run(string? text) => DraftChecker.Check(text, Facts);

    [Fact]
    public void A_sentence_with_a_known_citation_and_figures_from_that_record_is_not_flagged()
    {
        var d = Run("## Gates\n- The Code Freeze gate is certified, due 2026-11-20. [Gate:g1]\n- Two of three gates are certified or waived. [Train:t1]");
        Assert.Equal(3, d.Sentences.Count);
        Assert.True(d.Sentences[0].Heading);
        Assert.All(d.Sentences.Skip(1), s => { Assert.False(s.Flagged, string.Join("; ", s.Flags.Select(f => f.Message))); Assert.Single(s.Citations); });
        Assert.Equal(0, d.FlaggedCount);
    }

    [Fact]
    public void A_sentence_with_no_citation_is_flagged_uncited()
    {
        var d = Run("- All customers will see the change on Friday.");
        var s = Assert.Single(d.Sentences);
        Assert.Contains(s.Flags, f => f.Code == DraftFlagCodes.Uncited);
        Assert.Equal(1, d.UncitedCount);
    }

    [Fact]
    public void A_citation_of_a_record_that_was_not_given_is_flagged_unknown_and_does_not_count_as_a_source()
    {
        var s = Assert.Single(Run("- The change is fully tested. [Gate:made-up]").Sentences);
        Assert.Contains(s.Flags, f => f.Code == DraftFlagCodes.UnknownSource);
        Assert.False(s.Citations.Single().Known);
    }

    [Fact]
    public void A_figure_that_is_not_in_the_cited_record_is_flagged()
    {
        var s = Assert.Single(Run("- Three blockers are open, raised on 2026-11-26. [Blocker:b1]").Sentences);
        Assert.Contains(s.Flags, f => f.Code == DraftFlagCodes.FigureNotInSource && f.Message.Contains("2026-11-26"));
    }

    [Fact]
    public void The_models_own_review_mark_is_kept_as_a_flag_and_removed_from_the_sentence()
    {
        var s = Assert.Single(Run("- The gateway fix may be included. [Train:t1] [REVIEW]").Sentences);
        Assert.Contains(s.Flags, f => f.Code == DraftFlagCodes.ModelUnsure);
        Assert.DoesNotContain("REVIEW", s.Text);
        Assert.DoesNotContain("[", s.Text);
    }

    [Fact]
    public void Several_sentences_on_one_line_are_each_checked_and_a_release_number_does_not_end_a_sentence()
    {
        var d = Run("- Release R26.12 is gated. [Train:t1] The Code Freeze gate is certified. [Gate:g1] Payments are fine.");
        Assert.Equal(3, d.Sentences.Count);
        Assert.Equal("Release R26.12 is gated.", d.Sentences[0].Text);
        Assert.False(d.Sentences[0].Flagged);
        Assert.False(d.Sentences[1].Flagged);
        Assert.True(d.Sentences[2].Flagged);
    }

    [Fact]
    public void Tags_before_the_full_stop_and_after_it_both_attach_to_the_sentence()
    {
        var d = Run("- The gate is certified [Gate:g1]. The release is gated. [Train:t1]");
        Assert.All(d.Sentences, s => Assert.Single(s.Citations));
        Assert.Equal(0, d.FlaggedCount);
    }

    [Fact]
    public void Only_the_listed_headings_are_structure_any_other_heading_is_a_claim_that_needs_a_source()
    {
        var d = Run("## Known issues\n## Everything is perfect\n## 2026 plan");
        Assert.True(d.Sentences[0].Heading);
        Assert.False(d.Sentences[1].Heading);
        Assert.Contains(d.Sentences[1].Flags, f => f.Code == DraftFlagCodes.Uncited);
        Assert.False(d.Sentences[2].Heading);   // a heading with a figure is a claim too
    }

    [Fact]
    public void Nothing_is_clean_by_default_empty_and_whitespace_drafts_have_no_sentences_and_a_draft_of_only_citations_is_ignored()
    {
        Assert.Empty(Run("").Sentences);
        Assert.Empty(Run(null).Sentences);
        Assert.Empty(Run("- [Gate:g1]").Sentences);
    }

    [Fact]
    public void Every_non_heading_sentence_is_either_cited_with_a_known_record_or_flagged()
    {
        var d = Run("## Summary\n- A. [Gate:g1]\n- B.\n- C. [Nope:1]\n- D with 99 items. [Train:t1]\n- E. [Train:t1] [REVIEW]");
        Assert.All(d.Sentences.Where(s => !s.Heading), s => Assert.True(s.Citations.Any(c => c.Known) || s.Flagged));
        Assert.Equal(4, d.FlaggedCount);
    }

    [Fact]
    public void Clean_text_drops_citations_and_review_marks_and_headings_become_plain_lines()
    {
        var clean = DraftChecker.Clean("## Gates\n- The gate is certified. [Gate:g1]\n- Maybe more. [Train:t1] [REVIEW]");
        Assert.Equal("Gates\n- The gate is certified.\n- Maybe more.", clean);
    }
}
