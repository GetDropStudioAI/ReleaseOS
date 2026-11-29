using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>
/// REOS-178: how a CAB meeting looks in a calendar, in the ICS feeds and in the invitation mail, so both say the same thing about the same event. Ical.Net builds and writes it (D21).
/// <list type="bullet">
/// <item>UID = <c>{meetingId}-cab@releasemgmt</c> (<see cref="CabCalendarIds.Uid"/>), never derived from a date: moving the meeting updates the event a subscriber or an invitee already has, so it shows once.</item>
/// <item>SEQUENCE = the meeting's Version - 1 (it only grows, RFC 5545 3.8.7.4). DTSTAMP and LAST-MODIFIED are the meeting's stored times, never the clock: an unchanged database gives a byte-identical file.</item>
/// <item>A cancelled meeting stays as STATUS:CANCELLED, so a calendar that has it removes it instead of keeping a ghost.</item>
/// <item>Times are UTC in the file (a client shows them in the person's own zone).</item>
/// </list>
/// </summary>
public static class CabCalendar
{
    public const string ProdId = "-//ReleaseOS//CAB meeting//EN";
    private static CalDateTime Utc(DateTime t) => new(DateTime.SpecifyKind(t, DateTimeKind.Utc), "UTC");

    public static string Summary(CabMeetings m) => $"CAB meeting: {m.Title}";

    public static string StatusOf(CabMeetings m) => m.Status == CabMeetingStatuses.Cancelled ? "CANCELLED" : "CONFIRMED";

    public static int SequenceOf(CabMeetings m) => m.Version - 1;

    public static DateTime StampOf(CabMeetings m) => m.LastChangedAt ?? m.CreatedAt;

    /// <summary>The text under the title: who chairs it and where to answer. No agenda, no change keys, no minutes (titles and times only, as every feed).</summary>
    public static string Description(string chairName, int? seriesIndex, int? seriesCount) =>
        $"Chair: {chairName}" + (seriesIndex is int i && seriesCount is int n ? $"\nMeeting {i} of {n} in a series" : "") + "\nAccept, decline or mark tentative in ReleaseOS.";

    /// <summary>
    /// An invitation (METHOD:REQUEST) or a cancellation (METHOD:CANCEL, when every meeting given is cancelled) for one person: the meetings given, each as its own event with its own stable UID. The organiser is the system's
    /// sender address with the chair's name; answers are given in the app, so no reply is asked for (RSVP=FALSE).
    /// </summary>
    public static string Invitation(IReadOnlyList<CabMeetings> meetings, string workspace, IReadOnlyDictionary<string, string> names, IReadOnlyDictionary<string, int> seriesCounts,
        string recipientName, string recipientAddress, string organizerAddress)
    {
        var cancel = meetings.All(m => m.Status == CabMeetingStatuses.Cancelled);
        var cal = new Calendar { ProductId = ProdId, Version = "2.0", Method = cancel ? "CANCEL" : "REQUEST" };
        foreach (var m in meetings.OrderBy(x => x.StartsAt).ThenBy(x => x.Id, StringComparer.Ordinal))
        {
            var chair = names.GetValueOrDefault(m.ChairUserId, m.ChairUserId);
            var ev = new CalendarEvent
            {
                Uid = CabCalendarIds.Uid(m.Id), Summary = $"{workspace} · {Summary(m)}", DtStart = Utc(m.StartsAt), DtEnd = Utc(m.EndsAt), Sequence = SequenceOf(m),
                DtStamp = Utc(StampOf(m)), LastModified = Utc(StampOf(m)), Status = StatusOf(m), Location = m.Location, Transparency = "OPAQUE",
                Description = Description(chair, m.SeriesIndex, m.SeriesId is { } sid && seriesCounts.TryGetValue(sid, out var n) ? n : null),
                Organizer = new Organizer($"mailto:{organizerAddress}") { CommonName = chair },
            };
            ev.Attendees.Add(new Attendee($"mailto:{recipientAddress}") { CommonName = recipientName, ParticipationStatus = "NEEDS-ACTION", Rsvp = false });
            cal.Events.Add(ev);
        }
        return new CalendarSerializer().SerializeToString(cal) ?? "";
    }

    /// <summary>
    /// The calendar file for an invitation mail, read at the moment it is sent so it is always the meeting as it is now. An invitation about a series (<c>CabMeetingSeries</c>) carries every planned meeting of the series the
    /// person is on the roll of; one about a meeting carries that meeting. Null when there is nothing to attach (the meeting or the person is gone): the mail goes without a file, never fails for it.
    /// </summary>
    public static async Task<string?> InvitationForAsync(ReleaseDbContext db, string entityType, string entityId, string userId, string workspace, string organizerAddress, CancellationToken ct)
    {
        List<CabMeetings> meetings;
        if (entityType == "CabMeetingSeries")
            meetings = await db.Set<CabMeetings>().AsNoTracking().Where(m => m.SeriesId == entityId && db.Set<CabAttendees>().Any(a => a.MeetingId == m.Id && a.UserId == userId)).ToListAsync(ct);
        else if (entityType == "CabMeeting")
            meetings = await db.Set<CabMeetings>().AsNoTracking().Where(m => m.Id == entityId).ToListAsync(ct);
        else return null;
        if (meetings.Count == 0) return null;
        var user = await db.Set<Users>().AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.DisplayName, u.Email }).SingleOrDefaultAsync(ct);
        if (user is null) return null;
        var ids = meetings.Select(m => m.ChairUserId).Distinct().ToList();
        var names = await db.Set<Users>().AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var sids = meetings.Select(m => m.SeriesId).OfType<string>().Distinct().ToList();
        var counts = sids.Count == 0 ? [] : await db.Set<CabMeetingSeries>().AsNoTracking().Where(s => sids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.OccurrenceCount, ct);
        return Invitation(meetings, workspace, names, counts, user.DisplayName, user.Email, organizerAddress);
    }
}
