using ReleaseMgmt.Infrastructure.Exchange;

namespace ReleaseMgmt.Infrastructure.Exports.Reports;

/// <summary>
/// CSV of one section: header row, then the rows exactly as the report holds them, written by the same Sep writer as every grid export (RFC 4180, CRLF, UTF-8 with BOM, every text cell through
/// <see cref="ReleaseMgmt.Domain.Exchange.CsvSafety.Escape"/> against formula injection). Instants are ISO-8601 UTC and their headers say "(UTC)".
/// </summary>
public static class ReportCsv
{
    public static byte[] Write(ReportSection s) =>
        GridFiles.ToCsv(new GridTable(s.Key, s.Title, [.. s.Columns.Select(c => c.Header)], [.. s.Columns.Select(_ => false)], s.Rows, s.Rows.Count, false));
}
