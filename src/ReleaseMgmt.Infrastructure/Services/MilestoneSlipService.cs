using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>A dependency of a milestone that finishes after the milestone is due.</summary>
public sealed record SlipLate(string DependencyId, string DependsOnId, string Name, string TrainTitle, string FinishesOn, int Days, bool FinishedAlready);

/// <summary>
/// One milestone of one release as the Milestones screen lists it (REOS-216). <c>SlipDays</c> is the current due date minus the original one (positive = later); <c>Status</c> is one of
/// <see cref="MilestoneStatuses.All"/>. Nothing here is stored: it is read from the milestone, its audit rows and its dependencies.
/// </summary>
public sealed record SlipRow(string Id, string TrainId, string TrainTitle, string? ReleaseKey, string TrainStatus, string Name, string DueOn, string OriginalDueOn, int SlipDays, string Status,
    bool Done, string? DoneAt, string? OwnerUserId, string? OwnerTeamId, string? Owner, int Version, int NeedsCount, int NeededByCount, IReadOnlyList<SlipLate> Late, bool OnCriticalPath);

/// <summary>Filters of the Milestones screen: a release, an owner (person), an owner team (the team owns it, or the owner is a member), a status word. <c>Sort</c> is "due" (default) or "slip" (most slipped first).</summary>
public sealed record SlipFilter(string? TrainId = null, string? OwnerUserId = null, string? TeamId = null, string? Status = null, string? Sort = null);

public sealed record SlipMoveView(string At, string? ByUserId, string? By, string From, string To, int Days, string? Reason, string Kind);

/// <summary>A milestone on the other end of a dependency, with what the dependency means for the milestone that needs it.</summary>
public sealed record SlipLink(string DependencyId, string MilestoneId, string Name, string TrainId, string TrainTitle, string DueOn, string Status, bool Done, string FinishesOn, bool Late, int LateDays);

public sealed record SlipDetail(SlipRow Milestone, bool OriginalRecorded, string TargetDate, IReadOnlyList<SlipMoveView> Moves, IReadOnlyList<SlipLink> Needs, IReadOnlyList<SlipLink> NeededBy);

/// <summary>The critical path of a release: the longest chain of dependencies that ends at one of its milestones (see <see cref="MilestoneSlipRules.CriticalPathOf"/>).</summary>
public sealed record SlipPath(string TrainId, string TrainTitle, string TargetDate, IReadOnlyList<SlipRow> Chain, int SpanDays, int DaysBeforeTarget);

/// <summary>
/// REOS-216: milestone slip, dependencies and the portfolio roll-up, read-only. The screen, the Export menu's report and the weekly digest read these methods, so what is on screen is what is in the CSV.
/// The original date of a milestone is the one its audit "Add" row recorded (the plan is never overwritten, rule 7); slip is the current date minus that date, so it can be checked against the
/// audit trail by anyone. "Today" is the calendar day in the display zone, as on the Gate board.
/// </summary>
public sealed class MilestoneSlipService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, DisplayClock clock)
{
    public static readonly string[] Sorts = ["due", "slip"];

    /// <summary>Null when the filter is valid, else the readable reason (400 InvalidFilter).</summary>
    public static string? Validate(SlipFilter f) =>
        f.Status is not null && !MilestoneStatuses.All.Contains(f.Status) ? $"status must be one of {string.Join(", ", MilestoneStatuses.All)}"
        : f.Sort is not null && !Sorts.Contains(f.Sort) ? "sort must be due or slip" : null;

    private sealed record Loaded(List<SlipRow> All, Dictionary<string, MilestoneNode> Nodes, List<MilestoneEdge> Edges, Dictionary<string, ReleaseTrains> Trains,
        Dictionary<string, MilestoneTimeline> Timelines, Dictionary<string, string> People, Dictionary<string, List<MilestoneAuditRow>> Audit);

