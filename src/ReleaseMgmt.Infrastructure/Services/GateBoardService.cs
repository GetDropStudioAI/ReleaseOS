using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>One gate of one release as the cross-release Gate board lists it. <c>OverdueDays</c> is 0 unless the gate is past its due day and not yet Certified or Waived.</summary>
public sealed record GateBoardRow(string GateId, string GateName, string GateClass, string Status, string DueOn, long OverdueDays, string? Owner, string TrainId, string TrainTitle, string? ReleaseKey, string TrainStatus, int Order);

/// <summary>Filters of the Gate board: a gate status, a gate class, only the overdue ones, one release. All are optional; null means no limit.</summary>
public sealed record GateBoardFilter(string? Status = null, string? Class = null, bool Overdue = false, string? TrainId = null);

/// <summary>
/// REOS-213: the cross-release Gate board: one row per gate across the workspace's releases (archived ones are not listed), with its status, owner (a person, or the team that owns it), due day
/// and how many days it is overdue. Read-only; it changes no status. "Due" ends with the due day in the display zone (Q-037b), so overdue days count from that day's end, as the gate's own screen does.
/// The screen and the exports read this one method, so the rows on screen and the rows in the CSV are the same rows.
/// </summary>
public sealed class GateBoardService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, DisplayClock clock)
{
    public static readonly string[] Statuses = ["Pending", "InProgress", "Certified", "Failed", "Waived"];
    public static readonly string[] Classes = ["Standard", "Compliance"];

    /// <summary>Null when the filter is valid, else the readable reason (400 InvalidFilter).</summary>
    public static string? Validate(GateBoardFilter f) =>
        f.Status is not null && !Statuses.Contains(f.Status) ? $"status must be one of {string.Join(", ", Statuses)}"
        : f.Class is not null && !Classes.Contains(f.Class) ? $"class must be one of {string.Join(", ", Classes)}" : null;

    public async Task<List<GateBoardRow>> ListAsync(GateBoardFilter? filter = null, CancellationToken ct = default)
    {
        filter ??= new();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var today = clock.LocalDate(time.GetUtcNow().UtcDateTime);
        var trains = (await db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.ArchivedAt == null && (filter.TrainId == null || t.Id == filter.TrainId))
            .Select(t => new { t.Id, t.Title, t.ReleaseKey, t.CurrentStatus }).ToListAsync(ct)).ToDictionary(t => t.Id);
        var q = db.Set<StageGates>().AsNoTracking().AsQueryable();
        if (filter.Status is not null) q = q.Where(g => g.Status == filter.Status);
        if (filter.Class is not null) q = q.Where(g => g.GateClass == filter.Class);
        var gates = (await q.ToListAsync(ct)).Where(g => trains.ContainsKey(g.ReleaseTrainId)).ToList();
        var users = (await db.Set<Users>().AsNoTracking().Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct)).ToDictionary(u => u.Id, u => u.DisplayName);
        var teams = (await db.Set<Teams>().AsNoTracking().Select(t => new { t.Id, t.Name }).ToListAsync(ct)).ToDictionary(t => t.Id, t => t.Name);
        var rows = gates.Select(g =>
        {
            var t = trains[g.ReleaseTrainId];
            var open = g.Status is not ("Certified" or "Waived");
            var overdue = open && g.DueOn < today ? today.DayNumber - g.DueOn.DayNumber : 0;
            var owner = g.OwnerUserId is { } u ? users.GetValueOrDefault(u) : g.OwnerTeamId is { } tm ? teams.GetValueOrDefault(tm) : null;
            return new GateBoardRow(g.Id, g.GateName, g.GateClass, g.Status, g.DueOn.ToString("yyyy-MM-dd"), overdue, owner, t.Id, t.Title, t.ReleaseKey, t.CurrentStatus, g.SequenceOrder);
        });
        if (filter.Overdue) rows = rows.Where(r => r.OverdueDays > 0);
        return [.. rows.OrderBy(r => r.DueOn, StringComparer.Ordinal).ThenBy(r => r.TrainTitle, StringComparer.Ordinal).ThenBy(r => r.Order).ThenBy(r => r.GateId, StringComparer.Ordinal)];
    }
}
