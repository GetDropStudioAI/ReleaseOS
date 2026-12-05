using Ical.Net.CalendarComponents;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Services;
using IcsCalendar = Ical.Net.Calendar;

namespace ReleaseMgmt.Infrastructure.Microsoft365;

/// <summary>One event ReleaseOS wants in the shared Outlook calendar: what it is about, and the event as its ICS feed carries it. <see cref="Cancelled"/> is the ICS STATUS:CANCELLED (the event is removed from Outlook).</summary>
public sealed record CalendarPlanEntry(string Uid, string SubjectType, string SubjectId, Microsoft365EventValue Value, bool Cancelled);

/// <summary>
/// ICS parity by construction (REOS-172): the events written to Outlook are the events the ICS feed already carries, read back from the feed's own text, so an Outlook event and a subscriber's calendar entry say the same thing about the same
/// release window, freeze or CAB meeting: same UID, title, times, place, notes and type. Only four kinds are written (a release's target date, deployment windows, freezes and chill windows, CAB meetings); the rest of the feed (gates, milestones, client dates,
/// runbook steps) stays an ICS-only matter. The feed is built for the workspace that is current (<see cref="ReleaseMgmt.Domain.Common.WorkspaceScope"/>), with the CAB meetings only while the CAB module is on, exactly as the feed itself does.
/// </summary>
public sealed class Microsoft365Planner(IcsFeedService ics)
{
    public async Task<IReadOnlyList<CalendarPlanEntry>> PlanAsync(CancellationToken ct)
    {
        var text = await ics.BuildAsync(IcsScopes.All, null, "system", ct) ?? "";
        return Parse(text);
    }

    /// <summary>The Outlook events inside an ICS file's text (the part tests compare with a feed).</summary>
    public static IReadOnlyList<CalendarPlanEntry> Parse(string icsText)
    {
        var cal = IcsCalendar.Load(icsText);
        var list = new List<CalendarPlanEntry>();
        if (cal is null) return list;
        foreach (var e in cal.Events.OrderBy(x => x.Uid, StringComparer.Ordinal))
        {
            if (e.Uid is not { } uid || Microsoft365Rules.SubjectOfUid(uid) is not { } subject) continue;
            list.Add(new(uid, subject.Type, subject.Id, ValueOf(e, uid), string.Equals(e.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)));
        }
        return list;
    }

    private static Microsoft365EventValue ValueOf(CalendarEvent e, string uid)
    {
        var ds = e.DtStart ?? throw new InvalidOperationException($"The ICS event {uid} has no start");
        var de = e.DtEnd ?? throw new InvalidOperationException($"The ICS event {uid} has no end");
        var allDay = !ds.HasTime;
        var start = allDay ? ds.Value.ToString("yyyy-MM-dd") : ds.AsUtc.ToString("yyyy-MM-ddTHH:mm:ss") + "Z";
        var end = allDay ? de.Value.ToString("yyyy-MM-dd") : de.AsUtc.ToString("yyyy-MM-ddTHH:mm:ss") + "Z";
        var cats = e.Categories?.OrderBy(c => c, StringComparer.Ordinal).ToArray() ?? [];
        var showAs = string.Equals(e.Transparency, "TRANSPARENT", StringComparison.OrdinalIgnoreCase) ? "free" : "busy";
        return new(uid, e.Summary ?? "", start, end, allDay, string.IsNullOrWhiteSpace(e.Location) ? null : e.Location, cats, string.IsNullOrWhiteSpace(e.Description) ? null : e.Description, showAs, e.Sequence);
    }
}
