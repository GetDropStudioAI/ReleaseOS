using System.Net;
using System.Text;
using ReleaseMgmt.Infrastructure.Exports.Documents;
using ReleaseMgmt.Infrastructure.Exports.Reports;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Exports.Html;

/// <summary>
/// REOS-213: renders a <see cref="ReportModel"/> as ONE standalone HTML file. Everything is inside the file: the CSS is inline (the colours are the values of docs/ui/tokens.css, light and dark),
/// there is no script, no web font (the fonts are the OS's), no image and no link to anything, and a Content-Security-Policy meta tag makes a browser refuse any request or script even if one were
/// added later. Charts are inline SVG with a title and description, and every chart's numbers are also in the table below it. The page has one h1, a main landmark, captioned tables with scoped
/// header cells and a print stylesheet (header row repeats, rows do not split). Times are UTC with the display zone beside them (D51, D44). The renderer knows nothing about where the data came
/// from, so any later story can render any report model with it; the weekly executive email (REOS-214) does not share it.
/// </summary>
public static class HtmlReportRenderer
{
    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    public const string ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'";

    public static string Render(ReportModel m, DisplayClock clock)
    {
        var fmt = new PdfFmt(clock);
        var sb = new StringBuilder(8192);
        sb.Append("<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n");
        sb.Append($"<meta http-equiv=\"Content-Security-Policy\" content=\"{E(ContentSecurityPolicy)}\">\n");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n<meta name=\"color-scheme\" content=\"light dark\">\n<meta name=\"generator\" content=\"ReleaseOS\">\n");
        sb.Append($"<title>{E(m.Title)} · {E(m.Workspace)}</title>\n<style>{Css}</style>\n</head>\n<body>\n");

        sb.Append("<header class=\"top\">\n");
        sb.Append($"<h1>{E(m.Title)}</h1>\n");
        sb.Append($"<p class=\"meta\">Workspace {E(m.Workspace)} · generated <time datetime=\"{ReportCells.Utc(m.GeneratedAt)}\">{E(fmt.Stamp(m.GeneratedAt))}</time> by {E(m.GeneratedBy)} · <span class=\"mono\">{E(m.Ref)}</span> · {m.RowCount} {(m.RowCount == 1 ? "row" : "rows")}</p>\n");
        sb.Append("<h2 class=\"sr-only\">Filters</h2>\n<dl class=\"filters\">\n");
        if (m.Filters.Count == 0) sb.Append("<div><dt>Filters</dt><dd>None: every row you may read</dd></div>\n");
        foreach (var f in m.Filters) sb.Append($"<div><dt>{E(f.Name)}</dt><dd>{E(f.Value)}</dd></div>\n");
        sb.Append("</dl>\n</header>\n<main>\n");

