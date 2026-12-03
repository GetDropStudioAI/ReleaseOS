using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Analytics;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Email;

/// <summary>The workspaces a digest reads, already limited to what its sender may read.</summary>
public sealed record DigestScope(IReadOnlyList<string> WorkspaceIds, IReadOnlyList<string> Names);

/// <summary>The headline counts of the previous digest that was sent to the team (test sends are never one), for the week-on-week change.</summary>
public sealed record PreviousDigest(DateTime At, int InFlight, int OnTrack, int AtRisk, int OffTrack);

/// <summary>
/// REOS-214 (D61): reads the data of the executive digest. It reuses what the app already computes and adds no definition of its own:
/// <list type="bullet">
/// <item><b>Health</b> is the release risk score (<see cref="IReleaseRisk"/>, REOS-187) in three words (<see cref="ExecDigestHealth"/>); the one reason is the rule that added the most points, in its own sentence.</item>
/// <item><b>Decisions needed</b> are the Organization overview's "Needs your attention" approvals (<see cref="OverviewService"/>, Q-108a), unchanged.</item>
/// <item><b>Delivery health</b> is analytics M10 (change failure rate) and M23 (deployments, rollbacks) through <see cref="AnalyticsService"/>, for the week (the seven UTC days ending today) and the four weeks before it.</item>
/// <item>Gates and milestones are read from their tables: gates passed or waived this week (the gate's transition log), due in the next seven days and overdue; milestones done this week, open and past their date (slipped by the days since), and due in the next seven days.</item>
/// </list>
/// A figure that cannot be computed is a dash with its reason, never zero. Releases are those in flight (Planning, Gated or Executing, not archived) whose target date is within 30 days, or already past. Read-only; times are UTC.
/// </summary>
public sealed class ExecDigestBuilder(IDbContextFactory<ReleaseDbContext> dbf, OverviewService overview, IReleaseRisk risk, AnalyticsService analytics, PublicLinks links, DataQualityService dataQuality)
{
    public const int HorizonDays = 30, MaxLines = 5, MaxDecisions = 6;
    public static readonly int[] ReleaseCaps = [12, 8, 5, 3];
    private static readonly string[] Open = ["Planning", "Gated", "Executing"];
    private static readonly string[] Closed = ["Certified", "Waived"];

    /// <summary>
    /// The workspaces a sender may read: this one (Workspace scope), or every non-archived workspace they are an active member of (AllReadable). A sender who is inactive, or who is not a member of the workspace, gets nothing:
    /// the digest then fails with the reason instead of reading data the sender cannot see.
    /// </summary>
    public async Task<ServiceResult<DigestScope>> ResolveScopeAsync(string scope, string homeWorkspaceId, string senderUserId, CancellationToken ct)
    {
        using var _ = WorkspaceScope.HostWide();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var active = await db.Set<Users>().AsNoTracking().AnyAsync(u => u.Id == senderUserId && u.IsActive, ct);
        if (!active) return ServiceResult<DigestScope>.Fail(new GuardFailure(ExecDigestGuards.NoAccess, "The person the digest is sent on behalf of is no longer an active user, so it reads nothing. Save the settings again as someone who can read the releases."));
        var member = db.Set<WorkspaceMembers>().IgnoreQueryFilters().AsNoTracking().Where(m => m.UserId == senderUserId);
        var q = from w in db.Set<Workspaces>().AsNoTracking().Where(w => w.ArchivedAt == null)
                join m in member on w.Id equals m.WorkspaceId
                where scope == "AllReadable" || w.Id == homeWorkspaceId
                orderby w.Name, w.Id
                select new { w.Id, w.Name };
        var rows = await q.ToListAsync(ct);
        if (rows.Count == 0) return ServiceResult<DigestScope>.Fail(new GuardFailure(ExecDigestGuards.NoAccess, "The person the digest is sent on behalf of is not a member of any workspace it should read, so it reads nothing."));
        return ServiceResult<DigestScope>.Ok(new DigestScope(rows.Select(r => r.Id).ToList(), rows.Select(r => r.Name).ToList()));
    }

