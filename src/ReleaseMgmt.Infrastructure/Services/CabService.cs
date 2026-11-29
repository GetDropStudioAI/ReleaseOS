using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Services;

public sealed record CabAgendaItemView(string Id, string ChangeRequestId, string ChangeKey, string ChangeTitle, string ChangeStatus, int SequenceOrder, string? Notes, int Version);
/// <summary><c>Response</c> is the person's answer to the invitation (REOS-178: NoResponse, Accepted, Declined, Tentative); <c>Attendance</c> is what happened at the meeting.</summary>
public sealed record CabAttendeeView(NamedRef Person, string AttendeeRole, string Attendance, bool IsChair, int Version, string Response = CabResponses.NoResponse, string? RespondedAt = null, string? InvitedAt = null);
/// <summary>One meeting of a series as it was made: <c>MovedFrom</c> is the UTC day a weekend or holiday moved it away from, <c>MovedBecause</c> says why (the holiday's name or the weekday).</summary>
public sealed record CabSeriesSlotView(string MeetingId, int Index, string StartsAt, string EndsAt, string? MovedFrom, string? MovedBecause);
public sealed record CabSeriesView(string Id, string Pattern, int Count, IReadOnlyList<CabSeriesSlotView> Meetings);
public sealed record CabMeetingView(string Id, string Title, string StartsAt, string EndsAt, NamedRef Chair, string Status, string? Location, string? Minutes, string CreatedAt, string? LastChangedAt, int Version,
    IReadOnlyList<CabAgendaItemView> Agenda, IReadOnlyList<CabAttendeeView> Attendees, IReadOnlyList<ChangeDecisionView> Decisions, string? CompletedAt = null,
    string? SeriesId = null, int? SeriesIndex = null, string? SeriesPattern = null, int? SeriesCount = null, string Uid = "", CabSeriesView? Series = null);

/// <summary>REOS-178: <c>AttendeeUserIds</c> are invited when the meeting is made (the chair is always on the roll). <c>Repeat</c> is Weekly, Every2Weeks or Every4Weeks (null or None is a single meeting) and <c>Occurrences</c> is 4, 8, 12 or 26 (12 when left out).</summary>
public sealed record NewMeeting(string? Title, DateTime StartsAt, DateTime EndsAt, string? ChairUserId = null, string? Location = null, IReadOnlyList<string>? AttendeeUserIds = null, string? Repeat = null, int? Occurrences = null);
public sealed record CabHolidayView(string Day, string Name);
public sealed record CabProposal(string Pattern, int Count, IReadOnlyList<CabSeriesSlotView> Slots, IReadOnlyList<CabHolidayView> Holidays);
/// <summary>Null leaves a field as it is. <see cref="ClearLocation"/> and <see cref="ClearMinutes"/> empty those two, since null cannot say "empty".</summary>
public sealed record MeetingPatch(string? Title = null, DateTime? StartsAt = null, DateTime? EndsAt = null, string? ChairUserId = null, string? Location = null, string? Minutes = null,
    bool ClearLocation = false, bool ClearMinutes = false);

