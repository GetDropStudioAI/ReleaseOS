using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;
using static ReleaseMgmt.Infrastructure.Exports.Reports.ReportCells;

namespace ReleaseMgmt.Infrastructure.Exports.Reports;

/// <summary>What a report is: its key, title, the module it belongs to (null = core) and the tables a CSV can be made from.</summary>
public sealed record ReportInfo(string Key, string Title, string? Module, IReadOnlyList<(string Key, string Title)> Sections);

/// <summary>The filters of one request, by name (the query string), and who is asking.</summary>
public sealed record ReportRequest(string Key, IReadOnlyDictionary<string, string> Query, string UserId)
{
    public string? Get(string name) => Query.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
}

/// <summary>The outcome of building a report: the model, or an HTTP-shaped refusal (400 InvalidFilter, 404 not found).</summary>
public sealed record ReportBuild(ReportModel? Model, int Status = 200, string? Guard = null, string? Message = null)
{
    public bool IsOk => Model is not null;
    public static ReportBuild Bad(string message) => new(null, 400, "InvalidFilter", message);
    public static ReportBuild NotFound(string message) => new(null, 404, "NotFound", message);
}

/// <summary>
/// REOS-213: builds the report models for the screens that list things. Every list is read through the SAME service method the screen's endpoint calls (CalendarService, GateBoardService,
/// MilestoneService, ApprovalQueueService, DeploymentService, ChangeRequestService), with the same filters, in the caller's workspace, so the rows of a CSV are the rows on screen. Nothing here
/// writes. A module's report is not in <see cref="Catalog"/> while its module is off, and <see cref="BuildAsync"/> answers 404 for it. The analytics tabs are built by <see cref="AnalyticsReport"/>
/// (they need the request's window and workspace scope, which the API resolves).
/// </summary>
public sealed class ReportService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, CalendarService calendar, GateBoardService gateBoard, MilestoneService milestones, MilestoneSlipService slip,
    ApprovalQueueService approvals, DeploymentService deployments, ChangeRequestService changes, IModuleGate modules, DataQualityService dataQuality)
{
    public const string Portfolio = "portfolio", ReleaseSummary = "release-summary", Gates = "gates", Milestones = "milestones", Approvals = "approvals", Deployments = "deployments", CabChanges = "cab-changes", DataQuality = "data-quality";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] CalendarStatuses = ["Planning", "Gated", "Executing", "Complete", "Aborted"];

    /// <summary>Every non-analytics report. <c>Module</c> names the add-on module whose reports are absent while it is off.</summary>
    public static readonly IReadOnlyList<ReportInfo> Core =
    [
        new(Portfolio, "Portfolio and calendar", null, [("releases", "Releases"), ("gates", "Gates due"), ("milestones", "Milestones due"), ("freezes", "Freeze and chill windows")]),
        new(ReleaseSummary, "Release summary", null, [("gates", "Gates"), ("milestones", "Milestones"), ("risks", "Risks (blockers)"), ("dependencies", "Dependencies (external links)")]),
        new(Gates, "Gate board", null, [("gates", "Gates across releases")]),
        new(Milestones, "Milestones", null, [("milestones", "Milestones")]),
        new(Approvals, "Approvals", null, [("approvals", "Waiting for your decision")]),
        new(Deployments, "Deployments", null, [("deployments", "Deployments")]),
        new(DataQuality, "Data quality", null, [("findings", "Findings"), ("muted", "Muted findings"), ("not-evaluated", "Checks that could not run"), ("rules", "Rules and thresholds")]),
        new(CabChanges, "CAB change requests", ModuleKeys.Cab, [("changes", "Change requests")]),
    ];

    public static ReportInfo? FindCore(string? key) => Core.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The reports this workspace may export now: core ones always, a module's only while the module is on.</summary>
    public async Task<IReadOnlyList<ReportInfo>> CatalogAsync(string workspaceId, CancellationToken ct = default)
    {
        var cab = await modules.IsEnabledAsync(workspaceId, ModuleKeys.Cab, ct);
        return [.. Core.Where(r => r.Module is null || (r.Module == ModuleKeys.Cab && cab)), .. AnalyticsReport.Tabs.Where(t => t.Module is null || (t.Module == ModuleKeys.Cab && cab)).Select(AnalyticsReport.InfoOf)];
    }

    public async Task<ReportBuild> BuildAsync(ReportRequest r, string workspaceId, CancellationToken ct = default)
    {
        var info = FindCore(r.Key);
        if (info is null) return ReportBuild.NotFound($"{r.Key} is not a report");
        if (info.Module == ModuleKeys.Cab && !await modules.IsEnabledAsync(workspaceId, ModuleKeys.Cab, ct)) return new ReportBuild(null, 404);   // module off: exactly a route that does not exist
        var now = time.GetUtcNow().UtcDateTime;
        string workspace, by;
        await using (var db = await dbf.CreateDbContextAsync(ct))
        {
            workspace = await ReleaseFacts.WorkspaceNameAsync(db, ct);
            by = await db.Set<Users>().AsNoTracking().Where(u => u.Id == r.UserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? r.UserId;
        }
        return r.Key.ToLowerInvariant() switch
        {
            Portfolio => await PortfolioAsync(r, workspace, by, now, ct),
            ReleaseSummary => await ReleaseSummaryAsync(r, workspace, by, now, ct),
            Gates => await GateBoardAsync(r, workspace, by, now, ct),
            Milestones => await MilestonesAsync(r, workspace, by, now, ct),
            Approvals => await ApprovalsAsync(r, workspace, by, now, ct),
            Deployments => await DeploymentsAsync(r, workspace, by, now, ct),
            DataQuality => await DataQualityAsync(r, workspace, by, now, ct),
            CabChanges => await CabAsync(r, workspace, by, now, ct),
            _ => ReportBuild.NotFound($"{r.Key} is not a report"),
        };
    }

    private static ReportBuild Ok(ReportInfo info, string workspace, string by, DateTime now, List<ReportFilter> filters, params ReportSection[] sections) =>
        new(new ReportModel(info.Key, info.Title, workspace, now, by, filters, sections));

    private static ReportTotal T(string label, long v) => new(label, v.ToString(Inv));
    private static string Word(string? s) => Words(s);

    // ---- data quality (REOS-218) ----------------------------------------------------------------------------------------------------------

    private async Task<ReportBuild> DataQualityAsync(ReportRequest r, string ws, string by, DateTime now, CancellationToken ct)
    {
        string? role;
        await using (var db = await dbf.CreateDbContextAsync(ct)) role = await Memberships.RoleOf(db, r.UserId, ct);
        var admin = role is Roles.RTE or Roles.ReleaseManager;   // the same scope as the screen: connector findings are for the people who administer connectors
        var p = await dataQuality.GetAsync(admin, ct);
        var info = FindCore(DataQuality)!;
        var filters = new List<ReportFilter> { new("As of (UTC)", p.AsOf), new("Scope", admin ? "All rules" : "Rules that do not need connector access") };
        var findings = new ReportSection("findings", "Findings", Cols("Severity", "Rule", "Group", "Subject", "Detail", "Who can fix it", "Address"),
            [.. p.Findings.Select(f => new[] { f.SeverityWord, p.Rules.First(x => x.Key == f.RuleKey).Name, f.Group, f.Subject, f.Detail, f.WhoCanFix, f.Path })],
            [T("Needs action", p.NeedsAction), T("Worth a look", p.WorthALook), T("Muted", p.MutedCount)],
            CountChart("Findings by group", "Number of open findings in each group", p.Findings.Select(f => f.Group), "findings"));
        var muted = new ReportSection("muted", "Muted findings", Cols("Severity", "Rule", "Subject", "Reason", "Muted by", "Muted at (UTC)", "Ends at (UTC)"),
            [.. p.Muted.Select(f => new[] { f.SeverityWord, p.Rules.First(x => x.Key == f.RuleKey).Name, f.Subject, f.Mute!.Reason, f.Mute.MutedBy, f.Mute.MutedAt, f.Mute.ExpiresAt })],
            [T("Muted", p.MutedCount)], Note: p.MuteProblem is null ? "Muted findings are counted here and stay listed until the mute ends." : "The mutes file could not be read, so no mute is applied: " + p.MuteProblem);
        var not = new ReportSection("not-evaluated", "Checks that could not run", Cols("Rule", "Why it could not be checked"), [.. p.NotEvaluated.Select(n => new[] { n.RuleName, n.Reason })], [T("Not checked", p.NotEvaluated.Count)],
            Note: "A check that cannot run is not a pass: nothing is claimed about it.");
        var rules = new ReportSection("rules", "Rules and thresholds", Cols("Rule", "Group", "Severity", "Threshold", "What it means", "Who can fix it"),
            [.. p.Rules.Select(x => new[] { x.Name, x.Group, DataQualitySeverity.Word(x.Severity), x.Threshold, x.Explanation, x.WhoCanFix })], [T("Rules", p.Rules.Count)]);
        return Ok(info, ws, by, now, filters, findings, muted, not, rules);
    }

    // ---- portfolio and calendar ---------------------------------------------------------------------------------------------------------

    private async Task<ReportBuild> PortfolioAsync(ReportRequest r, string ws, string by, DateTime now, CancellationToken ct)
    {
        var err = CalendarService.Validate(r.Get("from"), r.Get("to"), out var from, out var to);
        if (err is not null) return ReportBuild.Bad(err);
        var segment = r.Get("segment");
        if (CalendarService.ValidateSegment(segment) is { } se) return ReportBuild.Bad(se);
        var type = r.Get("releaseTypeId");
        var status = r.Get("status"); var risk = r.Get("risk");
        if (status is not null && !CalendarStatuses.Contains(status)) return ReportBuild.Bad($"status must be one of {string.Join(", ", CalendarStatuses)}");
        var p = await calendar.GetAsync(from, to, type, segment, ct);
        var filters = new List<ReportFilter> { new("Period from (UTC day)", p.From), new("Period to (UTC day)", p.To) };
        if (type is not null) filters.Add(new("Release type", await TypeNameAsync(type, ct)));
        if (segment is not null) filters.Add(new("Client segment", segment));
        if (status is not null) filters.Add(new("Status", Word(status)));
        if (risk is not null) filters.Add(new("Risk tier", PdfFmt0.Risk(risk)));
        if (status is not null || risk is not null)
        {
            // the screen's own rule (calendarModel.applyFilters): the filters narrow releases, and the gates and milestones of those releases, together; freeze windows are the workspace's and are never filtered
            var riskOf = p.Trains.ToDictionary(t => t.Id, t => t.RiskTier);
            bool Ok(string id, string trainStatus) => (status is null || status == trainStatus) && (risk is null || (riskOf.TryGetValue(id, out var rk) && rk == risk));
            p = p with
            {
                Trains = [.. p.Trains.Where(t => Ok(t.Id, t.Status))], Gates = [.. p.Gates.Where(g => Ok(g.TrainId, g.TrainStatus))], Milestones = [.. p.Milestones.Where(m => Ok(m.TrainId, m.TrainStatus))],
            };
        }
        var releases = new ReportSection("releases", "Releases", Cols("Release", "Status", "Risk tier", "Target date (UTC day)", "Window starts (UTC)", "Window ends (UTC)", "Type", "Collisions"),
            [.. p.Trains.Select(t => new[] { t.Title, Word(t.Status), PdfFmt0.Risk(t.RiskTier), t.TargetDate, Iso(t.Window?.StartsAt), Iso(t.Window?.EndsAt), t.Type?.Name ?? "", t.Collisions.Count.ToString(Inv) })],
            [T("Releases", p.Trains.Count), T("With a collision", p.Trains.Count(t => t.Collisions.Count > 0))],
            CountChart("Releases by status", "Number of releases in the period for each status", p.Trains.Select(t => Word(t.Status)), "releases"));
        var gates = new ReportSection("gates", "Gates due", Cols("Gate", "Class", "Status", "Due (UTC day)", "Release", "Release status"),
            [.. p.Gates.Select(g => new[] { g.Name, g.Class, Word(g.Status), g.DueOn, g.TrainTitle, Word(g.TrainStatus) })], [T("Gates", p.Gates.Count)],
            CountChart("Gates due by status", "Number of gates due in the period for each status", p.Gates.Select(g => Word(g.Status)), "gates"));
        var ms = new ReportSection("milestones", "Milestones due", Cols("Milestone", "Due (UTC day)", "Done", "Release", "Release status"),
            [.. p.Milestones.Select(m => new[] { m.Name, m.DueOn, Bool(m.Done), m.TrainTitle, Word(m.TrainStatus) })], [T("Milestones", p.Milestones.Count), T("Done", p.Milestones.Count(m => m.Done))]);
        var fz = new ReportSection("freezes", "Freeze and chill windows", Cols("Window", "Kind", "Starts (UTC)", "Ends (UTC)", "Scope"),
            [.. p.FreezeWindows.Select(f => new[] { f.Name, f.Kind, f.StartsAt, f.EndsAt, f.Scope })], [T("Windows", p.FreezeWindows.Count)]);
        return Ok(Core[0], ws, by, now, filters, releases, gates, ms, fz);
    }

    private async Task<string> TypeNameAsync(string id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Set<ReleaseTypes>().AsNoTracking().Where(x => x.Id == id).Select(x => x.Name).SingleOrDefaultAsync(ct) ?? id;
    }

    // ---- one release's summary ------------------------------------------------------------------------------------------------------------

    private async Task<ReportBuild> ReleaseSummaryAsync(ReportRequest r, string ws, string by, DateTime now, CancellationToken ct)
    {
        var id = r.Get("trainId");
        if (id is null) return ReportBuild.Bad("trainId names the release to summarise");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var t = await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (t is null) return ReportBuild.NotFound("release not found");
        var board = await gateBoard.ListAsync(new GateBoardFilter(TrainId: id), ct);
        var ms = await milestones.ListAsync(id, ct) ?? [];
        var users = (await db.Set<Users>().AsNoTracking().Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct)).ToDictionary(u => u.Id, u => u.DisplayName);
        var gateRows = await db.Set<StageGates>().AsNoTracking().Where(g => g.ReleaseTrainId == id).ToListAsync(ct);
        var cert = gateRows.ToDictionary(g => g.Id);
        var products = await db.Set<BundledProducts>().AsNoTracking().Where(p => p.ReleaseTrainId == id).ToDictionaryAsync(p => p.Id, p => p.ProductName, ct);
        var gateNames = gateRows.ToDictionary(g => g.Id, g => g.GateName);
        var blockers = (await db.Set<Blockers>().AsNoTracking().Where(b => b.ReleaseTrainId == id).ToListAsync(ct)).OrderBy(b => b.ResolvedAt != null).ThenBy(b => SevRank(b.Severity)).ThenBy(b => b.RaisedAt).ThenBy(b => b.Id, StringComparer.Ordinal).ToList();
        var links = (await db.Set<ExternalLinks>().AsNoTracking().Where(l => l.ReleaseTrainId == id).ToListAsync(ct)).OrderBy(l => l.SourceSystem, StringComparer.Ordinal).ThenBy(l => l.ExternalKey, StringComparer.Ordinal).ToList();

        var filters = new List<ReportFilter> { new("Release", t.ReleaseKey is null ? t.Title : $"{t.ReleaseKey} {t.Title}"), new("Status", Word(t.CurrentStatus)), new("Risk tier", PdfFmt0.Risk(t.RiskTier)), new("Target date (UTC day)", Day(t.TargetReleaseDate)) };
        var gs = new ReportSection("gates", "Gates", Cols("Order", "Gate", "Class", "Status", "Due (UTC day)", "Owner", "Certified by", "Certified at (UTC)", "Overdue days"),
            [.. board.Select(g => { var row = cert[g.GateId]; return new[] { g.Order.ToString(Inv), g.GateName, g.GateClass, Word(g.Status), g.DueOn, g.Owner ?? "", row.CertifiedByUserId is { } u ? users.GetValueOrDefault(u) ?? "" : "", Utc(row.CertifiedAt), g.OverdueDays.ToString(Inv) }; })],
            [T("Gates", board.Count), T("Certified or waived", board.Count(g => g.Status is "Certified" or "Waived")), T("Overdue", board.Count(g => g.OverdueDays > 0))],
            CountChart("Gates by status", "Number of the release's gates in each status", board.Select(g => Word(g.Status)), "gates"));
        var mi = new ReportSection("milestones", "Milestones", Cols("Milestone", "Due (UTC day)", "T-minus (business days)", "Owner", "Done", "Done at (UTC)", "Note"),
            [.. ms.OrderBy(m => m.DueOn, StringComparer.Ordinal).ThenBy(m => m.Name, StringComparer.Ordinal).Select(m => new[] { m.Name, m.DueOn, m.TMinus.ToString(Inv), m.OwnerName ?? "", Bool(m.Done), Iso(m.DoneAt), m.Note ?? "" })],
            [T("Milestones", ms.Count), T("Done", ms.Count(m => m.Done))]);
        var rk = new ReportSection("risks", "Risks (blockers)", Cols("Blocker", "Severity", "Product", "Gate", "Owner", "Raised (UTC)", "Resolved (UTC)", "State"),
            [.. blockers.Select(b => new[] { b.Title, b.Severity, b.BundledProductId is { } p ? products.GetValueOrDefault(p) ?? "" : "", b.StageGateId is { } g ? gateNames.GetValueOrDefault(g) ?? "" : "", b.OwnerUserId is { } u ? users.GetValueOrDefault(u) ?? "" : "", Utc(b.RaisedAt), Utc(b.ResolvedAt), b.ResolvedAt is null ? "Open" : "Resolved" })],
            [T("Blockers", blockers.Count), T("Open", blockers.Count(b => b.ResolvedAt is null))],
            CountChart("Open blockers by severity", "Number of open blockers for each severity", blockers.Where(b => b.ResolvedAt is null).Select(b => b.Severity), "blockers"),
            "Risks are the release's blockers: what stops it, by severity and age. The product has no separate risk register.");
        var dp = new ReportSection("dependencies", "Dependencies (external links)", Cols("System", "Key", "Applies to", "Sync state", "Expected status", "Reported status", "Last synced (UTC)"),
            [.. links.Select(l => new[] { l.SourceSystem, l.ExternalKey, l.EntityType, Word(l.SyncState), l.ExpectedStatus ?? "", l.LastSyncedStatus ?? "", Utc(l.LastSyncedAt) })],
            [T("Links", links.Count), T("Out of sync", links.Count(l => l.SyncState is "Mismatch" or "NotFound" or "AuthFailed"))],
            Note: "Dependencies are the release's links to Jira and ServiceNow items. The product has no cross-release dependency list.");
        return Ok(Core[1], ws, by, now, filters, gs, mi, rk, dp);
    }

    private static int SevRank(string s) => s switch { "Critical" => 0, "High" => 1, "Medium" => 2, _ => 3 };

    // ---- gate board -----------------------------------------------------------------------------------------------------------------------

    private async Task<ReportBuild> GateBoardAsync(ReportRequest r, string ws, string by, DateTime now, CancellationToken ct)
    {
        var f = new GateBoardFilter(r.Get("status"), r.Get("class"), string.Equals(r.Get("overdue"), "true", StringComparison.OrdinalIgnoreCase), r.Get("trainId"));
        if (GateBoardService.Validate(f) is { } bad) return ReportBuild.Bad(bad);
        var rows = await gateBoard.ListAsync(f, ct);
        var filters = new List<ReportFilter>();
        if (f.Status is not null) filters.Add(new("Status", Word(f.Status)));
        if (f.Class is not null) filters.Add(new("Class", f.Class));
        if (f.Overdue) filters.Add(new("Overdue", "only overdue gates"));
        if (f.TrainId is not null) filters.Add(new("Release", rows.FirstOrDefault()?.TrainTitle ?? f.TrainId));
        var s = new ReportSection("gates", "Gates across releases", GateBoardColumns, [.. rows.Select(GateBoardCells)],
            [T("Gates", rows.Count), T("Overdue", rows.Count(g => g.OverdueDays > 0)), T("Overdue days (sum)", rows.Sum(g => g.OverdueDays))],
            CountChart("Gates by status", "Number of gates in each status across releases", rows.Select(g => Word(g.Status)), "gates"));
        return Ok(Core[2], ws, by, now, filters, s);
    }

    public static readonly ReportColumn[] GateBoardColumns = [C("Release"), C("Release key"), C("Gate"), C("Class"), C("Status"), C("Owner"), C("Due (UTC day)"), C("Overdue days", true)];

    public static string[] GateBoardCells(GateBoardRow g) => [g.TrainTitle, g.ReleaseKey ?? "", g.GateName, g.GateClass, Word(g.Status), g.Owner ?? "", g.DueOn, g.OverdueDays.ToString(Inv)];

    // ---- milestones -----------------------------------------------------------------------------------------------------------------------

    private async Task<ReportBuild> MilestonesAsync(ReportRequest r, string ws, string by, DateTime now, CancellationToken ct)
    {
        // REOS-216: the same rows as the Milestones screen (MilestoneSlipService), with the same filters; the milestone's own T-minus and note come from MilestoneService.
        var f = new SlipFilter(r.Get("trainId"), r.Get("owner"), r.Get("team"), r.Get("status"), r.Get("sort"));
        if (MilestoneSlipService.Validate(f) is { } bad) return ReportBuild.Bad(bad);
        var filters = new List<ReportFilter>();
        if (f.TrainId is not null)
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var title = await db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.Id == f.TrainId).Select(t => t.Title).SingleOrDefaultAsync(ct);
            if (title is null) return ReportBuild.NotFound("release not found");
            filters.Add(new("Release", title));
        }
        var rows = await slip.ListAsync(f, ct);
        if (f.OwnerUserId is not null) filters.Add(new("Owner", rows.FirstOrDefault(x => x.OwnerUserId == f.OwnerUserId)?.Owner ?? f.OwnerUserId));
        if (f.TeamId is not null) filters.Add(new("Team", f.TeamId));
        if (f.Status is not null) filters.Add(new("Status", f.Status));
        filters.Add(new("Order", f.Sort == "slip" ? "most slipped first" : "by due date"));
        var views = new Dictionary<string, MilestoneView>();
        foreach (var t in rows.Select(x => x.TrainId).Distinct(StringComparer.Ordinal))
            foreach (var m in await milestones.ListAsync(t, ct) ?? []) views[m.Id] = m;
        string[] Cells(SlipRow x)
        {
            var v = views.GetValueOrDefault(x.Id);
            var late = string.Join("; ", x.Late.Select(l => $"{l.Name} ({l.TrainTitle}) finishes {l.FinishesOn}, {l.Days} days after"));
            return [x.TrainTitle, x.Name, x.DueOn, (v?.TMinus ?? 0).ToString(Inv), x.Owner ?? "", Bool(x.Done), Iso(x.DoneAt), v?.Note ?? "",
                x.OriginalDueOn, x.SlipDays.ToString(Inv), x.Status, late];
        }
        var s = new ReportSection("milestones", "Milestones",
            [.. Cols("Release", "Milestone", "Due (UTC day)", "T-minus (business days)", "Owner", "Done", "Done at (UTC)", "Note", "Original due (UTC day)", "Slip (days)", "Status", "Late dependencies")],
            [.. rows.Select(Cells)],
            [T("Milestones", rows.Count), T("Done", rows.Count(x => x.Done)), T("Slipped", rows.Count(x => x.SlipDays > 0)), T("Late", rows.Count(x => x.Status == MilestoneStatuses.Late)),
             T("At risk", rows.Count(x => x.Status == MilestoneStatuses.AtRisk)), T("Slip days (sum of the slipped)", rows.Where(x => x.SlipDays > 0).Sum(x => x.SlipDays))],
            CountChart("Milestones by status", "Number of milestones in each status", rows.Select(x => x.Status), "milestones"));
        return Ok(Core[3], ws, by, now, filters, s);
    }

    // ---- approvals ------------------------------------------------------------------------------------------------------------------------

    private static readonly string[] ExceptionKinds = [ApprovalQueueService.ApproveWaiver, ApprovalQueueService.GrantOverride];

    private static string KindWord(string k) => k switch
    {
        ApprovalQueueService.CertifyGate => "Certify gate", ApprovalQueueService.ApproveWaiver => "Approve waiver", ApprovalQueueService.GrantOverride => "Grant freeze override",
        ApprovalQueueService.RecordGoNoGo => "Record Go/No-Go", ApprovalQueueService.CloseCondition => "Close condition", ApprovalQueueService.DecideApproval => "Decide approval", _ => Word(k),
    };

    private async Task<ReportBuild> ApprovalsAsync(ReportRequest r, string ws, string by, DateTime now, CancellationToken ct)
    {
        var tab = r.Get("tab") ?? "pending";
        if (tab is not ("pending" or "exceptions")) return ReportBuild.Bad("tab is pending or exceptions");
        var q = await approvals.GetAsync(r.UserId, ct);   // the queue of THIS person in THIS workspace: a Viewer's is empty, a Governance Officer's lists certifications
        var items = tab == "exceptions" ? [.. q.Items.Where(i => ExceptionKinds.Contains(i.Kind))] : q.Items.ToList();
        var filters = new List<ReportFilter> { new("Tab", tab == "exceptions" ? "Exceptions" : "Pending"), new("For", by) };
        var s = new ReportSection("approvals", "Waiting for your decision", Cols("Decision", "Item", "Detail", "Release", "Due (UTC day)", "Due (UTC)", "Overdue"),
            [.. items.Select(i => new[] { KindWord(i.Kind), i.Title, i.Detail ?? "", i.TrainTitle, Day(i.DueOn), Utc(i.DueAt), Bool(i.Overdue) })],
            [T("Pending", items.Count), T("Overdue", items.Count(i => i.Overdue))],
            CountChart("Waiting decisions by kind", "Number of decisions waiting for you, by kind", items.Select(i => KindWord(i.Kind)), "decisions"));
        return Ok(Core[4], ws, by, now, filters, s);
    }

    // ---- deployments ----------------------------------------------------------------------------------------------------------------------

    /// <summary>DEP- and the last six letters or digits of the id, as the Deployments screen shows it (<c>depKey</c> in deployLogic.ts).</summary>
    public static string DepKey(string id) { var t = new string(id.Where(char.IsAsciiLetterOrDigit).ToArray()); return "DEP-" + (t.Length > 6 ? t[^6..] : t).ToUpperInvariant(); }

    private async Task<ReportBuild> DeploymentsAsync(ReportRequest r, string ws, string by, DateTime now, CancellationToken ct)
    {
        var state = r.Get("state");
        if (state is not null && !DeploymentStates.All.Contains(state)) return ReportBuild.Bad($"state must be one of {string.Join(", ", DeploymentStates.All)}");
        var all = await deployments.ListAsync(new DeploymentFilter(r.Get("environmentId"), r.Get("serviceId"), r.Get("trainId"), state, 500), ct);   // the screen loads the newest 500, then filters
        var text = r.Get("q")?.Trim().ToLowerInvariant();
        var rows = text is null ? all : [.. all.Where(d => new[] { DepKey(d.Id), d.ExternalId, d.ServiceName, d.ServiceKey, d.ReleaseVersion, d.ReleaseKey ?? "", d.TrainTitle ?? "", d.EnvironmentName }.Any(t => t.ToLowerInvariant().Contains(text)))];
        var filters = new List<ReportFilter>();
        if (r.Get("environmentId") is not null) filters.Add(new("Environment", rows.FirstOrDefault()?.EnvironmentName ?? all.FirstOrDefault()?.EnvironmentName ?? r.Get("environmentId")!));
        if (r.Get("serviceId") is not null) filters.Add(new("Service", rows.FirstOrDefault()?.ServiceName ?? all.FirstOrDefault()?.ServiceName ?? r.Get("serviceId")!));
        if (state is not null) filters.Add(new("State", Word(state)));
        if (text is not null) filters.Add(new("Search", r.Get("q")!.Trim()));
        var s = new ReportSection("deployments", "Deployments", Cols("Deployment", "Service", "Service key", "Environment", "Environment kind", "Version", "Strategy", "State", "Release key", "Release", "Updated (UTC)"),
            [.. rows.Select(d => new[] { DepKey(d.Id), d.ServiceName, d.ServiceKey, d.EnvironmentName, d.EnvironmentKind, d.ReleaseVersion, d.Strategy, Word(d.State), d.ReleaseKey ?? "", d.TrainTitle ?? "", d.LastEventAt ?? d.UpdatedAt })],
            [T("Deployments", rows.Count), T("Shown of loaded", all.Count)],
            CountChart("Deployments by state", "Number of deployments in each state", rows.Select(d => Word(d.State)), "deployments"),
            all.Count >= 500 ? "The newest 500 deployments, as the screen lists them." : null);
        return Ok(Core[5], ws, by, now, filters, s);
    }

    // ---- CAB change requests ----------------------------------------------------------------------------------------------------------------

    private async Task<ReportBuild> CabAsync(ReportRequest r, string ws, string by, DateTime now, CancellationToken ct)
    {
        var rows = await changes.ListAsync(r.Get("status"), r.Get("type"), r.Get("releaseId"), ct);
        var filters = new List<ReportFilter>();
        if (r.Get("status") is { } st) filters.Add(new("Status", st));
        if (r.Get("type") is { } ty) filters.Add(new("Type", ty));
        var s = new ReportSection("changes", "Change requests", Cols("Key", "Change", "Type", "Status", "Risk", "Planned start (UTC)", "Planned end (UTC)", "Requested by", "Release"),
            [.. rows.Select(c => new[] { c.Key, c.Title, c.ChangeType, c.Status, Word(c.RiskLevel), Iso(c.PlannedStartAt), Iso(c.PlannedEndAt), c.RequestedBy.Name, c.Release?.Title ?? "" })],
            [T("Changes", rows.Count), T("High or very high risk", rows.Count(c => c.RiskLevel is "High" or "VeryHigh"))],
            CountChart("Change requests by status", "Number of change requests in each status", rows.Select(c => c.Status), "changes"));
        return Ok(Core[6], ws, by, now, filters, s);
    }

    /// <summary>Same wording the PDFs use for a risk tier ("VeryHigh" is "Very high").</summary>
    private static class PdfFmt0 { public static string Risk(string tier) => Documents.PdfFmt.Risk(tier); }
}
