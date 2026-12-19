using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using UglyToad.PdfPig;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-213: the shared Export menu's endpoints. For each report the CSV rows equal what the screen's own endpoint lists (cross-checks in the style of M16 to M24), the HTML is one standalone file
/// (no script, no external request) and the PDF carries the same totals, every export is recorded (ExportJobs row + audit row, SHA-256 of the file) in one transaction, a Viewer exports only what they
/// can read, a module that is off answers 404, and a missing QuestPDF licence is the existing readable 422. Fixed clock: 2026-10-26, so gate g1 (due 2026-10-23) is 3 days overdue.
/// </summary>
[Collection("PdfEnvironment")]
public class ReportExportTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-26T12:00:00Z");
    private sealed record Ctx(ApiFactory F, HttpClient Rte, HttpClient Rm, HttpClient Gov, HttpClient Viewer, string RteId, string GovId);

    private static async Task<Ctx> Setup(string? licence = "Community")
    {
        var settings = new Dictionary<string, string>();
        if (licence is not null) settings["Pdf:QuestPdfLicense"] = licence;
        Environment.SetEnvironmentVariable("Pdf__QuestPdfLicense", null);   // the PDF tests set it process-wide; these hosts choose their own
        var f = new ApiFactory(settings: settings) { Clock = new FakeTimeProvider(Now) };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        var (rteId, govId) = (UserId(f, "rte@x.com"), UserId(f, "gov@x.com"));
        SeedTrain(f, rteId, govId);
        Sql(f, $@"INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerUserId,Note,LastChangedByUserId) VALUES
            ('m1','t1','Code complete','2026-10-20','{rteId}','done early','{rteId}'),
            ('m2','t1','=HYPERLINK(""http://evil.example"",""x"")','2026-10-27',NULL,NULL,'{rteId}');
            INSERT INTO Blockers(Id,ReleaseTrainId,Title,Severity,OwnerUserId,RaisedAt) VALUES('b1','t1','Vendor patch missing','High','{rteId}','2026-10-20T10:00:00Z');
            INSERT INTO ExternalLinks(Id,ReleaseTrainId,EntityType,EntityId,SourceSystem,ExternalKey,SyncState) VALUES('l1','t1','Train','t1','Jira','REL-42','Mismatch');");
        return new Ctx(f, rte, rm, gov, viewer, rteId, govId);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) { var t = await r.Content.ReadAsStringAsync(); Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {t}"); return JsonDocument.Parse(t).RootElement; }

    /// <summary>The CSV as rows of cells (RFC 4180: quotes, doubled quotes, CRLF), BOM removed.</summary>
    internal static List<string[]> Parse(byte[] csv)
    {
        var text = Encoding.UTF8.GetString(csv).TrimStart('﻿');
        var rows = new List<string[]>(); var row = new List<string>(); var cell = new StringBuilder(); var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted) { if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; } else if (ch == '"') quoted = false; else cell.Append(ch); }
            else if (ch == '"') quoted = true;
            else if (ch == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (ch == '\r') { }
            else if (ch == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add([.. row]); row.Clear(); }
            else cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add([.. row]); }
        return rows;
    }

    private static async Task<List<string[]>> Csv(HttpClient c, string url) { var r = await c.GetAsync(url); Assert.Equal(HttpStatusCode.OK, r.StatusCode); return Parse(await r.Content.ReadAsByteArrayAsync()); }
    private static string PdfText(byte[] pdf) { using var d = PdfDocument.Open(pdf); return string.Join("\n", d.GetPages().Select(p => p.Text)); }

    [Fact]
    public async Task Catalog_lists_core_reports_and_a_module_only_while_it_is_on()
    {
        var c = await Setup(); using var _ = c.F;
        var keys = (await Json(await c.Viewer.GetAsync("/api/v1/reports"))).EnumerateArray().Select(e => e.GetProperty("key").GetString()!).ToList();
        Assert.Contains("portfolio", keys); Assert.Contains("gates", keys); Assert.Contains("analytics-ops", keys); Assert.Contains("approvals", keys);
        Assert.DoesNotContain("cab-changes", keys); Assert.DoesNotContain("analytics-cab", keys);
        (await c.Rte.PostAsJsonAsync("/api/v1/modules/cab:enable", new { })).EnsureSuccessStatusCode();
        keys = (await Json(await c.Viewer.GetAsync("/api/v1/reports"))).EnumerateArray().Select(e => e.GetProperty("key").GetString()!).ToList();
        Assert.Contains("cab-changes", keys); Assert.Contains("analytics-cab", keys);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.F.CreateClient().GetAsync("/api/v1/reports")).StatusCode);
    }

    [Fact]
    public async Task Gate_board_csv_equals_the_screen_list_and_html_and_pdf_carry_the_same_totals()
    {
        var c = await Setup(); using var _ = c.F;
        var screen = (await Json(await c.Viewer.GetAsync("/api/v1/gates"))).EnumerateArray().ToList();
        Assert.Equal(2, screen.Count);
        var csv = await Csv(c.Viewer, "/api/v1/reports/gates.csv");
        Assert.Equal("Release,Release key,Gate,Class,Status,Owner,Due (UTC day),Overdue days", string.Join(',', csv[0]));
        Assert.Equal(screen.Select(g => g.GetProperty("gateName").GetString()!).ToList(), csv.Skip(1).Select(r => r[2]).ToList());
        Assert.Equal(screen.Select(g => g.GetProperty("overdueDays").GetInt64().ToString()).ToList(), csv.Skip(1).Select(r => r[7]).ToList());
        Assert.Equal("3", csv[1][7]);   // Code Freeze: due 2026-10-23, today 2026-10-26, not certified

        var html = await c.Viewer.GetStringAsync("/api/v1/reports/gates.html");
        Assert.Contains("Code Freeze", html); Assert.Contains("Compliance Sign-off", html);
        Assert.Contains(">Gates</span> <strong class=\"mono\">2</strong>", html); Assert.Contains(">Overdue</span> <strong class=\"mono\">1</strong>", html);

        var pdf = await c.Viewer.GetByteArrayAsync("/api/v1/reports/gates.pdf");
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        var text = PdfText(pdf);
        Assert.Contains("Code Freeze", text); Assert.Contains("Gates 2", text.Replace("\n", " ")); Assert.Contains("Overdue 1", text.Replace("\n", " "));
    }

    [Fact]
    public async Task Gate_board_filters_apply_to_the_csv_exactly_as_to_the_list()
    {
        var c = await Setup(); using var _ = c.F;
        foreach (var q in new[] { "status=InProgress", "class=Standard", "overdue=true", "status=Certified" })
        {
            var screen = (await Json(await c.Viewer.GetAsync("/api/v1/gates?" + q))).EnumerateArray().Select(g => g.GetProperty("gateId").GetString()!).ToList();
            var csv = await Csv(c.Viewer, "/api/v1/reports/gates.csv?" + q);
            Assert.Equal(screen.Count, csv.Count - 1);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Viewer.GetAsync("/api/v1/reports/gates.csv?status=Nope")).StatusCode);
    }

    [Fact]
    public async Task Csv_has_a_BOM_a_header_UTC_labels_and_neutralises_formulas()
    {
        var c = await Setup(); using var _ = c.F;
        var bytes = await c.Rte.GetByteArrayAsync("/api/v1/reports/milestones.csv?trainId=t1");
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var rows = Parse(bytes);
        Assert.Contains("Due (UTC day)", rows[0]); Assert.Contains("Done at (UTC)", rows[0]);
        var screen = (await Json(await c.Rte.GetAsync("/api/v1/trains/t1/milestones"))).EnumerateArray().Select(m => m.GetProperty("name").GetString()!).ToHashSet();
        Assert.Equal(screen.Count, rows.Count - 1);
        var evil = rows.Single(r => r[1].Contains("HYPERLINK"));
        Assert.StartsWith("'=HYPERLINK", evil[1]);   // the OWASP prefix: the cell cannot be read back as a formula
        Assert.Equal(2, rows.Count - 1);
    }

    [Fact]
    public async Task Every_export_is_recorded_with_its_filters_row_count_and_the_files_SHA256_in_one_transaction()
    {
        var c = await Setup(); using var _ = c.F;
        var before = (jobs: Scalar(c.F, "SELECT COUNT(*) FROM ExportJobs"), audit: Scalar(c.F, "SELECT COUNT(*) FROM AuditEvents WHERE Action='ReportExport'"));
        Assert.Equal(("0", "0"), before);
        var res = await c.Rte.GetAsync("/api/v1/reports/gates.csv?status=Pending");
        var bytes = await res.Content.ReadAsByteArrayAsync();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Assert.Equal(sha, res.Headers.GetValues("X-Content-SHA256").Single());
        Assert.Equal("1", res.Headers.GetValues("X-Export-Rows").Single());
        Assert.Equal(sha, Scalar(c.F, "SELECT Sha256 FROM ExportJobs"));
        Assert.Equal("1", Scalar(c.F, "SELECT COUNT(*) FROM ExportJobs WHERE Status='Done' AND Kind='Csv' AND FileName LIKE 'gates-%.csv'"));
        var p = JsonDocument.Parse(Scalar(c.F, "SELECT Parameters FROM ExportJobs")).RootElement;
        Assert.Equal("csv", p.GetProperty("format").GetString()); Assert.Equal("gates", p.GetProperty("report").GetString()); Assert.Equal(1, p.GetProperty("rows").GetInt32());
        Assert.Equal("Status", p.GetProperty("filters")[0].GetProperty("name").GetString());
        var audit = JsonDocument.Parse(Scalar(c.F, "SELECT AfterJson FROM AuditEvents WHERE Action='ReportExport'")).RootElement;
        Assert.Equal(sha, audit.GetProperty("sha256").GetString()); Assert.Equal(1, audit.GetProperty("rows").GetInt32());
        Assert.Equal(c.RteId, Scalar(c.F, "SELECT ActorUserId FROM AuditEvents WHERE Action='ReportExport'"));
        Assert.Equal(Scalar(c.F, "SELECT Id FROM ExportJobs"), Scalar(c.F, "SELECT EntityId FROM AuditEvents WHERE Action='ReportExport'"));
        // html and pdf are recorded the same way
        await c.Rte.GetAsync("/api/v1/reports/gates.html"); await c.Rte.GetAsync("/api/v1/reports/gates.pdf");
        Assert.Equal("3", Scalar(c.F, "SELECT COUNT(*) FROM AuditEvents WHERE Action='ReportExport'"));
        Assert.Equal("html,pdf,csv".Split(',').OrderBy(x => x), Scalar(c.F, "SELECT group_concat(json_extract(Parameters,'$.format')) FROM ExportJobs").Split(',').OrderBy(x => x));
        // the release's export-job list (PDF kinds only) does not show these records
        Assert.Empty((await Json(await c.Rte.GetAsync("/api/v1/export-jobs"))).EnumerateArray());
    }

    [Fact]
    public async Task Html_is_one_standalone_file_with_no_script_and_no_external_request()
    {
        var c = await Setup(); using var _ = c.F;
        foreach (var key in new[] { "gates", "portfolio" })
        {
            var res = await c.Viewer.GetAsync($"/api/v1/reports/{key}.html?from=2026-10-01&to=2026-10-31");
            Assert.Equal("text/html", res.Content.Headers.ContentType!.MediaType);
            Assert.Contains("default-src 'none'", string.Join(';', res.Headers.GetValues("Content-Security-Policy")));
            var html = await res.Content.ReadAsStringAsync();
            Assert.StartsWith("<!doctype html>", html);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("@import", html); Assert.DoesNotContain("url(", html);
            Assert.DoesNotContain("src=", html); Assert.DoesNotContain("href=", html);
            Assert.Contains("<h1>", html); Assert.Contains("<main>", html); Assert.Contains("scope=\"col\"", html); Assert.Contains("<svg", html); Assert.Contains("role=\"img\"", html);
            // the only absolute URL in a report with no URL in its data is the SVG namespace, which is a name and not a request
            if (key == "gates") Assert.Equal(0, System.Text.RegularExpressions.Regex.Matches(html, "https?://").Count(m => !html[m.Index..].StartsWith("http://www.w3.org/2000/svg")));
        }
    }

    [Fact]
    public async Task Portfolio_csv_rows_equal_the_calendar_list_for_the_range()
    {
        var c = await Setup(); using var _ = c.F;
        var cal = await Json(await c.Viewer.GetAsync("/api/v1/calendar?from=2026-10-01&to=2026-10-31"));
        foreach (var (section, prop) in new[] { ("releases", "trains"), ("gates", "gates"), ("milestones", "milestones"), ("freezes", "freezeWindows") })
        {
            var csv = await Csv(c.Viewer, $"/api/v1/reports/portfolio.csv?from=2026-10-01&to=2026-10-31&section={section}");
            Assert.Equal(cal.GetProperty(prop).GetArrayLength(), csv.Count - 1);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Viewer.GetAsync("/api/v1/reports/portfolio.csv")).StatusCode);   // from and to are required
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Viewer.GetAsync("/api/v1/reports/portfolio.csv?from=2026-10-01&to=2026-10-31&section=nope")).StatusCode);
        var text = PdfText(await c.Viewer.GetByteArrayAsync("/api/v1/reports/portfolio.pdf?from=2026-10-01&to=2026-10-31"));
        Assert.Contains("R26.10", text); Assert.Contains("Releases 1", text.Replace("\n", " "));
    }

    [Fact]
    public async Task Release_summary_has_gates_milestones_risks_and_dependencies_and_the_csv_sections_match_the_screens()
    {
        var c = await Setup(); using var _ = c.F;
        Assert.Equal(2, (await Csv(c.Viewer, "/api/v1/reports/release-summary.csv?trainId=t1&section=gates")).Count - 1);
        Assert.Equal(2, (await Csv(c.Viewer, "/api/v1/reports/release-summary.csv?trainId=t1&section=milestones")).Count - 1);
        var risks = await Csv(c.Viewer, "/api/v1/reports/release-summary.csv?trainId=t1&section=risks");
        Assert.Equal("Vendor patch missing", risks[1][0]); Assert.Equal("Open", risks[1][7]);
        var deps = await Csv(c.Viewer, "/api/v1/reports/release-summary.csv?trainId=t1&section=dependencies");
        Assert.Equal("REL-42", deps[1][1]);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Viewer.GetAsync("/api/v1/reports/release-summary.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Viewer.GetAsync("/api/v1/reports/release-summary.csv?trainId=nope")).StatusCode);
        var html = await c.Viewer.GetStringAsync("/api/v1/reports/release-summary.html?trainId=t1");
        foreach (var t in new[] { "Gates", "Milestones", "Risks (blockers)", "Dependencies (external links)", "Vendor patch missing", "REL-42" }) Assert.Contains(t, html);
    }

    [Fact]
    public async Task Approvals_export_is_the_callers_own_queue_a_viewer_gets_only_what_they_can_read()
    {
        var c = await Setup(); using var _ = c.F;
        var other = await As(c.F, Roles.GovernanceOfficer, "gov2@x.com"); var g2 = UserId(c.F, "gov2@x.com"); var r = c.RteId;
        Sql(c.F, $@"
            UPDATE ChecklistTasks SET IsCompleted=1, CompletedAt='2026-10-20T10:00:00Z', CompletedByUserId='{r}', LastChangedByUserId='{r}' WHERE Id='k1';
            UPDATE StageGates SET Status='InProgress', LastChangedByUserId='{r}' WHERE Id='g1';
            UPDATE StageGates SET Status='Certified', CertifiedByUserId='{r}', CertifiedAt='2026-10-20T11:00:00Z', LastChangedByUserId='{r}', LastChangedAt='2026-10-20T11:00:00Z' WHERE Id='g1';
            UPDATE ChecklistTasks SET IsCompleted=1, CompletedAt='2026-10-20T12:00:00Z', CompletedByUserId='{g2}', LastChangedByUserId='{g2}' WHERE Id='k2';
            INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES('w1','g2','The auditor holds the evidence this cycle','{g2}','2026-10-20T13:00:00Z');");
        var govScreen = (await Json(await c.Gov.GetAsync("/api/v1/approvals"))).GetProperty("items").GetArrayLength();
        var govCsv = await Csv(c.Gov, "/api/v1/reports/approvals.csv");
        Assert.Equal(govScreen, govCsv.Count - 1);
        Assert.Equal(2, govScreen);   // certify g2 and approve the waiver
        Assert.Equal(1, (await Csv(c.Gov, "/api/v1/reports/approvals.csv?tab=exceptions")).Count - 1);   // the waiver
        var viewerScreen = (await Json(await c.Viewer.GetAsync("/api/v1/approvals"))).GetProperty("items").GetArrayLength();
        Assert.Equal(0, viewerScreen);
        Assert.Single(await Csv(c.Viewer, "/api/v1/reports/approvals.csv"));   // header only: nothing waits for a Viewer
        Assert.Equal(govScreen, (await Csv(c.Gov, "/api/v1/reports/approvals.csv?tab=pending")).Count - 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Gov.GetAsync("/api/v1/reports/approvals.csv?tab=x")).StatusCode);
    }

    [Fact]
    public async Task Deployments_csv_equals_the_screen_list_with_the_same_filters()
    {
        var c = await Setup(); using var _ = c.F;
        Sql(c.F, @"INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv1','payments-api','Payments API','2026-10-01T00:00:00Z'),('sv2','ledger','Ledger','2026-10-01T00:00:00Z');
            INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('e1','Prod EU','Production','2026-10-01T00:00:00Z'),('e2','Staging','Staging','2026-10-01T00:00:00Z');
            INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseTrainId,ReleaseVersion,State,StartedAt,FinishedAt,CreatedAt,UpdatedAt) VALUES
              ('d1','ci-1','sv1','e1','t1','1.0','Running','2026-10-01T00:00:00Z',NULL,'2026-10-01T00:00:00Z','2026-10-01T00:00:00Z'),
              ('d2','ci-2','sv2','e2',NULL,'2.1','Successful','2026-10-02T00:00:00Z','2026-10-02T01:00:00Z','2026-10-02T00:00:00Z','2026-10-02T00:00:00Z'),
              ('d3','ci-3','sv1','e2',NULL,'1.1','Failed','2026-10-03T00:00:00Z','2026-10-03T01:00:00Z','2026-10-03T00:00:00Z','2026-10-03T00:00:00Z');");
        var all = await Json(await c.Viewer.GetAsync("/api/v1/deployments?take=500"));
        var csv = await Csv(c.Viewer, "/api/v1/reports/deployments.csv");
        Assert.Equal(all.GetArrayLength(), csv.Count - 1);
        Assert.Equal(3, csv.Count - 1);
        Assert.Equal(all.EnumerateArray().Select(d => d.GetProperty("releaseVersion").GetString()!).ToList(), csv.Skip(1).Select(r => r[5]).ToList());
        foreach (var (q, screenQ) in new[] { ("state=Failed", "state=Failed&take=500"), ("environmentId=e2", "environmentId=e2&take=500"), ("serviceId=sv1", "serviceId=sv1&take=500") })
            Assert.Equal((await Json(await c.Viewer.GetAsync("/api/v1/deployments?" + screenQ))).GetArrayLength(), (await Csv(c.Viewer, "/api/v1/reports/deployments.csv?" + q)).Count - 1);
        Assert.Equal(1, (await Csv(c.Viewer, "/api/v1/reports/deployments.csv?q=ledger")).Count - 1);   // the screen's search box: key, service, version, release, environment
        Assert.Equal(1, (await Csv(c.Viewer, "/api/v1/reports/deployments.csv?q=payments&state=Failed")).Count - 1);
    }

    [Fact]
    public async Task A_module_that_is_off_answers_404_and_on_it_matches_the_cab_list()
    {
        var c = await Setup(); using var _ = c.F;
        foreach (var f in new[] { "csv", "pdf", "html" })
        {
            var r = await c.Viewer.GetAsync($"/api/v1/reports/cab-changes.{f}");
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode); Assert.Equal("", await r.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await c.Viewer.GetAsync("/api/v1/reports/analytics-cab.csv")).StatusCode);
        Assert.Equal("0", Scalar(c.F, "SELECT COUNT(*) FROM ExportJobs"));   // a refused export leaves no record of a file that was never made
        (await c.Rte.PostAsJsonAsync("/api/v1/modules/cab:enable", new { })).EnsureSuccessStatusCode();
        var made = await c.Rte.PostAsJsonAsync("/api/v1/cab/changes", new { title = "Patch the gateway", changeType = "Normal", rollbackNote = "Redeploy", plannedStartAt = "2026-12-01T02:00:00Z", plannedEndAt = "2026-12-01T04:00:00Z" });
        made.EnsureSuccessStatusCode();
        var screen = await Json(await c.Viewer.GetAsync("/api/v1/cab/changes"));
        var csv = await Csv(c.Viewer, "/api/v1/reports/cab-changes.csv");
        Assert.Equal(screen.GetArrayLength(), csv.Count - 1); Assert.Equal(1, csv.Count - 1);
        Assert.Equal("Patch the gateway", csv[1][1]);
        Assert.Equal(screen.GetArrayLength(), (await Csv(c.Viewer, "/api/v1/reports/cab-changes.csv?status=Draft")).Count - 1);
        Assert.Equal(0, (await Csv(c.Viewer, "/api/v1/reports/cab-changes.csv?status=Approved")).Count - 1);
    }

    [Fact]
    public async Task Unknown_report_and_unknown_format_answer_404_and_anonymous_401()
    {
        var c = await Setup(); using var _ = c.F;
        Assert.Equal(HttpStatusCode.NotFound, (await c.Viewer.GetAsync("/api/v1/reports/nope.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Viewer.GetAsync("/api/v1/reports/gates.xml")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Viewer.GetAsync("/api/v1/reports/gates")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.F.CreateClient().GetAsync("/api/v1/reports/gates.csv")).StatusCode);
    }

    [Fact]
    public async Task A_missing_licence_gives_the_readable_pdf_problem_and_csv_and_html_still_work()
    {
        var c = await Setup(licence: null); using var _ = c.F;
        var r = await c.Viewer.GetAsync("/api/v1/reports/gates.pdf");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        var body = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("ExportLicence", body.GetProperty("guard").GetString());
        Assert.Contains("Pdf:QuestPdfLicense", body.GetProperty("message").GetString());
        Assert.Equal("0", Scalar(c.F, "SELECT COUNT(*) FROM ExportJobs"));
        Assert.Equal(HttpStatusCode.OK, (await c.Viewer.GetAsync("/api/v1/reports/gates.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.Viewer.GetAsync("/api/v1/reports/gates.html")).StatusCode);
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task Analytics_tabs_render_in_all_three_formats_and_the_cab_tab_follows_its_module()
    {
        var c = await Setup(); using var _ = c.F;
        foreach (var tab in new[] { "analytics-ops", "analytics-vp", "analytics-director" })
        {
            Assert.StartsWith("%PDF", Encoding.ASCII.GetString((await c.Viewer.GetByteArrayAsync($"/api/v1/reports/{tab}.pdf"))[..4]));
            var html = await c.Viewer.GetStringAsync($"/api/v1/reports/{tab}.html");
            Assert.Contains("<h1>Analytics:", html); Assert.DoesNotContain("<script", html);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Viewer.GetAsync("/api/v1/reports/analytics-ops.csv?from=2026-12-31&to=2026-01-01")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Viewer.GetAsync("/api/v1/reports/analytics-ops.csv?section=m99")).StatusCode == HttpStatusCode.BadRequest ? HttpStatusCode.NotFound : HttpStatusCode.OK);
        (await c.Rte.PostAsJsonAsync("/api/v1/modules/cab:enable", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await c.Viewer.GetAsync("/api/v1/reports/analytics-cab.csv?section=m25")).StatusCode);
    }

    [Fact]
    public async Task Portfolio_status_and_risk_filters_narrow_releases_and_their_gates_and_milestones_like_the_screen()
    {
        var c = await Setup(); using var _ = c.F;
        const string range = "from=2026-10-01&to=2026-10-31";
        Assert.Equal(1, (await Csv(c.Viewer, $"/api/v1/reports/portfolio.csv?{range}&status=Planning")).Count - 1);
        Assert.Equal(1, (await Csv(c.Viewer, $"/api/v1/reports/portfolio.csv?{range}&risk=High")).Count - 1);
        Assert.Equal(0, (await Csv(c.Viewer, $"/api/v1/reports/portfolio.csv?{range}&status=Gated")).Count - 1);
        Assert.Equal(0, (await Csv(c.Viewer, $"/api/v1/reports/portfolio.csv?{range}&risk=Low")).Count - 1);
        // the gates and milestones of a release that is filtered out go with it; freeze windows are never filtered
        Assert.Equal(0, (await Csv(c.Viewer, $"/api/v1/reports/portfolio.csv?{range}&status=Gated&section=gates")).Count - 1);
        Assert.Equal(0, (await Csv(c.Viewer, $"/api/v1/reports/portfolio.csv?{range}&status=Gated&section=milestones")).Count - 1);
        Assert.Equal(2, (await Csv(c.Viewer, $"/api/v1/reports/portfolio.csv?{range}&status=Planning&section=gates")).Count - 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Viewer.GetAsync($"/api/v1/reports/portfolio.csv?{range}&status=Nope")).StatusCode);
        var html = await c.Viewer.GetStringAsync($"/api/v1/reports/portfolio.html?{range}&status=Planning&risk=High");
        Assert.Contains("<dt>Status</dt><dd>Planning</dd>", html); Assert.Contains("<dt>Risk tier</dt><dd>High</dd>", html);   // the active filters are printed in the file
    }
}