    public async Task<List<SlipRow>> ListAsync(SlipFilter? filter = null, CancellationToken ct = default)
    {
        filter ??= new();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var l = await LoadAsync(db, ct);
        IEnumerable<SlipRow> rows = l.All.Where(r => l.Trains[r.TrainId].ArchivedAt == null);
        if (filter.TrainId is not null) rows = rows.Where(r => r.TrainId == filter.TrainId);
        if (filter.OwnerUserId is not null) rows = rows.Where(r => r.OwnerUserId == filter.OwnerUserId);
        if (filter.TeamId is not null)
        {
            var members = (await db.Set<TeamMembers>().AsNoTracking().Where(t => t.TeamId == filter.TeamId).Select(t => t.UserId).ToListAsync(ct)).ToHashSet();
            rows = rows.Where(r => r.OwnerTeamId == filter.TeamId || (r.OwnerUserId is not null && members.Contains(r.OwnerUserId)));
        }
        if (filter.Status is not null) rows = rows.Where(r => r.Status == filter.Status);
        return Order(rows, filter.Sort);
    }

    public static List<SlipRow> Order(IEnumerable<SlipRow> rows, string? sort) =>
        sort == "slip"
            ? [.. rows.OrderByDescending(r => r.SlipDays).ThenBy(r => r.DueOn, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal)]
            : [.. rows.OrderBy(r => r.DueOn, StringComparer.Ordinal).ThenBy(r => r.TrainTitle, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal)];

    /// <summary>Null when the milestone does not exist in this workspace.</summary>
    public async Task<SlipDetail?> DetailAsync(string id, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var l = await LoadAsync(db, ct);
        var row = l.All.SingleOrDefault(r => r.Id == id);
        if (row is null) return null;
        var tl = l.Timelines[id];
        var moves = tl.Moves.Select(m => new SlipMoveView(Iso(m.At), m.ByUserId, m.ByUserId is null ? null : l.People.GetValueOrDefault(m.ByUserId), Day(m.From), Day(m.To), m.Days, m.Reason, m.Kind)).ToList();
        var byId = l.All.ToDictionary(r => r.Id);
        SlipLink Link(MilestoneEdge e, string otherId, SlipRow neededBy, SlipRow needs)
        {
            var o = byId[otherId]; var finish = MilestoneSlipRules.FinishDate(l.Nodes[needs.Id]);
            var late = !neededBy.Done && finish > l.Nodes[neededBy.Id].DueOn;
            return new(e.Id, o.Id, o.Name, o.TrainId, o.TrainTitle, o.DueOn, o.Status, o.Done, Day(finish), late, late ? finish.DayNumber - l.Nodes[neededBy.Id].DueOn.DayNumber : 0);
        }
        var needs = l.Edges.Where(e => e.MilestoneId == id && byId.ContainsKey(e.DependsOnId)).OrderBy(e => byId[e.DependsOnId].DueOn, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal)
            .Select(e => Link(e, e.DependsOnId, row, byId[e.DependsOnId])).ToList();
        var neededBy = l.Edges.Where(e => e.DependsOnId == id && byId.ContainsKey(e.MilestoneId)).OrderBy(e => byId[e.MilestoneId].DueOn, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal)
            .Select(e => Link(e, e.MilestoneId, byId[e.MilestoneId], row)).ToList();
        return new(row, tl.OriginalFromAdd, Day(l.Trains[row.TrainId].TargetReleaseDate), moves, needs, neededBy);
    }

    /// <summary>The critical path of a release, or null when the release does not exist; <c>Chain</c> is empty when none of its milestones is part of a chain.</summary>
    public async Task<SlipPath?> PathAsync(string trainId, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var l = await LoadAsync(db, ct);
        if (!l.Trains.TryGetValue(trainId, out var t)) return null;
        var p = MilestoneSlipRules.CriticalPathOf(trainId, l.Nodes, l.Edges);
        var byId = l.All.ToDictionary(r => r.Id);
        var chain = p is null ? [] : p.Ids.Select(i => byId[i]).ToList();
        var last = p is null ? 0 : t.TargetReleaseDate.DayNumber - l.Nodes[p.Ids[^1]].DueOn.DayNumber;
        return new(trainId, t.Title, Day(t.TargetReleaseDate), chain, p?.SpanDays ?? 0, last);
    }