        var i = 0;
        foreach (var s in m.Sections)
        {
            var id = $"s{i++}";
            sb.Append($"<section aria-labelledby=\"{id}-h\">\n<h2 id=\"{id}-h\">{E(s.Title)}</h2>\n");
            if (s.Note is not null) sb.Append($"<p class=\"note\">{E(s.Note)}</p>\n");
            if (s.Totals.Count > 0)
            {
                sb.Append("<ul class=\"totals\">");
                foreach (var t in s.Totals) sb.Append($"<li><span class=\"label\">{E(t.Label)}</span> <strong class=\"mono\">{E(t.Value)}</strong></li>");
                sb.Append("</ul>\n");
            }
            if (s.Chart is not null && s.Chart.Labels.Count > 0)
                sb.Append($"<figure class=\"chart\">{ReportChartSvg.Render(s.Chart, id + "c")}<figcaption>{E(s.Chart.Title)}. The same numbers are in the table below.</figcaption></figure>\n");
            if (s.Rows.Count == 0) sb.Append("<p class=\"empty\">No rows.</p>\n");
            else
            {
                sb.Append($"<div class=\"scroll\" tabindex=\"0\" role=\"region\" aria-labelledby=\"{id}-h\"><table>\n<caption class=\"sr-only\">{E(s.Title)}: {s.Rows.Count} {(s.Rows.Count == 1 ? "row" : "rows")}</caption>\n<thead><tr>");
                foreach (var c in s.Columns) sb.Append($"<th scope=\"col\"{(c.Numeric ? " class=\"end\"" : "")}>{E(c.Header)}</th>");
                sb.Append("</tr></thead>\n<tbody>\n");
                foreach (var r in s.Rows)
                {
                    sb.Append("<tr>");
                    for (var c = 0; c < s.Columns.Count; c++)
                    {
                        var text = c < r.Length ? r[c] : "";
                        sb.Append($"<td{(s.Columns[c].Numeric ? " class=\"end mono\"" : "")}>{(text.Length == 0 ? "<span aria-hidden=\"true\">—</span><span class=\"sr-only\">none</span>" : E(text))}</td>");
                    }
                    sb.Append("</tr>\n");
                }
                sb.Append("</tbody>\n</table></div>\n");
            }
            sb.Append("</section>\n");
        }
        sb.Append("</main>\n");
        sb.Append($"<footer><p class=\"meta\">{E(m.Ref)} · all times are UTC (the display zone is beside the generation time) · standalone file: no script, no external request</p></footer>\n</body>\n</html>\n");
        return sb.ToString();
    }

    // Token values copied from docs/ui/tokens.css (light, and dark under prefers-color-scheme). Fonts are the OS's.
    private const string Css = """
:root{--bg:#ffffff;--panel:#fbfbfd;--label:#1d1d1f;--secondary:#6e6e73;--separator-strong:#d1d1d6;--separator:#e5e5ea;--accent:#0a64d8;--font-sans:-apple-system,BlinkMacSystemFont,"SF Pro Text","Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;--font-mono:"SF Mono",ui-monospace,"Cascadia Mono",Consolas,monospace;color-scheme:light dark}
@media (prefers-color-scheme:dark){:root{--bg:#1e1e1e;--panel:#232325;--label:#f5f5f7;--secondary:#a1a1a6;--separator-strong:#48484a;--separator:#343436;--accent:#4aa3ff}}
*{box-sizing:border-box}
body{margin:0 auto;max-width:1200px;padding:24px 28px 40px;background:var(--bg);color:var(--label);font:13px/1.45 var(--font-sans)}
h1{font-size:28px;letter-spacing:-.02em;margin:0 0 4px}
h2{font-size:16px;margin:28px 0 8px}
.top h2{margin:0}
.meta,.note,.empty,figcaption{color:var(--secondary);margin:4px 0}
.mono,time{font-family:var(--font-mono);font-variant-numeric:tabular-nums}
.filters{display:flex;flex-wrap:wrap;gap:4px 24px;margin:12px 0 0}
.filters div{display:flex;gap:6px}.filters dt{color:var(--secondary)}.filters dd{margin:0;font-weight:600}
.totals{list-style:none;display:flex;flex-wrap:wrap;gap:6px 24px;margin:8px 0;padding:0}
.totals .label{color:var(--secondary)}
.chart{margin:12px 0;padding:12px;background:var(--panel);border:1px solid var(--separator)}
.chart svg{max-width:100%;height:auto;display:block}
.chart .bar{fill:var(--accent)}.chart .ink{fill:var(--label)}
.scroll{overflow-x:auto}
table{border-collapse:collapse;width:100%}
th,td{text-align:left;padding:6px 10px 6px 0;border-bottom:1px solid var(--separator);vertical-align:top}
th{border-bottom:2px solid var(--separator-strong);color:var(--secondary);font-weight:600;white-space:nowrap}
.end{text-align:right}
.sr-only{position:absolute;width:1px;height:1px;margin:-1px;padding:0;overflow:hidden;clip:rect(0,0,0,0);white-space:nowrap;border:0}
footer{margin-top:32px;border-top:1px solid var(--separator);padding-top:8px}
@media print{:root{--bg:#fff;--panel:#fff;--label:#1d1d1f;--secondary:#555;--separator:#c7c7cc;--separator-strong:#1d1d1f;--accent:#0a64d8}body{padding:0;max-width:none;font-size:10pt}.scroll{overflow:visible}thead{display:table-header-group}tr,figure{break-inside:avoid}h2{break-after:avoid}.chart{border-color:#c7c7cc}}
""";
}