/// <summary>
/// REOS-175 (D56, D63): CAB meetings, their agenda of changes, attendees and the decisions recorded under them. Status moves (<c>Planned &gt; InProgress &gt; Completed</c>, or Cancelled)
/// only here. Every write is one transaction with one audit row (<c>CabMeeting</c>, <c>CabAgendaItem</c> or <c>CabAttendee</c>), clock from the TimeProvider, UUIDv7 ids, If-Match with the
/// current row on 409. Decisions themselves are recorded by <see cref="ChangeRequestService.DecideAsync"/> (the separation-of-duties rules live with the change).
/// </summary>
public sealed class CabService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IRealtimePublisher? realtime = null, INotifier? notifier = null, SyncAlertWriter? alerts = null, DisplayClock? clock = null)
    : ServiceBase(dbf, time, realtime)
{
    private readonly IRealtimePublisher? _realtime = realtime;
    private static string Iso(DateTime t) => ChangeRequestService.Iso(t);
    private static GuardFailure Bad(string m) => new(CabGuards.CabMeetingInvalid, m);
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ---- reads -----------------------------------------------------------------------------------------------------------------------

    public async Task<List<CabMeetingView>> ListAsync(string? status = null, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var q = db.Set<CabMeetings>().AsNoTracking().AsQueryable();
        if (status is not null) q = q.Where(m => m.Status == status);
        var rows = await q.OrderByDescending(m => m.StartsAt).ThenBy(m => m.Id).ToListAsync(ct);
        return await ViewsAsync(db, rows, ct);
    }

    public async Task<CabMeetingView?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.Set<CabMeetings>().AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct);
        return row is null ? null : (await ViewsAsync(db, [row], ct))[0];
    }

    private static async Task<List<CabMeetingView>> ViewsAsync(ReleaseDbContext db, List<CabMeetings> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var agenda = (await db.Set<CabAgendaItems>().AsNoTracking().Where(a => ids.Contains(a.MeetingId)).OrderBy(a => a.SequenceOrder).ThenBy(a => a.Id).ToListAsync(ct)).ToLookup(a => a.MeetingId);
        var attendees = (await db.Set<CabAttendees>().AsNoTracking().Where(a => ids.Contains(a.MeetingId)).ToListAsync(ct)).ToLookup(a => a.MeetingId);
        var decisions = (await db.Set<CabDecisions>().AsNoTracking().Where(d => d.MeetingId != null && ids.Contains(d.MeetingId)).OrderBy(d => d.DecidedAt).ThenBy(d => d.Id).ToListAsync(ct)).ToLookup(d => d.MeetingId!);
        var changeIds = agenda.SelectMany(g => g.Select(a => a.ChangeRequestId)).Distinct().ToList();
        var changes = await db.Set<ChangeRequests>().AsNoTracking().Where(c => changeIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var userIds = rows.Select(r => r.ChairUserId).Concat(attendees.SelectMany(g => g.Select(a => a.UserId))).Concat(decisions.SelectMany(g => g.Select(d => d.DecidedByUserId))).Distinct().ToList();
        var names = await db.Set<Users>().AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        NamedRef Who(string id) => new(id, names.GetValueOrDefault(id, id));
        // REOS-179: the end time of a held meeting is when it was completed (the audit row of the move; EndsAt is only the scheduled end)
        var doneIds = rows.Where(r => r.Status == CabMeetingStatuses.Completed).Select(r => r.Id).ToList();
        var completed = doneIds.Count == 0 ? [] : (await db.Set<AuditEvents>().AsNoTracking().Where(a => a.EntityType == "CabMeeting" && a.Action == "Complete" && doneIds.Contains(a.EntityId)).ToListAsync(ct))
            .GroupBy(a => a.EntityId).ToDictionary(g => g.Key, g => g.Max(a => a.OccurredAt));
        var seriesIds = rows.Select(r => r.SeriesId).OfType<string>().Distinct().ToList();
        var series = seriesIds.Count == 0 ? [] : await db.Set<CabMeetingSeries>().AsNoTracking().Where(x => seriesIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        return [.. rows.Select(m => new CabMeetingView(m.Id, m.Title, Iso(m.StartsAt), Iso(m.EndsAt), Who(m.ChairUserId), m.Status, m.Location, m.Minutes, Iso(m.CreatedAt),
            m.LastChangedAt is { } lc ? Iso(lc) : null, m.Version,
            [.. agenda[m.Id].Select(a => new CabAgendaItemView(a.Id, a.ChangeRequestId, changes[a.ChangeRequestId].ChangeKey, changes[a.ChangeRequestId].Title, changes[a.ChangeRequestId].Status, a.SequenceOrder, a.Notes, a.Version))],
            [.. attendees[m.Id].OrderByDescending(a => a.UserId == m.ChairUserId).ThenBy(a => names.GetValueOrDefault(a.UserId, a.UserId)).Select(a => new CabAttendeeView(Who(a.UserId), a.AttendeeRole, a.Attendance, a.UserId == m.ChairUserId, a.Version, a.Response, a.RespondedAt is { } ra ? Iso(ra) : null, a.InvitedAt is { } ia ? Iso(ia) : null))],
            [.. decisions[m.Id].Select(d => new ChangeDecisionView(d.Id, d.Decision, d.Retroactive, d.MeetingId, d.Rationale, Who(d.DecidedByUserId), Iso(d.DecidedAt)))],
            completed.TryGetValue(m.Id, out var doneAt) ? Iso(doneAt) : null,
            m.SeriesId, m.SeriesIndex, m.SeriesId is { } sid && series.TryGetValue(sid, out var se) ? se.Pattern : null, m.SeriesId is { } sid2 && series.TryGetValue(sid2, out var se2) ? se2.OccurrenceCount : null, CabCalendarIds.Uid(m.Id)))];
    }

    private static object Snapshot(CabMeetings m) => new { m.Title, startsAt = Iso(m.StartsAt), endsAt = Iso(m.EndsAt), m.ChairUserId, m.Status, m.Location, m.Version };

    // ---- meetings --------------------------------------------------------------------------------------------------------------------

    private static async Task<List<GuardFailure>> CheckAsync(ReleaseDbContext db, CabMeetings m, CancellationToken ct)
    {
        var f = new List<GuardFailure>();
        if (m.Title.Length is 0 or > 200) f.Add(Bad("A title is 1 to 200 characters"));
        if (m.EndsAt <= m.StartsAt) f.Add(Bad("The meeting must end after it starts"));
        if (m.Location is { Length: > 200 }) f.Add(Bad("A location is at most 200 characters"));
        if (m.Minutes is { Length: > 8000 }) f.Add(Bad("Minutes are at most 8000 characters"));
        if (await Memberships.RoleOf(db, m.ChairUserId, ct) is null) f.Add(new(CabGuards.CabNotMember, "The chair is not a member of this workspace"));
        return f;
    }

    /// <summary>
    /// The chair always has an attendee row (a member, invited), so the roll is complete without a second step. A chair who is the person writing accepts their own meeting; anyone else made chair is invited.
    /// Returns true when it added the row (and, for someone else, they are to be told).
    /// </summary>
    private static async Task<bool> EnsureChairAttendsAsync(ReleaseDbContext db, string meetingId, string chairId, Actor actor, DateTime now, CancellationToken ct)
    {
        if (await db.Set<CabAttendees>().AnyAsync(a => a.MeetingId == meetingId && a.UserId == chairId, ct)) return false;
        var self = chairId == actor.UserId;
        db.Set<CabAttendees>().Add(new CabAttendees
        {
            MeetingId = meetingId, UserId = chairId, AttendeeRole = CabAttendeeRoles.Member, Attendance = CabAttendance.Invited, LastChangedByUserId = actor.UserId, LastChangedAt = now,
            Response = self ? CabResponses.Accepted : CabResponses.NoResponse, RespondedAt = self ? now : null, InvitedAt = self ? null : now,
        });
        return true;
    }

    // ---- scheduling (REOS-178) -------------------------------------------------------------------------------------------------------

    private sealed record Told(string UserId, string Kind, string EntityType, string EntityId, string Message, string Key);

    private string When(DateTime utc) => clock is null ? MessageStyle.Utc(utc) : EmailTemplates.When(utc, clock.Zone);

    /// <summary>Null when the repeat and count are one of the fixed set; the pattern (None for a single meeting) and the count otherwise.</summary>
    private static (string Pattern, int Count, GuardFailure? Failure) ParseRepeat(string? repeat, int? occurrences, DateTime start, DateTime end)
    {
        var pattern = string.IsNullOrWhiteSpace(repeat) ? CabRepeatPatterns.None : repeat.Trim();
        if (pattern == CabRepeatPatterns.None) return (pattern, 1, null);
        if (!CabRepeatPatterns.All.Contains(pattern)) return (pattern, 0, Bad($"A meeting repeats {string.Join(", ", CabRepeatPatterns.All)} or not at all; there is no custom repeat"));
        var count = occurrences ?? CabRepeatPatterns.DefaultCount;
        if (!CabRepeatPatterns.Counts.Contains(count)) return (pattern, count, Bad($"A series has {string.Join(", ", CabRepeatPatterns.Counts)} meetings"));
        var minutes = (end - start).TotalMinutes;
        if (minutes is < 5 or > 1440) return (pattern, count, Bad("A meeting in a series lasts from 5 minutes to 24 hours"));
        return (pattern, count, null);
    }

    private static async Task<Dictionary<DateOnly, string>> HolidaysAsync(ReleaseDbContext db, CancellationToken ct) =>
        await db.Set<Holidays>().AsNoTracking().ToDictionaryAsync(h => h.Day, h => h.Name, ct);

    /// <summary>
    /// A dry run of <see cref="CreateAsync"/>'s schedule: where each meeting of the series would land, which a holiday or weekend moved and why, and the workspace holidays around them. Nothing is written.
    /// A single meeting (no repeat) gets one slot, moved to the next business day when the time given is not on one: the schedule form offers that; the API itself makes a single meeting exactly when it is told.
    /// </summary>
    public async Task<ServiceResult<CabProposal>> ProposeAsync(DateTime startsAt, DateTime endsAt, string? repeat, int? occurrences, CancellationToken ct = default)
    {
        if (endsAt <= startsAt) return ServiceResult<CabProposal>.Fail(Bad("The meeting must end after it starts"));
        var (pattern, count, bad) = ParseRepeat(repeat, occurrences, startsAt, endsAt);
        if (bad is not null) return ServiceResult<CabProposal>.Fail(bad);
        await using var db = await OpenAsync(ct);
        var holidays = await HolidaysAsync(db, ct);
        var slots = CabSchedule.Plan(startsAt, (int)(endsAt - startsAt).TotalMinutes, pattern, count, holidays);
        var lo = DateOnly.FromDateTime(slots.Min(x => x.MovedFrom is { } f && f < DateOnly.FromDateTime(x.StartsAt) ? f.ToDateTime(TimeOnly.MinValue) : x.StartsAt));
        var hi = DateOnly.FromDateTime(slots.Max(x => x.StartsAt));
        return ServiceResult<CabProposal>.Ok(new CabProposal(pattern, count,
            [.. slots.Select(x => new CabSeriesSlotView("", x.Index, Iso(x.StartsAt), Iso(x.EndsAt), x.MovedFrom?.ToString("yyyy-MM-dd"), x.MovedBecause))],
            [.. holidays.Where(h => h.Key >= lo && h.Key <= hi).OrderBy(h => h.Key).Select(h => new CabHolidayView(h.Key.ToString("yyyy-MM-dd"), h.Value))]));
    }

    public async Task<ServiceResult<CabMeetingView>> CreateAsync(NewMeeting n, Actor actor, CancellationToken ct = default)
    {
        var told = new List<Told>();
        var r = await Announce(RunAsync(async db =>
        {
            var now = Now;
            var chairId = Blank(n.ChairUserId) ?? actor.UserId;
            var title = (n.Title ?? "").Trim();
            var (pattern, count, bad) = ParseRepeat(n.Repeat, n.Occurrences, n.StartsAt, n.EndsAt);
            if (bad is not null) return ServiceResult<CabMeetingView>.Fail(bad);
            var invitees = (n.AttendeeUserIds ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct().Where(x => x != chairId).ToList();
            if (invitees.Count > 100) return ServiceResult<CabMeetingView>.Fail(Bad("A meeting has at most 100 attendees"));
            var slots = pattern == CabRepeatPatterns.None
                ? [new CabSlot(1, n.StartsAt, n.EndsAt)]
                : CabSchedule.Plan(n.StartsAt, (int)(n.EndsAt - n.StartsAt).TotalMinutes, pattern, count, await HolidaysAsync(db, ct));
            var probe = new CabMeetings { Title = title, StartsAt = slots[0].StartsAt, EndsAt = slots[0].EndsAt, ChairUserId = chairId, Location = Blank(n.Location) };
            var f = await CheckAsync(db, probe, ct);
            foreach (var who in invitees) if (await Memberships.RoleOf(db, who, ct) is null) f.Add(new(CabGuards.CabNotMember, "An attendee is not a member of this workspace"));
            if (f.Count > 0) return ServiceResult<CabMeetingView>.Fail(f);

            CabMeetingSeries? series = null;
            if (pattern != CabRepeatPatterns.None)
            {
                series = new CabMeetingSeries { Id = Ids.New(), Pattern = pattern, OccurrenceCount = count, FirstStartsAt = n.StartsAt, DurationMinutes = (int)(n.EndsAt - n.StartsAt).TotalMinutes, ChairUserId = chairId, CreatedByUserId = actor.UserId, CreatedAt = now };
                db.Set<CabMeetingSeries>().Add(series);
            }
            var made = new List<CabMeetings>();
            foreach (var slot in slots)
            {
                var m = new CabMeetings
                {
                    Id = Ids.New(), Title = title, StartsAt = slot.StartsAt, EndsAt = slot.EndsAt, ChairUserId = chairId, Location = Blank(n.Location), CreatedByUserId = actor.UserId, CreatedAt = now,
                    LastChangedByUserId = actor.UserId, LastChangedAt = now, SeriesId = series?.Id, SeriesIndex = series is null ? null : slot.Index,
                };
                db.Set<CabMeetings>().Add(m);
                await EnsureChairAttendsAsync(db, m.Id, chairId, actor, now, ct);
                foreach (var who in invitees)
                {
                    var self = who == actor.UserId;   // the person making the meeting has accepted it by making it
                    db.Set<CabAttendees>().Add(new CabAttendees
                    {
                        MeetingId = m.Id, UserId = who, AttendeeRole = CabAttendeeRoles.Member, Attendance = CabAttendance.Invited, LastChangedByUserId = actor.UserId, LastChangedAt = now,
                        Response = self ? CabResponses.Accepted : CabResponses.NoResponse, RespondedAt = self ? now : null, InvitedAt = self ? null : now,
                    });
                }
                Audit(db, actor, null, "CabMeeting", m.Id, "Create", null, Snapshot(m));
                foreach (var who in chairId != actor.UserId ? [chairId, .. invitees.Where(x => x != actor.UserId)] : invitees.Where(x => x != actor.UserId))
                    Audit(db, actor, null, "CabAttendee", $"{m.Id}:{who}", "Invite", null, new { meetingId = m.Id, userId = who, role = CabAttendeeRoles.Member, seriesId = series?.Id });
                made.Add(m);
            }
            if (series is not null) Audit(db, actor, null, "CabMeetingSeries", series.Id, "Create", null, new { series.Pattern, series.OccurrenceCount, firstStartsAt = Iso(series.FirstStartsAt), series.DurationMinutes, chairUserId = chairId, meetings = made.Select(x => x.Id).ToList() });
            await db.SaveChangesAsync(ct);

            // one notice per person: for a series it is about the series (its calendar file carries every meeting), for a single meeting about that meeting
            var first = made[0];
            var what = series is null ? $"the CAB meeting \"{first.Title}\" on {When(first.StartsAt)}"
                : $"the CAB meeting \"{first.Title}\", {CabRepeatPatterns.Label(pattern).ToLowerInvariant()} for {count} meetings from {When(first.StartsAt)}";
            foreach (var who in chairId != actor.UserId ? [chairId, .. invitees.Where(x => x != actor.UserId)] : invitees.Where(x => x != actor.UserId))
                told.Add(new Told(who, "CabInvitation", series is null ? "CabMeeting" : "CabMeetingSeries", series?.Id ?? first.Id,
                    $"You are invited to {what}. Respond Accept, Decline or Tentative.", $"cab-invite:{(series?.Id ?? first.Id)}:{who}"));
            var view = (await ViewsAsync(db, [first], ct))[0];
            return ServiceResult<CabMeetingView>.Ok(series is null ? view : view with
            {
                Series = new CabSeriesView(series.Id, series.Pattern, series.OccurrenceCount,
                    [.. made.Zip(slots).Select(x => new CabSeriesSlotView(x.First.Id, x.Second.Index, Iso(x.First.StartsAt), Iso(x.First.EndsAt), x.Second.MovedFrom?.ToString("yyyy-MM-dd"), x.Second.MovedBecause))]),
            });
        }, ct), db => Memberships.WorkspaceOf(db));
        if (r.IsOk) await NotifyAsync(told, ct);
        return r;
    }

    /// <summary>
    /// After the commit (the row must exist before a person is told), one inbox notice per person, and the email their preferences call for. A failure to tell someone is raised as an alert and never swallowed (rule 8): the
    /// meeting is saved either way.
    /// </summary>
    private async Task NotifyAsync(IEnumerable<Told> told, CancellationToken ct)
    {
        if (notifier is null) return;
        foreach (var t in told)
        {
            try { await notifier.NotifyAsync(new NotificationRequest(t.UserId, t.Kind, t.EntityType, t.EntityId, t.Message, 0), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (alerts is null) throw;
                await alerts.RaiseAsync("Notifications", "DeliveryFailed", t.Key, $"A CAB meeting was saved but telling {t.UserId} failed: {ex.Message}", ct: ct);
            }
        }
    }

    public async Task<ServiceResult<CabMeetingView>> UpdateAsync(string id, MeetingPatch p, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        var told = new List<Told>();
        var r = await Mutate(id, actor, expectedVersion, "Update", ct, async (db, m, now) =>
        {
            if (m.Status is CabMeetingStatuses.Completed or CabMeetingStatuses.Cancelled)
            {
                // minutes may still be written after the meeting; everything else is fixed once it is over
                if (p.Title is not null || p.StartsAt is not null || p.EndsAt is not null || p.ChairUserId is not null || p.Location is not null || p.ClearLocation)
                    return new GuardFailure(CabGuards.CabMeetingClosed, $"A {m.Status} meeting keeps its title, time, chair and place; only its minutes can still be written");
            }
            var before = (m.Title, m.StartsAt, m.EndsAt, m.Location, m.ChairUserId);
            if (p.Title is not null) m.Title = p.Title.Trim();
            if (p.StartsAt is { } s) m.StartsAt = s;
            if (p.EndsAt is { } e) m.EndsAt = e;
            if (p.Location is not null) m.Location = Blank(p.Location);
            if (p.ClearLocation) m.Location = null;
            if (p.Minutes is not null) m.Minutes = Blank(p.Minutes);
            if (p.ClearMinutes) m.Minutes = null;
            if (Blank(p.ChairUserId) is { } chair && chair != m.ChairUserId) m.ChairUserId = chair;
            var f = await CheckAsync(db, m, ct);
            if (f.Count > 0) return f[0];
            var newChair = await EnsureChairAttendsAsync(db, m.Id, m.ChairUserId, new Actor(m.LastChangedByUserId ?? ""), now, ct);
            if (m.Status == CabMeetingStatuses.Planned)
            {
                // REOS-178: people on the roll are told when what they were invited to changes (time, place, name); a new chair is invited
                var changed = before.Title != m.Title || before.StartsAt != m.StartsAt || before.EndsAt != m.EndsAt || before.Location != m.Location;
                var who = changed ? (await db.Set<CabAttendees>().AsNoTracking().Where(a => a.MeetingId == m.Id).Select(a => a.UserId).ToListAsync(ct)).Where(x => x != actor.UserId).ToList() : [];
                if (newChair && m.ChairUserId != actor.UserId && !who.Contains(m.ChairUserId)) who.Add(m.ChairUserId);
                foreach (var u in who)
                {
                    var invited = u == m.ChairUserId && newChair;
                    told.Add(new Told(u, invited ? "CabInvitation" : "CabMeetingUpdated", "CabMeeting", m.Id,
                        invited ? $"You are invited to chair the CAB meeting \"{m.Title}\" on {When(m.StartsAt)}. Respond Accept, Decline or Tentative."
                                : $"The CAB meeting \"{m.Title}\" was changed: it is now {When(m.StartsAt)}{(m.Location is { } loc ? $" at {loc}" : "")}.",
                        $"cab-update:{m.Id}:{u}:{m.Version + 1}"));
                }
            }
            return null;
        });
        if (r.IsOk) await NotifyAsync(told, ct);
        return r;
    }

    public Task<ServiceResult<CabMeetingView>> StartAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) => MoveAsync(id, CabMeetingStatuses.InProgress, "Start", actor, expectedVersion, ct);
    public Task<ServiceResult<CabMeetingView>> CompleteAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) => MoveAsync(id, CabMeetingStatuses.Completed, "Complete", actor, expectedVersion, ct);
    public Task<ServiceResult<CabMeetingView>> CancelAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) => MoveAsync(id, CabMeetingStatuses.Cancelled, "Cancel", actor, expectedVersion, ct);

    private async Task<ServiceResult<CabMeetingView>> MoveAsync(string id, string to, string action, Actor actor, int? expectedVersion, CancellationToken ct)
    {
        var told = new List<Told>();
        var r = await Mutate(id, actor, expectedVersion, action, ct, async (db, m, now) =>
        {
            if (!CabRules.IsLegalMeetingMove(m.Status, to)) return new GuardFailure(CabGuards.IllegalMeetingTransition, $"A CAB meeting cannot move from {m.Status} to {to}");
            var was = m.Status;
            m.Status = to;
            if (to == CabMeetingStatuses.Cancelled && was == CabMeetingStatuses.Planned)   // REOS-178: the people invited are told it will not happen
                foreach (var u in (await db.Set<CabAttendees>().AsNoTracking().Where(a => a.MeetingId == m.Id).Select(a => a.UserId).ToListAsync(ct)).Where(x => x != actor.UserId))
                    told.Add(new Told(u, "CabMeetingCancelled", "CabMeeting", m.Id, $"The CAB meeting \"{m.Title}\" on {When(m.StartsAt)} was cancelled.", $"cab-cancel:{m.Id}:{u}"));
            return null;
        });
        if (r.IsOk) await NotifyAsync(told, ct);
        return r;
    }

    /// <summary>Load, version check, change, version bump, one audit row, save: the shape of every meeting write.</summary>
    private Task<ServiceResult<CabMeetingView>> Mutate(string id, Actor actor, int? expectedVersion, string action, CancellationToken ct, Func<ReleaseDbContext, CabMeetings, DateTime, Task<GuardFailure?>> change) =>
        Announce(RunAsync(async db =>
        {
            var m = await db.Set<CabMeetings>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (m is null) return ServiceResult<CabMeetingView>.NotFound("meeting");
            if (VersionMismatch(expectedVersion, m.Version)) return ServiceResult<CabMeetingView>.Conflict((await ViewsAsync(db, [m], ct))[0]);
            var now = Now;
            var before = Snapshot(m);
            m.LastChangedByUserId = actor.UserId;   // set before the change: the chair's attendee row takes it
            if (await change(db, m, now) is { } f) { db.ChangeTracker.Clear(); return ServiceResult<CabMeetingView>.Fail(f); }
            m.Version++; m.LastChangedAt = now;
            Audit(db, actor, null, "CabMeeting", m.Id, action, before, Snapshot(m));
            await db.SaveChangesAsync(ct);
            return ServiceResult<CabMeetingView>.Ok((await ViewsAsync(db, [m], ct))[0]);
        }, ct), db => Memberships.WorkspaceOf(db));

    // ---- agenda ----------------------------------------------------------------------------------------------------------------------

    /// <summary>Puts a submitted change in front of a meeting that has not been held yet or is being held. Returns the meeting. <paramref name="expectedVersion"/> is the meeting's.</summary>
    public Task<ServiceResult<CabMeetingView>> AddAgendaItemAsync(string meetingId, string changeId, string? notes, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        Mutate(meetingId, actor, expectedVersion, "AddAgendaItem", ct, async (db, m, now) =>
        {
            if (m.Status is not (CabMeetingStatuses.Planned or CabMeetingStatuses.InProgress)) return new GuardFailure(CabGuards.CabMeetingClosed, $"The agenda of a {m.Status} meeting is closed");
            var c = await db.Set<ChangeRequests>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == changeId, ct);
            if (c is null) return new GuardFailure(CabGuards.CabMeetingInvalid, "The change request does not exist in this workspace");
            if (c.Status != ChangeStatuses.Submitted) return new GuardFailure(CabGuards.CabChangeNotSubmitted, $"Only a Submitted change goes on an agenda; {c.ChangeKey} is {c.Status}");
            if (await db.Set<CabAgendaItems>().AnyAsync(a => a.MeetingId == m.Id && a.ChangeRequestId == c.Id, ct)) return new GuardFailure(CabGuards.CabDuplicate, $"{c.ChangeKey} is already on this agenda");
            if (notes is { Length: > 2000 }) return Bad("Agenda notes are at most 2000 characters");
            var next = (await db.Set<CabAgendaItems>().Where(a => a.MeetingId == m.Id).Select(a => (int?)a.SequenceOrder).MaxAsync(ct) ?? 0) + 1;
            var item = new CabAgendaItems { Id = Ids.New(), MeetingId = m.Id, ChangeRequestId = c.Id, SequenceOrder = next, Notes = Blank(notes), LastChangedByUserId = actor.UserId, LastChangedAt = now };
            db.Set<CabAgendaItems>().Add(item);
            Audit(db, actor, c.ReleaseTrainId, "CabAgendaItem", item.Id, "Create", null, new { meetingId = m.Id, changeRequestId = c.Id, c.ChangeKey, item.SequenceOrder });
            return null;
        });

    /// <summary>Edits an agenda item's notes or position. <paramref name="expectedVersion"/> is the item's.</summary>
    public Task<ServiceResult<CabAgendaItemView>> UpdateAgendaItemAsync(string meetingId, string itemId, string? notes, int? sequenceOrder, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var item = await db.Set<CabAgendaItems>().SingleOrDefaultAsync(a => a.Id == itemId && a.MeetingId == meetingId, ct);
            if (item is null) return ServiceResult<CabAgendaItemView>.NotFound("agenda item");
            if (await ClosedAsync(db, meetingId, "agenda", ct) is { } closed) return ServiceResult<CabAgendaItemView>.Fail(closed);
            if (VersionMismatch(expectedVersion, item.Version)) return ServiceResult<CabAgendaItemView>.Conflict(await ItemViewAsync(db, item, ct));
            if (notes is { Length: > 2000 }) return ServiceResult<CabAgendaItemView>.Fail(Bad("Agenda notes are at most 2000 characters"));
            if (sequenceOrder is < 1) return ServiceResult<CabAgendaItemView>.Fail(Bad("An agenda position starts at 1"));
            var before = new { item.SequenceOrder, item.Notes, item.Version };
            if (notes is not null) item.Notes = Blank(notes);
            if (sequenceOrder is int so) item.SequenceOrder = so;
            item.Version++; item.LastChangedByUserId = actor.UserId; item.LastChangedAt = Now;
            Audit(db, actor, null, "CabAgendaItem", item.Id, "Update", before, new { item.SequenceOrder, item.Notes, item.Version });
            await db.SaveChangesAsync(ct);
            return ServiceResult<CabAgendaItemView>.Ok(await ItemViewAsync(db, item, ct));
        }, ct);

    /// <summary>REOS-179: a Completed or Cancelled meeting is the record of what happened; its agenda and roll no longer change (minutes can still be written).</summary>
    private static async Task<GuardFailure?> ClosedAsync(ReleaseDbContext db, string meetingId, string what, CancellationToken ct)
    {
        var status = await db.Set<CabMeetings>().AsNoTracking().Where(m => m.Id == meetingId).Select(m => m.Status).SingleOrDefaultAsync(ct);
        return status is CabMeetingStatuses.Completed or CabMeetingStatuses.Cancelled ? new GuardFailure(CabGuards.CabMeetingClosed, $"The {what} of a {status} meeting is closed") : null;
    }

    /// <summary>
    /// REOS-179: puts one agenda item at <paramref name="position"/> (1 is first; past the end means last) and renumbers the others 1..n in the same transaction, so two chairs reordering at once
    /// cannot leave duplicate positions. <paramref name="expectedVersion"/> is the meeting's. Returns the meeting.
    /// </summary>
    public Task<ServiceResult<CabMeetingView>> MoveAgendaItemAsync(string meetingId, string itemId, int position, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        Mutate(meetingId, actor, expectedVersion, "ReorderAgenda", ct, async (db, m, now) =>
        {
            if (m.Status is not (CabMeetingStatuses.Planned or CabMeetingStatuses.InProgress)) return new GuardFailure(CabGuards.CabMeetingClosed, $"The agenda of a {m.Status} meeting is closed");
            if (position < 1) return Bad("An agenda position starts at 1");
            var items = await db.Set<CabAgendaItems>().Where(a => a.MeetingId == m.Id).OrderBy(a => a.SequenceOrder).ThenBy(a => a.Id).ToListAsync(ct);
            var item = items.SingleOrDefault(a => a.Id == itemId);
            if (item is null) return new GuardFailure(CabGuards.CabMeetingInvalid, "That change is not on this agenda");
            var before = items.Select(a => a.ChangeRequestId).ToList();
            items.Remove(item);
            items.Insert(Math.Min(position, items.Count + 1) - 1, item);
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].SequenceOrder == i + 1) continue;
                items[i].SequenceOrder = i + 1; items[i].Version++; items[i].LastChangedByUserId = actor.UserId; items[i].LastChangedAt = now;
            }
            Audit(db, actor, null, "CabAgendaItem", item.Id, "Reorder", new { meetingId = m.Id, order = before }, new { meetingId = m.Id, order = items.Select(a => a.ChangeRequestId).ToList() });
            return null;
        });

    private static async Task<CabAgendaItemView> ItemViewAsync(ReleaseDbContext db, CabAgendaItems a, CancellationToken ct)
    {
        var c = await db.Set<ChangeRequests>().AsNoTracking().SingleAsync(x => x.Id == a.ChangeRequestId, ct);
        return new CabAgendaItemView(a.Id, a.ChangeRequestId, c.ChangeKey, c.Title, c.Status, a.SequenceOrder, a.Notes, a.Version);
    }

    /// <summary>Takes a change off an agenda (hard delete, audited). Allowed until the meeting is over.</summary>
    public Task<ServiceResult<CabMeetingView>> RemoveAgendaItemAsync(string meetingId, string itemId, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        Mutate(meetingId, actor, expectedVersion, "RemoveAgendaItem", ct, async (db, m, now) =>
        {
            if (m.Status is not (CabMeetingStatuses.Planned or CabMeetingStatuses.InProgress)) return new GuardFailure(CabGuards.CabMeetingClosed, $"The agenda of a {m.Status} meeting is closed");
            var item = await db.Set<CabAgendaItems>().SingleOrDefaultAsync(a => a.Id == itemId && a.MeetingId == m.Id, ct);
            if (item is null) return new GuardFailure(CabGuards.CabMeetingInvalid, "That change is not on this agenda");
            db.Set<CabAgendaItems>().Remove(item);
            Audit(db, actor, null, "CabAgendaItem", item.Id, "Delete", new { meetingId = m.Id, item.ChangeRequestId, item.SequenceOrder }, null);
            return null;
        });

    // ---- attendees -------------------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<CabMeetingView>> InviteAsync(string meetingId, string userId, string? role, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        var told = new List<Told>();
        var r = await Mutate(meetingId, actor, expectedVersion, "Invite", ct, async (db, m, now) =>
        {
            if (m.Status is CabMeetingStatuses.Completed or CabMeetingStatuses.Cancelled) return new GuardFailure(CabGuards.CabMeetingClosed, $"A {m.Status} meeting takes no more invitations");
            var r = role ?? CabAttendeeRoles.Member;
            if (!CabAttendeeRoles.All.Contains(r)) return Bad("Role must be Member or Guest");
            if (await Memberships.RoleOf(db, userId, ct) is null) return new GuardFailure(CabGuards.CabNotMember, "That person is not a member of this workspace");
            if (await db.Set<CabAttendees>().AnyAsync(a => a.MeetingId == m.Id && a.UserId == userId, ct)) return new GuardFailure(CabGuards.CabDuplicate, "That person is already invited");
            var self = userId == actor.UserId;
            db.Set<CabAttendees>().Add(new CabAttendees
            {
                MeetingId = m.Id, UserId = userId, AttendeeRole = r, Attendance = CabAttendance.Invited, LastChangedByUserId = actor.UserId, LastChangedAt = now,
                Response = self ? CabResponses.Accepted : CabResponses.NoResponse, RespondedAt = self ? now : null, InvitedAt = self ? null : now,
            });
            Audit(db, actor, null, "CabAttendee", $"{m.Id}:{userId}", "Invite", null, new { meetingId = m.Id, userId, role = r });
            if (!self && m.Status == CabMeetingStatuses.Planned)
                told.Add(new Told(userId, "CabInvitation", "CabMeeting", m.Id, $"You are invited to the CAB meeting \"{m.Title}\" on {When(m.StartsAt)}. Respond Accept, Decline or Tentative.", $"cab-invite:{m.Id}:{userId}"));
            return null;
        });
        if (r.IsOk) await NotifyAsync(told, ct);
        return r;
    }

    /// <summary>
    /// REOS-178: a person answers their own invitation (Accepted, Declined or Tentative; they can change their mind until the meeting is over). <paramref name="applyToSeries"/> gives the same answer to this meeting
    /// and every later planned meeting of its series that they are invited to. Each meeting changed is one audit row. The chair is told (inbox) who answered what. <paramref name="expectedVersion"/> is the attendee row's.
    /// Returns the person's row for the meeting named.
    /// </summary>
    public async Task<ServiceResult<CabAttendeeView>> RespondAsync(string meetingId, string response, bool applyToSeries, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        if (!CabResponses.Answers.Contains(response)) return ServiceResult<CabAttendeeView>.Fail(new GuardFailure(CabGuards.CabResponseInvalid, "Answer Accepted, Declined or Tentative"));
        Told? chairNote = null;
        int meetingVersion = 0;
        var r = await RunAsync(async db =>
        {
            var m = await db.Set<CabMeetings>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == meetingId, ct);
            if (m is null) return ServiceResult<CabAttendeeView>.NotFound("meeting");
            meetingVersion = m.Version;
            var mine = await db.Set<CabAttendees>().SingleOrDefaultAsync(x => x.MeetingId == meetingId && x.UserId == actor.UserId, ct);
            if (mine is null) return ServiceResult<CabAttendeeView>.Fail(new GuardFailure(CabGuards.CabNotInvited, "You are not invited to this meeting"));
            if (m.Status is CabMeetingStatuses.Completed or CabMeetingStatuses.Cancelled) return ServiceResult<CabAttendeeView>.Fail(new GuardFailure(CabGuards.CabMeetingClosed, $"A {m.Status} meeting takes no more responses"));
            if (VersionMismatch(expectedVersion, mine.Version)) return ServiceResult<CabAttendeeView>.Conflict(await AttendeeViewAsync(db, mine, m.ChairUserId, ct));
            var now = Now;
            var rows = new List<(CabMeetings Meeting, CabAttendees Row)> { (m, mine) };
            if (applyToSeries && m.SeriesId is not null)
            {
                var later = await db.Set<CabMeetings>().AsNoTracking().Where(x => x.SeriesId == m.SeriesId && x.Id != m.Id && x.StartsAt > m.StartsAt && x.Status == CabMeetingStatuses.Planned).ToListAsync(ct);
                foreach (var l in later)
                    if (await db.Set<CabAttendees>().SingleOrDefaultAsync(x => x.MeetingId == l.Id && x.UserId == actor.UserId, ct) is { } row) rows.Add((l, row));
            }
            foreach (var (meeting, row) in rows)
            {
                var before = new { row.Response, row.RespondedAt, row.Version };
                row.Response = response; row.RespondedAt = now; row.Version++; row.LastChangedByUserId = actor.UserId; row.LastChangedAt = now;
                Audit(db, actor, null, "CabAttendee", $"{meeting.Id}:{actor.UserId}", "Respond", before, new { meetingId = meeting.Id, row.Response, respondedAt = Iso(now), row.Version, applyToSeries });
            }
            await db.SaveChangesAsync(ct);
            if (m.ChairUserId != actor.UserId)
            {
                var name = await db.Set<Users>().AsNoTracking().Where(u => u.Id == actor.UserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? actor.UserId;
                var word = response switch { CabResponses.Accepted => "accepted", CabResponses.Declined => "declined", _ => "marked tentative" };
                var more = rows.Count > 1 ? $" and the {rows.Count - 1} later meeting{(rows.Count == 2 ? "" : "s")} of its series" : "";
                chairNote = new Told(m.ChairUserId, "CabResponse", "CabMeeting", m.Id, $"{name} {word} the CAB meeting \"{m.Title}\" on {When(m.StartsAt)}{more}.", $"cab-response:{m.Id}:{actor.UserId}");
            }
            return ServiceResult<CabAttendeeView>.Ok(await AttendeeViewAsync(db, mine, m.ChairUserId, ct));
        }, ct);
        if (r.IsOk)
        {
            if (chairNote is not null) await NotifyAsync([chairNote], ct);
            if (_realtime is not null)
            {
                await using var db = await OpenAsync(default);
                await _realtime.ModuleEventAsync(Memberships.WorkspaceOf(db), ModuleKeys.Cab, ChangeRequestService.ModuleEvent, [meetingId, meetingVersion]);
            }
        }
        return r;
    }

    /// <summary>Records who came: Invited, Attended or Absent. <paramref name="expectedVersion"/> is the attendee row's.</summary>
    public Task<ServiceResult<CabAttendeeView>> SetAttendanceAsync(string meetingId, string userId, string attendance, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var a = await db.Set<CabAttendees>().SingleOrDefaultAsync(x => x.MeetingId == meetingId && x.UserId == userId, ct);
            if (a is null) return ServiceResult<CabAttendeeView>.NotFound("attendee");
            if (await ClosedAsync(db, meetingId, "roll", ct) is { } closed) return ServiceResult<CabAttendeeView>.Fail(closed);
            var chair = await db.Set<CabMeetings>().AsNoTracking().Where(m => m.Id == meetingId).Select(m => m.ChairUserId).SingleAsync(ct);
            if (VersionMismatch(expectedVersion, a.Version)) return ServiceResult<CabAttendeeView>.Conflict(await AttendeeViewAsync(db, a, chair, ct));
            if (!CabAttendance.All.Contains(attendance)) return ServiceResult<CabAttendeeView>.Fail(Bad("Attendance must be Invited, Attended or Absent"));
            var before = new { a.Attendance, a.Version };
            a.Attendance = attendance; a.Version++; a.LastChangedByUserId = actor.UserId; a.LastChangedAt = Now;
            Audit(db, actor, null, "CabAttendee", $"{meetingId}:{userId}", "Attendance", before, new { a.Attendance, a.Version });
            await db.SaveChangesAsync(ct);
            return ServiceResult<CabAttendeeView>.Ok(await AttendeeViewAsync(db, a, chair, ct));
        }, ct);

    private static async Task<CabAttendeeView> AttendeeViewAsync(ReleaseDbContext db, CabAttendees a, string chair, CancellationToken ct)
    {
        var name = await db.Set<Users>().AsNoTracking().Where(u => u.Id == a.UserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct);
        return new CabAttendeeView(new NamedRef(a.UserId, name ?? a.UserId), a.AttendeeRole, a.Attendance, a.UserId == chair, a.Version, a.Response, a.RespondedAt is { } ra ? Iso(ra) : null, a.InvitedAt is { } ia ? Iso(ia) : null);
    }

    /// <summary>Takes someone off the roll. The chair stays: change the chair first.</summary>
    public Task<ServiceResult<CabMeetingView>> RemoveAttendeeAsync(string meetingId, string userId, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        Mutate(meetingId, actor, expectedVersion, "RemoveAttendee", ct, async (db, m, now) =>
        {
            if (m.Status is CabMeetingStatuses.Completed or CabMeetingStatuses.Cancelled) return new GuardFailure(CabGuards.CabMeetingClosed, $"The roll of a {m.Status} meeting is closed");
            if (userId == m.ChairUserId) return new GuardFailure(CabGuards.CabMeetingInvalid, "The chair stays on the roll; make someone else the chair first");
            var a = await db.Set<CabAttendees>().SingleOrDefaultAsync(x => x.MeetingId == m.Id && x.UserId == userId, ct);
            if (a is null) return new GuardFailure(CabGuards.CabMeetingInvalid, "That person is not on the roll");
            db.Set<CabAttendees>().Remove(a);
            Audit(db, actor, null, "CabAttendee", $"{m.Id}:{userId}", "Remove", new { meetingId = m.Id, userId, a.AttendeeRole, a.Attendance }, null);
            return null;
        });

    // ---- live push -------------------------------------------------------------------------------------------------------------------

    private async Task<ServiceResult<CabMeetingView>> Announce(Task<ServiceResult<CabMeetingView>> task, Func<ReleaseDbContext, string> workspaceOf)
    {
        // The workspace is the caller's: read it from a fresh context (scoped like the call), which is cheap and keeps the transaction body free of capture state.
        var r = await task;
        if (r.IsOk && _realtime is not null)
        {
            await using var db = await OpenAsync(default);
            await _realtime.ModuleEventAsync(workspaceOf(db), ModuleKeys.Cab, ChangeRequestService.ModuleEvent, [r.Value!.Id, r.Value.Version]);
        }
        return r;
    }
}