    /// <summary>
    /// The dependencies that are late right now, one per (dependency, owner-to-tell): what the reminder rule notifies. Open milestones of releases that are still open only.
    /// </summary>
    public async Task<List<(SlipRow Milestone, SlipLate Late)>> LateDependenciesAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var l = await LoadAsync(db, ct);
        return [.. l.All.Where(r => !r.Done && l.Trains[r.TrainId].ArchivedAt == null && r.TrainStatus is not ("Complete" or "Aborted")).SelectMany(r => r.Late.Select(x => (r, x)))];
    }

    private async Task<Loaded> LoadAsync(ReleaseDbContext db, CancellationToken ct)
    {
        var today = clock.LocalDate(time.GetUtcNow().UtcDateTime);
        var trains = await db.Set<ReleaseTrains>().AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
        var ms = (await db.Set<TrainMilestones>().AsNoTracking().ToListAsync(ct)).Where(m => trains.ContainsKey(m.ReleaseTrainId)).ToList();
        var edges = (await db.Set<MilestoneDependencies>().AsNoTracking().ToListAsync(ct)).Select(d => new MilestoneEdge(d.Id, d.MilestoneId, d.DependsOnMilestoneId)).ToList();
        var holidays = (await db.Set<Holidays>().AsNoTracking().Select(h => h.Day).ToListAsync(ct)).ToHashSet();
        var people = await db.Set<Users>().AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var teams = await db.Set<Teams>().AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var audit = (await db.Set<AuditEvents>().AsNoTracking().Where(a => a.EntityType == "Milestone" && (a.Action == "Add" || a.Action == "Update" || a.Action == "MovedWithTarget"))
            .Select(a => new { a.Id, a.OccurredAt, a.ActorUserId, a.EntityId, a.Action, a.BeforeJson, a.AfterJson }).ToListAsync(ct))
            .GroupBy(a => a.EntityId).ToDictionary(g => g.Key, g => g.Select(a => new MilestoneAuditRow(a.Id, a.OccurredAt, a.ActorUserId, a.Action, a.BeforeJson, a.AfterJson)).ToList());

        var nodes = ms.ToDictionary(m => m.Id, m => new MilestoneNode(m.Id, m.ReleaseTrainId, m.Name, m.DueOn, m.IsDone, m.DoneAt is { } d ? clock.LocalDate(d) : null));
        var timelines = ms.ToDictionary(m => m.Id, m => MilestoneSlipRules.TimelineOf(audit.GetValueOrDefault(m.Id) ?? [], m.DueOn));
        var onPath = new HashSet<string>();
        foreach (var t in trains.Values.Where(t => t.ArchivedAt == null))
            if (MilestoneSlipRules.CriticalPathOf(t.Id, nodes, edges) is { } p) foreach (var i in p.Ids) onPath.Add(i);

        var rows = ms.Select(m =>
        {
            var n = nodes[m.Id]; var t = trains[m.ReleaseTrainId];
            var late = MilestoneSlipRules.LateDependencies(n, edges, nodes);
            var tl = timelines[m.Id];
            var owner = m.OwnerUserId is { } u ? people.GetValueOrDefault(u) : m.OwnerTeamId is { } tm ? teams.GetValueOrDefault(tm) : null;
            return new SlipRow(m.Id, t.Id, t.Title, t.ReleaseKey, t.CurrentStatus, m.Name, Day(m.DueOn), Day(tl.Original), MilestoneSlipRules.SlipDays(tl.Original, m.DueOn),
                MilestoneSlipRules.Status(n, today, holidays, late.Count > 0), m.IsDone, m.DoneAt is { } d ? Iso(d) : null, m.OwnerUserId, m.OwnerTeamId, owner, m.Version,
                edges.Count(e => e.MilestoneId == m.Id), edges.Count(e => e.DependsOnId == m.Id),
                [.. late.Select(x => new SlipLate(x.DependencyId, x.DependsOnId, nodes[x.DependsOnId].Name, trains[nodes[x.DependsOnId].TrainId].Title, Day(x.FinishesOn), x.Days, x.FinishedAlready))],
                onPath.Contains(m.Id));
        }).ToList();
        return new(rows, nodes, edges, trains, timelines, people, audit);
    }

    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd");
    private static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
}

