using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ReleaseMgmt.Infrastructure.Exports.Reports;

namespace ReleaseMgmt.Infrastructure.Email;

/// <summary>What a scheduled report says in its email: the subject, the plain text and the HTML. Its hash covers the attachment too, so the log and the audit row vouch for everything that was sent.</summary>
public sealed record RenderedReport(string Subject, string Text, string Html, string? AttachmentSha256)
{
    /// <summary>SHA-256 (lower-case hex) of the subject, the text, the HTML and the attachment's own hash, in that order with a line feed between.</summary>
    public string Hash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Subject + "\n" + Text + "\n" + Html + "\n" + (AttachmentSha256 ?? ""))));
}

/// <summary>The file that goes with a PDF or CSV report: its name, its size and the SHA-256 of its bytes.</summary>
public sealed record AttachmentNote(string Name, long Size, string Sha256);

/// <summary>
/// REOS-217 (D61): a scheduled report as mail. A pure function of the report model: the preview, the stored copy and every recipient's message come from the same call, so they cannot differ; a recipient's copy differs from the preview only
/// where the unsubscribe address is. Built like the executive digest to render in Outlook, Gmail and Apple Mail: tables for layout, every style inline, no style block, no remote image, no tracking pixel, no script. An HTML report puts its tables in the
/// body, each capped to a number of rows that fits one message and SAYS so ("Showing the first 50 of 213 rows"), never cutting silently; a PDF or CSV report says what is attached. A report with no rows says so. The colours are the light tokens'
/// values (<c>docs/ui/tokens.css</c>) because a mail client has no CSS variables.
/// </summary>
public static class ScheduledReportEmail
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const string Label = "#1d1d1f", Secondary = "#6e6e73", Rule = "#e5e5ea", Panel = "#fbfbfd";
    private const string Font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";
    public const string SampleUnsubscribe = "unsubscribe-link-of-each-recipient";

    /// <summary>The row caps tried in turn until the message fits (the first that does is used).</summary>
    public static readonly int[] RowCaps = [200, 100, 50, 25, 10, 5, 0];

    public sealed record Spec(string Subject, string ScheduleName, string Format, TimeZoneInfo Zone, string UnsubscribeUrl, AttachmentNote? Attachment, int RowCap, bool IsTest);

    public static string Subject(string subject, DateTime generatedUtc) =>
        Clean($"{subject.Trim()} ({DateTime.SpecifyKind(generatedUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd", Inv)})");

    public static RenderedReport Render(ReportModel m, Spec s)
    {
        var generated = EmailTemplates.When(m.GeneratedAt, s.Zone);
        return new RenderedReport(Subject(s.Subject, m.GeneratedAt), Text(m, s, generated), Html(m, s, generated), s.Attachment?.Sha256);
    }

    private static string Clean(string x) => x.Replace('\r', ' ').Replace('\n', ' ').Trim() is { Length: > 200 } t ? t[..200] : x.Replace('\r', ' ').Replace('\n', ' ').Trim();
    private static string E(string? x) => WebUtility.HtmlEncode(x ?? "");
    public static string Plural(long n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    private static string Size(long bytes) => bytes >= 1_048_576 ? (bytes / 1_048_576.0).ToString("0.0", Inv) + " MB" : bytes >= 1024 ? (bytes / 1024.0).ToString("0.0", Inv) + " KB" : bytes + " bytes";

    /// <summary>The words that say what is in the message, shared by the text and the HTML.</summary>
    public static string Lead(ReportModel m, Spec s)
    {
        if (m.RowCount == 0) return s.IsTest ? "This report has no rows right now, so a scheduled copy would not be sent. This test shows how it would look." : "This report has no rows.";
        if (s.Attachment is { } a) return $"{Plural(m.RowCount, "row")}. The report is attached as {a.Name} ({Size(a.Size)}; SHA-256 {a.Sha256[..12]}…).";
        return $"{Plural(m.RowCount, "row")}.";
    }

    private static string Cap(ReportSection sec, int cap) => sec.Rows.Count > cap ? $"Showing the first {cap} of {Plural(sec.Rows.Count, "row")}. Send this report as a CSV or PDF attachment to get every row." : "";

    private static string Text(ReportModel m, Spec s, string generated)
    {
        var t = new StringBuilder();
        t.Append(m.Title.ToUpperInvariant()).Append('\n').Append(m.Workspace).Append(" · generated ").Append(generated).Append(" for ").Append(m.GeneratedBy).Append(" · ").Append(m.Ref).Append("\n\n");
        t.Append(Lead(m, s)).Append("\n\n");
        t.Append("FILTERS\n");
        if (m.Filters.Count == 0) t.Append("None: every row the owner of this schedule may read\n");
        foreach (var f in m.Filters) t.Append(f.Name).Append(": ").Append(f.Value).Append('\n');
        t.Append('\n');
        if (s.Format == "Html" && m.RowCount > 0)
            foreach (var sec in m.Sections)
            {
                t.Append(sec.Title.ToUpperInvariant()).Append('\n');
                foreach (var tot in sec.Totals) t.Append(tot.Label).Append(": ").Append(tot.Value).Append('\n');
                if (sec.Note is not null) t.Append(sec.Note).Append('\n');
                if (sec.Rows.Count == 0) t.Append("(no rows)\n");
                else
                {
                    t.Append(string.Join(" | ", sec.Columns.Select(c => c.Header))).Append('\n');
                    foreach (var r in sec.Rows.Take(s.RowCap)) t.Append(string.Join(" | ", r)).Append('\n');
                    if (Cap(sec, s.RowCap) is { Length: > 0 } c) t.Append(c).Append('\n');
                }
                t.Append('\n');
            }
        t.Append("You get this because you are a recipient of the scheduled report \"").Append(Name(s)).Append("\". Unsubscribe: ").Append(s.UnsubscribeUrl).Append('\n');
        return t.ToString();
    }

    private static string Name(Spec s) => s.ScheduleName;

    private static string Html(ReportModel m, Spec s, string generated)
    {
        var h = new StringBuilder(4096);
        h.Append($"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>{E(m.Title)}</title></head>");
        h.Append($"<body style=\"margin:0;padding:0;background:{Panel};color:{Label};font-family:{Font};font-size:14px;line-height:1.45\">");
        h.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse\"><tr><td align=\"center\" style=\"padding:16px\">");
        h.Append("<table role=\"presentation\" width=\"640\" cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse;max-width:640px;width:100%\"><tr><td>");
        h.Append($"<h1 style=\"font-size:20px;margin:0 0 4px\">{E(m.Title)}</h1>");
        h.Append($"<p style=\"margin:0 0 12px;color:{Secondary};font-size:13px\">{E(m.Workspace)} · generated {E(generated)} for {E(m.GeneratedBy)} · {E(m.Ref)}</p>");
        h.Append($"<p style=\"margin:0 0 12px\"><strong>{E(Lead(m, s))}</strong></p>");
        h.Append($"<p style=\"margin:0 0 4px;font-size:12px;color:{Secondary};text-transform:uppercase\">Filters</p>");
        if (m.Filters.Count == 0) h.Append($"<p style=\"margin:0 0 16px;font-size:13px\">None: every row the owner of this schedule may read</p>");
        else
        {
            h.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse;margin:0 0 16px;font-size:13px\">");
            foreach (var f in m.Filters) h.Append($"<tr><td style=\"padding:1px 12px 1px 0;color:{Secondary}\">{E(f.Name)}</td><td style=\"padding:1px 0\">{E(f.Value)}</td></tr>");
            h.Append("</table>");
        }
        if (s.Format == "Html" && m.RowCount > 0)
            foreach (var sec in m.Sections)
            {
                h.Append($"<h2 style=\"font-size:16px;margin:16px 0 4px\">{E(sec.Title)}</h2>");
                if (sec.Note is not null) h.Append($"<p style=\"margin:0 0 4px;font-size:13px;color:{Secondary}\">{E(sec.Note)}</p>");
                if (sec.Totals.Count > 0) h.Append($"<p style=\"margin:0 0 6px;font-size:13px\">{string.Join(" · ", sec.Totals.Select(t => $"{E(t.Label)}: <strong>{E(t.Value)}</strong>"))}</p>");
                if (sec.Rows.Count == 0) { h.Append($"<p style=\"margin:0 0 8px;font-size:13px;color:{Secondary}\">No rows.</p>"); continue; }
                h.Append($"<table cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse;width:100%;font-size:12px\"><thead><tr>");
                foreach (var c in sec.Columns) h.Append($"<th scope=\"col\" align=\"{(c.Numeric ? "right" : "left")}\" style=\"padding:4px 6px;border-bottom:2px solid {Rule};text-align:{(c.Numeric ? "right" : "left")}\">{E(c.Header)}</th>");
                h.Append("</tr></thead><tbody>");
                foreach (var r in sec.Rows.Take(s.RowCap))
                {
                    h.Append("<tr>");
                    for (var i = 0; i < sec.Columns.Count; i++) h.Append($"<td align=\"{(sec.Columns[i].Numeric ? "right" : "left")}\" style=\"padding:4px 6px;border-bottom:1px solid {Rule};vertical-align:top\">{E(i < r.Length ? r[i] : "")}</td>");
                    h.Append("</tr>");
                }
                h.Append("</tbody></table>");
                if (Cap(sec, s.RowCap) is { Length: > 0 } cap) h.Append($"<p style=\"margin:6px 0 0;font-size:12px;color:{Secondary}\">{E(cap)}</p>");
            }
        h.Append($"<p style=\"margin:24px 0 0;padding-top:12px;border-top:1px solid {Rule};font-size:12px;color:{Secondary}\">You get this because you are a recipient of the scheduled report “{E(Name(s))}”. <a href=\"{E(s.UnsubscribeUrl)}\" style=\"color:{Label}\">Unsubscribe</a>.</p>");
        h.Append("</td></tr></table></td></tr></table></body></html>");
        return h.ToString();
    }
}
