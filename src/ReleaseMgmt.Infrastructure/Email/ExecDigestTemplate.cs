using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Infrastructure.Email;

public sealed record RenderedDigest(string Subject, string Text, string Html)
{
    /// <summary>SHA-256 (lower-case hex) of the subject, the text and the HTML, in that order with a line feed between: what the audit row and the log hold.</summary>
    public string Hash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Subject + "\n" + Text + "\n" + Html)));
}

/// <summary>
/// REOS-214 (D61): the executive digest as mail. A pure function of the model: the preview, the stored copy and every recipient's message come from the same call, so they cannot differ; a recipient's copy differs from the
/// preview only where the unsubscribe address is. Built to render in Outlook (Word engine), Gmail and Apple Mail: tables for layout, every style inline, no flex or grid, no style block, no external CSS, no remote image, no tracking
/// pixel and no script. Status is a word and a shape, never colour alone. The colours are hex values copied from the light tokens (<c>docs/ui/tokens.css</c>), because a mail client has no CSS variables.
/// </summary>
public static class ExecDigestTemplate
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    // light-theme token values (--label, --secondary, --separator, --panel, --ok, --warn, --bad, --accent)
    private const string Label = "#1d1d1f", Secondary = "#6e6e73", Rule = "#e5e5ea", Panel = "#fbfbfd", Ok = "#1e7b34", Warn = "#a14d00", Bad = "#c4161c", Accent = "#0a64d8";
    private const string Font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";
    public const string SampleUnsubscribe = "unsubscribe-link-of-each-recipient";

    public static string Subject(string subject, DateTime generatedUtc) =>
        Clean($"{subject.Trim()} ({DateTime.SpecifyKind(generatedUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd", Inv)})");

    public static RenderedDigest Render(DigestModel m, string subject, TimeZoneInfo zone, string unsubscribeUrl)
    {
        var generated = EmailTemplates.When(m.GeneratedAtUtc, zone);
        var from = DateTime.SpecifyKind(m.WeekFromUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm", Inv) + " UTC";
        return new RenderedDigest(Subject(subject, m.GeneratedAtUtc), Text(m, generated, from, unsubscribeUrl), Html(m, generated, from, unsubscribeUrl));
    }

    // ---- words shared by the text and the HTML ----------------------------------------------------------------------------------------

    public static string HeadlineWords(DigestHeadline h) =>
        h.InFlight == 0 ? "No releases are in flight."
        : $"{Plural(h.InFlight, "release")} in flight: {h.OnTrack} On track, {h.AtRisk} At risk, {h.OffTrack} Off track.";

    public static string ChangeWords(DigestHeadline h)
    {
        if (h.PreviousAt is not { } at || h.PreviousOnTrack is null) return "Week on week: –, there is no earlier digest to compare with.";
        string D(string label, int now, int before) { var d = now - before; return $"{label} {(d > 0 ? "+" : d < 0 ? "−" : "±")}{Math.Abs(d)}"; }
        return $"Week on week (since the digest of {at.ToString("yyyy-MM-dd", Inv)}): {D("On track", h.OnTrack, h.PreviousOnTrack ?? 0)}, {D("At risk", h.AtRisk, h.PreviousAtRisk ?? 0)}, {D("Off track", h.OffTrack, h.PreviousOffTrack ?? 0)}.";
    }

    public static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";
    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", Inv);
    private static string Pct(DigestFigure f) => f.Value is { } v ? v.ToString("0.0", Inv) + "%" : "–";
    private static string Num(DigestFigure f) => f.Value is { } v ? v.ToString("0.##", Inv) : "–";
    private static string CycleText(DigestFigure? f) => f is null ? "–" : (f.Has ? Num(f) + " hours" : "–" + Why(f));
    private static string FirstPassText(DigestFigure? f) => f is null ? "–" : (f.Has ? Pct(f) : "–" + Why(f));
    /// <summary>REOS-215: the two gate-analytics lines of the text mail; absent when the digest carries neither.</summary>
    private static string GateFigures(DigestGates g) => g.MedianCycle is null && g.FirstPass is null ? ""
        : $"Median gate cycle time, last 28 days: {CycleText(g.MedianCycle)}\nGates passed first time, last 28 days: {FirstPassText(g.FirstPass)}\n";
    private static string Why(DigestFigure f) => f.Has || f.Why is null ? "" : " (" + f.Why + ")";
    /// <summary>REOS-216: a slipped milestone says by how many days it moved and from when; one that only ran past its date keeps the old wording.</summary>
    public static string SlippedWords(DigestMilestoneLine x)
    {
        var late = x.DaysLate is > 0 ? $"{Plural(x.DaysLate.Value, "day")} late" : null;
        if (x.SlipDays is not > 0) return $"{x.Milestone} ({x.Release}), {late ?? $"{Plural(0, "day")} late"}";
        var moved = $"slipped {Plural(x.SlipDays.Value, "day")} (was due {Day(x.WasDueOn ?? x.DueOn)}{(late is null ? $", now due {Day(x.DueOn)}" : "")})";
        return $"{x.Milestone} ({x.Release}), {moved}{(late is null ? "" : $", {late}")}";
    }


    private static string FailureWords(DigestDelivery d)
    {
        var now = d.ChangeFailureThisWeek.Has ? $"{Pct(d.ChangeFailureThisWeek)} of {Plural(d.ReleasesFinishedThisWeek, "release")} this week" : $"– this week{Why(d.ChangeFailureThisWeek)}";
        var trend = d.ChangeFailureTrend.Has ? $"{Pct(d.ChangeFailureTrend)} of {Plural(d.ReleasesFinishedTrend, "release")} in the four weeks before" : $"– in the four weeks before{Why(d.ChangeFailureTrend)}";
        return $"{now}; {trend}";
    }

    private static string CountVsAverage(DigestFigure now, DigestFigure avg, string noun)
    {
        var a = now.Has ? $"{Num(now)} {noun} this week" : $"– {noun} this week{Why(now)}";
        var b = avg.Has ? $"{Num(avg)} a week over the four weeks before" : $"– over the four weeks before{Why(avg)}";
        return $"{a}; {b}";
    }

    // ---- plain text -------------------------------------------------------------------------------------------------------------------

    private static string Text(DigestModel m, string generated, string from, string unsubscribe)
    {
        var t = new StringBuilder();
        t.Append("WEEKLY RELEASE STATUS\n").Append(string.Join(", ", m.Workspaces)).Append('\n').Append("Week from ").Append(from).Append(" to ").Append(generated).Append("\n\n");
        t.Append(HeadlineWords(m.Headline)).Append('\n').Append(ChangeWords(m.Headline)).Append("\n\n");
        if (m.NoDataReason is { } nothing) t.Append("NOTHING TO REPORT: ").Append(nothing).Append("\n\n");

        t.Append("RELEASES IN THE NEXT 30 DAYS\n");
        if (m.Releases.Count == 0) t.Append("None is due in the next 30 days.\n");
        foreach (var r in m.Releases)
            t.Append("- ").Append(ExecDigestHealth.Shape(r.Health)).Append(' ').Append(r.Health).Append(": ").Append(r.Name).Append(" (").Append(r.Key).Append("), target ").Append(Day(r.Target)).Append(r.Overdue ? " (past)" : "")
                .Append(", ").Append(r.Status).Append(", owner ").Append(r.Owner).Append("\n    ").Append(r.Reason).Append('\n');
        if (m.ReleasesNotShown > 0) t.Append("- and ").Append(m.ReleasesNotShown).Append(" more in the portfolio\n");

        t.Append("\nGATES\n");
        t.Append("Passed this week: ").Append(m.Gates.PassedThisWeek).Append("\nDue next week: ").Append(m.Gates.DueNextWeekCount).Append(Lines(m.Gates.DueNextWeek, m.Gates.DueNextWeekCount, g => $"{g.Gate} ({g.Release}), due {Day(g.DueOn!.Value)}"))
            .Append("Overdue: ").Append(m.Gates.OverdueCount).Append(Lines(m.Gates.Overdue, m.Gates.OverdueCount, g => $"{g.Gate} ({g.Release}), was due {Day(g.DueOn!.Value)}"))
            .Append("Waivers granted this week: ").Append(m.Gates.WaiversGranted).Append('\n')
            .Append(GateFigures(m.Gates));

        t.Append("\nMILESTONES\n");
        t.Append("Hit this week: ").Append(m.Milestones.HitThisWeek).Append("\nSlipped: ").Append(m.Milestones.SlippedCount).Append(Lines(m.Milestones.Slipped, m.Milestones.SlippedCount, x => SlippedWords(x)))
            .Append("Due next week: ").Append(m.Milestones.DueNextWeekCount).Append(Lines(m.Milestones.DueNextWeek, m.Milestones.DueNextWeekCount, x => $"{x.Milestone} ({x.Release}), due {Day(x.DueOn)}"));

        t.Append("\nDELIVERY HEALTH\n");
        t.Append("Change failure rate: ").Append(FailureWords(m.Delivery)).Append('\n');
        t.Append("Rollbacks: ").Append(CountVsAverage(m.Delivery.RollbacksThisWeek, m.Delivery.RollbacksWeeklyAverage, "rolled back")).Append('\n');
        t.Append("Deployments: ").Append(CountVsAverage(m.Delivery.DeploymentsThisWeek, m.Delivery.DeploymentsWeeklyAverage, "deployments")).Append('\n');

        t.Append("\nDECISIONS NEEDED\n");
        if (m.Decisions.Count == 0) t.Append("None. Nothing is waiting for a decision.\n");
        foreach (var d in m.Decisions) t.Append("- ").Append(d.Title).Append(": ").Append(d.Detail).Append(" (").Append(d.Release).Append("), due ").Append(d.DueAtUtc).Append(d.ActionBy is { } by ? ", for " + by : "").Append('\n');
        if (m.DecisionsNotShown > 0) t.Append("- and ").Append(m.DecisionsNotShown).Append(" more in the portfolio\n");

        t.Append('\n').Append(ExecDigestHealth.Rule).Append("\nAll times are UTC.\n");
        if (m.DataQuality is { } dq) t.Append(dq).Append('\n');
        if (m.PortfolioLink is { } link) t.Append("\nOpen the live portfolio: ").Append(link).Append('\n');
        t.Append("\nYou get this because an administrator added you to the executive digest.\nUnsubscribe: ").Append(unsubscribe).Append('\n');
        return t.ToString();
    }

    private static string Lines<T>(IReadOnlyList<T> shown, int total, Func<T, string> line)
    {
        var s = new StringBuilder("\n");
        foreach (var x in shown) s.Append("  - ").Append(line(x)).Append('\n');
        if (total > shown.Count) s.Append("  - and ").Append(total - shown.Count).Append(" more\n");
        return s.ToString();
    }

    // ---- HTML -------------------------------------------------------------------------------------------------------------------------

    private static string Html(DigestModel m, string generated, string from, string unsubscribe)
    {
        var h = new StringBuilder();
        h.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Weekly release status</title></head>");
        h.Append("<body style=\"margin:0;padding:0;background:#ffffff;color:").Append(Label).Append(";font-family:").Append(Font).Append(";font-size:14px;line-height:1.45\">");
        h.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"background:#ffffff\"><tr><td align=\"center\" style=\"padding:16px\">");
        h.Append("<table role=\"presentation\" width=\"600\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"width:100%;max-width:600px\">");

        Row(h, $"<div style=\"font-size:22px;font-weight:600;color:{Label}\">Weekly release status</div><div style=\"color:{Secondary};font-size:12px;padding-top:4px\">{E(string.Join(", ", m.Workspaces))} · week from {E(from)} to {E(generated)}</div>", "0 0 12px 0");
        Row(h, $"<div style=\"font-size:16px;font-weight:600\">{E(HeadlineWords(m.Headline))}</div><div style=\"color:{Secondary};padding-top:4px\">{E(ChangeWords(m.Headline))}</div>", "12px 12px 12px 12px", $"background:{Panel};border:1px solid {Rule}");

        if (m.NoDataReason is { } nothing) Row(h, $"<strong>Nothing to report.</strong> {E(nothing)}", "12px 0 0 0");
        Heading(h, "Releases in the next 30 days");
        if (m.Releases.Count == 0) Row(h, $"<span style=\"color:{Secondary}\">None is due in the next 30 days.</span>", "0 0 4px 0");
        foreach (var r in m.Releases)
        {
            var color = r.Health == ExecDigestHealth.OffTrack ? Bad : r.Health == ExecDigestHealth.AtRisk ? Warn : Ok;
            h.Append("<tr><td style=\"padding:8px 0;border-top:1px solid ").Append(Rule).Append("\"><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\">");
            h.Append("<tr><td width=\"110\" valign=\"top\" style=\"font-weight:600;color:").Append(color).Append(";padding-right:8px\">").Append(ExecDigestHealth.Shape(r.Health)).Append(' ').Append(E(r.Health)).Append("</td>");
            h.Append("<td valign=\"top\" style=\"font-weight:600\">").Append(r.Link is { } l && Safe(l) ? $"<a href=\"{E(l)}\" style=\"color:{Accent};text-decoration:underline\">{E(r.Name)}</a>" : E(r.Name)).Append(" <span style=\"font-weight:400;color:").Append(Secondary).Append("\">").Append(E(r.Key)).Append("</span></td>");
            h.Append("<td valign=\"top\" align=\"right\" style=\"white-space:nowrap;color:").Append(Secondary).Append("\">").Append(E(r.Status)).Append(" · target ").Append(Day(r.Target)).Append(r.Overdue ? " (past)" : "").Append("</td></tr>");
            h.Append("<tr><td></td><td colspan=\"2\" style=\"padding-top:2px\">").Append(E(r.Reason)).Append(" <span style=\"color:").Append(Secondary).Append("\">Owner: ").Append(E(r.Owner)).Append("</span></td></tr></table></td></tr>");
        }
        if (m.ReleasesNotShown > 0) Row(h, $"<span style=\"color:{Secondary}\">and {m.ReleasesNotShown} more in the portfolio.</span>", "4px 0 0 0");

        Heading(h, "Gates");
        var facts = new List<(string, string)> { ("Passed this week", m.Gates.PassedThisWeek.ToString(Inv)), ("Waivers granted this week", m.Gates.WaiversGranted.ToString(Inv)) };
        if (m.Gates.MedianCycle is not null || m.Gates.FirstPass is not null) { facts.Add(("Median gate cycle time, 28 days", CycleText(m.Gates.MedianCycle))); facts.Add(("Gates passed first time, 28 days", FirstPassText(m.Gates.FirstPass))); }   // REOS-215
        Facts(h, [.. facts]);
        ListBlock(h, "Due next week", m.Gates.DueNextWeekCount, m.Gates.DueNextWeek, g => $"{g.Gate} ({g.Release}), due {Day(g.DueOn!.Value)}");
        ListBlock(h, "Overdue", m.Gates.OverdueCount, m.Gates.Overdue, g => $"{g.Gate} ({g.Release}), was due {Day(g.DueOn!.Value)}");

        Heading(h, "Milestones");
        Facts(h, ("Hit this week", m.Milestones.HitThisWeek.ToString(Inv)));
        ListBlock(h, "Slipped", m.Milestones.SlippedCount, m.Milestones.Slipped, x => SlippedWords(x));
        ListBlock(h, "Due next week", m.Milestones.DueNextWeekCount, m.Milestones.DueNextWeek, x => $"{x.Milestone} ({x.Release}), due {Day(x.DueOn)}");

        Heading(h, "Delivery health");
        Facts(h, ("Change failure rate", FailureWords(m.Delivery)), ("Rollbacks", CountVsAverage(m.Delivery.RollbacksThisWeek, m.Delivery.RollbacksWeeklyAverage, "rolled back")),
            ("Deployments", CountVsAverage(m.Delivery.DeploymentsThisWeek, m.Delivery.DeploymentsWeeklyAverage, "deployments")));

        Heading(h, "Decisions needed");
        if (m.Decisions.Count == 0) Row(h, $"<span style=\"color:{Secondary}\">None. Nothing is waiting for a decision.</span>", "0 0 4px 0");
        foreach (var d in m.Decisions)
            Row(h, $"<span style=\"font-weight:600\">{E(d.Title)}</span>: {E(d.Detail)} <span style=\"color:{Secondary}\">({E(d.Release)}), due {E(d.DueAtUtc)}{(d.ActionBy is { } by ? ", for " + E(by) : "")}</span>", "4px 0 4px 0", $"border-top:1px solid {Rule}");
        if (m.DecisionsNotShown > 0) Row(h, $"<span style=\"color:{Secondary}\">and {m.DecisionsNotShown} more in the portfolio.</span>", "4px 0 0 0");

        if (m.PortfolioLink is { } link && Safe(link))
            Row(h, $"<a href=\"{E(link)}\" style=\"color:{Accent};font-weight:600;text-decoration:underline\">Open the live portfolio</a>", "16px 0 0 0");
        Row(h, $"{E(ExecDigestHealth.Rule)} All times are UTC.", "12px 0 0 0", $"color:{Secondary};font-size:12px");
        if (m.DataQuality is { } dq) Row(h, E(dq), "4px 0 0 0", $"color:{Secondary};font-size:12px");
        Row(h, $"You get this because an administrator added you to the executive digest. <a href=\"{E(unsubscribe)}\" style=\"color:{Accent};text-decoration:underline\">Unsubscribe</a>", "8px 0 0 0", $"color:{Secondary};font-size:12px");
        h.Append("</table></td></tr></table></body></html>");
        return h.ToString();
    }

    private static void Row(StringBuilder h, string inner, string padding, string? style = null) =>
        h.Append("<tr><td style=\"padding:").Append(padding).Append(style is null ? "" : ";" + style).Append("\">").Append(inner).Append("</td></tr>");

    private static void Heading(StringBuilder h, string text) =>
        h.Append("<tr><td style=\"padding:20px 0 6px 0;font-size:15px;font-weight:600;color:").Append(Label).Append("\">").Append(E(text)).Append("</td></tr>");

    private static void Facts(StringBuilder h, params (string Label, string Value)[] facts)
    {
        h.Append("<tr><td><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\">");
        foreach (var (l, v) in facts)
            h.Append("<tr><td width=\"170\" valign=\"top\" style=\"padding:3px 8px 3px 0;color:").Append(Secondary).Append("\">").Append(E(l)).Append("</td><td valign=\"top\" style=\"padding:3px 0\">").Append(E(v)).Append("</td></tr>");
        h.Append("</table></td></tr>");
    }

    private static void ListBlock<T>(StringBuilder h, string label, int total, IReadOnlyList<T> shown, Func<T, string> line)
    {
        var inner = new StringBuilder($"<span style=\"color:{Secondary}\">{E(label)}: </span><strong>{total}</strong>");
        foreach (var x in shown) inner.Append("<br>&nbsp;&nbsp;– ").Append(E(line(x)));
        if (total > shown.Count) inner.Append("<br>&nbsp;&nbsp;– and ").Append(total - shown.Count).Append(" more");
        Row(h, inner.ToString(), "3px 0 3px 0");
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);
    private static string Clean(string s) => s.Replace('\r', ' ').Replace('\n', ' ').Trim() is { Length: > 200 } t ? t[..200] : s.Replace('\r', ' ').Replace('\n', ' ').Trim();
    private static bool Safe(string link) => Uri.TryCreate(link, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";
}
