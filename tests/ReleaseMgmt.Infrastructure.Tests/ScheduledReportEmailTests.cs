using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Exports.Reports;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>REOS-217: the mail of a scheduled report is a pure function of the report: capped lists say so, an empty report says so, an attachment is named, the hash vouches for the file too, and nothing in it is a script or a remote file.</summary>
public class ScheduledReportEmailTests
{
    private static readonly TimeZoneInfo Chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
    private static readonly DateTime At = new(2026, 12, 14, 14, 0, 0, DateTimeKind.Utc);

    private static ReportModel Model(int rows) => new("gates", "Gate board", "Default", At, "Rita <RTE>", [new ReportFilter("Status", "Gated")],
        [new ReportSection("gates", "Gates across releases", [new ReportColumn("Gate"), new ReportColumn("Overdue days", true)], [.. Enumerable.Range(0, rows).Select(i => new[] { $"Gate <{i}>", i.ToString() })], [new ReportTotal("Rows", rows.ToString())])]);

    private static ScheduledReportEmail.Spec Spec(string format = "Html", int cap = 200, AttachmentNote? note = null, bool test = false) =>
        new("Gate status", "Weekly gates", format, Chicago, "https://r.example/u?t=" + ScheduledReportEmail.SampleUnsubscribe, note, cap, test);

    [Fact]
    public void An_html_report_puts_its_rows_in_the_body_escaped_with_utc_and_local_time_and_an_unsubscribe_link()
    {
        var r = ScheduledReportEmail.Render(Model(3), Spec());
        Assert.Equal("Gate status (2026-12-14)", r.Subject);
        Assert.Contains("Gate &lt;1&gt;", r.Html); Assert.DoesNotContain("<Gate", r.Html);
        Assert.Contains("Rita &lt;RTE&gt;", r.Html);
        Assert.Contains("2026-12-14 14:00 UTC (2026-12-14 08:00 America/Chicago)", r.Text);
        Assert.Contains("Unsubscribe", r.Html); Assert.Contains(ScheduledReportEmail.SampleUnsubscribe, r.Text);
        Assert.DoesNotContain("<script", r.Html, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("src=", r.Html); Assert.DoesNotContain("<link", r.Html);
        Assert.Contains("3 rows.", r.Text);
    }

    [Fact]
    public void A_list_cut_to_fit_says_how_many_rows_are_shown_of_how_many_there_are()
    {
        var r = ScheduledReportEmail.Render(Model(30), Spec(cap: 10));
        Assert.Contains("Showing the first 10 of 30 rows", r.Text);
        Assert.Contains("Showing the first 10 of 30 rows", r.Html);
        Assert.DoesNotContain("Gate &lt;11&gt;", r.Html);
        Assert.DoesNotContain("Showing the first", ScheduledReportEmail.Render(Model(5), Spec(cap: 10)).Text);
    }

    [Fact]
    public void A_report_with_no_rows_says_so_and_a_test_says_what_a_scheduled_copy_would_do()
    {
        Assert.Contains("This report has no rows.", ScheduledReportEmail.Render(Model(0), Spec()).Text);
        Assert.Contains("a scheduled copy would not be sent", ScheduledReportEmail.Render(Model(0), Spec(test: true)).Text);
    }

    [Fact]
    public void An_attachment_is_named_with_its_size_and_hash_and_the_hash_of_the_mail_covers_the_file()
    {
        var note = new AttachmentNote("gates-20261214.csv", 2048, new string('a', 64));
        var a = ScheduledReportEmail.Render(Model(3), Spec("Csv", note: note));
        Assert.Contains("attached as gates-20261214.csv (2.0 KB; SHA-256 aaaaaaaaaaaa…)", a.Text);
        Assert.DoesNotContain("Gate &lt;1&gt;", a.Html);   // the rows are in the file, not the body
        var b = ScheduledReportEmail.Render(Model(3), Spec("Csv", note: note with { Sha256 = new string('b', 64) }));
        Assert.NotEqual(a.Hash(), b.Hash());
        Assert.Equal(a.Hash(), ScheduledReportEmail.Render(Model(3), Spec("Csv", note: note)).Hash());   // the same input is the same mail, byte for byte
    }
}
