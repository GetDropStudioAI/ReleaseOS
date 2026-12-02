using System.Globalization;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Exports.Documents;

public sealed record MinutesAttendee(string Name, string Role, string Response, string Attendance);
public sealed record MinutesDecision(string Decision, string By, DateTime At, string? Rationale, bool Retroactive, string Where);
public sealed record MinutesConflict(string Rule, string Summary);
public sealed record MinutesItem(int No, string Key, string Title, string ChangeType, string Status, string Risk, string RequestedBy, string? Release, DateTime? PlannedStart, DateTime? PlannedEnd,
    string? Notes, bool ConflictsChecked, string? ConflictsReason, IReadOnlyList<MinutesConflict> Conflicts, IReadOnlyList<MinutesDecision> Decisions);

/// <summary>
/// What the CAB minutes print (REOS-181): one meeting as it stands at <see cref="GeneratedAt"/>. <see cref="Ref"/> is derived from the meeting, its version and the generation time, so the same data renders the same file.
/// </summary>
public sealed record CabMinutesReport(string Ref, DateTime GeneratedAt, string GeneratedBy, DisplayClock Clock, string Workspace, string MeetingId, int MeetingVersion, string Title, string Status,
    DateTime StartsAt, DateTime EndsAt, string Chair, string? Location, string? Series, string? Minutes, IReadOnlyList<MinutesAttendee> Attendees, IReadOnlyList<MinutesItem> Items);

/// <summary>
/// The CAB minutes PDF (REOS-181): attendees, agenda items, the decisions on them with their rationale, the notes and comments, the conflicts found, and the free-text minutes. Same page identity and time rule as
/// the other PDFs (D51): Letter, deterministic metadata, every instant in UTC with the display zone's reading beside it. Reuses the blocks of <see cref="TrainDocument"/>.
/// </summary>
public sealed class CabMinutesDocument(CabMinutesReport report, ExportOptions options) : IDocument
{
    private CabMinutesReport R { get; } = report;
    private PdfFmt F { get; } = new(report.Clock);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const string DocumentName = "CAB minutes";

    public DocumentMetadata GetMetadata() => new()
    {
        Title = $"{DocumentName}: {R.Title}",
        Author = R.GeneratedBy,
        Subject = $"{R.Ref} for the CAB meeting {R.Title} (version {R.MeetingVersion}) in workspace {R.Workspace}",
        Creator = "ReleaseOS",
        Producer = "ReleaseOS (QuestPDF)",
        Language = "en-US",
        CreationDate = new DateTimeOffset(DateTime.SpecifyKind(R.GeneratedAt, DateTimeKind.Utc)),
        ModifiedDate = new DateTimeOffset(DateTime.SpecifyKind(R.GeneratedAt, DateTimeKind.Utc)),
    };

    public DocumentSettings GetSettings() => options.TryPdfA(out var level) is null && level is not null ? PdfASettings.Apply(new DocumentSettings(), level) : DocumentSettings.Default;

    public void Compose(IDocumentContainer container) =>
        container.Page(page =>
        {
            page.Size(PageSizes.Letter);
            page.MarginTop(39); page.MarginBottom(30); page.MarginHorizontal(42);
            page.PageColor(Colors.White);
            page.DefaultTextStyle(x => x.FontFamily(PdfStyle.SansFamilies).FontSize(PdfStyle.Body).FontColor(PdfStyle.Ink).LineHeight(1.4f));
            page.Header().PaddingBottom(10.5f).Element(Header);
            page.Content().Element(c => c.Column(col => { col.Spacing(10.5f); Body(col); }));
            page.Footer().Element(Footer);
        });

    private void Header(IContainer c) =>
        c.BorderBottom(1.5f).BorderColor(PdfStyle.Ink).PaddingBottom(4.5f).Row(r =>
        {
            r.RelativeItem().Text(t => { t.Span(DocumentName).SemiBold(); t.Span($" · {R.Workspace}").FontColor(PdfStyle.Quiet); });
            r.AutoItem().Text($"{R.Ref} · generated {F.Stamp(R.GeneratedAt)} by {R.GeneratedBy}").FontFamily(PdfStyle.MonoFamilies).FontSize(PdfStyle.MonoSize).FontColor(PdfStyle.Quiet);
        });

    private void Footer(IContainer c) =>
        c.BorderTop(0.75f).BorderColor(PdfStyle.Hair).PaddingTop(4.5f).Row(r =>
        {
            r.RelativeItem().Text($"{R.Ref} · generated {F.Stamp(R.GeneratedAt)} by {R.GeneratedBy} · meeting {R.Title} ({R.Workspace}) version {R.MeetingVersion}")
                .FontFamily(PdfStyle.MonoFamilies).FontSize(PdfStyle.MonoSize).FontColor(PdfStyle.Quiet);
            r.AutoItem().Text(t =>
            {
                t.DefaultTextStyle(x => x.FontFamily(PdfStyle.MonoFamilies).FontSize(PdfStyle.MonoSize).FontColor(PdfStyle.Quiet));
                t.Span("Page "); t.CurrentPageNumber(); t.Span(" of "); t.TotalPages();
            });
        });

