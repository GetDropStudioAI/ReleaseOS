using System.Globalization;
using System.Net;
using System.Text;
using ReleaseMgmt.Infrastructure.Exports.Reports;

namespace ReleaseMgmt.Infrastructure.Exports.Html;

/// <summary>Literal colours for a chart drawn outside a page that has the stylesheet (the PDF). A null palette draws with CSS classes (the HTML file styles them from its tokens).</summary>
public sealed record ChartColors(string Bar, string Ink, string Quiet, string Grid);

/// <summary>
/// A horizontal bar chart as one inline SVG: a title and a description for assistive technology, one bar per value with its label at the left and its value at the right (so the numbers are
/// in the picture, never colour alone), no script and no reference to anything outside the file. The same function feeds the HTML file and the PDF.
/// </summary>
public static class ReportChartSvg
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public const int Width = 560, RowHeight = 24, LabelWidth = 190, ValueWidth = 70;

    public static string Render(ReportChart c, string id, ChartColors? colors = null)
    {
        var n = Math.Min(c.Labels.Count, c.Values.Count);
        var height = Math.Max(1, n) * RowHeight + 8;
        var max = n == 0 ? 1 : Math.Max(1e-9, c.Values.Take(n).Max());
        var plot = Width - LabelWidth - ValueWidth;
        string E(string s) => WebUtility.HtmlEncode(s);
        string Fill(string cls, string literal) => colors is null ? $" class=\"{cls}\"" : $" fill=\"{literal}\"";
        var sb = new StringBuilder();
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {Width} {height}\" width=\"{Width}\" height=\"{height}\" role=\"img\" aria-labelledby=\"{id}-t {id}-d\" font-family=\"sans-serif\" font-size=\"12\">");
        sb.Append($"<title id=\"{id}-t\">{E(c.Title)}</title><desc id=\"{id}-d\">{E(c.Description)}</desc>");
        for (var i = 0; i < n; i++)
        {
            var y = 4 + i * RowHeight;
            var w = Math.Max(c.Values[i] <= 0 ? 0 : 2, c.Values[i] / max * plot);
            var label = c.Labels[i].Length > 30 ? c.Labels[i][..29] + "…" : c.Labels[i];
            var value = c.Values[i].ToString("0.##", Inv) + (c.Unit.Length > 0 ? " " + c.Unit : "");
            sb.Append($"<text x=\"{LabelWidth - 8}\" y=\"{y + 15}\" text-anchor=\"end\"{Fill("ink", colors?.Ink ?? "")}>{E(label)}</text>");
            sb.Append($"<rect x=\"{LabelWidth}\" y=\"{y + 3}\" width=\"{w.ToString("0.##", Inv)}\" height=\"{RowHeight - 8}\" rx=\"2\"{Fill("bar", colors?.Bar ?? "")}/>");
            sb.Append($"<text x=\"{(LabelWidth + w + 6).ToString("0.##", Inv)}\" y=\"{y + 15}\"{Fill("ink", colors?.Ink ?? "")}>{E(value)}</text>");
        }
        sb.Append("</svg>");
        return sb.ToString();
    }
}
