using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ReleaseMgmt.Infrastructure.Exports.Reports;

// REOS-213: the one model every on-screen report is exported from. A report is built once (rows exactly as the screen lists them, the filters applied), then rendered three ways
// (CSV, PDF through QuestPDF, one standalone HTML file) from this same object, so the three files carry the same rows and the same totals.

/// <summary>A column header (units included: "median_h (hours)", times say "(UTC)") and whether its cells are numbers (right-aligned).</summary>
public sealed record ReportColumn(string Header, bool Numeric = false);

/// <summary>A total printed under a table and in the PDF and HTML summary: <c>Rows</c> = 12, <c>Overdue</c> = 3.</summary>
public sealed record ReportTotal(string Label, string Value);

/// <summary>A horizontal bar chart of one section: a label and a number per bar. The HTML file draws it as inline SVG (no script, no external file); the PDF embeds the same SVG.</summary>
public sealed record ReportChart(string Title, string Description, IReadOnlyList<string> Labels, IReadOnlyList<double> Values, string Unit = "");

/// <summary>One table of a report. <see cref="Key"/> is what <c>?section=</c> selects for the CSV. Rows are already text: nothing is formatted after this point.</summary>
public sealed record ReportSection(string Key, string Title, IReadOnlyList<ReportColumn> Columns, IReadOnlyList<string[]> Rows, IReadOnlyList<ReportTotal> Totals, ReportChart? Chart = null, string? Note = null);

/// <summary>A filter that was active, as the person set it ("Status: Gated"). Printed in the PDF and HTML and kept in the audit row.</summary>
public sealed record ReportFilter(string Name, string Value);

public sealed record ReportModel(string Key, string Title, string Workspace, DateTime GeneratedAt, string GeneratedBy, IReadOnlyList<ReportFilter> Filters, IReadOnlyList<ReportSection> Sections)
{
    public long RowCount => Sections.Sum(s => (long)s.Rows.Count);

    /// <summary>RP- and six hex digits over the key, the filters and the generation time (the same report at the same instant is the same reference).</summary>
    public string Ref
    {
        get
        {
            var text = Key + "|" + string.Join(';', Filters.Select(f => f.Name + "=" + f.Value)) + $"|{GeneratedAt:yyyy-MM-ddTHH:mm:ssZ}";
            return "RP-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..6];
        }
    }

    /// <summary>The section a CSV is made from: the named one, or the first. Null when a name is given and no section has it.</summary>
    public ReportSection? CsvSection(string? key) => string.IsNullOrWhiteSpace(key) ? Sections.FirstOrDefault() : Sections.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Cell text helpers shared by the report builders: instants and dates always as ISO-8601 UTC, numbers with the invariant culture, empty for none.</summary>
public static class ReportCells
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Utc(DateTime? t) => t is null ? "" : DateTime.SpecifyKind(t.Value, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", Inv);
    public static string Day(DateOnly? d) => d is null ? "" : d.Value.ToString("yyyy-MM-dd", Inv);
    public static string Num(double? v) => v is null ? "" : v.Value.ToString("0.##########", Inv);
    public static string Num(long? v) => v is null ? "" : v.Value.ToString(Inv);
    public static string Bool(bool v) => v ? "yes" : "no";
    public static string Text(string? s) => s ?? "";
    /// <summary>Splits an instant already written as <c>…Z</c> text (the services hand those out) back into the label rule: unchanged when it already ends in Z.</summary>
    public static string Iso(string? s) => s ?? "";

    /// <summary>Days past a date (today minus the due day) when positive, else 0: "overdue days" of a gate or milestone not yet done.</summary>
    public static long OverdueDays(DateOnly due, DateOnly today) => Math.Max(0, today.DayNumber - due.DayNumber);

    /// <summary>"Pending" -> "Pending", "InProgress" -> "In progress": the word a status chip shows, so CSV, PDF and HTML read like the screen.</summary>
    public static string Words(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (i > 0 && char.IsUpper(s[i]) && !char.IsUpper(s[i - 1])) sb.Append(' ').Append(char.ToLowerInvariant(s[i]));
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    public static ReportColumn[] Cols(params string[] headers) => [.. headers.Select(h => new ReportColumn(h, false))];
    public static ReportColumn C(string header, bool numeric = false) => new(header, numeric);

    /// <summary>Counts of a value across rows as a chart (one bar per distinct value, most first, then by name).</summary>
    public static ReportChart? CountChart(string title, string description, IEnumerable<string> values, string unit = "")
    {
        var groups = values.Select(v => v.Length == 0 ? "(none)" : v).GroupBy(v => v).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        return groups.Count == 0 ? null : new ReportChart(title, description, [.. groups.Select(g => g.Key)], [.. groups.Select(g => (double)g.Count())], unit);
    }
}
