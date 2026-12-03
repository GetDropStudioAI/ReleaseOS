using ReleaseMgmt.Domain.Sync;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-168: the pure rules of Jira write-back: what to write, the idempotency hash and marker, the back-off.</summary>
public class JiraWritebackRulesTests
{
    private static readonly JiraWritebackSettingsView All = new(true, true, true, true, true, null, null, null);

    [Fact]
    public void A_release_plans_a_status_a_fix_version_and_a_comment_with_the_link()
    {
        var plan = JiraWritebackRules.Plan(All, "R26.10", "RLS-4", "Gated", "4.5.0", "https://releaseos.example.com/trains/t1");
        Assert.Equal(["Status", "FixVersion", "Comment"], plan.Select(p => p.Kind));
        Assert.Equal("Gated", plan[0].Value);
        Assert.Equal("4.5.0", plan[1].Value);
        Assert.Equal("ReleaseOS: release RLS-4 \"R26.10\" is now Gated. https://releaseos.example.com/trains/t1", plan[2].Value);
    }

    [Fact]
    public void Kinds_that_are_switched_off_and_a_missing_version_or_link_are_left_out()
    {
        Assert.Equal(["Status"], JiraWritebackRules.Plan(All with { WriteFixVersion = false, WriteComment = false }, "t", null, "Planning", "4.5.0", null).Select(p => p.Kind));
        Assert.DoesNotContain(JiraWritebackRules.Plan(All, "t", null, "Planning", null, null), p => p.Kind == JiraWritebackKinds.FixVersion);
        Assert.Equal("ReleaseOS: release \"t\" is now Planning.", JiraWritebackRules.Plan(All, "t", null, "Planning", null, null).Single(p => p.Kind == JiraWritebackKinds.Comment).Value);   // no link is guessed
    }

    [Fact]
    public void A_title_typed_by_a_person_is_cleaned_before_it_leaves_the_app()
    {
        Assert.Equal("ab", JiraWritebackRules.Plain("a\u0007b\n"));
        Assert.Equal(200, JiraWritebackRules.Plain(new string('x', 500))!.Length);
        Assert.Null(JiraWritebackRules.Plain("  \u0001 "));
        Assert.Null(JiraWritebackRules.Plain(null));
    }

    [Fact]
    public void The_hash_is_stable_per_kind_and_value_and_the_marker_names_the_release_and_the_value()
    {
        var h = JiraWritebackRules.Hash("Status", "Gated");
        Assert.Equal(64, h.Length);
        Assert.Equal(h, JiraWritebackRules.Hash("Status", "Gated"));
        Assert.NotEqual(h, JiraWritebackRules.Hash("Comment", "Gated"));
        Assert.NotEqual(h, JiraWritebackRules.Hash("Status", "Executing"));
        Assert.Equal("ReleaseOS ref 0192abcd-" + h[..12], JiraWritebackRules.Marker("0192abcd-1111-7000-8000-000000000000", h));
    }

    [Fact]
    public void The_backoff_doubles_honours_Retry_After_and_is_capped()
    {
        var b = TimeSpan.FromSeconds(30);
        Assert.Equal(TimeSpan.FromSeconds(30), JiraWritebackRules.Backoff(1, b, null, TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromSeconds(120), JiraWritebackRules.Backoff(3, b, null, TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromSeconds(600), JiraWritebackRules.Backoff(1, b, TimeSpan.FromSeconds(600), TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromSeconds(30), JiraWritebackRules.Backoff(1, b, TimeSpan.FromSeconds(5), TimeSpan.FromHours(1)));   // a Retry-After shorter than our own wait does not shorten it
        Assert.Equal(TimeSpan.FromHours(1), JiraWritebackRules.Backoff(20, b, null, TimeSpan.FromHours(1)));
    }
}
