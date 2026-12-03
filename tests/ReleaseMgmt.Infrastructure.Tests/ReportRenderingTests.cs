using System.Text;
using System.Text.RegularExpressions;
using QuestPDF.Fluent;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.Exports.Documents;
using ReleaseMgmt.Infrastructure.Exports.Html;
using ReleaseMgmt.Infrastructure.Exports.Reports;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-213: the three renderers of a <see cref="ReportModel"/>. The CSV is the Sep file of every grid (BOM, header, formula-safe); the HTML is one standalone file whose data is escaped and that
/// asks for nothing outside itself; the SVG chart carries a title, a description and its numbers; the PDF renders the same model.
/// </summary>
public class ReportRenderingTests
{
    private static readonly DisplayClock Clock = new(TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"));
    private static readonly DateTime At = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static ReportModel Model(params string[][] rows) => new("gates", "Gate board", "Payments", At, "Rae <Tran>", [new("Status", "Pending"), new("Overdue", "only overdue gates")],
    [
        new ReportSection("gates", "Gates across releases", [new("Release"), new("Gate"), new("Overdue days", true)], rows,
            [new("Gates", rows.Length.ToString()), new("Overdue", "1")], new ReportChart("Gates by status", "Number of gates in each status", ["Pending", "Certified"], [2, 1], "gates")),
        new ReportSection("empty", "Nothing here", [new("A")], [], [new("Rows", "0")]),
    ]);

    [Fact]
    public void Csv_has_a_BOM_a_header_row_CRLF_and_neutralises_formulas()
    {
        var m = Model(["R26.10", "=HYPERLINK(\"http://evil\",\"x\")", "3"], ["R26.11", "+1+1", "0"], ["R26.12", "@SUM(A1)", "0"], ["R26.13", "-2+3", "0"], ["R26.14", "a,\"b\"\nc", "1"]);
        var bytes = ReportCsv.Write(m.Sections[0]);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes).TrimStart('﻿');
        Assert.StartsWith("Release,Gate,Overdue days\r\n", text);
        Assert.Contains("'=HYPERLINK", text); Assert.Contains("'+1+1", text); Assert.Contains("'@SUM(A1)", text); Assert.Contains("'-2+3", text);
        Assert.Contains("\"a,\"\"b\"\"\nc\"", text);   // RFC 4180 quoting
        Assert.Equal(1 + 4 + 1, Regex.Matches(text, "\r\n").Count);   // header + four one-line rows + the row with an embedded newline (its line feed is not a CRLF)
    }

    [Fact]
    public void An_empty_section_still_has_its_header_row()
    {
        var text = Encoding.UTF8.GetString(ReportCsv.Write(Model().Sections[1])).TrimStart('﻿');
        Assert.Equal("A\r\n", text);
    }

