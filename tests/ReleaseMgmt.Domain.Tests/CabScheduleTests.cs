using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-178: where a CAB series lands. A fixed set of patterns, holidays and weekends move one meeting to the next business day, and the rest still count from the first.</summary>
public class CabScheduleTests
{
    private static readonly DateTime Thu = new(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc);   // a Thursday
    private static readonly IReadOnlyDictionary<DateOnly, string> None = new Dictionary<DateOnly, string>();
    private static readonly IReadOnlyDictionary<DateOnly, string> Holidays = new Dictionary<DateOnly, string> { [new(2026, 12, 24)] = "Christmas Eve", [new(2026, 12, 25)] = "Christmas Day" };

    [Theory]
    [InlineData("Weekly", 7)]
    [InlineData("Every2Weeks", 14)]
    [InlineData("Every4Weeks", 28)]
    public void Each_pattern_steps_a_fixed_number_of_days(string pattern, int days)
    {
        var slots = CabSchedule.Plan(Thu, 60, pattern, 4, None);
        Assert.Equal([1, 2, 3, 4], slots.Select(s => s.Index));
        Assert.Equal(Enumerable.Range(0, 4).Select(i => Thu.AddDays(days * i)), slots.Select(s => s.StartsAt));
        Assert.All(slots, s => { Assert.Equal(s.StartsAt.AddMinutes(60), s.EndsAt); Assert.Null(s.MovedFrom); });
    }

    [Fact]
    public void No_repeat_is_one_meeting_exactly_where_it_was_put()
    {
        var one = Assert.Single(CabSchedule.Plan(Thu, 90, CabRepeatPatterns.None, 12, None));
        Assert.Equal(Thu, one.StartsAt);
        Assert.Equal(Thu.AddMinutes(90), one.EndsAt);
    }

    [Fact]
    public void A_holiday_moves_that_meeting_to_the_next_business_day_and_says_why_and_the_others_stay()
    {
        var slots = CabSchedule.Plan(Thu, 60, CabRepeatPatterns.Weekly, 4, Holidays);   // 12-17, 12-24 (holiday), 12-31, 01-07
        Assert.Equal(new DateTime(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc), slots[0].StartsAt);
        Assert.Equal(new DateTime(2026, 12, 28, 15, 0, 0, DateTimeKind.Utc), slots[1].StartsAt);   // 24th is a holiday, 25th too, then a weekend: Monday
        Assert.Equal(new DateOnly(2026, 12, 24), slots[1].MovedFrom);
        Assert.Equal("Christmas Eve", slots[1].MovedBecause);
        Assert.Equal(new DateTime(2026, 12, 31, 15, 0, 0, DateTimeKind.Utc), slots[2].StartsAt);   // counts from the first, not from the moved one
        Assert.Equal(new DateTime(2027, 1, 7, 15, 0, 0, DateTimeKind.Utc), slots[3].StartsAt);
        Assert.Null(slots[2].MovedFrom);
    }

    [Fact]
    public void A_weekend_start_moves_to_Monday_and_names_the_weekday()
    {
        var sat = new DateTime(2026, 12, 19, 15, 0, 0, DateTimeKind.Utc);
        var s = Assert.Single(CabSchedule.Plan(sat, 30, CabRepeatPatterns.None, 1, None));
        Assert.Equal(new DateTime(2026, 12, 21, 15, 0, 0, DateTimeKind.Utc), s.StartsAt);
        Assert.Equal("Saturday", s.MovedBecause);
    }

    [Fact]
    public void The_fixed_sets_are_the_whole_menu_and_the_uid_never_depends_on_a_date()
    {
        Assert.Equal(["Weekly", "Every2Weeks", "Every4Weeks"], CabRepeatPatterns.All);
        Assert.Equal([4, 8, 12, 26], CabRepeatPatterns.Counts);
        Assert.Contains(CabRepeatPatterns.DefaultCount, CabRepeatPatterns.Counts);
        Assert.Throws<ArgumentOutOfRangeException>(() => CabRepeatPatterns.StepDays("Daily"));
        Assert.Equal("abc-cab@releasemgmt", CabCalendarIds.Uid("abc"));
        Assert.Equal(["Accepted", "Declined", "Tentative"], CabResponses.Answers);
    }
}
