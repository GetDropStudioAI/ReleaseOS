using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using ReleaseMgmt.Infrastructure.Exports.Html;
using ReleaseMgmt.Infrastructure.Exports.Reports;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Exports.Documents;

/// <summary>
/// REOS-213: the PDF of any <see cref="ReportModel"/>, through the same QuestPDF pipeline and page identity as the other PDFs (Letter, deterministic metadata, header with the document name and
/// reference, footer with the stamp and page n of m, D51 times: UTC with the display zone beside it). Tables repeat their header row on each page; charts are the same SVG the HTML file draws.
/// </summary>
public sealed class ReportPdfDocument(ReportModel model, DisplayClock clock, ExportOptions options) : IDocument
{
    private readonly PdfFmt _f = new(clock);
    private static readonly ChartColors Colors2 = new("#0a64d8", PdfStyle.Ink, PdfStyle.Quiet, "#ececf0");

    public DocumentMetadata GetMetadata() => new()
    {
        Title = $"{model.Title}: {model.Workspace}", Author = model.GeneratedBy, Subject = $"{model.Ref}, {model.RowCount} rows", Creator = "ReleaseOS", Producer = "ReleaseOS (QuestPDF)", Language = "en-US",
        CreationDate = new DateTimeOffset(DateTime.SpecifyKind(model.GeneratedAt, DateTimeKind.Utc)), ModifiedDate = new DateTimeOffset(DateTime.SpecifyKind(model.GeneratedAt, DateTimeKind.Utc)),
    };

    public DocumentSettings GetSettings() => options.TryPdfA(out var level) is null && level is not null ? PdfASettings.Apply(new DocumentSettings(), level) : DocumentSettings.Default;

    public void Compose(IDocumentContainer container) =>
        container.Page(page =>
        {
            page.Size(PageSizes.Letter.Landscape());
            page.MarginTop(36); page.MarginBottom(30); page.MarginHorizontal(36);
            page.PageColor(Colors.White);
            page.DefaultTextStyle(x => x.FontFamily(PdfStyle.SansFamilies).FontSize(PdfStyle.Small).FontColor(PdfStyle.Ink).LineHeight(1.35f));
            page.Header().PaddingBottom(8).BorderBottom(1.5f).BorderColor(PdfStyle.Ink).PaddingBottom(4).Row(r =>
            {
                r.RelativeItem().Text(t => { t.Span(model.Title).SemiBold(); t.Span($" · {model.Workspace}").FontColor(PdfStyle.Quiet); });
                r.AutoItem().Text($"{model.Ref} · generated {_f.Stamp(model.GeneratedAt)} by {model.GeneratedBy}").FontFamily(PdfStyle.MonoFamilies).FontSize(PdfStyle.MonoSize).FontColor(PdfStyle.Quiet);
            });
            page.Content().Column(col =>
            {
                col.Spacing(9);
                col.Item().Text(model.Title).FontSize(17f).SemiBold();
                col.Item().Text(string.Join(" · ", model.Filters.Count == 0 ? ["Filters: none, every row you may read"] : model.Filters.Select(f => $"{f.Name}: {f.Value}")) + $" · {model.RowCount} {(model.RowCount == 1 ? "row" : "rows")}")
                    .FontColor(PdfStyle.Quiet);
                var i = 0;
                foreach (var s in model.Sections) Section(col, s, $"p{i++}");
            });
            page.Footer().BorderTop(0.75f).BorderColor(PdfStyle.Hair).PaddingTop(4).Row(r =>
            {
                r.RelativeItem().Text($"{model.Ref} · all times UTC · {model.Workspace}").FontFamily(PdfStyle.MonoFamilies).FontSize(PdfStyle.MonoSize).FontColor(PdfStyle.Quiet);
                r.AutoItem().Text(t => { t.DefaultTextStyle(x => x.FontFamily(PdfStyle.MonoFamilies).FontSize(PdfStyle.MonoSize).FontColor(PdfStyle.Quiet)); t.Span("Page "); t.CurrentPageNumber(); t.Span(" of "); t.TotalPages(); });
            });
        });

    private static void Section(ColumnDescriptor col, ReportSection s, string id)
    {
        col.Item().Column(c =>
        {
            c.Item().SectionTitle(s.Title);
            if (s.Totals.Count > 0)
                c.Item().PaddingBottom(3).Text(t => { for (var i = 0; i < s.Totals.Count; i++) { if (i > 0) t.Span("   "); t.Span(s.Totals[i].Label + " ").FontColor(PdfStyle.Quiet); t.Span(s.Totals[i].Value).SemiBold(); } });
            if (s.Note is not null) c.Item().PaddingBottom(3).Text(s.Note).FontColor(PdfStyle.Quiet);
            if (s.Chart is { Labels.Count: > 0 } chart) c.Item().PaddingBottom(4).Width(ReportChartSvg.Width * 0.75f).Svg(ReportChartSvg.Render(chart, id, Colors2));
            if (s.Rows.Count == 0) { c.Item().Text("No rows.").FontColor(PdfStyle.Quiet); return; }
            c.Item().Table(t =>
            {
                t.ColumnsDefinition(d => { foreach (var _ in s.Columns) d.RelativeColumn(); });
                t.Header(h => { foreach (var col2 in s.Columns) h.Cell().HeadText(col2.Header); });
                foreach (var r in s.Rows)
                    for (var i = 0; i < s.Columns.Count; i++)
                    {
                        var text = i < r.Length ? r[i] : "";
                        t.Cell().BodyCell().Text(text.Length == 0 ? "—" : text);
                    }
            });
        });
    }
}
