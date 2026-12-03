using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-214: the pure rules of the executive digest: when it goes out, how a risk level becomes a word and a shape, and which sentence is the one reason.</summary>
public class ExecDigestRulesTests
{
    private static readonly TimeZoneInfo Chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
    private static DateTime Utc(string s) => DateTime.SpecifyKind(DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal), DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-12-07T14:00:00Z", "2026-12-07T14:00:00Z")]   // exactly at the time
    [InlineData("2026-12-07T13:59:59Z", "2026-11-30T14:00:00Z")]   // a second before: last week's
    [InlineData("2026-12-10T03:00:00Z", "2026-12-07T14:00:00Z")]
    [InlineData("2026-12-13T23:00:00Z", "2026-12-07T14:00:00Z")]   // Sunday evening
    public void The_latest_fire_is_the_most_recent_monday_08_00_in_the_zone_in_UTC(string now, string expected) =>
        Assert.Equal(Utc(expected), ExecDigestSchedule.LatestFire(1, new TimeOnly(8, 0), Chicago, Utc(now)));

    [Fact]
    public void The_next_fire_is_a_week_after_the_latest_and_follows_the_zone_through_a_clock_change()
    {
        Assert.Equal(Utc("2026-12-14T14:00:00Z"), ExecDigestSchedule.NextFire(1, new TimeOnly(8, 0), Chicago, Utc("2026-12-07T14:00:00Z")));
        // the US moves to summer time on 2027-03-14: Monday 08:00 is 14:00 UTC before it and 13:00 UTC after
        Assert.Equal(Utc("2027-03-08T14:00:00Z"), ExecDigestSchedule.LatestFire(1, new TimeOnly(8, 0), Chicago, Utc("2027-03-10T00:00:00Z")));
        Assert.Equal(Utc("2027-03-15T13:00:00Z"), ExecDigestSchedule.NextFire(1, new TimeOnly(8, 0), Chicago, Utc("2027-03-10T00:00:00Z")));
        // a time the zone skips moves an hour on rather than being lost: Sunday 02:30 on the day the clocks go forward
        Assert.Equal(Utc("2027-03-14T08:30:00Z"), ExecDigestSchedule.LatestFire(0, new TimeOnly(2, 30), Chicago, Utc("2027-03-14T09:00:00Z")));
    }

    [Fact]
    public void A_weekday_is_found_whatever_the_zones_date_is_in_UTC()
    {
        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");   // Monday 08:00 there is Sunday 23:00 UTC
        Assert.Equal(Utc("2026-12-06T23:00:00Z"), ExecDigestSchedule.LatestFire(1, new TimeOnly(8, 0), tokyo, Utc("2026-12-07T10:00:00Z")));
        Assert.Equal("schedule:2026-12-06T23:00:00Z", ExecDigestSchedule.PeriodKey(Utc("2026-12-06T23:00:00Z")));
    }

    [Theory]
    [InlineData("08:00", true)] [InlineData("00:00", true)] [InlineData("23:59", true)] [InlineData("24:00", false)] [InlineData("8:00", false)] [InlineData("08:60", false)] [InlineData("", false)] [InlineData("08-00", false)]
    public void A_time_is_hours_and_minutes(string text, bool ok) => Assert.Equal(ok, ExecDigestSchedule.TryTime(text, out _));

    [Theory]
    [InlineData("America/Chicago", true)] [InlineData("UTC", true)] [InlineData("Mars/Olympus", false)] [InlineData("", false)] [InlineData(null, false)]
    public void A_zone_is_one_the_host_knows(string? id, bool ok) => Assert.Equal(ok, ExecDigestSchedule.TryZone(id, out _));

    [Theory]
    [InlineData("Low", "On track", "●")] [InlineData("Medium", "On track", "●")] [InlineData("High", "At risk", "▲")] [InlineData("Critical", "Off track", "■")]
    public void Health_is_the_risk_level_in_a_word_with_a_shape_of_its_own(string level, string word, string shape)
    {
        Assert.Equal(word, ExecDigestHealth.FromRiskLevel(level));
        Assert.Equal(shape, ExecDigestHealth.Shape(word));
    }

    private static RiskFactorView F(string rule, bool applied, int points, string why) => new(rule, rule, applied, points, 3, why, "source", []);
    private static ReleaseRiskView View(params RiskFactorView[] factors) => new("t", "T", "Gated", true, "High", 4, "rule", "v", DateTime.UtcNow, "", factors, "", "advisory");

    [Fact]
    public void The_reason_is_the_rule_that_added_the_most_in_its_own_sentence_and_the_first_in_rule_order_when_tied()
    {
        Assert.Equal("Nothing is stopping this release.", ExecDigestHealth.Reason(View(F("Blockers", false, 0, "Nothing stops the move."))));
        Assert.Equal("Two gates are late.", ExecDigestHealth.Reason(View(F("Blockers", true, 1, "One item stops it."), F("GateSlip", true, 2, "Two gates are late."))));
        Assert.Equal("One item stops it.", ExecDigestHealth.Reason(View(F("Blockers", true, 2, "One item stops it."), F("GateSlip", true, 2, "Two gates are late."))));
    }

    [Fact]
    public void A_long_reason_is_cut_at_a_word_with_an_ellipsis()
    {
        var long1 = string.Join(" ", Enumerable.Repeat("blocked", 60)) + ".";
        var r = ExecDigestHealth.Reason(View(F("Blockers", true, 3, long1)), 100);
        Assert.True(r.Length <= 100); Assert.EndsWith("…", r); Assert.DoesNotContain("blocke…", r);
    }

    [Fact]
    public void A_figure_is_a_number_or_a_dash_with_the_reason_never_a_zero_standing_in_for_nothing()
    {
        Assert.True(DigestFigure.Of(0).Has);
        var missing = DigestFigure.Missing("no release finished this week");
        Assert.False(missing.Has); Assert.Null(missing.Value); Assert.Equal("no release finished this week", missing.Why);
    }
}
