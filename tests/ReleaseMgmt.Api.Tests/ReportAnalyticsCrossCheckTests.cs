using System.Net;
using System.Net.Http.Json;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Exports.Reports;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-213: every section of every Analytics tab report is, byte for byte, the CSV the per-metric endpoint writes for the same window (M1 to M24 on the seeded history, as M16 to M24 are checked in
/// ExecutiveCrossCheckTests), and the HTML and the CSV agree on the row count of each section.
/// </summary>
public class ReportAnalyticsCrossCheckTests(AnalyticsFixture fx) : IClassFixture<AnalyticsFixture>
{
    private const string Q = "from=2026-01-01&to=2026-12-31&now=2026-09-28T12%3A00%3A00Z";

    public static IEnumerable<object[]> Sections() =>
        AnalyticsReport.Tabs.Where(t => t.Module is null).SelectMany(t => t.Metrics.Select(m => new object[] { t.Key, m }));

    private async Task<HttpClient> As(string role)
    {
        var c = fx.Web.CreateClient();
        (await c.PostAsJsonAsync("/auth/dev-login", new { email = $"{role}-rep@x.com", name = role, role })).EnsureSuccessStatusCode();
        return c;
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task A_tab_section_csv_equals_the_metric_csv(string tab, string metric)
    {
        var c = await As(Roles.Viewer);
        var expected = await c.GetByteArrayAsync($"/api/v1/analytics/{metric}/csv?{Q}");
        var actual = await c.GetByteArrayAsync($"/api/v1/reports/{tab}.csv?{Q}&section={metric.ToLowerInvariant()}");
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("analytics-ops")]
    [InlineData("analytics-vp")]
    [InlineData("analytics-director")]
    public async Task Html_and_csv_agree_on_the_rows_of_every_section(string tab)
    {
        var c = await As(Roles.Viewer);
        var html = await c.GetStringAsync($"/api/v1/reports/{tab}.html?{Q}");
        foreach (var m in AnalyticsReport.Find(tab)!.Metrics)
        {
            var rows = ReportExportTests.Parse(await c.GetByteArrayAsync($"/api/v1/reports/{tab}.csv?{Q}&section={m.ToLowerInvariant()}")).Count - 1;
            Assert.Contains($"-h\">{m} ", html);   // the section's heading is there, rows or not
            if (rows > 0) Assert.True(html.Contains($": {rows} {(rows == 1 ? "row" : "rows")}</caption>"), $"{tab} {m} csv rows {rows}");
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync($"/api/v1/reports/{tab}.csv?{Q}&section=zz")).StatusCode);
    }
}