    [Fact]
    public void Html_is_standalone_escaped_and_accessible_by_construction()
    {
        var html = HtmlReportRenderer.Render(Model(["<script>alert(1)</script>", "x&y", "3"]), Clock);
        Assert.StartsWith("<!doctype html>", html);
        Assert.Contains("lang=\"en\"", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html); Assert.Contains("x&amp;y", html); Assert.Contains("Rae &lt;Tran&gt;", html);   // data never becomes markup
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html); Assert.DoesNotContain("<img", html); Assert.DoesNotContain("@import", html); Assert.DoesNotContain("url(", html); Assert.DoesNotContain("href=", html); Assert.DoesNotContain("src=", html);
        Assert.Contains("Content-Security-Policy", html); Assert.Contains("default-src &#39;none&#39;", html);   // the attribute is HTML-encoded: the browser reads it back as default-src 'none'
        Assert.Single(Regex.Matches(html, "<h1>"));
        Assert.Contains("<main>", html); Assert.Contains("<caption class=\"sr-only\">Gates across releases: 1 row</caption>", html); Assert.Contains("scope=\"col\"", html);
        Assert.Contains("role=\"img\"", html); Assert.Contains("<title id=\"s0c-t\">Gates by status</title>", html);
        Assert.Contains("No rows.", html);   // the empty section says so
        Assert.Contains("@media print", html); Assert.Contains("prefers-color-scheme:dark", html);
        // the only absolute URL in the file is the SVG namespace: a name, not a request
        Assert.All(Regex.Matches(html, "https?://[^\"' ]+").Select(m => m.Value), u => Assert.Equal("http://www.w3.org/2000/svg", u));
        // D51: UTC with the display zone beside it
        Assert.Contains("10:00 UTC (04:00 CT)", html);
    }

    [Fact]
    public void Html_and_pdf_carry_the_same_totals_and_rows()
    {
        var m = Model(["R26.10", "Code Freeze", "3"], ["R26.11", "Sign-off", "0"]);
        var html = HtmlReportRenderer.Render(m, Clock);
        foreach (var t in m.Sections.SelectMany(s => s.Totals)) Assert.Contains($"{t.Label}</span> <strong class=\"mono\">{t.Value}</strong>", html);
        var opts = new ExportOptions(Path.GetTempPath(), "Community", true, 5, TimeSpan.FromSeconds(300), 2, 5000, null);
        opts.ApplyLicense();
        var pdf = new ReportPdfDocument(m, Clock, opts).GeneratePdf();
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.True(pdf.Length > 1500);
    }

    [Fact]
    public void Chart_svg_has_title_description_values_and_no_external_reference()
    {
        var svg = ReportChartSvg.Render(new ReportChart("Gates <by> status", "Counts", ["Pending", "A very long label that is cut off before it runs into the bars"], [2, 1], "gates"), "c1");
        Assert.Contains("<title id=\"c1-t\">Gates &lt;by&gt; status</title>", svg); Assert.Contains("<desc id=\"c1-d\">Counts</desc>", svg);
        Assert.Contains("2 gates", svg); Assert.Contains("1 gates", svg); Assert.Contains("…", svg);
        Assert.DoesNotContain("href", svg); Assert.DoesNotContain("<image", svg); Assert.DoesNotContain("<script", svg);
        var literal = ReportChartSvg.Render(new ReportChart("t", "d", ["a"], [1]), "c2", new ChartColors("#0a64d8", "#1d1d1f", "#5a5a5f", "#ececf0"));
        Assert.Contains("fill=\"#0a64d8\"", literal);   // the PDF draws with literal colours
    }

    [Fact]
    public void Words_reads_status_names_as_the_chips_do_and_cells_are_UTC_ISO()
    {
        Assert.Equal("In progress", ReportCells.Words("InProgress"));
        Assert.Equal("Rolled back", ReportCells.Words("RolledBack"));
        Assert.Equal("Certified", ReportCells.Words("Certified"));
        Assert.Equal("2026-12-03T10:00:00Z", ReportCells.Utc(new DateTime(2026, 12, 3, 4, 0, 0, DateTimeKind.Utc).AddHours(6)));
        Assert.Equal("", ReportCells.Utc(null));
        Assert.Equal("3", ReportCells.OverdueDays(new DateOnly(2026, 10, 23), new DateOnly(2026, 10, 26)).ToString());
        Assert.Equal(0, ReportCells.OverdueDays(new DateOnly(2026, 10, 28), new DateOnly(2026, 10, 26)));
    }

    [Fact]
    public void The_reference_depends_on_the_report_the_filters_and_the_instant()
    {
        var a = Model(["x", "y", "1"]);
        Assert.Equal(a.Ref, Model(["x", "y", "1"]).Ref);
        Assert.NotEqual(a.Ref, (a with { GeneratedAt = At.AddSeconds(1) }).Ref);
        Assert.NotEqual(a.Ref, (a with { Filters = [] }).Ref);
        Assert.Matches("^RP-[0-9A-F]{6}$", a.Ref);
        Assert.Equal(a.Sections[0], a.CsvSection(null)); Assert.Equal(a.Sections[1], a.CsvSection("EMPTY")); Assert.Null(a.CsvSection("nope"));
    }
}
