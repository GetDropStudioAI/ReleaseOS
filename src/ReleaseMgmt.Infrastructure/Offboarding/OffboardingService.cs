using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Backup;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Residency;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Offboarding;

public static class OffboardingGuards
{
    public const string Disabled = "OffboardingDisabled", DefaultTenant = "OffboardingDefaultTenant", Live = "OffboardingAlreadyOpen", NotOpen = "OffboardingNotOpen", Confirmation = "OffboardingConfirmation",
        Checklist = "OffboardingChecklist", Export = "OffboardingExport", Step = "OffboardingStep", Residency = "OffboardingResidency", NotOperator = "NotOperator", Hold = "OffboardingHold",
        RetentionNotElapsed = "RetentionNotElapsed", LegalHold = "LegalHold", NotDownloadable = "ExportNotDownloadable";
}

public static class ChecklistKeys
{
    public const string ExportComplete = "export-complete", ExportVerified = "export-verified", Integrations = "integrations-disconnected", Billing = "billing-settled",
        RetentionElapsed = "retention-elapsed", LegalHoldClear = "legal-hold-clear", DataDeleted = "data-deleted", CertificateIssued = "certificate-issued", BackupsExpired = "backups-expired";
    /// <summary>The seven steps stored as rows (the other two are computed live: a hold can come back).</summary>
    public static readonly string[] Stored = [ExportComplete, ExportVerified, Integrations, Billing, DataDeleted, CertificateIssued, BackupsExpired];
    public static readonly string[] Manual = [Integrations, Billing];
    public static readonly string[] Display = [ExportComplete, ExportVerified, Integrations, Billing, RetentionElapsed, LegalHoldClear, DataDeleted, CertificateIssued, BackupsExpired];
    public static string Title(string key) => key switch
    {
        ExportComplete => "A full export of your data is complete", ExportVerified => "The export was checked: an import into a clean instance reproduced the data", Integrations => "Integrations are disconnected (Jira, ServiceNow, GitHub, Slack, Microsoft 365, single sign-on)",
        Billing => "Billing is settled and the subscription is canceled", RetentionElapsed => "The retention period after the deletion request has passed", LegalHoldClear => "No legal hold applies",
        DataDeleted => "Live data is deleted", CertificateIssued => "The deletion certificate is issued", BackupsExpired => "Backups made before the deletion have aged out", _ => key,
    };
}

public sealed record ChecklistItemView(string Key, string Title, string Mode, string Status, string? Detail, DateTime? CompletedAt, string? CompletedBy, int? Version);
public sealed record ExportView(string Id, string? OffboardingId, string Status, string Region, DateTime RequestedAt, DateTime? CompletedAt, DateTime? ExpiresAt, string? FileName, long? ArchiveBytes, string? ArchiveSha256, string? ManifestSha256,
    string? DataSha256, int? Tables, int? Rows, int? Files, string? Error, DateTime? VerifiedAt, string? VerifyOutcome, bool Downloadable, int Version);
public sealed record HoldView(string Id, string Scope, string Status, DateTime PlacedAt, DateTime? ReleasedAt, string? Reference, string? Reason, int Version);
public sealed record CertificateView(string Id, string TenantSlug, string TenantName, string Region, DateTime DeletionRequestedAt, string DeleteNotBefore, DateTime DeletedAt, int TablesPurged, int RowsPurged, int FilesPurged, int RowsRetained,
    string RetainedSummary, string? ExportId, string? ExportManifestSha256, DateTime BackupsExpireAt, string AuditRetainUntil, string ContentSha256, DateTime IssuedAt);
public sealed record OffboardingView(string Id, string Status, string? Reason, string Region, int RetentionDays, int BackupWindowDays, int AuditRetentionYears, bool ExportWaived, DateTime RequestedAt, DateTime? DeletionRequestedAt,
    string? DeleteNotBefore, DateTime? DeletedAt, DateTime? BackupsExpireAt, string? AuditRetainUntil, DateTime? AuditPurgedAt, DateTime? CanceledAt, int Version, IReadOnlyList<ChecklistItemView> Checklist, bool CanRequestDeletion, IReadOnlyList<string> Blockers);
public sealed record OffboardingSettings(int RetentionDays, int BackupWindowDays, int ExportDownloadDays, int AuditRetentionYears);
public sealed record OffboardingSummary(bool Enabled, string TenantId, string TenantName, string TenantSlug, string Region, OffboardingSettings Settings, OffboardingView? Current, IReadOnlyList<ExportView> Exports, IReadOnlyList<HoldView> Holds,
    CertificateView? Certificate, bool IsDefaultTenant, string Now);
public sealed record DeletionOutcome(string Result, string Message);   // Deleted | NotPending | RetentionNotElapsed | LegalHold | Residency
public sealed record MaintenanceReport(int DeletionsQueued, int ExportsQueued, int ExportsExpired, int AuditPurged, int BackupsChecked, IReadOnlyList<string> Problems);

