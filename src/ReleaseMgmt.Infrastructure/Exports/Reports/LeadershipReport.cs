using System.Globalization;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Dashboard;
using static ReleaseMgmt.Infrastructure.Exports.Reports.ReportCells;

namespace ReleaseMgmt.Infrastructure.Exports.Reports;

/// <summary>REOS-219: the Leadership page as a report (CSV, PDF, HTML through the shared Export menu). One section per block of the page, built from the same <see cref="DigestModel"/> the page shows.</summary>
public static class LeadershipReport
{
    public const string Key = "leadership";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static ReportInfo Info { get; } = new(Key, "Leadership", null,
        [("summary", "Releases in flight"), ("releases", "Releases, next 30 days"), ("gates", "Gates"), ("milestones", "Milestones"), ("delivery", "Delivery health"), ("decisions", "Decisions needed"), ("quality", "Data quality")]);

    private static string Fig(DigestFigure f, string unit = "") => f.Has ? f.Value!.Value.ToString("0.##", Inv) + unit : "— (" + f.Why + ")";
    private static ReportTotal T(string l, long v) => new(l, v.ToString(Inv));

    public static ReportModel Build(ExecDashboard d, string workspace, string by)
    {
        var m = d.Model; var h = m.Headline;
        string Change(int now, int? before) => before is null ? "—" : (now - before.Value).ToString("+0;-0;0", Inv);
        var summary = new ReportSection("summary", "Releases in flight", [new("Measure"), new("Releases", true), new("Change since last digest", true)],
            [["In flight", h.InFlight.ToString(Inv), Change(h.InFlight, h.PreviousInFlight)], [ExecDigestHealth.OnTrack, h.OnTrack.ToString(Inv), Change(h.OnTrack, h.PreviousOnTrack)],
             [ExecDigestHealth.AtRisk, h.AtRisk.ToString(Inv), Change(h.AtRisk, h.PreviousAtRisk)], [ExecDigestHealth.OffTrack, h.OffTrack.ToString(Inv), Change(h.OffTrack, h.PreviousOffTrack)]],
            [T("In flight", h.InFlight)], null, h.PreviousAt is null ? "No weekly digest has been sent yet: no week-on-week change." : $"Compared with the digest sent {Utc(h.PreviousAt)}. " + ExecDigestHealth.Rule);
        var releases = new ReportSection("releases", "Releases, next 30 days", [new("Release"), new("Name"), new("Workspace"), new("Target (UTC day)"), new("Status"), new("Health"), new("Reason"), new("Owner"), new("Past target")],
            [.. m.Releases.Select(r => new[] { r.Key, r.Name, r.Workspace, Day(r.Target), Words(r.Status), r.Health, r.Reason, r.Owner, Bool(r.Overdue) })], [T("Releases", m.Releases.Count + m.ReleasesNotShown)]);
        var gates = new ReportSection("gates", "Gates", [new("Group"), new("Gate"), new("Release"), new("Due (UTC day)")],
            [.. m.Gates.Overdue.Select(g => new[] { "Overdue", g.Gate, g.Release, Day(g.DueOn) }), .. m.Gates.DueNextWeek.Select(g => new[] { "Due in the next 7 days", g.Gate, g.Release, Day(g.DueOn) })],
            [T("Passed this week", m.Gates.PassedThisWeek), T("Waivers granted", m.Gates.WaiversGranted), T("Due in the next 7 days", m.Gates.DueNextWeekCount), T("Overdue", m.Gates.OverdueCount)]);
        var milestones = new ReportSection("milestones", "Milestones", [new("Group"), new("Milestone"), new("Release"), new("Due (UTC day)"), new("Days late", true)],
            [.. m.Milestones.Slipped.Select(x => new[] { "Slipped", x.Milestone, x.Release, Day(x.DueOn), (x.DaysLate ?? 0).ToString(Inv) }), .. m.Milestones.DueNextWeek.Select(x => new[] { "Due in the next 7 days", x.Milestone, x.Release, Day(x.DueOn), "" })],
            [T("Hit this week", m.Milestones.HitThisWeek), T("Slipped", m.Milestones.SlippedCount), T("Due in the next 7 days", m.Milestones.DueNextWeekCount)]);
        var dv = m.Delivery;
        var delivery = new ReportSection("delivery", "Delivery health", [new("Measure"), new("This week"), new("Four-week trend")],
            [["Change failure rate (%)", Fig(dv.ChangeFailureThisWeek), Fig(dv.ChangeFailureTrend)], ["Rollbacks", Fig(dv.RollbacksThisWeek), Fig(dv.RollbacksWeeklyAverage)], ["Deployments", Fig(dv.DeploymentsThisWeek), Fig(dv.DeploymentsWeeklyAverage)]],
            [T("Releases finished this week", dv.ReleasesFinishedThisWeek)], null, "Trend: the weekly average of the four weeks before this week (change failure rate: the rate over those weeks).");
        var decisions = new ReportSection("decisions", "Decisions needed", [new("Decision"), new("Detail"), new("Release"), new("Due (UTC)"), new("Action by")],
            [.. m.Decisions.Select(x => new[] { x.Title, x.Detail, x.Release, x.DueAtUtc, x.ActionBy ?? "" })], [T("Decisions", m.Decisions.Count + m.DecisionsNotShown)]);
        var q = d.Quality;
        var quality = new ReportSection("quality", "Data quality", [new("Item"), new("Detail")],
            [["Read at (UTC)", q.GeneratedAtUtc], .. q.Sources.Select(s => new[] { "Source", s }), .. q.Gaps.Select(g => new[] { "Not available: " + g.Figure, g.Why })], [T("Figures not available", q.Gaps.Count)]);
        return new ReportModel(Key, "Leadership", workspace, m.GeneratedAtUtc, by, [new ReportFilter("Scope", d.Scope == ExecDashboardService.ScopeAllReadable ? "Every workspace I can read: " + string.Join(", ", m.Workspaces) : string.Join(", ", m.Workspaces))],
            [summary, releases, gates, milestones, delivery, decisions, quality]);
    }
}
