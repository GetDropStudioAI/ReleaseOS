using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Analytics;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.Exports.Documents;
using ReleaseMgmt.Infrastructure.Exports.Html;
using ReleaseMgmt.Infrastructure.Exports.Reports;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;
using QuestPDF.Fluent;

namespace ReleaseMgmt.Api.Endpoints;

/// <summary>
/// REOS-213: any report a person can see, they can take away by hand. <c>GET /reports</c> lists the reports this workspace may export (a module's only while the module is on);
/// <c>GET /reports/{key}.csv|pdf|html</c> builds the report with the filters in the query string, renders it, records the export (who, what, filters, row count, SHA-256 of the file: an
/// ExportJobs row and an audit row in one transaction) and answers the file. CSV takes <c>?section=</c> to pick a table of a multi-table report (default: the first). A report whose module is
/// off, an unknown key and an unknown format all answer 404. The PDF is rendered in the request (a table or a few): a QuestPDF licence that is not set is the same readable 422 as the train
/// exports. Roles: any signed-in role reads; what a report lists is what the screen's own endpoint lists for that person, in their workspace. <c>GET /gates</c> is the Gate board's list.
/// </summary>
public static class ReportEndpoints
{
    public const string RowsHeader = "X-Export-Rows";
    private static readonly string[] Formats = ["csv", "pdf", "html"];

    public static void MapReports(this RouteGroupBuilder api)
    {
        api.MapGet("/gates", async (string? status, string? @class, bool? overdue, string? trainId, GateBoardService s, CancellationToken ct) =>
        {
            var f = new GateBoardFilter(status, @class, overdue == true, trainId);
            return GateBoardService.Validate(f) is { } bad ? AnalyticsEndpoints.Bad(bad) : Results.Ok(await s.ListAsync(f, ct));
        }).RequireAuthorization(Policies.Read);

        api.MapGet("/reports", async (HttpContext http, ReportService s, CancellationToken ct) =>
        {
            var ws = http.User.FindFirstValue(WorkspaceResolution.Claim);
            var list = ws is null || ws == WorkspaceResolution.Nowhere ? [] : await s.CatalogAsync(ws, ct);
            if (list.Count > 0) list = [.. list, LeadershipReport.Info];   // REOS-219: the Leadership page's own report, for any role that can read the workspace
            return Results.Ok(list.Select(r => new { key = r.Key, title = r.Title, module = r.Module, formats = Formats, sections = r.Sections.Select(x => new { key = x.Key, title = x.Title }) }));
        }).RequireAuthorization(Policies.Read);

        api.MapGet("/reports/{file}", Export).RequireAuthorization(Policies.Read);
    }

    private static IResult Refuse(ReportBuild b) =>
        b.Status == 404 && b.Guard is null ? Results.NotFound()
        : Results.Json(new { guard = b.Guard, message = b.Message }, statusCode: b.Status);

    private static async Task<IResult> Export(string file, HttpContext http, ReportService reports, AnalyticsService analytics, AnalyticsScope scope, ReportExportService recorder, ExportOptions options,
        DisplayClock clock, ReleaseMgmt.Infrastructure.Dashboard.ExecDashboardService dash, TimeProvider time, IDbContextFactory<ReleaseDbContext> dbf, CancellationToken ct)
    {
        var dot = file.LastIndexOf('.');
        if (dot <= 0) return Results.NotFound();
        var key = file[..dot];
        var format = file[(dot + 1)..].ToLowerInvariant();
        if (!Formats.Contains(format)) return Results.NotFound();
        var ws = http.User.FindFirstValue(WorkspaceResolution.Claim);
        if (ws is null || ws == WorkspaceResolution.Nowhere) return Results.NotFound();
        var uid = http.User.FindFirstValue("uid") ?? throw new InvalidOperationException("Signed-in user has no uid claim");
        var query = http.Request.Query.Where(q => q.Key is not "section").ToDictionary(q => q.Key, q => q.Value.ToString().Trim(), StringComparer.OrdinalIgnoreCase);
        var section = http.Request.Query["section"].ToString() is { Length: > 0 } sec ? sec : null;

        var built = string.Equals(key, LeadershipReport.Key, StringComparison.OrdinalIgnoreCase) ? await BuildLeadershipAsync(http, uid, dash, clock, dbf, ct) : await BuildModelAsync(key, http, ws, uid, query, reports, analytics, scope, time, dbf, ct);
        if (!built.IsOk) return Refuse(built);
        var model = built.Model!;

        byte[] bytes;
        string type;
        string? usedSection = null;
        long rows = model.RowCount;
        switch (format)
        {
            case "csv":
                var s = model.CsvSection(section);
                if (s is null) return AnalyticsEndpoints.Bad($"section is one of {string.Join(", ", model.Sections.Select(x => x.Key))}");
                bytes = ReportCsv.Write(s); type = "text/csv; charset=utf-8"; usedSection = s.Key; rows = s.Rows.Count;
                break;
            case "html":
                bytes = System.Text.Encoding.UTF8.GetBytes(HtmlReportRenderer.Render(model, clock)); type = "text/html; charset=utf-8";
                break;
            default:
                try { options.ApplyLicense(); bytes = new ReportPdfDocument(model, clock, options).GeneratePdf(); type = "application/pdf"; }
                catch (ExportConfigException ex) { return Results.Json(new { guard = options.LicenseProblem is not null ? ExportGuards.Licence : ExportGuards.Config, message = ex.Message }, statusCode: StatusCodes.Status422UnprocessableEntity); }
                break;
        }

        var stamp = time.GetUtcNow().UtcDateTime;
        var name = $"{model.Key}{(usedSection is not null && model.Sections.Count > 1 ? "-" + usedSection : "")}-{stamp:yyyyMMdd-HHmmss}.{format}";
        var rec = await recorder.RecordAsync(model, format, type, name, bytes, usedSection, rows, query.GetValueOrDefault("trainId"), new Actor(uid), ct);
        if (!rec.IsOk) return Results.Json(new { guard = "ExportNotRecorded", message = "The export could not be recorded in the audit log, so no file was handed out: " + (rec.Failures.Count > 0 ? rec.Failures[0].Message : "try again") }, statusCode: StatusCodes.Status500InternalServerError);

        var res = http.Response;
        res.Headers.XContentTypeOptions = "nosniff";
        res.Headers.CacheControl = "private, no-store";
        res.Headers["X-Content-SHA256"] = rec.Value!.Sha256;
        res.Headers[RowsHeader] = rows.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (format == "html") res.Headers.ContentSecurityPolicy = HtmlReportRenderer.ContentSecurityPolicy;
        return Results.File(bytes, type, name);
    }

