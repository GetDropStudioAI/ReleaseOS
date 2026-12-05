using ReleaseMgmt.Domain.Ai;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-192: the recurring-cause clusterer is a pure, explainable rule: groups need the minimum number of different reviews, say how many, and show the words and fields behind them.</summary>
public class PirClustererTests
{
    private static PirClusterInput Pir(string id, params (string Field, string Text)[] fields) =>
        new(id, "t-" + id, "Release " + id, "Held", "RollbackPerformed", "/trains/t-" + id, [.. fields.Select(f => new PirField(f.Field, f.Text))]);

    private static readonly DateTime At = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_group_needs_the_minimum_number_of_different_reviews_and_smaller_ones_are_not_returned()
    {
        var inputs = new[]
        {
            Pir("a", (PirClusterRules.FieldSummary, "The database timeout stopped the migration.")), Pir("b", (PirClusterRules.FieldSummary, "Database timeouts again.")),
            Pir("c", (PirClusterRules.FieldStep, "Migrate. Database connection timeout")), Pir("d", (PirClusterRules.FieldSummary, "Certificate expired.")), Pir("e", (PirClusterRules.FieldSummary, "Certificate expired again.")),
        };
        var r = PirClusterer.Build(inputs, 3, At);
        var c = Assert.Single(r.Clusters);
        Assert.Equal(3, c.Reviews);
        Assert.Contains("timeout", c.SharedTerms);
        Assert.Contains("database", c.SharedTerms);
        Assert.DoesNotContain(r.Clusters.SelectMany(x => x.SharedTerms), t => t == "certificate");   // two reviews: below the minimum
        Assert.Equal(5, r.Reviews);
        Assert.Contains("3 of 5 reviews", c.Statement);
    }

    [Fact]
    public void Fewer_reviews_than_the_minimum_show_nothing_and_say_so_in_words()
    {
        var r = PirClusterer.Build([Pir("a", (PirClusterRules.FieldSummary, "database timeout")), Pir("b", (PirClusterRules.FieldSummary, "database timeout"))], 3, At);
        Assert.False(r.Enough);
        Assert.Empty(r.Clusters);
        Assert.Contains("Only 2 reviews have been held or closed", r.Message);
        Assert.Contains("from 3", r.Message);
    }

    [Fact]
    public void One_review_counts_once_however_often_it_repeats_a_word_and_stems_match_plurals()
    {
        var spam = Pir("a", (PirClusterRules.FieldSummary, "timeout timeout timeout timeout"), (PirClusterRules.FieldBlocker, "timeouts"));
        var r = PirClusterer.Build([spam, Pir("b", (PirClusterRules.FieldSummary, "an unrelated matter")), Pir("c", (PirClusterRules.FieldSummary, "another thing"))], 3, At);
        Assert.Empty(r.Clusters);   // one review, many mentions: not a pattern
        var r2 = PirClusterer.Build([spam, Pir("b", (PirClusterRules.FieldSummary, "Timeouts hit us")), Pir("c", (PirClusterRules.FieldIssue, "a timeout"))], 3, At);
        var c = Assert.Single(r2.Clusters);
        Assert.Equal("timeout", Assert.Single(c.SharedTerms));   // the shortest form seen is the one shown
    }

    [Fact]
    public void Every_group_is_explained_by_its_reviews_shared_fields_and_the_sentence_each_word_is_in()
    {
        var r = PirClusterer.Build([
            Pir("a", (PirClusterRules.FieldSummary, "Gateway health check failed. Retried twice.")), Pir("b", (PirClusterRules.FieldSummary, "The gateway health check never passed."), (PirClusterRules.FieldStep, "Roll out. Gateway health")),
            Pir("c", (PirClusterRules.FieldSummary, "Gateway health check was red.")),
        ], 3, At);
        var c = Assert.Single(r.Clusters);
        Assert.Equal(new[] { "check", "gateway", "health" }, c.SharedTerms.Order().ToArray());
        Assert.Equal(new[] { PirClusterRules.FieldSummary }, c.SharedFields);
        Assert.Equal("RollbackPerformed", c.CommonReason);
        Assert.Equal(new[] { "a", "b", "c" }, c.Members.Select(m => m.PirId).Order().ToArray());
        Assert.All(c.Members, m => { Assert.NotEmpty(m.Evidence); Assert.All(m.Evidence, e => Assert.Contains(e.Term, e.Excerpt, StringComparison.OrdinalIgnoreCase)); });
        Assert.Contains("health", c.Members.First(m => m.PirId == "a").Evidence.Select(e => e.Term));
        Assert.DoesNotContain("Retried twice", string.Join(" ", c.Members.SelectMany(m => m.Evidence).Select(e => e.Excerpt)));   // the excerpt is the sentence the word is in, not the whole field
    }

    [Fact]
    public void Common_words_and_the_tools_own_vocabulary_are_never_a_cause_and_the_result_is_deterministic()
    {
        var inputs = Enumerable.Range(0, 4).Select(i => Pir("p" + i, (PirClusterRules.FieldSummary, "The release review step failed because the team needed an action"))).ToArray();
        Assert.Empty(PirClusterer.Build(inputs, 3, At).Clusters);
        var real = Enumerable.Range(0, 4).Select(i => Pir("p" + i, (PirClusterRules.FieldSummary, "Vault token rotation broke the deploy"))).ToArray();
        var a = PirClusterer.Build(real, 3, At); var b = PirClusterer.Build(real.Reverse().ToArray(), 3, At);
        Assert.Equal(a.Clusters.Select(c => c.Id), b.Clusters.Select(c => c.Id));
        Assert.Equal(string.Join(",", a.Clusters[0].SharedTerms), string.Join(",", b.Clusters[0].SharedTerms));
    }

    [Fact]
    public void The_answer_carries_the_label_and_the_method_so_nothing_is_an_opaque_score()
    {
        var r = PirClusterer.Build([], 3, At);
        Assert.Contains("Advisory only", r.Label);
        Assert.Contains("at least 3 reviews", r.Method);
        Assert.Empty(r.Clusters);
    }
}
