using System.Globalization;

namespace ReleaseMgmt.Domain.Services;

/// <summary>REOS-217: the guards of scheduled reports.</summary>
public static class ScheduledReportGuards
{
    public const string EmailOff = "EmailOff", PublicUrlMissing = "PublicUrlMissing", NoRecipients = "NoRecipients", BadZone = "BadZone", BadTime = "BadTime", BadFrequency = "BadFrequency", BadWeekDay = "BadWeekDay",
        BadDayOfMonth = "BadDayOfMonth", BadRunOn = "BadRunOn", BadSubject = "BadSubject", BadName = "BadName", BadAddress = "BadAddress", BadFormat = "BadFormat", BadFilters = "BadFilters", BadSection = "BadSection",
        UnknownReport = "UnknownReport", Unsubscribed = "Unsubscribed", AlreadyRecipient = "AlreadyRecipient", NotMember = "NotMember", NotAllowed = "NotAllowed", NoAccess = "NoAccess", NotOwner = "NotOwner",
        DuplicateName = "DuplicateName", WrongState = "WrongState", TooLarge = "TooLarge", Gone = "Gone";
}

/// <summary>
/// REOS-217 (D61): which roles may read a report, therefore receive it and own a schedule for it. Every report of the export catalogue (REOS-213) is readable by any signed-in role in the workspace (<c>Policies.Read</c>), so
/// today the answer is the same for all of them; the rule is one place so a report that needs a narrower role (an audit pack: <c>AuditRead</c>) is narrowed here and nowhere else.
/// </summary>
public static class ScheduledReportAccess
{
    public static IReadOnlyList<string> RolesFor(string reportKey) => Common.Roles.All;

    public static bool MayRead(string reportKey, string role) => RolesFor(reportKey).Contains(role, StringComparer.Ordinal);
}

/// <summary>The formats of a scheduled report: HTML is the report in the body of the email, PDF and CSV are an attachment.</summary>
public static class ScheduledReportFormats
{
    public const string Html = "Html", Pdf = "Pdf", Csv = "Csv";
    public static readonly IReadOnlyList<string> All = [Html, Pdf, Csv];
    public static bool IsAttachment(string format) => format is Pdf or Csv;
    public static string Extension(string format) => format switch { Pdf => "pdf", Csv => "csv", _ => "html" };
    public static string ContentType(string format) => format switch { Pdf => "application/pdf", Csv => "text/csv; charset=utf-8", _ => "text/html; charset=utf-8" };
}

/// <summary>
/// REOS-217: when a schedule fires. Pure, so a frozen test clock drives it. Weekly is the digest's rule (<see cref="ExecDigestSchedule"/>); Monthly is a day 1 to 28 (so every month has it); Once is one calendar day. All are a local
/// time in the schedule's zone, so a daylight-saving change keeps the clock time (a time the zone skips moves an hour on).
/// </summary>
public static class ScheduledReportSchedule
{
    public const string Weekly = "Weekly", Monthly = "Monthly", Once = "Once";
    public static readonly IReadOnlyList<string> Frequencies = [Weekly, Monthly, Once];
    public const string DefaultTime = "08:00";

    public static bool TryRunOn(string? text, out DateOnly day) { day = default; return text is { Length: 10 } && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day); }

    private static DateTime At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>The latest scheduled instant at or before <paramref name="now"/> (UTC), or null when there is none yet (a one-off whose day has not come).</summary>
    public static DateTime? LatestFire(string frequency, int? weekDay, int? dayOfMonth, string? runOn, TimeOnly time, TimeZoneInfo zone, DateTime now)
    {
        now = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        switch (frequency)
        {
            case Weekly when weekDay is { } wd: return ExecDigestSchedule.LatestFire(wd, time, zone, now);
            case Monthly when dayOfMonth is { } dom:
                {
                    var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));
                    for (var back = 0; back < 3; back++)
                    {
                        var month = new DateOnly(local.Year, local.Month, 1).AddMonths(-back);
                        var fire = At(new DateOnly(month.Year, month.Month, dom), time, zone);
                        if (fire <= now) return fire;
                    }
                    return null;
                }
            case Once when TryRunOn(runOn, out var day):
                {
                    var fire = At(day, time, zone);
                    return fire <= now ? fire : null;
                }
            default: return null;
        }
    }

    /// <summary>The next scheduled instant after <paramref name="now"/> (UTC), or null for a one-off that has passed.</summary>
    public static DateTime? NextFire(string frequency, int? weekDay, int? dayOfMonth, string? runOn, TimeOnly time, TimeZoneInfo zone, DateTime now)
    {
        now = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        switch (frequency)
        {
            case Weekly when weekDay is { } wd: return ExecDigestSchedule.NextFire(wd, time, zone, now);
            case Monthly when dayOfMonth is { } dom:
                {
                    var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));
                    for (var ahead = 0; ahead < 3; ahead++)
                    {
                        var month = new DateOnly(local.Year, local.Month, 1).AddMonths(ahead);
                        var fire = At(new DateOnly(month.Year, month.Month, dom), time, zone);
                        if (fire > now) return fire;
                    }
                    return null;
                }
            case Once when TryRunOn(runOn, out var day):
                {
                    var fire = At(day, time, zone);
                    return fire > now ? fire : null;
                }
            default: return null;
        }
    }

    public static string FrequencyWords(string frequency, int? weekDay, int? dayOfMonth, string? runOn, string time, string zoneId) => frequency switch
    {
        Weekly when weekDay is { } wd => $"Every {ExecDigestSchedule.WeekDayName(wd)} at {time} ({zoneId})",
        Monthly when dayOfMonth is { } dom => $"On day {dom} of every month at {time} ({zoneId})",
        Once => $"Once, on {runOn} at {time} ({zoneId})",
        _ => frequency,
    };
}
