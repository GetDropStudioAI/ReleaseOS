using System.Globalization;
using System.Text.Json;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Analytics;
using static ReleaseMgmt.Infrastructure.Exports.Reports.ReportCells;

namespace ReleaseMgmt.Infrastructure.Exports.Reports;

/// <summary>One tab of the Analytics screen as a report: the metrics it shows, in order. <c>Module</c> is the add-on module the tab belongs to (null = core).</summary>
public sealed record AnalyticsTab(string Key, string Title, IReadOnlyList<string> Metrics, string? Module = null);

/// <summary>
/// REOS-213: an Analytics tab as a report. One section per metric of the tab, each holding the rows the metric query returned for the request's window (the same rows the per-metric
/// <c>/analytics/{m}/csv</c> writes) and a bar chart of the first numeric column. The API runs the queries (it resolves the window and the workspaces); this class only shapes them.
/// </summary>
public static class AnalyticsReport
{
    public static readonly IReadOnlyList<AnalyticsTab> Tabs =
    [
        new("analytics-ops", "Analytics: Operations", ["M1", "M2", "M3", "M4", "M5", "M6", "M7", "M8", "M9", "M10", "M11", "M12", "M13", "M14", "M15"]),
        new("analytics-vp", "Analytics: VP", ["M17", "M16", "M18", "M21", "M23"]),
        new("analytics-director", "Analytics: Director", ["M22", "M17", "M3", "M9", "M20", "M19", "M24"]),
        new("analytics-cab", "Analytics: Change advisory", ["M25", "M26", "M27", "M28"], ModuleKeys.Cab),
        new("analytics-gates", "Analytics: Gates", ["M29", "M30", "M31", "M32", "M33", "M34", "M35", "M36"]),   // REOS-215: core, module-free
    ];

    /// <summary>REOS-215: lists of gates (one row per gate, an id in the first column) and the dimension table M29 have no bar chart: the first numeric column of such a row set would be a count against a hex id.</summary>
    private static readonly HashSet<string> NoChart = ["M29", "M33", "M34", "M36"];

    public static AnalyticsTab? Find(string? key) => Tabs.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));

    public static ReportInfo InfoOf(AnalyticsTab t) => new(t.Key, t.Title, t.Module, [.. t.Metrics.Select(m => (SectionKey(m), AnalyticsService.Find(m)?.Title is { } title ? $"{m} {title}" : m))]);

    public static string SectionKey(string metricId) => metricId.ToLowerInvariant();

    /// <summary>Header text shared with the screen's CSV and data table: "median_h (hours)".</summary>
    public static string Header(MetricColumn c) => c.Unit.Length > 0 ? $"{c.Name} ({c.Unit})" : c.Name;

    public static ReportModel Build(AnalyticsTab tab, IReadOnlyList<(MetricInfo Info, IReadOnlyList<object> Rows)> results, IReadOnlyList<ReportFilter> filters, string workspace, string by, DateTime now) =>
        new(tab.Key, tab.Title, workspace, now, by, filters, [.. results.Select(r => Section(r.Info, r.Rows))]);

    public static ReportSection Section(MetricInfo info, IReadOnlyList<object> rows)
    {
        var cells = rows.Select(Cells).ToList();
        var numeric = new bool[info.Columns.Count];
        if (rows.Count > 0)
        {
            var first = JsonSerializer.SerializeToElement(rows[0]).EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.Number).ToArray();
            for (var i = 0; i < numeric.Length && i < first.Length; i++) numeric[i] = first[i];
        }
        var columns = info.Columns.Select((c, i) => new ReportColumn(Header(c), numeric[i])).ToList();
        ReportChart? chart = null;
        var valueAt = Array.IndexOf(numeric, true);
        if (valueAt >= 0 && rows.Count is > 0 and <= 40 && !NoChart.Contains(info.Id))
        {
            var labelAt = Array.IndexOf(numeric, false);
            var labels = cells.Select((c, i) => labelAt >= 0 && c[labelAt].Length > 0 ? c[labelAt] : $"row {i + 1}").ToList();
            var values = cells.Select(c => double.TryParse(c[valueAt], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0).ToList();
            chart = new ReportChart($"{info.Id} {info.Title}", $"{Header(info.Columns[valueAt])} for each row of {info.Id} {info.Title}", labels, values, info.Columns[valueAt].Unit);
        }
        return new ReportSection(SectionKey(info.Id), $"{info.Id} {info.Title}", columns, cells, [new ReportTotal("Rows", rows.Count.ToString(CultureInfo.InvariantCulture))], chart,
            info.Snapshot ? "As of now: ignores the period." : null);
    }

    /// <summary>One row as CSV cells in column order: null is empty, numbers are written with the invariant culture (the same rule as the per-metric CSV).</summary>
    public static string[] Cells(object row) =>
        [.. JsonSerializer.SerializeToElement(row).EnumerateObject().Select(p => p.Value.ValueKind switch
        {
            JsonValueKind.Null => "",
            JsonValueKind.String => p.Value.GetString() ?? "",
            JsonValueKind.Number => p.Value.GetDouble().ToString("0.##########", CultureInfo.InvariantCulture),
            _ => p.Value.GetRawText(),
        })];
}
