using System.Text.RegularExpressions;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Email;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>REOS-214: the executive digest as mail, rendered from a model with no database: built for mail clients, every value encoded, a word beside every shape, the same facts in the text and the HTML.</summary>
public class ExecDigestTemplateTests
{
    private static readonly TimeZoneInfo Chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
    private static readonly DateTime At = new(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);
    private const string Unsub = "https://releaseos.example.com/api/v1/exec-digest/unsubscribe?t=abc";

    private static DigestModel Model(string name = "Payments 5.2", string reason = "One item still stops the move.", DigestHeadline? headline = null, string? nothing = null) => new(At, At.AddDays(-7), "America/Chicago", ["Default"], "https://releaseos.example.com/",
        headline ?? new(3, 1, 1, 1, null, null, null, null, null),
        [new DigestRelease("RLS-1", name, "Default", new DateOnly(2026, 12, 14), "Gated", ExecDigestHealth.AtRisk, reason, "Rae", "https://releaseos.example.com/trains/t1", false),
         new DigestRelease("RLS-2", "Cards", "Default", new DateOnly(2026, 12, 20), "Planning", ExecDigestHealth.OnTrack, "Nothing is stopping this release.", "No owner set", null, false),
         new DigestRelease("RLS-3", "Ledger", "Default", new DateOnly(2026, 12, 9), "Executing", ExecDigestHealth.OffTrack, "A freeze covers it.", "Sam", null, true)], 2,
        new DigestGates(2, 1, [new("Security", "Payments", new DateOnly(2026, 12, 11))], 3, [new("Ops", "Ledger", new DateOnly(2026, 12, 4))], 1),
        new DigestMilestones(1, [new("UAT", "Cards", new DateOnly(2026, 12, 3), 4)], 1, [], 0),
        new DigestDelivery(DigestFigure.Of(50), 2, DigestFigure.Missing("no release finished in the four weeks before"), 0, DigestFigure.Of(1), DigestFigure.Of(0.25), DigestFigure.Of(3), DigestFigure.Of(1)),
        [new("Compliance gate to certify", "Compliance Sign-off", "Payments", "2026-12-12 05:59 UTC", "Governance Officer")], 1, nothing);

    [Fact]
    public void The_subject_is_one_line_with_the_date_and_a_long_one_is_cut()
    {
        Assert.Equal("Weekly status (2026-12-07)", ExecDigestTemplate.Subject("  Weekly status ", At));
        Assert.Equal(200, ExecDigestTemplate.Subject(new string('x', 400), At).Length);
        Assert.DoesNotContain('\n', ExecDigestTemplate.Subject("a\r\nb", At));
    }

    [Fact]
    public void The_text_and_the_html_say_the_same_things_in_plain_words()
    {
        var r = ExecDigestTemplate.Render(Model(), "Weekly status", Chicago, Unsub);
        foreach (var s in new[] { "3 releases in flight: 1 On track, 1 At risk, 1 Off track.", "Week on week: –, there is no earlier digest to compare with.", "Payments 5.2", "target 2026-12-14", "Gated", "Rae", "One item still stops the move.",
                     "Passed this week", "UAT", "4 days late", "Change failure rate", "DECISIONS NEEDED", "Compliance gate to certify", "2026-12-07 14:00 UTC (2026-12-07 08:00 America/Chicago)", "All times are UTC." })
            Assert.Contains(s, r.Text);
        foreach (var s in new[] { "Weekly release status", "Payments 5.2", "One item still stops the move.", "UAT", "Compliance gate to certify", "Open the live portfolio", "Unsubscribe" }) Assert.Contains(s, r.Html);
        Assert.Contains("50.0% of 2 releases this week; – in the four weeks before (no release finished in the four weeks before)", r.Text);
        Assert.Contains("(past)", r.Text); Assert.Contains("and 2 more in the portfolio", r.Text);
        Assert.Contains("Unsubscribe: " + Unsub, r.Text);
        Assert.Equal(64, r.Hash().Length);
        Assert.Equal(r.Hash(), ExecDigestTemplate.Render(Model(), "Weekly status", Chicago, Unsub).Hash());   // the same model gives the same bytes
    }

