using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QuestPDF.Fluent;
using ReleaseMgmt.Infrastructure.Exports.Documents;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Exports;

/// <summary>
/// REOS-181: gathers what the CAB minutes PDF prints from the meeting, its changes (with their decisions) and the derived conflicts, through the same services the CAB screens use, so the file
/// shows what the screens show. Read-only. The caller (the endpoint) is already behind the CAB module guard and inside the workspace.
/// </summary>
public sealed class CabMinutesBuilder(CabService meetings, ChangeRequestService changes, ChangeConflictService conflicts, ExportOptions options, DisplayClock clock)
{
    private static DateTime T(string iso) => DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    /// <summary>Null when the meeting does not exist in the workspace.</summary>
    public async Task<CabMinutesReport?> BuildAsync(string meetingId, string workspaceName, DateTime generatedAt, string generatedBy, CancellationToken ct = default)
    {
        var m = await meetings.GetAsync(meetingId, ct);
        if (m is null) return null;
        var found = await conflicts.ForMeetingAsync(meetingId, ct);
        var items = new List<MinutesItem>();
        foreach (var a in m.Agenda.OrderBy(x => x.SequenceOrder))
        {
            var c = await changes.GetAsync(a.ChangeRequestId, ct);
            if (c is null) continue;   // a change is never deleted; a row that cannot be read is skipped rather than guessed
            var f = found?.Items.FirstOrDefault(x => x.ChangeId == a.ChangeRequestId);
            var decisions = c.Decisions.Select(d => new MinutesDecision(d.Decision, d.DecidedBy.Name, T(d.DecidedAt), d.Rationale, d.Retroactive,
                d.MeetingId == m.Id ? "This meeting" : d.MeetingId is null ? "Outside a meeting" : "Another meeting")).ToList();
            items.Add(new MinutesItem(items.Count + 1, c.Key, c.Title, c.ChangeType, c.Status, c.RiskLevel, c.RequestedBy.Name, c.Release?.Title,
                c.PlannedStartAt is { } ps ? T(ps) : null, c.PlannedEndAt is { } pe ? T(pe) : null, a.Notes,
                f?.Checked ?? false, f?.Reason, f is null ? [] : [.. f.Conflicts.Select(k => new MinutesConflict(k.RuleLabel, k.Summary))], decisions));
        }
        var attendees = m.Attendees.OrderByDescending(x => x.IsChair).ThenBy(x => x.Person.Name, StringComparer.Ordinal)
            .Select(x => new MinutesAttendee(x.Person.Name, x.IsChair ? "Chair" : x.AttendeeRole, x.Response, x.Attendance)).ToList();
        var series = m.SeriesId is null ? null : $"{m.SeriesPattern}, meeting {m.SeriesIndex} of {m.SeriesCount}";
        return new CabMinutesReport(Ref(m.Id, m.Version, generatedAt), generatedAt, generatedBy, clock, workspaceName, m.Id, m.Version, m.Title, m.Status, T(m.StartsAt), T(m.EndsAt), m.Chair.Name, m.Location,
            series, m.Minutes, attendees, items);
    }

    /// <summary>CM- and six hex digits of a hash over the meeting, its version and the generation time.</summary>
    public static string Ref(string meetingId, int version, DateTime generatedAt) =>
        "CM-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{meetingId}|{version}|{generatedAt:yyyy-MM-ddTHH:mm:ssZ}")))[..6];

    /// <summary>Renders the minutes. Throws <see cref="ExportConfigException"/> with a readable message when the QuestPDF licence is missing or not permitted here.</summary>
    public byte[] Render(CabMinutesReport report)
    {
        options.ApplyLicense();
        return new CabMinutesDocument(report, options).GeneratePdf();
    }
}