    /// <summary>
    /// The report's model for this request: an analytics tab (window and workspaces resolved from <paramref name="http"/>'s query and its user's memberships) or a core report. REOS-217: a scheduled report calls this with a context made for the schedule's
    /// OWNER, so a scheduled copy is built by exactly the code, and with exactly the read scope, of that person's own export.
    /// </summary>
    internal static async Task<ReportBuild> BuildModelAsync(string key, HttpContext http, string ws, string uid, IReadOnlyDictionary<string, string> query, ReportService reports, AnalyticsService analytics, AnalyticsScope scope, TimeProvider time,
        IDbContextFactory<ReleaseDbContext> dbf, CancellationToken ct) =>
        AnalyticsReport.Find(key) is { } tab ? await BuildAnalyticsAsync(tab, http, ws, uid, analytics, scope, reports, time, dbf, ct) : await reports.BuildAsync(new ReportRequest(key, query, uid), ws, ct);

    private static async Task<ReportBuild> BuildAnalyticsAsync(AnalyticsTab tab, HttpContext http, string ws, string uid, AnalyticsService analytics, AnalyticsScope scope, ReportService reports, TimeProvider time,
        IDbContextFactory<ReleaseDbContext> dbf, CancellationToken ct)
    {
        if (tab.Module == ModuleKeys.Cab && !await AnalyticsEndpoints.CabOnAsync(http, ct)) return new ReportBuild(null, 404);
        var r = await AnalyticsEndpoints.WindowAsync(http.Request, time, scope, ct);
        if (r.Bad is not null) return new ReportBuild(null, 400, "InvalidFilter", "The period, workspaces or grouping of the request are not valid");
        var w = r.Window!;
        var results = new List<(MetricInfo Info, IReadOnlyList<object> Rows)>();
        foreach (var id in tab.Metrics)
        {
            var info = AnalyticsService.Find(id)!;
            results.Add((info, await analytics.RunAsync(info.Id, info.Grouped ? w : w with { GroupBy = [] }, ct)));   // M1..M15 are not grouped; asking them to group is the screen's 400, here it is simply not applied
        }
        string by, workspace, typeName = "";
        await using (var db = await dbf.CreateDbContextAsync(ct))
        {
            by = await db.Set<Users>().AsNoTracking().Where(u => u.Id == uid).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? uid;
            workspace = http.Request.Query.ContainsKey(AnalyticsScope.Query) ? string.Join(", ", r.Workspaces.Select(x => x.Name)) : await ReleaseFacts.WorkspaceNameAsync(db, ct);
            if (w.ReleaseTypeId is not null) typeName = await db.Set<ReleaseTypes>().AsNoTracking().Where(x => x.Id == w.ReleaseTypeId).Select(x => x.Name).SingleOrDefaultAsync(ct) ?? w.ReleaseTypeId;
        }
        var filters = new List<ReportFilter> { new("Period from (UTC day)", w.FromText), new("Period to (UTC day)", w.ToText), new("Data as of (UTC)", w.NowText) };
        if (typeName.Length > 0) filters.Add(new("Release type", typeName));
        if (w.GroupBy.Count > 0) filters.Add(new("Group by", string.Join(", ", w.GroupBy)));
        return new ReportBuild(AnalyticsReport.Build(tab, results, filters, workspace, by, time.GetUtcNow().UtcDateTime));
    }

    private static async Task<ReportBuild> BuildLeadershipAsync(HttpContext http, string uid, ReleaseMgmt.Infrastructure.Dashboard.ExecDashboardService dash, DisplayClock clock, IDbContextFactory<ReleaseDbContext> dbf, CancellationToken ct)
    {
        var scope = http.Request.Query["scope"].ToString() is { Length: > 0 } sc ? sc : null;
        if (!ReleaseMgmt.Infrastructure.Dashboard.ExecDashboardService.ValidScope(scope)) return ReportBuild.Bad("scope is Workspace or AllReadable");
        var d = await dash.GetAsync(uid, scope, clock.Zone.Id, ct);
        if (!d.IsOk) return new ReportBuild(null, 422, d.Failures.Count > 0 ? d.Failures[0].Guard : "NoAccess", d.Failures.Count > 0 ? d.Failures[0].Message : "The Leadership page cannot be read");
        string by, workspace;
        await using (var db = await dbf.CreateDbContextAsync(ct))
        {
            by = await db.Set<Users>().AsNoTracking().Where(u => u.Id == uid).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? uid;
            workspace = await ReleaseFacts.WorkspaceNameAsync(db, ct);
        }
        return new ReportBuild(LeadershipReport.Build(d.Value!, workspace, by));
    }
}