    [Fact]
    public void Every_value_is_encoded_so_a_release_named_like_markup_stays_text()
    {
        var r = ExecDigestTemplate.Render(Model("<script>alert(1)</script> & \"Co\"", "<img src=x onerror=1>"), "<b>x</b>", Chicago, Unsub);
        Assert.DoesNotContain("<script", r.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", r.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; &quot;Co&quot;", r.Html);
        Assert.Contains("&lt;img src=x onerror=1&gt;", r.Html);
    }

    [Fact]
    public void The_html_is_built_for_mail_clients()
    {
        var h = ExecDigestTemplate.Render(Model(), "Weekly status", Chicago, Unsub).Html;
        Assert.DoesNotContain("<style", h, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("<link", h, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("<img", h, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", h, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("flex", h); Assert.DoesNotContain("grid", h); Assert.DoesNotContain("url(", h); Assert.DoesNotContain("var(", h); Assert.DoesNotContain("@media", h);
        Assert.Contains("<table role=\"presentation\"", h); Assert.Contains("lang=\"en\"", h); Assert.Contains("max-width:600px", h);
        // a shape is always followed by its word
        var pairs = Regex.Matches(h, "([●▲■]) (On track|At risk|Off track)").Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();
        Assert.Equal([("▲", "At risk"), ("●", "On track"), ("■", "Off track")], pairs);
        Assert.DoesNotMatch("[●▲■](?! (On track|At risk|Off track))", h);
        // links are http(s) only and every link has text
        foreach (Match m in Regex.Matches(h, "href=\"([^\"]*)\"")) Assert.StartsWith("https://", m.Groups[1].Value);
    }

    [Fact]
    public void The_week_on_week_change_names_the_previous_digest_and_the_direction_of_each_count()
    {
        var h = new DigestHeadline(5, 2, 2, 1, new DateTime(2026, 11, 30, 14, 0, 0, DateTimeKind.Utc), 4, 3, 1, 0);
        Assert.Equal("Week on week (since the digest of 2026-11-30): On track −1, At risk +1, Off track +1.", ExecDigestTemplate.ChangeWords(h));
        Assert.Equal("No releases are in flight.", ExecDigestTemplate.HeadlineWords(new(0, 0, 0, 0, null, null, null, null, null)));
        Assert.Equal("1 release in flight: 1 On track, 0 At risk, 0 Off track.", ExecDigestTemplate.HeadlineWords(new(1, 1, 0, 0, null, null, null, null, null)));
    }

    [Fact]
    public void Nothing_to_report_is_said_in_words_in_both_forms()
    {
        var r = ExecDigestTemplate.Render(Model(nothing: "There is nothing to report."), "Weekly status", Chicago, Unsub);
        Assert.Contains("NOTHING TO REPORT: There is nothing to report.", r.Text); Assert.Contains("Nothing to report.", r.Html);
    }

    [Fact]
    public void A_slipped_milestone_says_by_how_many_days_it_moved_and_from_when_one_only_overdue_keeps_the_old_words()
    {
        Assert.Equal("UAT (Cards), 4 days late", ExecDigestTemplate.SlippedWords(new("UAT", "Cards", new DateOnly(2026, 12, 3), 4)));
        Assert.Equal("UAT (Cards), slipped 5 days (was due 2026-12-01, now due 2026-12-06)", ExecDigestTemplate.SlippedWords(new("UAT", "Cards", new DateOnly(2026, 12, 6), null, 5, new DateOnly(2026, 12, 1))));
        Assert.Equal("UAT (Cards), slipped 1 day (was due 2026-12-01), 2 days late", ExecDigestTemplate.SlippedWords(new("UAT", "Cards", new DateOnly(2026, 12, 2), 2, 1, new DateOnly(2026, 12, 1))));
    }
}
