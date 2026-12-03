using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Exports.Reports;

public sealed record ReportExportRecord(string JobId, string Sha256, long SizeBytes);

/// <summary>
/// REOS-213: records a report export that was just rendered: who, which report, the filters, the format, the row count and the SHA-256 of the exact bytes handed over. The record is an
/// <c>ExportJobs</c> row (Done, no stored file: these are produced for the request and not kept, so retention has nothing to delete) and one <c>AuditEvents</c> row (<c>ExportJob</c>/<c>ReportExport</c>),
/// written in ONE transaction. The schema's <c>ExportJobs.Kind</c> has no value for a report, so the row says <c>Csv</c> whatever the format and the real format is in <c>Parameters.format</c> and in the file
/// name (no schema change in this story; docs/QUESTIONS.md). The job list of the release screen only shows the PDF kinds, so these rows do not appear there. The caller does not hand out the file when this fails.
/// </summary>
public sealed class ReportExportService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    public const string JobKind = "Csv", EntityType = "ExportJob", Action = "ReportExport";

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public Task<ServiceResult<ReportExportRecord>> RecordAsync(ReportModel model, string format, string contentType, string fileName, byte[] bytes, string? section, long rows, string? trainId, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var id = Ids.New();
            var sha = Sha256Hex(bytes);
            var now = Now;
            var filters = model.Filters.Select(f => new { name = f.Name, value = f.Value }).ToList();
            var parameters = JsonSerializer.Serialize(new { format, contentType, sizeBytes = (long)bytes.Length, report = model.Key, section, rows, filters, kindNote = "report export; Kind is Csv for every format (no schema change)" }, Json);
            string? release = trainId is not null && await db.Set<ReleaseTrains>().AnyAsync(t => t.Id == trainId, ct) ? trainId : null;
            db.Set<ExportJobs>().Add(new ExportJobs
            {
                Id = id, Kind = JobKind, ReleaseTrainId = release, Parameters = parameters, FileName = fileName, Sha256 = sha, StoragePath = null, RequestedByUserId = actor.UserId, CreatedAt = now, CompletedAt = now, Status = "Done",
            });
            var a = Audit(db, actor, null, EntityType, id, Action, null, new { report = model.Key, title = model.Title, format, section, filters, rows, sha256 = sha, sizeBytes = bytes.Length, fileName, workspace = model.Workspace });
            a.ReleaseTrainId = release;   // filed under the release without a TrainChanged hint: nothing about the release changed
            await db.SaveChangesAsync(ct);
            return ServiceResult<ReportExportRecord>.Ok(new(id, sha, bytes.Length));
        }, ct);
}