    private static string Dash(string? s) => string.IsNullOrWhiteSpace(s) ? "—" : s.Trim();

    private Cell At(DateTime t) => Cell.M(F.Stamp(t));

    private Cell Window(DateTime? s, DateTime? e) => s is { } a && e is { } b ? Cell.M($"{F.Day(a)} {F.Span(a, b)}") : Cell.Q("no planned window");

    private void Body(ColumnDescriptor col)
    {
        col.Item().Column(c =>
        {
            c.Item().Text(R.Title).FontSize(18f).SemiBold().LetterSpacing(-0.02f);
            c.Item().Text(t => { t.DefaultTextStyle(x => x.FontColor(PdfStyle.Quiet)); t.Span($"{DocumentName} · status {R.Status} · chair {R.Chair}"); });
        });

        TrainDocument.Section(col, "Meeting", c => TrainDocument.KeyVal(c,
        [
            ("Starts", At(R.StartsAt)),
            ("Ends", At(R.EndsAt)),
            ("Window", Cell.M($"{F.Day(R.StartsAt)} {F.Span(R.StartsAt, R.EndsAt)}")),
            ("Chair", R.Chair),
            ("Location", Dash(R.Location)),
            ("Series", Dash(R.Series)),
            ("Agenda items", Cell.M(R.Items.Count.ToString(Inv))),
        ]), "Times are UTC; the display zone's reading follows in brackets (D51).");

        TrainDocument.Section(col, "Attendees", c =>
        {
            if (R.Attendees.Count == 0) { TrainDocument.Empty(c, "Nobody is on the roll."); return; }
            TrainDocument.Grid(c, [new("Name", 2f), new("Role", 1f), new("Answered the invitation", 1.4f), new("Attendance", 1f)],
                R.Attendees.Select(a => new Cell[] { a.Name, a.Role, a.Response, a.Attendance }));
        }, $"{R.Attendees.Count(a => a.Attendance == "Attended")} of {R.Attendees.Count} attended.");

        var decided = R.Items.SelectMany(i => i.Decisions).Where(d => d.Where == "This meeting").ToList();
        TrainDocument.Section(col, "Decisions at this meeting", c =>
        {
            if (decided.Count == 0) { TrainDocument.Empty(c, "No decision was recorded at this meeting."); return; }
            TrainDocument.Grid(c, [new("Decision", 1f), new("Count", 0.6f)],
                new[] { "Approved", "Rejected", "Deferred" }.Select(k => new Cell[] { k, Cell.M(decided.Count(d => d.Decision == k).ToString(Inv)) }));
        });

        foreach (var item in R.Items)
        {
            TrainDocument.Section(col, $"{item.No}. {item.Key} {TrainDocument.Clip(item.Title, 80)}", c => c.Column(cc =>
            {
                cc.Spacing(4);
                cc.Item().Element(x => TrainDocument.KeyVal(x,
                [
                    ("Type", item.ChangeType),
                    ("Status", item.Status),
                    ("Risk", item.Risk),
                    ("Requested by", item.RequestedBy),
                    ("Release", Dash(item.Release)),
                    ("Planned window", Window(item.PlannedStart, item.PlannedEnd)),
                    ("Notes", Dash(item.Notes)),
                ]));
                cc.Item().Text("Conflicts").SemiBold();
                cc.Item().Element(x =>
                {
                    if (!item.ConflictsChecked) TrainDocument.Empty(x, item.ConflictsReason ?? "Not checked.");
                    else if (item.Conflicts.Count == 0) TrainDocument.Empty(x, "No conflict found.");
                    else TrainDocument.Grid(x, [new("Rule", 1.4f), new("What was found", 3f)], item.Conflicts.Select(k => new Cell[] { k.Rule, k.Summary }));
                });
                cc.Item().Text("Decisions and comments").SemiBold();
                cc.Item().Element(x =>
                {
                    if (item.Decisions.Count == 0) TrainDocument.Empty(x, "No decision recorded yet.");
                    else TrainDocument.Grid(x, [new("Decision", 0.9f), new("By", 1.2f), new("At (UTC)", 1.8f), new("Where", 1.1f), new("Rationale", 2.4f)],
                        item.Decisions.Select(d => new Cell[] { d.Retroactive ? $"{d.Decision} (retroactive review)" : d.Decision, d.By, At(d.At), d.Where, Dash(d.Rationale) }));
                });
            }));
        }
        if (R.Items.Count == 0) TrainDocument.Section(col, "Agenda", c => TrainDocument.Empty(c, "The agenda is empty."));

        TrainDocument.Section(col, "Minutes", c => { if (string.IsNullOrWhiteSpace(R.Minutes)) TrainDocument.Empty(c, "No minutes were written."); else c.Text(R.Minutes.Trim()); },
            "Conflicts are derived when this file is generated (a change that has moved on is not checked again); decisions are immutable records.");
    }
}
