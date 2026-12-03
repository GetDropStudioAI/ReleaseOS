using System.Globalization;
using ReleaseMgmt.Domain.Ai;

namespace ReleaseMgmt.Domain.Services;

/// <summary>REOS-214: the guards of the executive weekly digest.</summary>
public static class ExecDigestGuards
{
    public const string EmailOff = "EmailOff", PublicUrlMissing = "PublicUrlMissing", NoRecipients = "NoRecipients", BadZone = "BadZone", BadTime = "BadTime", BadScope = "BadScope", BadWeekDay = "BadWeekDay",
        BadSubject = "BadSubject", BadAddress = "BadAddress", Unsubscribed = "Unsubscribed", AlreadyRecipient = "AlreadyRecipient", NotMember = "NotMember", NoAccess = "NoAccess", NotSet = "NotSet", Off = "DigestOff";
}

/// <summary>
/// REOS-214 (D61): the health of a release in the executive digest. It is NOT a new score. It is the level of the existing explainable release risk score (REOS-187, <see cref="ReleaseRiskRules"/>: fixed rules over stored inputs, which
/// already include the same readiness blockers Advance checks, late gates, waivers and freeze windows), put into three words: Low and Medium are On track, High is At risk, Critical is Off track. A health is always a word and a shape, never colour alone.
/// </summary>
public static class ExecDigestHealth
{
    public const string OnTrack = "On track", AtRisk = "At risk", OffTrack = "Off track";
    public const string Rule = "Health comes from the release risk score: Low or Medium is On track, High is At risk, Critical is Off track.";

    public static string FromRiskLevel(string level) => level switch
    {
        ChangeRiskLevels.Critical => OffTrack,
        ChangeRiskLevels.High => AtRisk,
        _ => OnTrack,
    };

    /// <summary>A shape beside the word (the word is what carries the meaning): a circle, a triangle, a square.</summary>
    public static string Shape(string health) => health switch { OffTrack => "■", AtRisk => "▲", _ => "●" };

    /// <summary>The one reason for a release, as a sentence: the rule that added the most points (the first of them in rule order when tied), in its own words. Nothing applied means nothing is in the way.</summary>
    public static string Reason(ReleaseRiskView view, int maxLength = 240)
    {
        var top = view.Factors.Where(f => f.Applied).OrderByDescending(f => f.Points).FirstOrDefault();
        var text = top is null ? "Nothing is stopping this release." : top.Why.Trim();
        if (text.Length <= maxLength) return text;
        var cut = text[..(maxLength - 1)];
        var space = cut.LastIndexOf(' ');
        return (space > maxLength / 2 ? cut[..space] : cut).TrimEnd(',', ';', ':', ' ') + "…";
    }
}

/// <summary>A number that could be worked out, or a dash and why not. A figure that cannot be computed is never shown as zero.</summary>
public sealed record DigestFigure(double? Value, string? Why)
{
    public static DigestFigure Of(double value) => new(value, null);
    public static DigestFigure Missing(string why) => new(null, why);
    public bool Has => Value is not null;
}

public sealed record DigestRelease(string Key, string Name, string Workspace, DateOnly Target, string Status, string Health, string Reason, string Owner, string? Link, bool Overdue);
public sealed record DigestGateLine(string Gate, string Release, DateOnly? DueOn);
/// <summary><c>SlipDays</c> (REOS-216) is the days the due date has moved later since the milestone was added, read from the audit trail; <c>WasDueOn</c> is that original date. Both are null when it never moved.</summary>
public sealed record DigestMilestoneLine(string Milestone, string Release, DateOnly DueOn, int? DaysLate, int? SlipDays = null, DateOnly? WasDueOn = null);
public sealed record DigestDecision(string Title, string Detail, string Release, string DueAtUtc, string? ActionBy);

/// <param name="PreviousAt">When the previous digest was sent, or null when there is none to compare with (the first digest).</param>
public sealed record DigestHeadline(int InFlight, int OnTrack, int AtRisk, int OffTrack, DateTime? PreviousAt, int? PreviousInFlight, int? PreviousOnTrack, int? PreviousAtRisk, int? PreviousOffTrack);

