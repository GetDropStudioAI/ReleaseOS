using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Analytics;
using ReleaseMgmt.Infrastructure.Exports.Reports;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-215 acceptance. The gate analytics M29..M36 (core, no module) reproduce the oracle's rows for the seeded history (tests/reference/seed_and_query.py, the "gates" cases of
/// expected_metrics.json), through the service and through the endpoint; the business-day count the app computes equals the oracle's; a metric with too little data has no figure (null), never 0;
/// a Viewer reads them with no module on, and sees only the workspaces they are a member of.
/// </summary>
public class GateAnalyticsTests(AnalyticsFixture fx) : IClassFixture<AnalyticsFixture>
{
    private const string Window = "from=2026-01-01&to=2026-12-31&now=2026-09-28T12%3A00%3A00Z";
    private static readonly string[] Gates = Enumerable.Range(29, 8).Select(i => $"M{i}").ToArray();

    private JsonElement Cases => fx.Expected.GetProperty("gates").GetProperty("cases");
    private JsonElement Case(string name) => Cases.EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);
    public static IEnumerable<object[]> CaseNames() => [["default workspace"], ["all three workspaces"]];

    private AnalyticsWindow WindowOf(JsonElement c, bool oracleBusinessDays)
    {
        var p = fx.Expected.GetProperty("gates").GetProperty("params");
        return new AnalyticsWindow(DateOnly.Parse(p.GetProperty("from").GetString()!), DateOnly.Parse(p.GetProperty("to").GetString()!), DateTime.Parse(p.GetProperty("now").GetString()!).ToUniversalTime())
        {
            Workspaces = c.GetProperty("workspaces").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            LocalDay = DateOnly.Parse(p.GetProperty("localDay").GetString()!),
            GateBusinessDaysJson = oracleBusinessDays ? c.GetProperty("gateBusinessDays").GetRawText() : null,
        };
    }

    private AnalyticsService Service => new(new SqliteAnalyticsConnectionFactory(fx.SeedCopy), null, new GateAgeMap());

    [Fact]
    public void The_catalog_has_the_eight_gate_metrics_in_the_oracles_order_and_none_belongs_to_a_module()
    {
        var oracle = Cases[0].GetProperty("metrics").EnumerateObject().Select(m => (m.Value.GetProperty("key").GetString()!, m.Name)).ToArray();
        var ours = AnalyticsService.Catalog.Where(m => Gates.Contains(m.Id)).ToArray();
        Assert.Equal(oracle, ours.Select(m => (m.Id, m.Name)).ToArray());
        Assert.All(ours, m => Assert.Null(m.Module));
        foreach (var m in Cases[0].GetProperty("metrics").EnumerateObject())
            Assert.Equal(m.Value.GetProperty("columns").EnumerateArray().Select(c => c.GetString()), AnalyticsService.Find(m.Value.GetProperty("key").GetString())!.Columns.Select(c => c.Name));
    }

    [Theory, MemberData(nameof(CaseNames))]
    public async Task The_service_returns_exactly_the_oracles_rows_when_given_the_oracles_business_days(string name)
    {
        var c = Case(name);
        foreach (var m in c.GetProperty("metrics").EnumerateObject())
            OracleRows.Assert_($"{name} / {m.Value.GetProperty("key").GetString()}", m.Value, OracleRows.Serialise(await Service.RunAsync(m.Value.GetProperty("key").GetString()!, WindowOf(c, true))));
    }

    [Theory, MemberData(nameof(CaseNames))]
    public async Task The_apps_own_business_day_count_equals_the_oracles_and_so_do_the_rows(string name)
    {
        var c = Case(name);
        var w = WindowOf(c, false);
        await using var conn = await new SqliteAnalyticsConnectionFactory(fx.SeedCopy).OpenAsync();
        var mine = JsonDocument.Parse(await new GateAgeMap().JsonAsync(conn, w.Scope, w.LocalDayText)).RootElement;
        var theirs = c.GetProperty("gateBusinessDays");
        Assert.Equal(theirs.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"{p.Name}={p.Value.GetInt32()}"), mine.EnumerateObject().Select(p => $"{p.Name}={p.Value.GetInt32()}"));
        Assert.True(theirs.EnumerateObject().Any(), "the seeded history has overdue gates");
        foreach (var m in c.GetProperty("metrics").EnumerateObject())
            OracleRows.Assert_($"{name} / {m.Value.GetProperty("key").GetString()} with the app's own days", m.Value, OracleRows.Serialise(await Service.RunAsync(m.Value.GetProperty("key").GetString()!, w)));
    }

    [Fact]
    public async Task A_figure_built_from_fewer_than_three_gates_has_no_value_and_is_never_zero()
    {
        // one day of data: at most a gate or two certified, so no cycle time, first-pass rate or waiver rate may be shown
        var w = WindowOf(Case("default workspace"), true) with { };
        var narrow = new AnalyticsWindow(new DateOnly(2026, 4, 9), new DateOnly(2026, 4, 9), w.Now) { Workspaces = w.Workspaces, LocalDay = w.LocalDay };
        var cycle = await Service.M29Async(narrow);
        Assert.All(cycle, r => { Assert.True(r.Samples < 3); Assert.Null(r.MedianH); Assert.Null(r.P90H); });
        Assert.All(await Service.M30Async(narrow), r => { Assert.True(r.Certified < 3); Assert.Null(r.FirstPassPct); });
        Assert.All(await Service.M31Async(narrow), r => { Assert.True(r.Decided < 3); Assert.Null(r.WaiverPct); });
        // an empty period: no rows at all, not a row of zeros
        var none = new AnalyticsWindow(new DateOnly(2020, 1, 1), new DateOnly(2020, 1, 2), w.Now) { Workspaces = w.Workspaces, LocalDay = w.LocalDay };
        Assert.Empty(await Service.M29Async(none)); Assert.Empty(await Service.M32Async(none));
    }

    [Fact]
    public async Task The_overdue_buckets_add_up_to_the_overdue_list_and_the_list_is_oldest_due_day_first()
    {
        var w = WindowOf(Case("default workspace"), false);
        var list = await Service.M34Async(w); var buckets = await Service.M35Async(w);
        Assert.NotEmpty(list);
        Assert.Equal(["1-2", "3-5", "6-10", "11+"], buckets.Select(b => b.Bucket));
        Assert.Equal(list.Count, buckets.Sum(b => b.Gates));
        Assert.Equal(list.Select(r => r.DueOn).Order(StringComparer.Ordinal), list.Select(r => r.DueOn));
        Assert.All(list, r => { Assert.True(r.BusinessDays >= 1); Assert.True(r.DaysOverdue >= 1); Assert.NotEqual("", r.Bucket); });
        foreach (var b in buckets) Assert.Equal(b.Gates, list.Count(r => r.Bucket == b.Bucket));
    }

    // ---- through the endpoint, as people with different memberships ---------------------------------------------------------------------------------

    private async Task<JsonElement> Get(HttpClient c, string url)
    {
        var res = await c.GetAsync(url);
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{url}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
    }

    [Fact]
    public async Task A_viewer_in_one_workspace_reads_the_gate_metrics_with_no_module_on_and_gets_exactly_that_workspaces_figures()
    {
        var c = await Members.SignInAsync(fx, fx.Web, "gates-one@x.com", "default");
        foreach (var m in Case("default workspace").GetProperty("metrics").EnumerateObject())
        {
            var body = await Get(c, $"/api/v1/analytics/{m.Value.GetProperty("key").GetString()}?{Window}");
            OracleRows.Assert_($"default workspace / {m.Name} over HTTP", m.Value, body.GetProperty("rows").EnumerateArray().ToArray());
        }
        var index = await Get(c, "/api/v1/analytics");
        var listed = index.EnumerateArray().Where(e => Gates.Contains(e.GetProperty("id").GetString())).ToArray();
        Assert.Equal(8, listed.Length);
        Assert.All(listed, e => Assert.Equal(JsonValueKind.Null, e.GetProperty("module").ValueKind));
    }

    [Fact]
    public async Task A_person_in_all_three_workspaces_reads_the_combined_figures_and_one_in_two_never_sees_the_third()
    {
        var all = await Members.SignInAsync(fx, fx.Web, "gates-all@x.com", "default", "ws-cards", "ws-pay");
        foreach (var m in Case("all three workspaces").GetProperty("metrics").EnumerateObject())
            OracleRows.Assert_($"all three / {m.Name} over HTTP", m.Value, (await Get(all, $"/api/v1/analytics/{m.Value.GetProperty("key").GetString()}?{Window}&workspaces=all")).GetProperty("rows").EnumerateArray().ToArray());
        var two = await Members.SignInAsync(fx, fx.Web, "gates-two@x.com", "default", "ws-cards");
        Assert.Equal(HttpStatusCode.NotFound, (await two.GetAsync($"/api/v1/analytics/M34?{Window}&workspaces=ws-pay")).StatusCode);
        var combined = (await Get(two, $"/api/v1/analytics/M35?{Window}&workspaces=all")).GetProperty("rows").EnumerateArray().Sum(r => r.EnumerateObject().ElementAt(1).Value.GetInt64());
        var perWs = 0L;
        foreach (var ws in new[] { "default", "ws-cards" }) perWs += (await Get(two, $"/api/v1/analytics/M35?{Window}&workspaces={ws}")).GetProperty("rows").EnumerateArray().Sum(r => r.EnumerateObject().ElementAt(1).Value.GetInt64());
        Assert.Equal(perWs, combined);
    }

    [Fact]
    public async Task The_gates_report_offers_csv_pdf_and_html_and_its_sections_are_the_metrics()
    {
        var c = await Members.SignInAsync(fx, fx.Web, "gates-report@x.com", "default");
        var catalog = await Get(c, "/api/v1/reports");
        var gates = catalog.EnumerateArray().Single(e => e.GetProperty("key").GetString() == "analytics-gates");
        Assert.Equal(["csv", "pdf", "html"], gates.GetProperty("formats").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(Gates.Select(g => g.ToLowerInvariant()), gates.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("key").GetString()));
        Assert.Equal(Gates, AnalyticsReport.Find("analytics-gates")!.Metrics);
        var html = await c.GetStringAsync($"/api/v1/reports/analytics-gates.html?{Window}");
        Assert.Contains("<h1>Analytics: Gates", html); Assert.DoesNotContain("<script", html);
        foreach (var m in Gates) Assert.Contains($"-h\">{m} ", html);
        var pdf = await c.GetAsync($"/api/v1/reports/analytics-gates.pdf?{Window}");
        Assert.True(pdf.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, $"pdf: {(int)pdf.StatusCode}");   // 422 is the readable licence refusal of a host with no QuestPDF licence set
        var csv = await c.GetByteArrayAsync($"/api/v1/reports/analytics-gates.csv?{Window}&section=m34");
        Assert.Equal(await c.GetByteArrayAsync($"/api/v1/analytics/M34/csv?{Window}"), csv);
    }
}