    /// <summary>Builds the digest for <paramref name="now"/> (UTC). <paramref name="maxReleases"/> caps the release list so the mail fits (the rest is counted).</summary>
    public async Task<DigestModel> BuildAsync(DigestScope scope, string zoneId, DateTime now, PreviousDigest? previous, int maxReleases, CancellationToken ct)
    {
        if (!ExecDigestSchedule.TryZone(zoneId, out var zone)) throw new InvalidOperationException($"The time zone '{zoneId}' is not known on this host");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));
        var weekFrom = now.AddDays(-7);
        var multi = scope.WorkspaceIds.Count > 1;

        var releases = new List<(DigestRelease R, int Rank)>();
        int inFlight = 0, onTrack = 0, atRisk = 0, offTrack = 0, passed = 0, waivers = 0, hit = 0;
        var dueGates = new List<DigestGateLine>(); var overdueGates = new List<DigestGateLine>();
        var slipped = new List<DigestMilestoneLine>(); var dueMilestones = new List<DigestMilestoneLine>();
        var decisions = new List<DigestDecision>();
        int dqNeeds = 0, dqNotRun = 0;   // REOS-218: the data-quality footer

        for (var i = 0; i < scope.WorkspaceIds.Count; i++)
        {
            var ws = scope.WorkspaceIds[i];
            using var _ = WorkspaceScope.Enter(ws);
            await using var db = await dbf.CreateDbContextAsync(ct);
            var trains = await db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.ArchivedAt == null).ToListAsync(ct);
            var open = trains.Where(t => Open.Contains(t.CurrentStatus)).ToList();
            var title = trains.ToDictionary(t => t.Id, t => t.Title);
            var users = await db.Set<Users>().AsNoTracking().Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            var teams = await db.Set<Teams>().AsNoTracking().Select(t => new { t.Id, t.Name }).ToDictionaryAsync(t => t.Id, t => t.Name, ct);

            // Releases and health: the existing risk score, in words
            foreach (var t in open.OrderBy(t => t.TargetReleaseDate).ThenBy(t => t.Id, StringComparer.Ordinal))
            {
                var scored = await risk.GetAsync(t.Id, ct);
                if (!scored.IsOk || !scored.Value!.Scored || scored.Value.Level is null)
                    throw new InvalidOperationException($"The risk score of release {t.Id} could not be read: {string.Join("; ", scored.Failures.Select(f => f.Message))}");
                var health = ExecDigestHealth.FromRiskLevel(scored.Value.Level);
                inFlight++;
                if (health == ExecDigestHealth.OffTrack) offTrack++; else if (health == ExecDigestHealth.AtRisk) atRisk++; else onTrack++;
                if (t.TargetReleaseDate > today.AddDays(HorizonDays)) continue;
                var owner = t.OwnerUserId is { } ou && users.TryGetValue(ou, out var un) ? un : t.OwnerTeamId is { } ot && teams.TryGetValue(ot, out var tn) ? tn + " (team)" : "No owner set";
                var key = t.ReleaseKey ?? "no key";
                releases.Add((new DigestRelease(multi ? $"{scope.Names[i]} · {key}" : key, t.Title, scope.Names[i], t.TargetReleaseDate, t.CurrentStatus, health, ExecDigestHealth.Reason(scored.Value), owner, links.Train(t.Id), t.TargetReleaseDate < today),
                    health == ExecDigestHealth.OffTrack ? 0 : health == ExecDigestHealth.AtRisk ? 1 : 2));
            }

            // Gates
            var gates = await (from g in db.Set<StageGates>().AsNoTracking() join t in db.Set<ReleaseTrains>().AsNoTracking() on g.ReleaseTrainId equals t.Id where t.ArchivedAt == null
                               select new { g.Id, g.GateName, g.DueOn, g.Status, TrainId = t.Id, t.CurrentStatus }).ToListAsync(ct);
            foreach (var g in gates.Where(g => Open.Contains(g.CurrentStatus) && !Closed.Contains(g.Status)))
            {
                if (g.DueOn < today) overdueGates.Add(new DigestGateLine(g.GateName, title[g.TrainId], g.DueOn));
                else if (g.DueOn <= today.AddDays(6)) dueGates.Add(new DigestGateLine(g.GateName, title[g.TrainId], g.DueOn));
            }
            var gateIds = gates.Select(g => g.Id).ToList();
            passed += await db.Set<GateTransitions>().AsNoTracking().CountAsync(x => gateIds.Contains(x.StageGateId) && (x.ToStatus == "Certified" || x.ToStatus == "Waived") && x.OccurredAt > weekFrom && x.OccurredAt <= now, ct);
            waivers += await db.Set<GateWaivers>().AsNoTracking().CountAsync(w => gateIds.Contains(w.StageGateId) && w.ApprovedAt != null && w.ApprovedAt > weekFrom && w.ApprovedAt <= now, ct);

            // Milestones
            var ms = await db.Set<TrainMilestones>().AsNoTracking().ToListAsync(ct);
            // REOS-216: slip is the current date minus the original one in the audit trail (the same rule as the Milestones screen); a milestone that moved later counts as slipped even before it is overdue
            var trail = (await db.Set<AuditEvents>().AsNoTracking().Where(a => a.EntityType == "Milestone" && (a.Action == "Add" || a.Action == "Update" || a.Action == "MovedWithTarget"))
                .Select(a => new { a.Id, a.OccurredAt, a.ActorUserId, a.EntityId, a.Action, a.BeforeJson, a.AfterJson }).ToListAsync(ct))
                .GroupBy(a => a.EntityId).ToDictionary(g => g.Key, g => g.Select(a => new MilestoneAuditRow(a.Id, a.OccurredAt, a.ActorUserId, a.Action, a.BeforeJson, a.AfterJson)).ToList());
            foreach (var m in ms.Where(m => title.ContainsKey(m.ReleaseTrainId)))
            {
                if (m.IsDone) { if (m.DoneAt is { } d && d > weekFrom && d <= now) hit++; continue; }
                var t = trains.First(x => x.Id == m.ReleaseTrainId);
                if (!Open.Contains(t.CurrentStatus)) continue;
                var original = MilestoneSlipRules.TimelineOf(trail.GetValueOrDefault(m.Id) ?? [], m.DueOn).Original;
                var slip = MilestoneSlipRules.SlipDays(original, m.DueOn);
                if (m.DueOn < today || slip > 0)
                    slipped.Add(new DigestMilestoneLine(m.Name, t.Title, m.DueOn, m.DueOn < today ? today.DayNumber - m.DueOn.DayNumber : null, slip > 0 ? slip : null, slip > 0 ? original : null));
                if (m.DueOn >= today && m.DueOn <= today.AddDays(6)) dueMilestones.Add(new DigestMilestoneLine(m.Name, t.Title, m.DueOn, null));
            }

            // Data quality (REOS-218): the count of Needs-action findings in this workspace, for the footer. Connector rules are included: the digest speaks for the whole workspace.
            var dq = await dataQuality.GetAsync(true, ct);
            dqNeeds += dq.NeedsAction; dqNotRun += dq.NotEvaluated.Count;

            // Decisions needed: the overview's approvals
            var ov = await overview.GetAsync(today, today, ct);
            foreach (var a in ov.Attention.Where(a => a.Category == "Approval"))
                decisions.Add(new DigestDecision(a.Title, a.Detail, multi ? $"{scope.Names[i]} · {a.TrainTitle}" : a.TrainTitle, Utc(a.DueAt), a.ActionBy));
        }

        var shown = releases.OrderBy(r => r.Rank).ThenBy(r => r.R.Target).ThenBy(r => r.R.Name, StringComparer.Ordinal).Select(r => r.R).ToList();
        var delivery = await DeliveryAsync(scope, now, ct);
        decisions = [.. decisions.OrderBy(d => d.DueAtUtc, StringComparer.Ordinal).ThenBy(d => d.Title, StringComparer.Ordinal).ThenBy(d => d.Release, StringComparer.Ordinal)];
        var dueG = dueGates.OrderBy(g => g.DueOn).ThenBy(g => g.Gate, StringComparer.Ordinal).ToList();
        var overG = overdueGates.OrderBy(g => g.DueOn).ThenBy(g => g.Gate, StringComparer.Ordinal).ToList();
        var slipM = slipped.OrderByDescending(m => m.SlipDays ?? 0).ThenByDescending(m => m.DaysLate ?? 0).ThenBy(m => m.Milestone, StringComparer.Ordinal).ToList();
        var dueM = dueMilestones.OrderBy(m => m.DueOn).ThenBy(m => m.Milestone, StringComparer.Ordinal).ToList();

        // REOS-215: the gate analytics' two headline figures, over the last 28 UTC days, in the same definitions as the Gates tab (M29 and M30, the "All gates" rows)
        var (cycle, firstPass) = await GateFiguresAsync(scope, now, ct);
        var headline = new DigestHeadline(inFlight, onTrack, atRisk, offTrack, previous?.At, previous?.InFlight, previous?.OnTrack, previous?.AtRisk, previous?.OffTrack);
        var nothing = inFlight == 0 && passed == 0 && waivers == 0 && hit == 0 && overdueGates.Count == 0 && dueGates.Count == 0 && slipped.Count == 0 && dueMilestones.Count == 0 && decisions.Count == 0
                      && !delivery.ChangeFailureThisWeek.Has && !delivery.DeploymentsThisWeek.Has && !delivery.ChangeFailureTrend.Has && !delivery.DeploymentsWeeklyAverage.Has;
        return new DigestModel(now, weekFrom, zoneId, scope.Names, links.To("/"), headline, shown.Take(maxReleases).ToList(), Math.Max(0, shown.Count - maxReleases),
            new DigestGates(passed, waivers, dueG.Take(MaxLines).ToList(), dueG.Count, overG.Take(MaxLines).ToList(), overG.Count, cycle, firstPass),
            new DigestMilestones(hit, slipM.Take(MaxLines).ToList(), slipM.Count, dueM.Take(MaxLines).ToList(), dueM.Count), delivery,
            decisions.Take(MaxDecisions).ToList(), Math.Max(0, decisions.Count - MaxDecisions),
            nothing ? "No release is in flight and nothing happened in the last seven days, so there is nothing to report." : null,
            DataQualityLine(dqNeeds, dqNotRun));
    }

    /// <summary>The one-line footer (REOS-218): says how far to trust the figures. A check that could not run is said, never counted as clean.</summary>
    public static string DataQualityLine(int needsAction, int notChecked)
    {
        var head = needsAction == 0 ? "Data quality: no findings need action." : $"Data quality: {needsAction} {(needsAction == 1 ? "finding needs" : "findings need")} action, so some figures above may be incomplete or out of date.";
        return notChecked == 0 ? head : head + $" {notChecked} {(notChecked == 1 ? "check" : "checks")} could not run.";
    }

    private async Task<(DigestFigure Cycle, DigestFigure FirstPass)> GateFiguresAsync(DigestScope scope, DateTime now, CancellationToken ct)
    {
        var utc = DateOnly.FromDateTime(now);
        var w = new AnalyticsWindow(utc.AddDays(-27), utc, now) { Workspaces = scope.WorkspaceIds, WorkspaceId = scope.WorkspaceIds[0], LocalDay = utc };
        var cycle = (await analytics.M29Async(w, ct)).FirstOrDefault(r => r.Dimension == "all");
        var first = (await analytics.M30Async(w, ct)).FirstOrDefault(r => r.GateName == "All gates");
        static DigestFigure Fig(double? v, long n, string what) => v is { } x ? DigestFigure.Of(x) : DigestFigure.Missing(n == 0 ? $"no gate was {what} in the last 28 days" : $"only {n} {(n == 1 ? "gate was" : "gates were")} {what} in the last 28 days; at least 3 are needed");
        return (Fig(cycle?.MedianH, cycle?.Samples ?? 0, "certified"), Fig(first?.FirstPassPct, first?.Certified ?? 0, "certified"));
    }

    private async Task<DigestDelivery> DeliveryAsync(DigestScope scope, DateTime now, CancellationToken ct)
    {
        var utc = DateOnly.FromDateTime(now);
        AnalyticsWindow W(DateOnly from, DateOnly to) => new(from, to, now) { Workspaces = scope.WorkspaceIds, WorkspaceId = scope.WorkspaceIds[0], LocalDay = utc };
        var week = W(utc.AddDays(-6), utc);
        var before = W(utc.AddDays(-34), utc.AddDays(-7));
        var m10w = (await analytics.M10Async(week, ct)).Single(); var m10b = (await analytics.M10Async(before, ct)).Single();
        var m23w = await analytics.M23Async(week, ct); var m23b = await analytics.M23Async(before, ct);

        DigestFigure Fail(M10Row r, string period) => r.Completed == 0 ? DigestFigure.Missing($"no release finished {period}") : r.ChangeFailPct is { } p ? DigestFigure.Of(p) : DigestFigure.Missing("it could not be worked out");
        long Sum(IReadOnlyList<M23Row> rows, Func<M23Row, long?> pick) => rows.Sum(r => pick(r) ?? 0);
        DigestFigure Count(IReadOnlyList<M23Row> rows, Func<M23Row, long?> pick, string period, double divide = 1) =>
            rows.Count == 0 || Sum(rows, r => r.Deployments) == 0 ? DigestFigure.Missing($"no deployment finished {period}") : DigestFigure.Of(Sum(rows, pick) / divide);

        return new DigestDelivery(Fail(m10w, "this week"), (int)m10w.Completed, Fail(m10b, "in the four weeks before"), (int)m10b.Completed,
            Count(m23w, r => r.RolledBack, "this week"), Count(m23b, r => r.RolledBack, "in the four weeks before", 4),
            Count(m23w, r => r.Deployments, "this week"), Count(m23b, r => r.Deployments, "in the four weeks before", 4));
    }

    private static string Utc(string iso) => DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC" : iso;

    /// <summary>The headline counts as stored with a send, so the next digest can say what changed.</summary>
    public static string SnapshotJson(DigestModel m) => System.Text.Json.JsonSerializer.Serialize(new { inFlight = m.Headline.InFlight, onTrack = m.Headline.OnTrack, atRisk = m.Headline.AtRisk, offTrack = m.Headline.OffTrack });
}