/// <param name="MedianCycle">REOS-215: the median gate cycle time in hours over the last 28 days (analytics M29, "All gates"), or a dash with the reason when fewer than 3 gates were certified; null when the digest was built without it.</param>
/// <param name="FirstPass">REOS-215: the share of gates first certified in those 28 days that were never failed or de-certified (analytics M30, "All gates"); same dash rule.</param>
public sealed record DigestGates(int PassedThisWeek, int WaiversGranted, IReadOnlyList<DigestGateLine> DueNextWeek, int DueNextWeekCount, IReadOnlyList<DigestGateLine> Overdue, int OverdueCount,
    DigestFigure? MedianCycle = null, DigestFigure? FirstPass = null);
public sealed record DigestMilestones(int HitThisWeek, IReadOnlyList<DigestMilestoneLine> Slipped, int SlippedCount, IReadOnlyList<DigestMilestoneLine> DueNextWeek, int DueNextWeekCount);
/// <summary>The delivery figures use the analytics definitions: M10 (change failure rate: the share of releases that finished with anything but Successful) and M23 (deployments and rollbacks). The trend is the four weeks before this week.</summary>
public sealed record DigestDelivery(DigestFigure ChangeFailureThisWeek, int ReleasesFinishedThisWeek, DigestFigure ChangeFailureTrend, int ReleasesFinishedTrend,
    DigestFigure RollbacksThisWeek, DigestFigure RollbacksWeeklyAverage, DigestFigure DeploymentsThisWeek, DigestFigure DeploymentsWeeklyAverage);

/// <summary>Everything the digest says, with no markup. The template turns it into HTML and text; nothing else is read when it is rendered, so the preview and the mail cannot differ.</summary>
public sealed record DigestModel(DateTime GeneratedAtUtc, DateTime WeekFromUtc, string ZoneId, IReadOnlyList<string> Workspaces, string? PortfolioLink,
    DigestHeadline Headline, IReadOnlyList<DigestRelease> Releases, int ReleasesNotShown, DigestGates Gates, DigestMilestones Milestones, DigestDelivery Delivery,
    IReadOnlyList<DigestDecision> Decisions, int DecisionsNotShown, string? NoDataReason, string? DataQuality = null)
{
    /// <summary>Nothing to report: no release in flight and nothing happened this week. Then nothing is mailed to the team and the log says so.</summary>
    public bool NothingToReport => NoDataReason is not null;
}

/// <summary>The unit a settings row names: when the digest goes out. Pure, so a frozen test clock drives it.</summary>
public static class ExecDigestSchedule
{
    public const int DefaultWeekDay = 1;
    public const string DefaultTime = "08:00";
    public const string DefaultSubject = "ReleaseOS weekly release status";

    public static bool TryZone(string? id, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64) return false;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(id); return true; }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
    }

    public static bool TryTime(string? text, out TimeOnly time)
    {
        time = default;
        return text is { Length: 5 } && text[2] == ':' && TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    /// <summary>The latest scheduled instant at or before <paramref name="now"/> (UTC): the most recent <paramref name="weekDay"/> at <paramref name="time"/> in <paramref name="zone"/>. A time the zone skips (a DST change) moves an hour on.</summary>
    public static DateTime LatestFire(int weekDay, TimeOnly time, TimeZoneInfo zone, DateTime now)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(now, DateTimeKind.Utc), zone);
        var day = DateOnly.FromDateTime(local);
        for (var back = 0; back < 8; back++)
        {
            var d = day.AddDays(-back);
            if ((int)d.DayOfWeek != weekDay) continue;
            var fire = At(d, time, zone);
            if (fire <= now) return fire;
        }
        throw new InvalidOperationException("No scheduled instant in the last eight days"); // unreachable: a weekday recurs within seven
    }

    /// <summary>The next scheduled instant after <paramref name="now"/> (UTC).</summary>
    public static DateTime NextFire(int weekDay, TimeOnly time, TimeZoneInfo zone, DateTime now)
    {
        var latest = LatestFire(weekDay, time, zone, now);
        var local = TimeZoneInfo.ConvertTimeFromUtc(latest, zone);
        var next = At(DateOnly.FromDateTime(local).AddDays(7), time, zone);
        return next > now ? next : At(DateOnly.FromDateTime(local).AddDays(14), time, zone);
    }

    private static DateTime At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    public static string PeriodKey(DateTime fireUtc) => "schedule:" + DateTime.SpecifyKind(fireUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string WeekDayName(int weekDay) => ((DayOfWeek)weekDay).ToString();
}