/// <summary>
/// REOS-205: tenant export, deletion and offboarding (docs/OFFBOARDING.md). A tenant's administrator OPENS an offboarding, takes a full EXPORT (a job on the durable queue: data files, evidence packs, a manifest with a SHA-256
/// for every file; an import into a clean instance must reproduce it, checked by the job itself), works the CHECKLIST, and RECORDS a deletion request (typed confirmation; the earliest deletion is the request plus
/// <c>Offboarding:RetentionDays</c>). Nothing deletes on demand: the deletion job runs only when the retention period has passed and no legal hold applies, re-checks both itself, purges the live data in ONE transaction
/// (the rules are suspended only inside it and restored before it commits; the trigger on the offboarding row re-checks retention and hold at the moment of recording), writes the audit row and the immutable DELETION CERTIFICATE,
/// and queues backup expiry. Audit data is kept for <c>Retention:AuditYears</c> and past it under a legal hold. A legal hold is placed and released only by the OPERATOR (an administrator of the default tenant), never by the tenant that
/// is leaving. Every change is one transaction with an audit row and a Version bump (rules 3), times come from the injected clock (rule 4), the tenant is the signed-in person's own and never named by a request (the operator names it
/// explicitly and only for holds), and the tenant's region is honoured (REOS-204): a tenant pinned to another region is refused here, and its export files live inside its own region.
/// </summary>
public sealed class OffboardingService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, OffboardingOptions options, JobQueueService queue, SyncAlertWriter alerts, ResidencyPolicy? residency = null,
    AttachmentOptions? attachments = null, ExportOptions? exportOptions = null, BackupOptions? backups = null, PgSchemaSource? pgSchema = null, AuditAnchorService? auditAnchors = null) : ServiceBase(dbf, time)
{
    public const string OffEntity = "TenantOffboarding", StepEntity = "OffboardingStep", ExportEntity = "TenantExport", HoldEntity = "TenantLegalHold", CertEntity = "TenantDeletionCertificate";
    public const string ExportJob = "tenant.export", DeleteJob = "tenant.delete", MaintenanceJob = "offboarding.maintenance";
    private static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static ServiceResult<T> Bad<T>(string guard, string message, IReadOnlyList<string>? items = null) => ServiceResult<T>.Fail(new GuardFailure(guard, message, items));
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;

    public OffboardingOptions Options => options;

    private ServiceResult<T>? Gate<T>() => options.Enabled ? null : Bad<T>(OffboardingGuards.Disabled, "Tenant offboarding is switched off on this host (Offboarding:Enabled)");

    private async Task<string> TenantAsync(CancellationToken ct)
    {
        if (TenantScope.Current is { } t) return t;
        await using var db = await OpenAsync(ct);
        var ws = Memberships.WorkspaceOf(db);
        return await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.Id == ws).Select(w => w.TenantId).SingleOrDefaultAsync(ct) ?? TenantIds.Default;
    }

    /// <summary>The region this tenant is in and whether this stack may serve it. Residency off: the single region "local".</summary>
    private (string Region, string? Problem) RegionOf(string tenant)
    {
        if (residency is not { Enabled: true }) return ("local", null);
        try { residency.EnsureServedHere(tenant); return (residency.RegionOf(tenant), null); }
        catch (ResidencyViolationException ex) { return (SafeRegion(residency, tenant), ex.Message); }
    }
    private static string SafeRegion(ResidencyPolicy r, string tenant) { try { return r.RegionOf(tenant); } catch (ResidencyViolationException) { return "unknown"; } }

    /// <summary>Where this tenant's export files live: inside its region's data root when residency is on, else under <c>Offboarding:ExportDirectory</c> (default: tenant-exports beside the exports directory).</summary>
    public string ExportFolder(string tenant)
    {
        if (residency is { Enabled: true }) return residency.PathFor(tenant, ResidencyKind.Data, "tenant-exports");
        if (!System.Text.RegularExpressions.Regex.IsMatch(tenant, "^[a-z0-9][a-z0-9-]{0,63}$")) throw new InvalidOperationException($"'{tenant}' is not a safe tenant id for a folder name");
        return Path.GetFullPath(Path.Combine(options.ExportDirectory ?? Path.Combine(exportOptions?.Directory ?? "data/exports", "tenant-exports"), tenant));
    }

    private async Task FileAuditAsync(ReleaseDbContext db, string tenant, Actor? actor, string entity, string id, string action, object? before, object? after, string? workspaceId, CancellationToken ct)
    {
        var row = Audit(db, actor, null, entity, id, action, before, after);
        row.WorkspaceId = workspaceId ?? await SsoTenantsWorkspace(db, tenant, ct);
        row.TenantId = tenant;
    }
    private static async Task<string?> SsoTenantsWorkspace(ReleaseDbContext db, string tenant, CancellationToken ct) =>
        await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.TenantId == tenant && w.ArchivedAt == null).OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Select(w => w.Id).FirstOrDefaultAsync(ct);

    // ---- views -----------------------------------------------------------------------------------------------------------------------------

    private static bool Live(TenantOffboardings o) => o.Status is "Open" or "DeletionRequested";

    private ExportView View(TenantExports e, DateTime now) => new(e.Id, e.OffboardingId, e.Status, e.Region, e.RequestedAt, e.CompletedAt, e.ExpiresAt, e.FileName, e.ArchiveBytes, e.ArchiveSha256, e.ManifestSha256, e.DataSha256, e.TableCount, e.RowCount, e.FileCount,
        e.Error, e.VerifiedAt, e.VerifyOutcome, e.Status == "Done" && e.StoragePath is not null && e.ExpiresAt > now, e.Version);

    private static CertificateView View(TenantDeletionCertificates k) => new(k.Id, k.TenantSlug, k.TenantName, k.Region, k.DeletionRequestedAt, k.DeleteNotBefore, k.DeletedAt, k.TablesPurged, k.RowsPurged, k.FilesPurged, k.RowsRetained, k.RetainedSummary,
        k.ExportId, k.ExportManifestSha256, k.BackupsExpireAt, k.AuditRetainUntil, k.ContentSha256, k.IssuedAt);

    private OffboardingView View(TenantOffboardings o, List<OffboardingChecklistItems> items, List<TenantExports> exports, List<TenantLegalHolds> holds, DateTime now)
    {
        var rows = new List<ChecklistItemView>();
        foreach (var key in ChecklistKeys.Display)
        {
            var item = items.SingleOrDefault(i => i.ItemKey == key);
            string mode = ChecklistKeys.Manual.Contains(key) ? "Manual" : ChecklistKeys.Stored.Contains(key) ? "Automatic" : "Computed";
            string status = item?.Status ?? "Pending"; string? detail = null;
            if (key == ChecklistKeys.RetentionElapsed)
            {
                status = o.Status == "Deleted" || (o.Status == "DeletionRequested" && string.CompareOrdinal(Iso(now), o.DeleteNotBefore) >= 0) ? "Done" : "Pending";
                detail = o.Status switch { "Open" => $"Starts when you request deletion; then {o.RetentionDays} days must pass", "DeletionRequested" => $"Earliest deletion {o.DeleteNotBefore} UTC", _ => null };
            }
            else if (key == ChecklistKeys.LegalHoldClear)
            {
                var held = holds.Any(h => h.Status == "Active" && h.Scope == "All");
                status = held ? "Blocked" : "Done";
                detail = held ? "A legal hold applies: deletion waits until the operator releases it" : holds.Any(h => h.Status == "Active") ? "A hold on audit data applies: audit rows are kept past their retention" : null;
            }
            else if (key == ChecklistKeys.BackupsExpired && o.BackupsExpireAt is { } b && item?.Status != "Done") detail = $"Backups made before the deletion age out by {Iso(b)} UTC";
            else if (key == ChecklistKeys.ExportVerified && item?.Status != "Done" && exports.Any(e => e.Status == "Failed")) detail = "The last export failed its check: see the export's reason and request another";
            rows.Add(new(key, ChecklistKeys.Title(key), mode, status, detail ?? item?.Note, item?.CompletedAt, item?.CompletedByUserId, item?.Version));
        }
        var blockers = Blockers(o, items, exports);
        return new(o.Id, o.Status, o.Reason, o.Region, o.RetentionDays, o.BackupWindowDays, o.AuditRetentionYears, o.ExportWaived, o.RequestedAt, o.DeletionRequestedAt, o.DeleteNotBefore, o.DeletedAt, o.BackupsExpireAt, o.AuditRetainUntil, o.AuditPurgedAt,
            o.CanceledAt, o.Version, rows, o.Status == "Open" && blockers.Count == 0, blockers);
    }

    /// <summary>Why a deletion cannot be requested yet (each is a sentence a person can act on).</summary>
    private static List<string> Blockers(TenantOffboardings o, List<OffboardingChecklistItems> items, List<TenantExports> exports)
    {
        var b = new List<string>();
        if (o.Status != "Open") return b;
        foreach (var k in ChecklistKeys.Manual) if (items.SingleOrDefault(i => i.ItemKey == k)?.Status != "Done") b.Add($"Confirm: {ChecklistKeys.Title(k)}");
        if (!exports.Any(e => e.OffboardingId == o.Id && e.Status is "Done" or "Expired" && e.VerifiedAt != null)) b.Add("Take a full export and let it be checked, or choose to continue without one");
        return b;
    }

    public async Task<OffboardingSummary> GetAsync(CancellationToken ct = default)
    {
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        await using var db = await OpenAsync(ct);
        var now = Now;
        var t = await db.Set<Tenants>().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == tenant, ct);
        var all = await db.Set<TenantOffboardings>().AsNoTracking().OrderByDescending(o => o.RequestedAt).ThenByDescending(o => o.Id).ToListAsync(ct);
        var current = all.FirstOrDefault(Live) ?? all.FirstOrDefault();
        var holds = await db.Set<TenantLegalHolds>().AsNoTracking().OrderByDescending(h => h.PlacedAt).ToListAsync(ct);
        var exports = await db.Set<TenantExports>().AsNoTracking().OrderByDescending(e => e.RequestedAt).ThenByDescending(e => e.Id).Take(20).ToListAsync(ct);
        OffboardingView? view = null; CertificateView? cert = null;
        if (current is not null)
        {
            var items = await db.Set<OffboardingChecklistItems>().AsNoTracking().Where(i => i.OffboardingId == current.Id).ToListAsync(ct);
            view = View(current, items, [.. exports.Where(e => e.OffboardingId == current.Id)], holds, now);
            if (await db.Set<TenantDeletionCertificates>().AsNoTracking().SingleOrDefaultAsync(k => k.OffboardingId == current.Id, ct) is { } k) cert = View(k);
        }
        // a tenant sees THAT a hold applies and its scope, not the case it is for (the reference and reason are the operator's, shown only on the operator's screen)
        return new(options.Enabled, tenant, t.Name, t.Slug, RegionOf(tenant).Region, new(options.RetentionDays, options.BackupWindowDays, options.ExportDownloadDays, options.AuditRetentionYears), view,
            [.. exports.Select(e => View(e, now))], [.. holds.Select(h => new HoldView(h.Id, h.Scope, h.Status, h.PlacedAt, h.ReleasedAt, null, null, h.Version))], cert, tenant == TenantIds.Default, Iso(now));
    }

    // ---- open, steps, cancel -----------------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<OffboardingSummary>> OpenAsync(string? reason, Actor actor, CancellationToken ct = default)
    {
        if (Gate<OffboardingSummary>() is { } off) return off;
        var tenant = await TenantAsync(ct);
        if (tenant == TenantIds.Default) return Bad<OffboardingSummary>(OffboardingGuards.DefaultTenant, "The default tenant holds this installation's own data and cannot be offboarded");
        var (region, problem) = RegionOf(tenant);
        if (problem is not null) return Bad<OffboardingSummary>(OffboardingGuards.Residency, problem);
        if (reason is { Length: > 500 }) return Bad<OffboardingSummary>(OffboardingGuards.Step, "The reason is at most 500 characters");
        using var _ = TenantScope.Enter(tenant);
        var r = await RunAsync<bool>(async db =>
        {
            if (await db.Set<TenantOffboardings>().AnyAsync(o => o.Status == "Open" || o.Status == "DeletionRequested", ct)) return Bad<bool>(OffboardingGuards.Live, "An offboarding is already open for this tenant");
            var now = Now;
            var o = new TenantOffboardings { Status = "Open", Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), Region = region, RetentionDays = options.RetentionDays, BackupWindowDays = options.BackupWindowDays, AuditRetentionYears = options.AuditRetentionYears,
                RequestedByUserId = actor.UserId, RequestedAt = now, LastChangedByUserId = actor.UserId, LastChangedAt = now, TenantId = tenant };
            db.Set<TenantOffboardings>().Add(o);
            foreach (var key in ChecklistKeys.Stored) db.Set<OffboardingChecklistItems>().Add(new OffboardingChecklistItems { OffboardingId = o.Id, ItemKey = key, TenantId = tenant });
            await FileAuditAsync(db, tenant, actor, OffEntity, o.Id, "Open", null, new { o.Region, o.RetentionDays, o.BackupWindowDays, o.AuditRetentionYears, o.Reason }, null, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return r.IsOk ? ServiceResult<OffboardingSummary>.Ok(await GetAsync(ct)) : r.Failed<OffboardingSummary>();
    }

    public async Task<ServiceResult<OffboardingSummary>> CompleteStepAsync(string? key, string? note, Actor actor, int? ifMatch, CancellationToken ct = default)
    {
        if (Gate<OffboardingSummary>() is { } off) return off;
        if (key is null || !ChecklistKeys.Manual.Contains(key)) return Bad<OffboardingSummary>(OffboardingGuards.Step, "Only the integrations and billing steps are confirmed by a person; the others are recorded by the system");
        if (note is { Length: > 500 }) return Bad<OffboardingSummary>(OffboardingGuards.Step, "The note is at most 500 characters");
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        var r = await RunAsync<bool>(async db =>
        {
            var o = await db.Set<TenantOffboardings>().SingleOrDefaultAsync(x => x.Status == "Open" || x.Status == "DeletionRequested", ct);
            if (o is null) return ServiceResult<bool>.NotFound("offboarding");
            var item = await db.Set<OffboardingChecklistItems>().SingleOrDefaultAsync(i => i.OffboardingId == o.Id && i.ItemKey == key, ct);
            if (item is null) return ServiceResult<bool>.NotFound("checklist step");
            if (VersionMismatch(ifMatch, item.Version)) return ServiceResult<bool>.Conflict(new { item.Id, item.ItemKey, item.Status, item.Version });
            if (item.Status == "Done") return Bad<bool>(OffboardingGuards.Step, "That step is already confirmed");
            var now = Now;
            item.Status = "Done"; item.CompletedAt = now; item.CompletedByUserId = actor.UserId; item.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(); item.Version++;
            await FileAuditAsync(db, tenant, actor, StepEntity, item.Id, "Complete", new { status = "Pending" }, new { key, item.Status, item.Note }, null, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return r.IsOk ? ServiceResult<OffboardingSummary>.Ok(await GetAsync(ct)) : r.Failed<OffboardingSummary>();
    }

    public async Task<ServiceResult<OffboardingSummary>> CancelAsync(Actor actor, int? ifMatch, CancellationToken ct = default)
    {
        if (Gate<OffboardingSummary>() is { } off) return off;
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        var r = await RunAsync<bool>(async db =>
        {
            var o = await db.Set<TenantOffboardings>().SingleOrDefaultAsync(x => x.Status == "Open" || x.Status == "DeletionRequested", ct);
            if (o is null) return Bad<bool>(OffboardingGuards.NotOpen, "There is no open offboarding to cancel");
            if (VersionMismatch(ifMatch, o.Version)) return ServiceResult<bool>.Conflict(View(o, [], [], [], Now));
            var now = Now; var before = o.Status;
            o.Status = "Canceled"; o.CanceledAt = now; o.CanceledByUserId = actor.UserId; o.Version++; o.LastChangedByUserId = actor.UserId; o.LastChangedAt = now;
            await FileAuditAsync(db, tenant, actor, OffEntity, o.Id, "Cancel", new { status = before }, new { o.Status }, null, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return r.IsOk ? ServiceResult<OffboardingSummary>.Ok(await GetAsync(ct)) : r.Failed<OffboardingSummary>();
    }

    // ---- export ----------------------------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<ExportView>> RequestExportAsync(Actor actor, CancellationToken ct = default)
    {
        if (Gate<ExportView>() is { } off) return off;
        var tenant = await TenantAsync(ct);
        var (region, problem) = RegionOf(tenant);
        if (problem is not null) return Bad<ExportView>(OffboardingGuards.Residency, problem);
        using var _ = TenantScope.Enter(tenant);
        TenantExports? row = null;
        var r = await RunAsync<bool>(async db =>
        {
            if (await db.Set<TenantExports>().AnyAsync(e => e.Status == "Queued" || e.Status == "Running", ct)) return Bad<bool>(OffboardingGuards.Export, "An export is already waiting or running: wait for it to finish");
            var o = await db.Set<TenantOffboardings>().SingleOrDefaultAsync(x => x.Status == "Open" || x.Status == "DeletionRequested", ct);
            if (o is { Status: "DeletionRequested" }) return Bad<bool>(OffboardingGuards.Export, "A deletion is already requested: cancel it to take another export");
            row = new TenantExports { OffboardingId = o?.Id, Region = region, RequestedByUserId = actor.UserId, RequestedAt = Now, TenantId = tenant };
            db.Set<TenantExports>().Add(row);
            await FileAuditAsync(db, tenant, actor, ExportEntity, row.Id, "Request", null, new { row.OffboardingId, row.Region }, null, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) return r.Failed<ExportView>();
        await queue.EnqueueAsync(tenant, ExportJob, new { exportId = row!.Id }, key: $"tenant-export:{row.Id}", ct: ct);
        return ServiceResult<ExportView>.Ok(View(row, Now));
    }

    /// <summary>The file of a finished export (and an audit row: who took the data). Null path means it is not downloadable (still running, failed, expired or its file is gone).</summary>
    public async Task<ServiceResult<(string Path, string FileName, string Sha256)>> OpenDownloadAsync(string exportId, Actor actor, CancellationToken ct = default)
    {
        if (Gate<(string, string, string)>() is { } off) return off;
        var tenant = await TenantAsync(ct);
        using var _ = TenantScope.Enter(tenant);
        (string, string, string) found = default;
        var r = await RunAsync<bool>(async db =>
        {
            var e = await db.Set<TenantExports>().SingleOrDefaultAsync(x => x.Id == exportId, ct);
            if (e is null) return ServiceResult<bool>.NotFound("export");
            if (e.Status != "Done" || e.StoragePath is null || e.ExpiresAt is null || e.ExpiresAt <= Now) return Bad<bool>(OffboardingGuards.NotDownloadable, e.Status == "Expired" ? "This export passed its download window and its file was deleted: request another" : "This export is not ready to download");
            var path = Path.GetFullPath(Path.Combine(ExportFolder(tenant), e.StoragePath));
            if (!path.StartsWith(ExportFolder(tenant) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(path)) return Bad<bool>(OffboardingGuards.NotDownloadable, "The export file is missing: request another");
            await FileAuditAsync(db, tenant, actor, ExportEntity, e.Id, "Download", null, new { e.FileName, e.ArchiveSha256 }, null, ct);
            await db.SaveChangesAsync(ct);
            found = (path, e.FileName ?? "tenant-export.zip", e.ArchiveSha256!);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return r.IsOk ? ServiceResult<(string, string, string)>.Ok(found) : r.Failed<(string, string, string)>();
    }

    /// <summary>REOS-198: the export, deletion and purge read the SQLite catalog (sqlite_master), PRAGMAs and an in-memory SQLite archive. Until their Postgres versions are built they stop loudly (the job fails and the
    /// maintenance pass reports it) instead of failing deep in a query; they have never been silently skipped.</summary>
    private async Task RequireSqliteAsync(string what, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        if (db.Database.IsNpgsql()) throw new ProviderNotSupportedException(what);
    }

    /// <summary>The job: renders the export, imports it into a clean in-memory instance to prove it reproduces the data, and records the result. Idempotent: a retry starts the render clean.</summary>
    public async Task RunExportAsync(string exportId, CancellationToken ct)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        TenantExports? e;
        string slug, name; string tenant;
        await using (var db = await OpenAsync(ct))
        {
            e = await db.Set<TenantExports>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == exportId, ct);
            if (e is null || e.Status is "Done" or "Failed" or "Expired") return;
            tenant = e.TenantId;
            var t = await db.Set<Tenants>().AsNoTracking().SingleAsync(x => x.Id == tenant, ct); slug = t.Slug; name = t.Name;
        }
        await SetExportAsync(exportId, tenant, "Start", x => { x.Status = "Running"; x.StartedAt = Now; }, ct);
        var folder = ExportFolder(tenant);
        Directory.CreateDirectory(folder);
        var tmp = Path.Combine(folder, $"{exportId}.zip.tmp"); var final = Path.Combine(folder, $"{exportId}.zip");
        try
        {
            ArchiveResult result; string? pgConnection = null;
            await using (var ctx = await _dbf.CreateDbContextAsync(ct))
            {
                if (ctx.Database.IsNpgsql()) pgConnection = ctx.Database.GetConnectionString();
                var conn = ctx.Database.GetDbConnection(); await conn.OpenAsync(ct);
                result = await TenantArchive.WriteAsync(conn, tenant, new(tenant, slug, name, e.Region), Now, tmp, p => Resolve(attachments?.Directory, p), p => Resolve(exportOptions?.Directory, p), ct);
            }
            File.Move(tmp, final, overwrite: true);
            var check = pgConnection is null ? await VerifyAsync(final, ct)
                : await VerifyOnPostgresAsync(final, pgConnection, (pgSchema ?? throw new InvalidOperationException("The clean-instance check on Postgres needs the generated schema (PgSchemaSource); none is registered")).Ddl, ct);
            if (!check.Matches)
            {
                File.Delete(final);
                throw new ArchiveException("The check import into a clean instance did not reproduce the data: " + string.Join("; ", check.Differences.Take(5)));
            }
            var now = Now;
            await SetExportAsync(exportId, tenant, "Complete", x =>
            {
                x.Status = "Done"; x.FileName = $"{slug}-export-{now:yyyyMMdd-HHmmss}.zip"; x.StoragePath = $"{exportId}.zip"; x.ArchiveSha256 = result.ArchiveSha256; x.ArchiveBytes = result.ArchiveBytes; x.ManifestSha256 = result.ManifestSha256;
                x.DataSha256 = result.DataSha256; x.TableCount = result.TableCount; x.RowCount = (int)Math.Min(int.MaxValue, result.RowCount); x.FileCount = result.FileCount; x.CompletedAt = now; x.ExpiresAt = now.AddDays(options.ExportDownloadDays);
                x.VerifiedAt = now; x.VerifyOutcome = $"Import into a clean instance reproduced {check.Rows} rows in {check.Tables} tables; data checksum {check.ActualDataSha256[..12]} matches"; x.Error = null;
            }, ct, after: async (db, x) =>
            {
                foreach (var key in new[] { ChecklistKeys.ExportComplete, ChecklistKeys.ExportVerified })
                    if (x.OffboardingId is not null && await db.Set<OffboardingChecklistItems>().SingleOrDefaultAsync(i => i.OffboardingId == x.OffboardingId && i.ItemKey == key && i.Status == "Pending", ct) is { } item)
                    { item.Status = "Done"; item.CompletedAt = now; item.Version++; }
            });
        }
        catch (ArchiveException ex)
        {
            TryDelete(tmp); TryDelete(final);
            await SetExportAsync(exportId, tenant, "Fail", x => { x.Status = "Failed"; x.Error = Truncate(ex.Message, 1000); }, ct);
            using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Export", "ExportFailed", $"tenant-export:{exportId}", $"The tenant export {exportId} failed: {Truncate(ex.Message, 300)}", ct: ct);
        }
    }

    /// <summary>The clean-instance check: a migrated in-memory database built from db/schema.sql, the archive imported, the rows re-exported and compared.</summary>
    public static async Task<ImportResult> VerifyAsync(string archivePath, CancellationToken ct)
    {
        await using var mem = new SqliteConnection("Data Source=:memory:");
        await mem.OpenAsync(ct);
        foreach (var sql in SchemaSql.TablesAndIndexes().Concat(SchemaSql.Rows()).Concat(SchemaSql.Triggers()))
            await using (var c = mem.CreateCommand()) { c.CommandText = sql; await c.ExecuteNonQueryAsync(ct); }
        await using (var c = mem.CreateCommand()) { c.CommandText = "PRAGMA foreign_keys = ON"; await c.ExecuteNonQueryAsync(ct); }
        return await TenantArchive.ImportAsync(archivePath, mem, ct);
    }

    /// <summary>
    /// REOS-230: the same clean-instance check on Postgres. A scratch schema is created in the database the host already uses, the generated schema (the one the host started with) is applied inside it, the archive
    /// is imported and re-exported there, and the schema is dropped again whatever happened. No second database, no extra privilege beyond CREATE on the database, and the live tables are never touched (every
    /// statement of the check runs with the scratch schema first on the search path and the live one not on it).
    /// </summary>
    public static async Task<ImportResult> VerifyOnPostgresAsync(string archivePath, string connectionString, string ddl, CancellationToken ct)
    {
        var scratch = "reos_verify_" + Guid.NewGuid().ToString("N");
        var admin = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        var inScratch = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, SearchPath = $"\"{scratch}\", public" };   // public: the citext type and the extension's functions
        await using var adminConn = new NpgsqlConnection(admin.ConnectionString);
        await adminConn.OpenAsync(ct);
        await using (var c = new NpgsqlCommand($"CREATE SCHEMA \"{scratch}\"", adminConn)) await c.ExecuteNonQueryAsync(ct);
        try
        {
            await using var conn = new NpgsqlConnection(inScratch.ConnectionString);
            await conn.OpenAsync(ct);
            await using (var c = new NpgsqlCommand(ddl, conn) { CommandTimeout = 300 }) await c.ExecuteNonQueryAsync(ct);
            return await TenantArchive.ImportAsync(archivePath, conn, ct);
        }
        finally
        {
            try { await using var c = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{scratch}\" CASCADE", adminConn) { CommandTimeout = 120 }; await c.ExecuteNonQueryAsync(CancellationToken.None); }
            catch (Exception ex) { _ = ex; throw; }   // a scratch schema that cannot be dropped must be seen, not left behind silently
        }
    }

    private static string? Resolve(string? root, string relative)
    {
        if (root is null || string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative)) return null;
        var full = Path.GetFullPath(Path.Combine(root, relative)); var r = Path.GetFullPath(root);
        return full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { /* surfaced by the caller's failure record; a stuck temp file is swept with the tenant's folder */ } }
    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    private async Task SetExportAsync(string id, string tenant, string action, Action<TenantExports> change, CancellationToken ct, Func<ReleaseDbContext, TenantExports, Task>? after = null)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var x = await db.Set<TenantExports>().SingleAsync(e => e.Id == id, ct);
            var before = x.Status; change(x); x.Version++;
            await FileAuditAsync(db, tenant, null, ExportEntity, id, action, new { status = before }, new { x.Status, x.ArchiveSha256, x.ManifestSha256, x.DataSha256, x.Error }, null, ct);
            if (after is not null) await after(db, x);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException($"Could not record the export {action}: {string.Join(" | ", r.Failures.Select(f => f.Message))}");
    }

    public async Task MarkExportFailedAsync(string exportId, string reason, CancellationToken ct)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        await using var db = await OpenAsync(ct);
        var e = await db.Set<TenantExports>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == exportId, ct);
        if (e is null || e.Status is not ("Queued" or "Running")) return;
        await SetExportAsync(exportId, e.TenantId, "Fail", x => { x.Status = "Failed"; x.Error = Truncate(reason, 1000); }, ct);
        using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Export", "ExportFailed", $"tenant-export:{exportId}", $"The tenant export {exportId} failed: {Truncate(reason, 300)}", ct: ct);
    }

    // ---- deletion request ------------------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<OffboardingSummary>> RequestDeletionAsync(string? confirmation, bool continueWithoutExport, Actor actor, int? ifMatch, CancellationToken ct = default)
    {
        if (Gate<OffboardingSummary>() is { } off) return off;
        var tenant = await TenantAsync(ct);
        if (tenant == TenantIds.Default) return Bad<OffboardingSummary>(OffboardingGuards.DefaultTenant, "The default tenant holds this installation's own data and cannot be offboarded");
        var (_, problem) = RegionOf(tenant);
        if (problem is not null) return Bad<OffboardingSummary>(OffboardingGuards.Residency, problem);
        using var _t = TenantScope.Enter(tenant);
        TenantOffboardings? done = null;
        var r = await RunAsync<bool>(async db =>
        {
            var o = await db.Set<TenantOffboardings>().SingleOrDefaultAsync(x => x.Status == "Open" || x.Status == "DeletionRequested", ct);
            if (o is null) return Bad<bool>(OffboardingGuards.NotOpen, "Open an offboarding first");
            if (VersionMismatch(ifMatch, o.Version)) return ServiceResult<bool>.Conflict(new { o.Id, o.Status, o.Version });
            if (o.Status != "Open") return Bad<bool>(OffboardingGuards.NotOpen, "A deletion is already requested");
            var slug = await db.Set<Tenants>().IgnoreQueryFilters().Where(t => t.Id == tenant).Select(t => t.Slug).SingleAsync(ct);
            if (!string.Equals(confirmation?.Trim(), slug, StringComparison.OrdinalIgnoreCase)) return Bad<bool>(OffboardingGuards.Confirmation, $"Type the organisation's short name ({slug}) exactly to confirm that all of its data will be deleted");
            var items = await db.Set<OffboardingChecklistItems>().AsNoTracking().Where(i => i.OffboardingId == o.Id).ToListAsync(ct);
            var exports = await db.Set<TenantExports>().AsNoTracking().Where(e => e.OffboardingId == o.Id).ToListAsync(ct);
            var blockers = Blockers(o, items, exports);
            if (continueWithoutExport) blockers.RemoveAll(x => x.StartsWith("Take a full export", StringComparison.Ordinal));
            if (blockers.Count > 0) return Bad<bool>(OffboardingGuards.Checklist, "The checklist is not finished", blockers);
            var now = Now;
            var verified = exports.Any(e => e.Status is "Done" or "Expired" && e.VerifiedAt != null);
            o.Status = "DeletionRequested"; o.DeletionRequestedAt = now; o.DeletionRequestedByUserId = actor.UserId; o.DeletionConfirmation = slug; o.DeleteNotBefore = Iso(now.AddDays(o.RetentionDays));
            o.ExportWaived = !verified; o.Version++; o.LastChangedByUserId = actor.UserId; o.LastChangedAt = now;
            await FileAuditAsync(db, tenant, actor, OffEntity, o.Id, "RequestDeletion", new { status = "Open" }, new { o.Status, o.DeleteNotBefore, o.ExportWaived, confirmed = slug }, null, ct);
            await db.SaveChangesAsync(ct);
            done = o;
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) return r.Failed<OffboardingSummary>();
        await queue.EnqueueAsync(TenantIds.Default, DeleteJob, new { offboardingId = done!.Id }, key: $"tenant-delete:{done.Id}", runAt: DateTime.Parse(done.DeleteNotBefore!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), ct: ct);
        return ServiceResult<OffboardingSummary>.Ok(await GetAsync(ct));
    }

    // ---- the operator's legal holds ----------------------------------------------------------------------------------------------------------

    private ServiceResult<T>? OperatorOnly<T>() => TenantScope.Current == TenantIds.Default ? null : Bad<T>(OffboardingGuards.NotOperator, "Legal holds are placed and released by the operator of this installation only");

    public async Task<ServiceResult<IReadOnlyList<HoldView>>> ListHoldsAsync(string tenantId, CancellationToken ct = default)
    {
        if (OperatorOnly<IReadOnlyList<HoldView>>() is { } no) return no;
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        await using var db = await OpenAsync(ct);
        var rows = await db.Set<TenantLegalHolds>().AsNoTracking().Where(h => h.TenantId == tenantId).OrderByDescending(h => h.PlacedAt).ToListAsync(ct);
        return ServiceResult<IReadOnlyList<HoldView>>.Ok([.. rows.Select(h => new HoldView(h.Id, h.Scope, h.Status, h.PlacedAt, h.ReleasedAt, h.Reference, h.Reason, h.Version))]);
    }

    public async Task<ServiceResult<HoldView>> PlaceHoldAsync(string tenantId, string? scope, string? reference, string? reason, Actor actor, CancellationToken ct = default)
    {
        if (OperatorOnly<HoldView>() is { } no) return no;
        if (scope is not ("Audit" or "All")) return Bad<HoldView>(OffboardingGuards.Hold, "The scope is 'Audit' (keep the audit data) or 'All' (stop the deletion)");
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 200) return Bad<HoldView>(OffboardingGuards.Hold, "Name the case or matter the hold is for (1 to 200 characters)");
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500) return Bad<HoldView>(OffboardingGuards.Hold, "Give the reason (1 to 500 characters)");
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        TenantLegalHolds? row = null;
        var r = await RunAsync<bool>(async db =>
        {
            if (!await db.Set<Tenants>().AnyAsync(t => t.Id == tenantId, ct)) return ServiceResult<bool>.NotFound("tenant");
            row = new TenantLegalHolds { Scope = scope, Reference = reference.Trim(), Reason = reason.Trim(), PlacedByUserId = actor.UserId, PlacedAt = Now, TenantId = tenantId };
            db.Set<TenantLegalHolds>().Add(row);
            await FileAuditAsync(db, tenantId, actor, HoldEntity, row.Id, "Place", null, new { row.Scope, row.Reference }, null, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return r.IsOk ? ServiceResult<HoldView>.Ok(new(row!.Id, row.Scope, row.Status, row.PlacedAt, null, row.Reference, row.Reason, row.Version)) : r.Failed<HoldView>();
    }

    public async Task<ServiceResult<HoldView>> ReleaseHoldAsync(string tenantId, string holdId, string? note, Actor actor, int? ifMatch, CancellationToken ct = default)
    {
        if (OperatorOnly<HoldView>() is { } no) return no;
        if (note is { Length: > 500 }) return Bad<HoldView>(OffboardingGuards.Hold, "The note is at most 500 characters");
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        TenantLegalHolds? row = null;
        var r = await RunAsync<bool>(async db =>
        {
            row = await db.Set<TenantLegalHolds>().SingleOrDefaultAsync(h => h.Id == holdId && h.TenantId == tenantId, ct);
            if (row is null) return ServiceResult<bool>.NotFound("hold");
            if (VersionMismatch(ifMatch, row.Version)) return ServiceResult<bool>.Conflict(new { row.Id, row.Status, row.Version });
            if (row.Status != "Active") return Bad<bool>(OffboardingGuards.Hold, "That hold is already released");
            row.Status = "Released"; row.ReleasedAt = Now; row.ReleasedByUserId = actor.UserId; row.ReleaseNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim(); row.Version++;
            await FileAuditAsync(db, tenantId, actor, HoldEntity, row.Id, "Release", new { status = "Active" }, new { row.Status, row.ReleaseNote }, null, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return r.IsOk ? ServiceResult<HoldView>.Ok(new(row!.Id, row.Scope, row.Status, row.PlacedAt, row.ReleasedAt, row.Reference, row.Reason, row.Version)) : r.Failed<HoldView>();
    }

    // ---- the deletion ----------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The deletion job's body. Re-checks everything itself (the request is recorded, the retention period has passed, no legal hold of scope All applies, this stack serves the tenant's region), then purges the live data and
    /// issues the certificate in ONE transaction. A refusal is returned, never thrown, and changes nothing: the maintenance pass looks again every hour.
    /// </summary>
    public async Task<DeletionOutcome> ExecuteDeletionAsync(string offboardingId, CancellationToken ct)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        await RequireSqliteAsync("Tenant deletion", ct);
        DeletionOutcome? refused = null;
        var r = await RunAsync<bool>(async db =>
        {
            var o = await db.Set<TenantOffboardings>().SingleOrDefaultAsync(x => x.Id == offboardingId, ct);
            if (o is null || o.Status != "DeletionRequested") { refused = new("NotPending", "No deletion is pending for this offboarding"); return ServiceResult<bool>.Ok(false); }
            var tenant = o.TenantId; var now = Now;
            if (string.CompareOrdinal(Iso(now), o.DeleteNotBefore) < 0) { refused = new("RetentionNotElapsed", $"The retention period has not passed: the earliest deletion is {o.DeleteNotBefore} UTC"); return ServiceResult<bool>.Ok(false); }
            if (await db.Set<TenantLegalHolds>().AnyAsync(h => h.TenantId == tenant && h.Scope == "All" && h.Status == "Active", ct)) { refused = new("LegalHold", "A legal hold applies to this tenant: the deletion waits until the operator releases it"); return ServiceResult<bool>.Ok(false); }
            var (_, problem) = RegionOf(tenant);
            if (problem is not null) { refused = new("Residency", problem); return ServiceResult<bool>.Ok(false); }
            if (tenant == TenantIds.Default) { refused = new("NotPending", "The default tenant is never deleted"); return ServiceResult<bool>.Ok(false); }

            var t = await db.Set<Tenants>().SingleAsync(x => x.Id == tenant, ct);
            var auditWorkspace = await SsoTenantsWorkspace(db, tenant, ct);
            var exportRow = await db.Set<TenantExports>().AsNoTracking().Where(e => e.OffboardingId == o.Id && (e.Status == "Done" || e.Status == "Expired") && e.VerifiedAt != null).OrderByDescending(e => e.CompletedAt).FirstOrDefaultAsync(ct);
            var conn = db.Database.GetDbConnection(); var tx = db.Database.CurrentTransaction!.GetDbTransaction();
            var map = await TenantDataMap.ClassifyAsync(conn, tx, ct);

            // files first (inside the transaction: a failure here rolls the whole deletion back and the job retries), collected before the rows that name them go
            var files = new List<string>();
            foreach (var (table, column, root) in new[] { ("Attachments", "StoragePath", attachments?.Directory), ("ExportJobs", "StoragePath", exportOptions?.Directory) })
            {
                if (root is null) continue;
                await using var cmd = TenantDataMap.Command(conn, tx, $"SELECT \"{column}\" FROM \"{table}\" WHERE {TenantDataMap.Predicate(map, table)} AND \"{column}\" IS NOT NULL", ("@t", tenant));
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) if (Resolve(root, rd.GetString(0)) is { } p) files.Add(p);
            }
            var purgeTables = map.Keys.Where(k => !TenantDataMap.Retained.Contains(k)).ToList();
            var order = await TenantDataMap.ParentsFirstAsync(conn, tx, purgeTables, ct); order.Reverse();   // children first
            long rowsPurged = 0; var tablesPurged = 0;
            await using (var defer = TenantDataMap.Command(conn, tx, "PRAGMA defer_foreign_keys = ON")) await defer.ExecuteNonQueryAsync(ct);
            var rules = await RuleSuspension.SuspendAsync(conn, tx, ct);
            foreach (var table in order)
            {
                await using var del = TenantDataMap.Command(conn, tx, $"DELETE FROM \"{table}\" WHERE {TenantDataMap.Predicate(map, table)}", ("@t", tenant));
                var n = await del.ExecuteNonQueryAsync(ct);
                if (n > 0) { rowsPurged += n; tablesPurged++; }
            }
            await RuleSuspension.RestoreAsync(conn, tx, rules, ct);
            await using (var fk = TenantDataMap.Command(conn, tx, "PRAGMA foreign_key_check")) await using (var rd = await fk.ExecuteReaderAsync(ct))
                if (await rd.ReadAsync(ct)) throw new InvalidOperationException($"The deletion would leave a dangling reference in {rd.GetString(0)}: nothing was deleted");
            var filesPurged = 0;
            foreach (var f in files.Distinct(StringComparer.Ordinal)) if (File.Exists(f)) { File.Delete(f); filesPurged++; }
            var folder = ExportFolder(tenant);
            if (Directory.Exists(folder)) { filesPurged += Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count(); Directory.Delete(folder, recursive: true); }
            if (residency is { Enabled: true })
                foreach (var kind in new[] { ResidencyKind.Data, ResidencyKind.Support })
                {
                    var p = residency.PathFor(tenant, kind);
                    if (Directory.Exists(p)) { filesPurged += Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Count(); Directory.Delete(p, recursive: true); }
                }

            // what is kept, and why
            var auditRows = await ScalarAsync(conn, tx, "SELECT COUNT(*) FROM AuditEvents WHERE TenantId = @t", tenant, ct);
            var heads = await ScalarAsync(conn, tx, "SELECT COUNT(*) FROM AuditChainHeads WHERE ChainId IN (SELECT DISTINCT WorkspaceId FROM AuditEvents WHERE TenantId = @t AND WorkspaceId IS NOT NULL)", tenant, ct);
            var retainUntil = Iso(now.AddYears(o.AuditRetentionYears)); var backupsExpire = now.AddDays(o.BackupWindowDays);
            var summary = JsonSerializer.Serialize(new object[]
            {
                new { table = "AuditEvents", rows = auditRows, reason = "Audit data is kept for the retention policy (Retention:AuditYears), and past it under a legal hold", until = retainUntil },
                new { table = "AuditChainHeads", rows = heads, reason = "The audit chain's heads, so the kept audit rows still verify", until = retainUntil },
                new { table = "Tenants", rows = 1, reason = "The organisation's own row is kept, suspended, so the deletion record has an owner", until = (string?)null },
                new { table = "TenantOffboardings, OffboardingChecklistItems, TenantExports, TenantLegalHolds, TenantDeletionCertificates", rows = 0, reason = "The record of this offboarding and the proof of the deletion", until = (string?)null },
            });

            // record it: the tenant, the offboarding (the trigger re-checks retention and hold), the checklist, the exports, the certificate
            t.Status = "Suspended"; t.Version++;
            o.Status = "Deleted"; o.DeletedAt = now; o.BackupsExpireAt = backupsExpire; o.AuditRetainUntil = retainUntil; o.Version++; o.LastChangedAt = now;
            foreach (var item in await db.Set<OffboardingChecklistItems>().Where(i => i.OffboardingId == o.Id && (i.ItemKey == ChecklistKeys.DataDeleted || i.ItemKey == ChecklistKeys.CertificateIssued)).ToListAsync(ct))
            { item.Status = "Done"; item.CompletedAt = now; item.Version++; }
            foreach (var ex in await db.Set<TenantExports>().Where(e => e.TenantId == tenant && e.Status == "Done").ToListAsync(ct))
            { ex.Status = "Expired"; ex.ExpiredAt = now; ex.StoragePath = null; ex.Version++; }
            await db.SaveChangesAsync(ct);   // the offboarding is Deleted (its trigger re-checks the retention period and the holds) BEFORE the certificate that depends on it is inserted
            var content = new { tenantSlug = t.Slug, tenantName = t.Name, region = o.Region, deletionRequestedAt = Iso(o.DeletionRequestedAt!.Value), deletionRequestedBy = o.DeletionRequestedByUserId, deleteNotBefore = o.DeleteNotBefore, deletedAt = Iso(now),
                tablesPurged, rowsPurged, filesPurged, rowsRetained = auditRows, retained = summary, exportId = exportRow?.Id, exportManifestSha256 = exportRow?.ManifestSha256, backupsExpireAt = Iso(backupsExpire), auditRetainUntil = retainUntil };
            var cert = new TenantDeletionCertificates
            {
                OffboardingId = o.Id, TenantSlug = t.Slug, TenantName = t.Name, Region = o.Region, DeletionRequestedAt = o.DeletionRequestedAt!.Value, DeletionRequestedByUserId = o.DeletionRequestedByUserId!, DeleteNotBefore = o.DeleteNotBefore!, DeletedAt = now,
                TablesPurged = tablesPurged, RowsPurged = (int)Math.Min(int.MaxValue, rowsPurged), FilesPurged = filesPurged, RowsRetained = (int)Math.Min(int.MaxValue, auditRows), RetainedSummary = summary, ExportId = exportRow?.Id, ExportManifestSha256 = exportRow?.ManifestSha256, BackupsExpireAt = backupsExpire,
                AuditRetainUntil = retainUntil, ContentSha256 = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(content))), IssuedAt = now, TenantId = tenant,
            };
            db.Set<TenantDeletionCertificates>().Add(cert);
            await FileAuditAsync(db, tenant, null, OffEntity, o.Id, "Delete", new { status = "DeletionRequested" }, new { status = "Deleted", tablesPurged, rowsPurged, filesPurged, rowsRetained = auditRows, certificate = cert.Id, requestedBy = o.DeletionRequestedByUserId }, auditWorkspace, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) return new("Failed", string.Join(" | ", r.Failures.Select(f => f.Message)));
        if (refused is not null) return refused;
        using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Export", "ExportFailed", $"tenant-delete:{offboardingId}", ct);
        return new("Deleted", "The tenant's live data is deleted and the certificate is issued");
    }

    private static async Task<long> ScalarAsync(System.Data.Common.DbConnection c, System.Data.Common.DbTransaction tx, string sql, string tenant, CancellationToken ct)
    {
        await using var cmd = TenantDataMap.Command(c, tx, sql, ("@t", tenant));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    // ---- maintenance (hourly, host-wide) ---------------------------------------------------------------------------------------------------

    public async Task<MaintenanceReport> RunMaintenanceAsync(CancellationToken ct)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        var now = Now; var problems = new List<string>(); int del = 0, exp = 0, expired = 0, audit = 0, backupsChecked = 0;
        List<TenantOffboardings> due; List<TenantExports> stuck, lapsed; List<TenantOffboardings> auditDue, backupDue;
        await using (var db = await OpenAsync(ct))
        {
            var iso = Iso(now);
            due = await db.Set<TenantOffboardings>().AsNoTracking().Where(o => o.Status == "DeletionRequested" && o.DeleteNotBefore != null && string.Compare(o.DeleteNotBefore, iso) <= 0).ToListAsync(ct);
            var queuedBefore = now.AddMinutes(-2);
            stuck = await db.Set<TenantExports>().AsNoTracking().Where(e => e.Status == "Queued" && e.RequestedAt <= queuedBefore).ToListAsync(ct);
            lapsed = await db.Set<TenantExports>().AsNoTracking().Where(e => e.Status == "Done" && e.ExpiresAt != null && e.ExpiresAt <= now).ToListAsync(ct);
            auditDue = await db.Set<TenantOffboardings>().AsNoTracking().Where(o => o.Status == "Deleted" && o.AuditPurgedAt == null && o.AuditRetainUntil != null && string.Compare(o.AuditRetainUntil, iso) <= 0).ToListAsync(ct);
            backupDue = await db.Set<TenantOffboardings>().AsNoTracking().Where(o => o.Status == "Deleted" && o.BackupsExpireAt != null && o.BackupsExpireAt <= now).ToListAsync(ct);
        }
        var slot = now.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
        foreach (var o in due) { await queue.EnqueueAsync(TenantIds.Default, DeleteJob, new { offboardingId = o.Id }, key: $"tenant-delete:{o.Id}@{slot}", ct: ct); del++; }
        foreach (var e in stuck) { await queue.EnqueueAsync(e.TenantId, ExportJob, new { exportId = e.Id }, key: $"tenant-export:{e.Id}", ct: ct); exp++; }
        foreach (var e in lapsed) if (await ExpireExportAsync(e.Id, ct)) expired++;
        foreach (var o in auditDue) { var res = await PurgeAuditAsync(o.Id, ct); if (res is null) audit++; else problems.Add(res); }
        foreach (var o in backupDue)
        {
            await using var db = await OpenAsync(ct);
            var item = await db.Set<OffboardingChecklistItems>().AsNoTracking().SingleOrDefaultAsync(i => i.OffboardingId == o.Id && i.ItemKey == ChecklistKeys.BackupsExpired, ct);
            if (item is null || item.Status == "Done") continue;
            backupsChecked++;
            var leftover = BackupsOlderThan(o.DeletedAt!.Value);
            if (leftover.Count > 0)
            {
                var msg = $"{leftover.Count} backup(s) made before the deletion of tenant {o.TenantId} are still present after {Iso(o.BackupsExpireAt!.Value)}: {string.Join(", ", leftover.Take(3).Select(Path.GetFileName))}";
                problems.Add(msg);
                using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Backup", "RetentionFailed", $"tenant-backups:{o.Id}", msg, ct: ct);
                continue;
            }
            await SetStepDoneAsync(o.Id, o.TenantId, ChecklistKeys.BackupsExpired, "Backups made before the deletion have aged out", ct);
            using (WorkspaceScope.HostWide()) await alerts.ResolveAsync("Backup", "RetentionFailed", $"tenant-backups:{o.Id}", ct);
        }
        return new(del, exp, expired, audit, backupsChecked, problems);
    }

    /// <summary>Backup files made before <paramref name="deletedAt"/> (they still hold the deleted data). Empty when no backup directory is configured here.</summary>
    public List<string> BackupsOlderThan(DateTime deletedAt)
    {
        if (backups is null || !Directory.Exists(backups.Directory)) return [];
        return [.. Directory.EnumerateFiles(backups.Directory, $"{BackupRunner.Prefix}*{BackupRunner.Extension}").Where(f => File.GetLastWriteTimeUtc(f) < deletedAt)];
    }

    private async Task SetStepDoneAsync(string offboardingId, string tenant, string key, string note, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var item = await db.Set<OffboardingChecklistItems>().SingleOrDefaultAsync(i => i.OffboardingId == offboardingId && i.ItemKey == key, ct);
            if (item is null || item.Status == "Done") return ServiceResult<bool>.Ok(false);
            item.Status = "Done"; item.CompletedAt = Now; item.Note = note; item.Version++;
            await FileAuditAsync(db, tenant, null, StepEntity, item.Id, "Complete", new { status = "Pending" }, new { key, item.Status }, null, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException("Could not record the checklist step: " + string.Join(" | ", r.Failures.Select(f => f.Message)));
    }

    private async Task<bool> ExpireExportAsync(string exportId, CancellationToken ct)
    {
        string? path = null; var ok = false;
        var r = await RunAsync<bool>(async db =>
        {
            var e = await db.Set<TenantExports>().SingleOrDefaultAsync(x => x.Id == exportId, ct);
            if (e is null || e.Status != "Done" || e.StoragePath is null) return ServiceResult<bool>.Ok(false);
            path = Path.GetFullPath(Path.Combine(ExportFolder(e.TenantId), e.StoragePath));
            if (File.Exists(path)) File.Delete(path);
            e.Status = "Expired"; e.ExpiredAt = Now; e.StoragePath = null; e.Version++;
            await FileAuditAsync(db, e.TenantId, null, ExportEntity, e.Id, "Expire", new { status = "Done" }, new { e.Status }, null, ct);
            await db.SaveChangesAsync(ct);
            ok = true;
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync("Export", "ExportFailed", $"tenant-export-expiry:{exportId}", $"The expired tenant export {exportId} could not be removed: {string.Join(" | ", r.Failures.Select(f => f.Message))}", ct: ct); return false; }
        return ok;
    }

    /// <summary>After the audit retention period: deletes the tenant's audit rows and chain heads, unless any legal hold applies (the trigger on the offboarding row re-checks both). Returns null on success, else why not.</summary>
    public async Task<string?> PurgeAuditAsync(string offboardingId, CancellationToken ct)
    {
        using var _ = TenantScope.HostWide(); using var __ = WorkspaceScope.HostWide();
        await RequireSqliteAsync("The audit purge", ct);
        string? refused = null;
        var purgedChains = new List<string>();   // REOS-238: the workspace chains this purge removes, retired in the anchor log once it commits (the host-wide chain is REOS-239's)
        var r = await RunAsync<bool>(async db =>
        {
            var o = await db.Set<TenantOffboardings>().SingleOrDefaultAsync(x => x.Id == offboardingId, ct);
            if (o is null || o.Status != "Deleted" || o.AuditPurgedAt != null) { refused = "Nothing to purge"; return ServiceResult<bool>.Ok(false); }
            var now = Now;
            if (string.CompareOrdinal(Iso(now), o.AuditRetainUntil) < 0) { refused = $"The audit data is kept until {o.AuditRetainUntil}"; return ServiceResult<bool>.Ok(false); }
            if (await db.Set<TenantLegalHolds>().AnyAsync(h => h.TenantId == o.TenantId && h.Status == "Active", ct)) { refused = "A legal hold applies: the audit data is kept"; return ServiceResult<bool>.Ok(false); }
            o.AuditPurgedAt = now; o.Version++; o.LastChangedAt = now;
            await db.SaveChangesAsync(ct);   // the trigger re-checks the retention end and the holds
            var conn = db.Database.GetDbConnection(); var tx = db.Database.CurrentTransaction!.GetDbTransaction();
            var rules = await RuleSuspension.SuspendAsync(conn, tx, ct);
            await using (var q = TenantDataMap.Command(conn, tx, "SELECT DISTINCT WorkspaceId FROM AuditEvents WHERE TenantId = @t AND WorkspaceId IS NOT NULL", ("@t", o.TenantId)))
            await using (var rd = await q.ExecuteReaderAsync(ct)) while (await rd.ReadAsync(ct)) purgedChains.Add(rd.GetString(0));
            await using (var d1 = TenantDataMap.Command(conn, tx, "DELETE FROM AuditChainHeads WHERE ChainId IN (SELECT DISTINCT WorkspaceId FROM AuditEvents WHERE TenantId = @t AND WorkspaceId IS NOT NULL)", ("@t", o.TenantId))) await d1.ExecuteNonQueryAsync(ct);
            long n;
            await using (var d2 = TenantDataMap.Command(conn, tx, "DELETE FROM AuditEvents WHERE TenantId = @t", ("@t", o.TenantId))) n = await d2.ExecuteNonQueryAsync(ct);
            await RuleSuspension.RestoreAsync(conn, tx, rules, ct);
            var row = Audit(db, null, null, OffEntity, o.Id, "AuditPurge", null, new { tenant = o.TenantId, auditRows = n });   // filed under the operator's own (default) tenant: the tenant's audit data is what was just deleted
            row.WorkspaceId = null; row.TenantId = TenantIds.Default;
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) return string.Join(" | ", r.Failures.Select(f => f.Message));
        if (refused is null && auditAnchors is not null && purgedChains.Count > 0) await auditAnchors.RetireChainsAsync(purgedChains, ct);
        return refused;
    }
}