/// <summary>
/// REOS-216: dependencies between milestones, in the same release or another release of the same workspace. A dependency row is added or removed, never edited (the trigger refuses an edit), so it has no Version;
/// every write is one transaction with one AuditEvents row (entity "MilestoneDependency") filed under the milestone that needs the other. Cycles and cross-workspace dependencies are refused here in words, and by
/// trigger for any other writer.
/// </summary>
public sealed class MilestoneDependencyService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    private const string Entity = "MilestoneDependency";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;

    public Task<ServiceResult<MilestoneDependencies>> AddAsync(string milestoneId, string? dependsOnId, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var m = await db.Set<TrainMilestones>().SingleOrDefaultAsync(x => x.Id == milestoneId, ct);
            if (m is null) return ServiceResult<MilestoneDependencies>.NotFound("milestone");
            if (string.IsNullOrWhiteSpace(dependsOnId)) return Bad("Name the milestone it depends on");
            if (dependsOnId == milestoneId) return Bad("A milestone cannot depend on itself");
            var d = await db.Set<TrainMilestones>().SingleOrDefaultAsync(x => x.Id == dependsOnId, ct);
            if (d is null)
            {
                // Not visible in this workspace: say so in words when it exists elsewhere, instead of pretending it is not there (the answer reveals no data).
                await using var host = await _dbf.CreateDbContextAsync(ct);
                var elsewhere = await host.Set<TrainMilestones>().IgnoreQueryFilters().AnyAsync(x => x.Id == dependsOnId, ct);
                return elsewhere ? Bad("A milestone cannot depend on a milestone of another workspace") : ServiceResult<MilestoneDependencies>.NotFound("milestone it depends on");
            }
            if (await db.Set<MilestoneDependencies>().AnyAsync(x => x.MilestoneId == milestoneId && x.DependsOnMilestoneId == dependsOnId, ct)) return Bad($"'{m.Name}' already depends on '{d.Name}'");
            var edges = (await db.Set<MilestoneDependencies>().AsNoTracking().ToListAsync(ct)).Select(e => new MilestoneEdge(e.Id, e.MilestoneId, e.DependsOnMilestoneId)).ToList();
            if (MilestoneSlipRules.CycleThrough(milestoneId, dependsOnId, edges) is { } loop)
            {
                var names = await db.Set<TrainMilestones>().AsNoTracking().Where(x => loop.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
                return Bad($"That would make a loop: {string.Join(" needs ", loop.Select(i => $"'{names.GetValueOrDefault(i, i)}'"))}. A milestone cannot depend on itself, directly or through other milestones");
            }
            var row = new MilestoneDependencies { Id = Ids.New(), MilestoneId = milestoneId, DependsOnMilestoneId = dependsOnId, CreatedByUserId = actor.UserId, CreatedAt = Now };
            db.Set<MilestoneDependencies>().Add(row);
            Audit(db, actor, m.ReleaseTrainId, Entity, row.Id, "Add", null, Describe(row, m, d));
            if (d.ReleaseTrainId != m.ReleaseTrainId) Touch(d.ReleaseTrainId);   // the other release's screen shows who needs it
            await db.SaveChangesAsync(ct);
            return ServiceResult<MilestoneDependencies>.Ok(row);
        }, ct);

    public Task<ServiceResult<object>> RemoveAsync(string dependencyId, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var row = await db.Set<MilestoneDependencies>().SingleOrDefaultAsync(x => x.Id == dependencyId, ct);
            if (row is null) return ServiceResult<object>.NotFound("dependency");
            var m = await db.Set<TrainMilestones>().AsNoTracking().SingleAsync(x => x.Id == row.MilestoneId, ct);
            var d = await db.Set<TrainMilestones>().AsNoTracking().SingleAsync(x => x.Id == row.DependsOnMilestoneId, ct);
            Audit(db, actor, m.ReleaseTrainId, Entity, row.Id, "Remove", Describe(row, m, d), null);
            if (d.ReleaseTrainId != m.ReleaseTrainId) Touch(d.ReleaseTrainId);
            db.Set<MilestoneDependencies>().Remove(row);
            await db.SaveChangesAsync(ct);
            return ServiceResult<object>.Ok(new { id = row.Id, deleted = true });
        }, ct);

    private static object Describe(MilestoneDependencies r, TrainMilestones m, TrainMilestones d) => new
    {
        milestoneId = m.Id, milestone = m.Name, dueOn = m.DueOn.ToString("yyyy-MM-dd"), dependsOnMilestoneId = d.Id, dependsOn = d.Name, dependsOnDueOn = d.DueOn.ToString("yyyy-MM-dd"),
        dependsOnTrainId = d.ReleaseTrainId,
    };

    private static ServiceResult<MilestoneDependencies> Bad(string message) => ServiceResult<MilestoneDependencies>.Fail(new GuardFailure(MilestoneSlipGuards.InvalidDependency, message));
}
