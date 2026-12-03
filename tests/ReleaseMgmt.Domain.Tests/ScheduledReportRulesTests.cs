using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-217: the pure rules of scheduled reports: when a weekly, a monthly and a one-off schedule fire, in the schedule's zone and through a clock change, and who may read which report.</summary>
public class ScheduledReportRulesTests
{
    private static readonly TimeZoneInfo Chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
    private static readonly TimeOnly Eight = new(8, 0);
    private static DateTime Utc(string s) => DateTime.SpecifyKind(DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal), DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-12-15T14:00:00Z", "2026-12-15T14:00:00Z")]   // exactly at the time
    [InlineData("2026-12-15T13:59:59Z", "2026-11-15T14:00:00Z")]   // a second before: last month's
    [InlineData("2027-01-02T00:00:00Z", "2026-12-15T14:00:00Z")]
    [InlineData("2027-01-31T23:00:00Z", "2027-01-15T14:00:00Z")]
    public void A_monthly_schedule_fires_on_its_day_at_its_time_in_the_zone(string now, string expected) =>
        Assert.Equal(Utc(expected), ScheduledReportSchedule.LatestFire("Monthly", null, 15, null, Eight, Chicago, Utc(now)));

    [Fact]
    public void A_monthly_schedule_crosses_the_year_and_follows_the_zone_through_a_clock_change()
    {
        Assert.Equal(Utc("2027-01-15T14:00:00Z"), ScheduledReportSchedule.NextFire("Monthly", null, 15, null, Eight, Chicago, Utc("2026-12-15T14:00:00Z")));
        Assert.Equal(Utc("2026-12-28T14:00:00Z"), ScheduledReportSchedule.LatestFire("Monthly", null, 28, null, Eight, Chicago, Utc("2027-01-10T00:00:00Z")));
        // summer time starts 2027-03-14: the 15th at 08:00 is 14:00 UTC before the change and 13:00 UTC after it
        Assert.Equal(Utc("2027-02-15T14:00:00Z"), ScheduledReportSchedule.LatestFire("Monthly", null, 15, null, Eight, Chicago, Utc("2027-03-10T00:00:00Z")));
        Assert.Equal(Utc("2027-03-15T13:00:00Z"), ScheduledReportSchedule.NextFire("Monthly", null, 15, null, Eight, Chicago, Utc("2027-03-10T00:00:00Z")));
        // day 28 exists in every month: february included
        Assert.Equal(Utc("2027-02-28T14:00:00Z"), ScheduledReportSchedule.NextFire("Monthly", null, 28, null, Eight, Chicago, Utc("2027-02-01T00:00:00Z")));
    }

    [Fact]
    public void A_one_off_fires_once_on_its_day_and_never_again()
    {
        Assert.Null(ScheduledReportSchedule.LatestFire("Once", null, null, "2026-12-24", Eight, Chicago, Utc("2026-12-24T13:59:59Z")));   // not yet
        Assert.Equal(Utc("2026-12-24T14:00:00Z"), ScheduledReportSchedule.NextFire("Once", null, null, "2026-12-24", Eight, Chicago, Utc("2026-12-20T00:00:00Z")));
        Assert.Equal(Utc("2026-12-24T14:00:00Z"), ScheduledReportSchedule.LatestFire("Once", null, null, "2026-12-24", Eight, Chicago, Utc("2026-12-24T14:00:00Z")));
        Assert.Equal(Utc("2026-12-24T14:00:00Z"), ScheduledReportSchedule.LatestFire("Once", null, null, "2026-12-24", Eight, Chicago, Utc("2027-06-01T00:00:00Z")));   // the same instant for ever: one period key
        Assert.Null(ScheduledReportSchedule.NextFire("Once", null, null, "2026-12-24", Eight, Chicago, Utc("2026-12-24T14:00:00Z")));
    }

    [Fact]
    public void A_weekly_schedule_is_the_digests_rule_and_a_bad_combination_has_no_fire()
    {
        Assert.Equal(Utc("2026-12-07T14:00:00Z"), ScheduledReportSchedule.LatestFire("Weekly", 1, null, null, Eight, Chicago, Utc("2026-12-10T03:00:00Z")));
        Assert.Equal(Utc("2026-12-14T14:00:00Z"), ScheduledReportSchedule.NextFire("Weekly", 1, null, null, Eight, Chicago, Utc("2026-12-07T14:00:00Z")));
        Assert.Null(ScheduledReportSchedule.LatestFire("Weekly", null, null, null, Eight, Chicago, Utc("2026-12-10T03:00:00Z")));
        Assert.Null(ScheduledReportSchedule.NextFire("Fortnightly", 1, null, null, Eight, Chicago, Utc("2026-12-10T03:00:00Z")));
        Assert.Equal("On day 15 of every month at 08:00 (America/Chicago)", ScheduledReportSchedule.FrequencyWords("Monthly", null, 15, null, "08:00", "America/Chicago"));
        Assert.Equal("Once, on 2026-12-24 at 08:00 (UTC)", ScheduledReportSchedule.FrequencyWords("Once", null, null, "2026-12-24", "08:00", "UTC"));
    }

    [Theory]
    [InlineData("gates", "Viewer")]
    [InlineData("analytics-vp", "GovernanceOfficer")]
    [InlineData("portfolio", "RTE")]
    public void Every_catalogue_report_is_readable_by_every_signed_in_role_today_and_nobody_else(string report, string role)
    {
        Assert.True(ScheduledReportAccess.MayRead(report, role));
        Assert.False(ScheduledReportAccess.MayRead(report, "Stranger"));
        Assert.Equal(Roles.All, ScheduledReportAccess.RolesFor(report));
    }

    [Fact]
    public void The_formats_say_which_travel_as_an_attachment_and_their_file_types()
    {
        Assert.False(ScheduledReportFormats.IsAttachment("Html"));
        Assert.True(ScheduledReportFormats.IsAttachment("Pdf")); Assert.True(ScheduledReportFormats.IsAttachment("Csv"));
        Assert.Equal(("pdf", "application/pdf"), (ScheduledReportFormats.Extension("Pdf"), ScheduledReportFormats.ContentType("Pdf")));
        Assert.StartsWith("text/csv", ScheduledReportFormats.ContentType("Csv"));
    }
}
