using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using QuestPDF.Fluent;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.Exports.Documents;
using ReleaseMgmt.Infrastructure.Exports.Reports;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Email;

/// <summary>
/// REOS-217: <c>Notifications:ScheduledReports:*</c>. <c>MaxAttempts</c> 3 builds of one send, <c>RetryMinutes</c> 5 (doubling), <c>LeaseMinutes</c> 10 (how long a host that claimed a send keeps it before another may take it over),
/// <c>CatchUpHours</c> 12 (a scheduled send not started within this long of its time is recorded as missed, never sent late), <c>PollSeconds</c> 30, <c>MaxAttachmentBytes</c> 5 MB (at most 10 MB, the schema's own limit).
/// </summary>
public sealed record ScheduledReportOptions(int MaxAttempts, int RetryMinutes, int LeaseMinutes, int CatchUpHours, TimeSpan Poll, bool WorkerEnabled, long MaxAttachmentBytes)
{
    public static ScheduledReportOptions From(IConfiguration c)
    {
        static double D(IConfiguration c, string key, double def, double min, double max) =>
            Math.Clamp(double.TryParse(c[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def, min, max);
        return new((int)D(c, "Notifications:ScheduledReports:MaxAttempts", 3, 1, 10), (int)D(c, "Notifications:ScheduledReports:RetryMinutes", 5, 0, 1440), (int)D(c, "Notifications:ScheduledReports:LeaseMinutes", 10, 1, 1440),
            (int)D(c, "Notifications:ScheduledReports:CatchUpHours", 12, 1, 168), TimeSpan.FromSeconds(D(c, "Notifications:ScheduledReports:PollSeconds", 30, 0.05, 3600)),
            !string.Equals(c["Notifications:ScheduledReports:Worker:Enabled"], "false", StringComparison.OrdinalIgnoreCase),
            (long)D(c, "Notifications:ScheduledReports:MaxAttachmentBytes", 5_242_880, 10_000, 10_485_760));
    }
}

/// <summary>The result of building a report as its owner: the model, or why not (<see cref="Permanent"/>: it will not work on a retry, the owner lost access or the report is gone).</summary>
public sealed record ScheduledReportBuild(ReportModel? Model, string? Guard = null, string? Message = null, bool Permanent = false)
{
    public bool IsOk => Model is not null;
}

/// <summary>
/// REOS-217: where a scheduled report's content comes from. The implementation (in the API project, because the analytics tabs resolve their window and workspaces from a request) builds the report <b>as the owner</b>: through the same code as
/// the owner's own export, with the owner's workspace membership and nothing wider. It never reads as anyone else.
/// </summary>
public interface IScheduledReportSource
{
    /// <summary>The reports this person may read in the workspace now (a module's only while it is on; filtered by the person's role).</summary>
    Task<IReadOnlyList<ReportInfo>> CatalogAsync(string workspaceId, string userId, CancellationToken ct);
    Task<ScheduledReportBuild> BuildAsync(string workspaceId, string ownerUserId, string reportKey, IReadOnlyDictionary<string, string> filters, CancellationToken ct);
}

public sealed record ScheduledReportInput(string? Name, string? ReportKey, string? Section, string? Format, IReadOnlyDictionary<string, string>? Filters, string? Frequency, int? WeekDay, int? DayOfMonth, string? RunOn, string? SendTime, string? ZoneId, string? Subject);

public sealed record ScheduledReportView(string Id, string Name, string ReportKey, string ReportTitle, string? Section, string Format, IReadOnlyDictionary<string, string> Filters, string Frequency, int? WeekDay, int? DayOfMonth, string? RunOn,
    string SendTime, string ZoneId, string Subject, string When, string OwnerUserId, string OwnerName, bool OwnedByViewer, string Status, string? PauseReason, string? ActivatedAt, string? PausedAt, string? CompletedAt, string? NextFireAt,
    int RecipientCount, int ActiveRecipientCount, int ExternalRecipientCount, string? LastSendStatus, string? LastSendAt, string CreatedAt, int Version);
public sealed record ScheduledReportRecipientView(string Id, string Kind, string? UserId, string Name, string Address, bool Unsubscribed, string? UnsubscribedAt, string CreatedAt, int Version);
public sealed record ScheduledReportStatusView(bool EmailEnabled, bool PublicUrlSet, bool CanSend, string? CannotSendBecause, long MaxAttachmentBytes, string AsOf);
public sealed record ScheduledReportDetail(ScheduledReportView Schedule, IReadOnlyList<ScheduledReportRecipientView> Recipients, ScheduledReportStatusView Status);
public sealed record ScheduledReportList(IReadOnlyList<ScheduledReportView> Schedules, ScheduledReportStatusView Status);
public sealed record ScheduledReportPreview(string Subject, string Html, string Text, string BodyHash, bool NothingToReport, int RowCount, string? AttachmentName, long? AttachmentSize, string? AttachmentSha256, string GeneratedAt,
    int RecipientCount, int ExternalRecipientCount, string OwnerName, string UnsubscribePlaceholder);
public sealed record ScheduledReportSendView(string Id, string ScheduleId, string ScheduleName, string Kind, string Status, string ReportKey, string Format, IReadOnlyDictionary<string, string> Filters, string OwnerName, string? RequestedBy,
    int? RowCount, int? RecipientCount, int Sent, int Waiting, int Bounced, int GivenUp, int Suppressed, string? BodyHash, string? AttachmentName, long? AttachmentSize, string? AttachmentSha256, int AttemptCount, string? NextAttemptAt,
    string? LastError, string CreatedAt, string? FinishedAt, string PeriodKey, int Version);
public sealed record ScheduledReportSendCopy(ScheduledReportSendView Send, string? Subject, string? Html, string? Text);
public sealed record ScheduledReportAttachment(string Name, string ContentType, byte[] Bytes, string Sha256);
public sealed record ScheduledReportUnsubscribed(bool Found, bool AlreadyUnsubscribed, string Name, string ScheduleName);

/// <summary>
/// REOS-217 (D61): scheduled reports, the generalisation of the weekly digest's mechanism: any report of the export catalogue (REOS-213) goes by email on a schedule to chosen recipients. <b>Opt-in</b>: a schedule is made as a Draft and nothing is
/// built, queued or sent until a person switches it on (a confirmation that states who gets it). Each recipient's copy is an <c>EmailOutbox</c> row (category ScheduledReport), so retries, bounces, the suppression list and the per-address
/// alerts are the email feature's own; a PDF or CSV travels as an attachment read from the send's stored copy.
/// <para><b>Exactly once.</b> A scheduled send is claimed by inserting its <c>ScheduledReportSends</c> row; <c>UNIQUE (ScheduleId, PeriodKey)</c> lets exactly one host win. The winner holds a lease (<c>NextAttemptAt</c>) while it builds; if it dies the
/// lease runs out and any host takes the row over (an optimistic <c>Version</c> update decides who). Each recipient's message has a dedup key, so a send built twice still mails once. Time comes from the injected clock.</para>
/// <para><b>Never silent.</b> A failed build is retried with growing waits and, at the last attempt, given up on; every failure raises one <c>Notifications/DeliveryFailed</c> alert per schedule (and its live push) that resolves on the next success.
/// A report with no rows is recorded as NoData and not mailed. Every send is audited (recipients, report, filters, row count, SHA-256 of what was sent) and a copy is stored.</para>
/// <para><b>Who can read what.</b> The report is built as the schedule's owner (<see cref="IScheduledReportSource"/>): that person's read scope, never wider. If the owner stops being an active member, or the report is no longer available to them, the schedule
/// pauses and says why. A person recipient receives only a report their role may read; an outside address is typed by an administrator and confirmed before anything is sent to it.</para>
/// </summary>
public sealed class ScheduledReportService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IScheduledReportSource source, EmailQueue queue, EmailOptions email, ScheduledReportOptions options, PublicLinks links,
    IDataProtectionProvider dataProtection, SyncAlertWriter alerts, DisplayClock clock, ExportOptions exportOptions, ILogger<ScheduledReportService> log, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    public const string Entity = "ScheduledReport", RecipientEntity = "ScheduledReportRecipient", SendEntity = "ScheduledReportSend", UnsubscribePurpose = "ReleaseMgmt.ScheduledReport.Unsubscribe.v1", UnsubscribePath = "/api/v1/scheduled-reports/unsubscribe";
    private const string Iso = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    private static readonly System.Text.RegularExpressions.Regex KeyOk = new("^[A-Za-z0-9_.-]{1,40}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    // ---- reading -----------------------------------------------------------------------------------------------------------------------

    private ScheduledReportStatusView Status()
    {
        var because = !email.Enabled ? "Email delivery is off on this host (Notifications:Smtp:Enabled), so nothing can be sent."
            : links.BaseUrl is null ? "App:PublicBaseUrl is not set, so a report has no unsubscribe link and is not sent." : null;
        return new ScheduledReportStatusView(email.Enabled, links.BaseUrl is not null, because is null, because, options.MaxAttachmentBytes, Now.ToString(Iso));
    }

    public async Task<IReadOnlyList<ReportInfo>> CatalogAsync(Actor actor, CancellationToken ct = default) =>
        await source.CatalogAsync(WorkspaceScope.Current ?? WorkspaceIds.Default, actor.UserId, ct);

    public async Task<ScheduledReportList> ListAsync(Actor viewer, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var ids = await db.Set<ScheduledReports>().AsNoTracking().OrderBy(s => s.Name).Select(s => s.Id).ToListAsync(ct);
        return new ScheduledReportList(await ViewsAsync(db, ids, viewer.UserId, ct), Status());
    }

    public async Task<ScheduledReportDetail?> GetAsync(string id, Actor viewer, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var v = (await ViewsAsync(db, [id], viewer.UserId, ct)).FirstOrDefault();
        return v is null ? null : new ScheduledReportDetail(v, await RecipientViewsAsync(db, id, ct), Status());
    }

    private async Task<List<ScheduledReportView>> ViewsAsync(ReleaseDbContext db, IReadOnlyList<string> ids, string viewerId, CancellationToken ct)
    {
        var rows = await db.Set<ScheduledReports>().AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        var users = await db.Set<Users>().AsNoTracking().Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var counts = (await db.Set<ScheduledReportRecipients>().AsNoTracking().Where(r => ids.Contains(r.ScheduleId)).Select(r => new { r.ScheduleId, r.UserId, Unsub = r.UnsubscribedAt != null }).ToListAsync(ct))
            .GroupBy(r => r.ScheduleId).ToDictionary(g => g.Key, g => (Total: g.Count(), Active: g.Count(x => !x.Unsub), External: g.Count(x => !x.Unsub && x.UserId == null)));
        var last = (await db.Set<ScheduledReportSends>().AsNoTracking().Where(s => ids.Contains(s.ScheduleId)).Select(s => new { s.ScheduleId, s.Status, s.CreatedAt, s.Id }).ToListAsync(ct))
            .GroupBy(s => s.ScheduleId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).First());
        var now = Now;
        return [.. ids.Select(id => rows.FirstOrDefault(r => r.Id == id)).Where(r => r is not null).Select(s =>
        {
            string? next = null;
            if (s!.Status == "Active" && ScheduledReportSchedule.NextFire(s.Frequency, s.WeekDay, s.DayOfMonth, DayText(s.RunOn), TimeOf(s.SendTime), ZoneOf(s.ZoneId), now) is { } n) next = n.ToString(Iso);
            var c = counts.GetValueOrDefault(s.Id);
            var l = last.GetValueOrDefault(s.Id);
            return new ScheduledReportView(s.Id, s.Name, s.ReportKey, TitleOf(s.ReportKey), s.Section, s.Format, FiltersOf(s.FiltersJson), s.Frequency, s.WeekDay, s.DayOfMonth, DayText(s.RunOn), s.SendTime, s.ZoneId, s.Subject,
                ScheduledReportSchedule.FrequencyWords(s.Frequency, s.WeekDay, s.DayOfMonth, DayText(s.RunOn), s.SendTime, s.ZoneId), s.OwnerUserId, users.GetValueOrDefault(s.OwnerUserId, s.OwnerUserId), s.OwnerUserId == viewerId, s.Status, s.PauseReason,
                s.ActivatedAt?.ToString(Iso), s.PausedAt?.ToString(Iso), s.CompletedAt?.ToString(Iso), next, c.Total, c.Active, c.External, l?.Status, l?.CreatedAt.ToString(Iso), s.CreatedAt.ToString(Iso), s.Version);
        })];
    }

    private static string? DayText(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static TimeOnly TimeOf(string t) => ExecDigestSchedule.TryTime(t, out var x) ? x : new TimeOnly(8, 0);
    private static TimeZoneInfo ZoneOf(string id) => ExecDigestSchedule.TryZone(id, out var z) ? z : TimeZoneInfo.Utc;
    private static string TitleOf(string key) => ReportService.FindCore(key)?.Title ?? AnalyticsReport.Find(key)?.Title ?? key;
    private static IReadOnlyDictionary<string, string> FiltersOf(string json)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []; }
        catch (JsonException) { return new Dictionary<string, string>(); }
    }

    private static async Task<List<ScheduledReportRecipientView>> RecipientViewsAsync(ReleaseDbContext db, string scheduleId, CancellationToken ct)
    {
        var rows = await (from r in db.Set<ScheduledReportRecipients>().AsNoTracking().Where(r => r.ScheduleId == scheduleId)
                          join u in db.Set<Users>().AsNoTracking() on r.UserId equals u.Id into us
                          from u in us.DefaultIfEmpty()
                          orderby r.CreatedAt, r.Id
                          select new { r, u }).ToListAsync(ct);
        return rows.Select(x => new ScheduledReportRecipientView(x.r.Id, x.r.UserId is null ? "External" : "Internal", x.r.UserId, x.u?.DisplayName ?? x.r.Address!, x.u?.Email ?? x.r.Address!, x.r.UnsubscribedAt is not null,
            x.r.UnsubscribedAt?.ToString(Iso), x.r.CreatedAt.ToString(Iso), x.r.Version)).ToList();
    }

    // ---- making and changing a schedule --------------------------------------------------------------------------------------------------

    private sealed record Valid(string Name, string ReportKey, string? Section, string Format, string FiltersJson, string Frequency, int? WeekDay, int? DayOfMonth, DateOnly? RunOn, string SendTime, string ZoneId, string Subject);

    private static (Valid? Value, List<GuardFailure> Failures) Validate(ScheduledReportInput i, string? fixedReportKey, string defaultZone)
    {
        var fail = new List<GuardFailure>();
        var name = (i.Name ?? "").Trim();
        if (name.Length is < 1 or > 100 || name.IndexOfAny(['\r', '\n']) >= 0) fail.Add(new(ScheduledReportGuards.BadName, "The name is 1 to 100 characters on one line"));
        var key = fixedReportKey ?? (i.ReportKey ?? "").Trim().ToLowerInvariant();
        if (key.Length is < 1 or > 40 || key.Any(c => !(char.IsAsciiLetterOrDigit(c) && !char.IsUpper(c)) && c != '-')) fail.Add(new(ScheduledReportGuards.UnknownReport, "Choose a report from the list"));
        var format = i.Format ?? ScheduledReportFormats.Html;
        if (!ScheduledReportFormats.All.Contains(format)) fail.Add(new(ScheduledReportGuards.BadFormat, "The format is Html (in the email), Pdf or Csv (attached)"));
        var section = string.IsNullOrWhiteSpace(i.Section) ? null : i.Section.Trim().ToLowerInvariant();
        if (section is not null && (format != ScheduledReportFormats.Csv || section.Length > 40 || section.Any(c => !(char.IsAsciiLetterOrDigit(c) && !char.IsUpper(c)) && c != '-'))) fail.Add(new(ScheduledReportGuards.BadSection, "Only a CSV picks one table of the report"));
        var filters = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in i.Filters ?? new Dictionary<string, string>())
        {
            if (!KeyOk.IsMatch(k) || k.Equals("section", StringComparison.OrdinalIgnoreCase) || v is null || v.Length > 200 || v.IndexOfAny(['\r', '\n']) >= 0) { fail.Add(new(ScheduledReportGuards.BadFilters, $"The filter '{(k.Length > 40 ? k[..40] : k)}' is not one a report takes")); break; }
            if (v.Trim().Length > 0) filters[k] = v.Trim();
        }
        var filtersJson = JsonSerializer.Serialize(filters);
        if (filters.Count > 20 || filtersJson.Length > 2000) fail.Add(new(ScheduledReportGuards.BadFilters, "Too many filters, or too long"));
        var freq = i.Frequency ?? "";
        if (!ScheduledReportSchedule.Frequencies.Contains(freq)) fail.Add(new(ScheduledReportGuards.BadFrequency, "The schedule is weekly, monthly or once"));
        int? wd = null, dom = null; DateOnly? runOn = null;
        if (freq == ScheduledReportSchedule.Weekly) { if (i.WeekDay is < 0 or > 6 or null) fail.Add(new(ScheduledReportGuards.BadWeekDay, "The day is Sunday to Saturday")); else wd = i.WeekDay; }
        if (freq == ScheduledReportSchedule.Monthly) { if (i.DayOfMonth is < 1 or > 28 or null) fail.Add(new(ScheduledReportGuards.BadDayOfMonth, "The day of the month is 1 to 28, so every month has it")); else dom = i.DayOfMonth; }
        if (freq == ScheduledReportSchedule.Once) { if (!ScheduledReportSchedule.TryRunOn(i.RunOn, out var d)) fail.Add(new(ScheduledReportGuards.BadRunOn, "The day is a date such as 2026-12-24")); else runOn = d; }
        var sendTime = i.SendTime ?? ScheduledReportSchedule.DefaultTime;
        if (!ExecDigestSchedule.TryTime(sendTime, out _)) fail.Add(new(ScheduledReportGuards.BadTime, "The time is hours and minutes, such as 08:00"));
        var zone = i.ZoneId ?? defaultZone;
        if (!ExecDigestSchedule.TryZone(zone, out _)) fail.Add(new(ScheduledReportGuards.BadZone, "The time zone is not one this host knows; use its name, such as America/Chicago or Europe/London"));
        var subject = (i.Subject ?? name).Trim();
        if (subject.Length is < 1 or > 150 || subject.IndexOfAny(['\r', '\n']) >= 0) fail.Add(new(ScheduledReportGuards.BadSubject, "The subject is 1 to 150 characters on one line"));
        return fail.Count > 0 ? (null, fail) : (new Valid(name, key, section, format, filtersJson, freq, wd, dom, runOn, sendTime, zone, subject), fail);
    }

    private static string FieldsOf(ScheduledReports s) => JsonSerializer.Serialize(new { s.Name, s.Section, s.Format, s.FiltersJson, s.Frequency, s.WeekDay, s.DayOfMonth, RunOn = DayText(s.RunOn), s.SendTime, s.ZoneId, s.Subject, s.OwnerUserId, s.Status });

    private async Task<GuardFailure?> CheckReportAsync(string workspaceId, string key, string ownerUserId, CancellationToken ct)
    {
        var catalog = await source.CatalogAsync(workspaceId, ownerUserId, ct);
        return catalog.Any(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase)) ? null
            : new GuardFailure(ScheduledReportGuards.UnknownReport, "That report is not available to you in this workspace (its module may be off, or your role may not read it).");
    }

    /// <summary>Makes a schedule as a Draft (off). The person making it is its owner: the report is built with their access.</summary>
    public async Task<ServiceResult<ScheduledReportView>> CreateAsync(ScheduledReportInput input, Actor actor, CancellationToken ct = default)
    {
        var (v, fail) = Validate(input, null, clock.Zone.Id);
        if (v is null) return ServiceResult<ScheduledReportView>.Fail(fail);
        var ws = WorkspaceScope.Current ?? WorkspaceIds.Default;
        if (await CheckReportAsync(ws, v.ReportKey, actor.UserId, ct) is { } bad) return ServiceResult<ScheduledReportView>.Fail(bad);
        return await RunAsync<ScheduledReportView>(async db =>
        {
            if (await db.Set<ScheduledReports>().AnyAsync(s => s.Name == v.Name, ct)) return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.DuplicateName, "A schedule with that name already exists in this workspace."));
            var now = Now;
            var s = new ScheduledReports
            {
                WorkspaceId = Memberships.WorkspaceOf(db), Name = v.Name, ReportKey = v.ReportKey, Section = v.Section, Format = v.Format, FiltersJson = v.FiltersJson, Frequency = v.Frequency, WeekDay = v.WeekDay, DayOfMonth = v.DayOfMonth, RunOn = v.RunOn,
                SendTime = v.SendTime, ZoneId = v.ZoneId, Subject = v.Subject, OwnerUserId = actor.UserId, Status = "Draft", CreatedByUserId = actor.UserId, CreatedAt = now, LastChangedByUserId = actor.UserId, LastChangedAt = now,
            };
            db.Set<ScheduledReports>().Add(s);
            Audit(db, actor, null, Entity, s.Id, "Created", null, new { s.ReportKey, fields = JsonDocument.Parse(FieldsOf(s)).RootElement });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ScheduledReportView>.Ok((await ViewsAsync(db, [s.Id], actor.UserId, ct))[0]);
        }, ct);
    }

    /// <summary>Changes what a schedule says and when. The report cannot change (make a new schedule) and neither can the owner (see <see cref="TakeOverAsync"/>); the status does not change here.</summary>
    public async Task<ServiceResult<ScheduledReportView>> UpdateAsync(string id, ScheduledReportInput input, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        return await RunAsync<ScheduledReportView>(async db =>
        {
            var s = await db.Set<ScheduledReports>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return ServiceResult<ScheduledReportView>.NotFound("scheduled report");
            if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<ScheduledReportView>.Conflict((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
            if (s.Status == "Completed") return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.WrongState, "A completed one-off schedule does not change. Make a new schedule."));
            var (v, fail) = Validate(input, s.ReportKey, s.ZoneId);
            if (v is null) return ServiceResult<ScheduledReportView>.Fail(fail);
            if (await db.Set<ScheduledReports>().AnyAsync(x => x.Id != id && x.Name == v.Name, ct)) return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.DuplicateName, "A schedule with that name already exists in this workspace."));
            var before = FieldsOf(s);
            s.Name = v.Name; s.Section = v.Section; s.Format = v.Format; s.FiltersJson = v.FiltersJson; s.Frequency = v.Frequency; s.WeekDay = v.WeekDay; s.DayOfMonth = v.DayOfMonth; s.RunOn = v.RunOn; s.SendTime = v.SendTime; s.ZoneId = v.ZoneId; s.Subject = v.Subject;
            s.LastChangedByUserId = actor.UserId; s.LastChangedAt = Now; s.Version++;
            if (s.Status == "Active") s.ActivatedAt = Now;   // a changed schedule does not send a time it has already passed
            Audit(db, actor, null, Entity, s.Id, "Updated", JsonDocument.Parse(before).RootElement, JsonDocument.Parse(FieldsOf(s)).RootElement);
            await db.SaveChangesAsync(ct);
            return ServiceResult<ScheduledReportView>.Ok((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
        }, ct);
    }

    /// <summary>Makes the person the owner: the report is built with their access from now on. Another person's schedule is theirs only on purpose; the screen asks first and says so.</summary>
    public async Task<ServiceResult<ScheduledReportView>> TakeOverAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        await RunAsync<ScheduledReportView>(async db =>
        {
            var s = await db.Set<ScheduledReports>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return ServiceResult<ScheduledReportView>.NotFound("scheduled report");
            if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<ScheduledReportView>.Conflict((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
            if (s.Status == "Completed") return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.WrongState, "A completed one-off schedule does not change."));
            if (s.OwnerUserId == actor.UserId) return ServiceResult<ScheduledReportView>.Ok((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
            if (await CheckReportAsync(s.WorkspaceId, s.ReportKey, actor.UserId, ct) is { } bad) return ServiceResult<ScheduledReportView>.Fail(bad);
            var was = s.OwnerUserId;
            s.OwnerUserId = actor.UserId; s.LastChangedByUserId = actor.UserId; s.LastChangedAt = Now; s.Version++;
            Audit(db, actor, null, Entity, s.Id, "OwnerChanged", new { owner = was }, new { owner = actor.UserId });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ScheduledReportView>.Ok((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
        }, ct);

    private static GuardFailure NotOwner() => new(ScheduledReportGuards.NotOwner, "The report is built with its owner's access, so only the owner can preview, test, send or switch it on. Take the schedule over first if it should be yours.");

    /// <summary>Switches a schedule on (or resumes it). The owner only; needs email on, the public address, a report the owner may read, a recipient who has not unsubscribed, and (a one-off) a day that has not passed. It does not send a time that has already passed.</summary>
    public async Task<ServiceResult<ScheduledReportView>> ActivateAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        if (!email.Enabled) return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.EmailOff, "Email delivery is off on this host (Notifications:Smtp:Enabled), so a schedule cannot be switched on."));
        if (links.BaseUrl is null) return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.PublicUrlMissing, "App:PublicBaseUrl is not set. Every report carries an unsubscribe link, so a schedule cannot be switched on without it."));
        return await RunAsync<ScheduledReportView>(async db =>
        {
            var s = await db.Set<ScheduledReports>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return ServiceResult<ScheduledReportView>.NotFound("scheduled report");
            if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<ScheduledReportView>.Conflict((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
            if (s.Status == "Active") return ServiceResult<ScheduledReportView>.Ok((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
            if (s.Status == "Completed") return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.WrongState, "A completed one-off schedule does not run again. Make a new schedule."));
            if (s.OwnerUserId != actor.UserId) return ServiceResult<ScheduledReportView>.Fail(NotOwner());
            if (await CheckReportAsync(s.WorkspaceId, s.ReportKey, s.OwnerUserId, ct) is { } bad) return ServiceResult<ScheduledReportView>.Fail(bad);
            if (!await db.Set<ScheduledReportRecipients>().AnyAsync(r => r.ScheduleId == id && r.UnsubscribedAt == null, ct))
                return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.NoRecipients, "Add at least one recipient who has not unsubscribed before switching the schedule on."));
            // a dry run as the owner: a filter the report refuses is told now, in the report's own words, not found out by a failed send on the first day
            var probe = await source.BuildAsync(s.WorkspaceId, s.OwnerUserId, s.ReportKey, FiltersOf(s.FiltersJson), ct);
            if (!probe.IsOk) return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(probe.Permanent && probe.Guard == ScheduledReportGuards.NoAccess ? ScheduledReportGuards.NoAccess : ScheduledReportGuards.BadFilters, "The report cannot be built with these filters: " + probe.Message));
            var now = Now;
            if (s.Frequency == ScheduledReportSchedule.Once && ScheduledReportSchedule.NextFire(s.Frequency, s.WeekDay, s.DayOfMonth, DayText(s.RunOn), TimeOf(s.SendTime), ZoneOf(s.ZoneId), now) is null)
                return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.BadRunOn, "The day and time of this one-off have passed. Change them first."));
            var was = s.Status;
            s.Status = "Active"; s.ActivatedAt = now; s.PausedAt = null; s.PauseReason = null; s.LastChangedByUserId = actor.UserId; s.LastChangedAt = now; s.Version++;
            Audit(db, actor, null, Entity, s.Id, was == "Paused" ? "Resumed" : "Enabled", new { status = was }, new { status = s.Status, recipients = await db.Set<ScheduledReportRecipients>().AsNoTracking().Where(r => r.ScheduleId == id && r.UnsubscribedAt == null).CountAsync(ct) });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ScheduledReportView>.Ok((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
        }, ct);
    }

    /// <summary>Pauses a schedule: anyone who may manage schedules can (it only stops mail). Nothing is built or sent while it is paused; resuming does not send what was missed.</summary>
    public async Task<ServiceResult<ScheduledReportView>> PauseAsync(string id, string? reason, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        await RunAsync<ScheduledReportView>(async db =>
        {
            var s = await db.Set<ScheduledReports>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return ServiceResult<ScheduledReportView>.NotFound("scheduled report");
            if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<ScheduledReportView>.Conflict((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
            if (s.Status == "Paused") return ServiceResult<ScheduledReportView>.Ok((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
            if (s.Status != "Active") return ServiceResult<ScheduledReportView>.Fail(new GuardFailure(ScheduledReportGuards.WrongState, "Only a schedule that is on can be paused."));
            var why = string.IsNullOrWhiteSpace(reason) ? "Paused by a person." : reason.Trim().Replace('\r', ' ').Replace('\n', ' ');
            if (why.Length > 300) why = why[..300];
            var now = Now;
            s.Status = "Paused"; s.ActivatedAt = null; s.PausedAt = now; s.PauseReason = why; s.LastChangedByUserId = actor.UserId; s.LastChangedAt = now; s.Version++;
            Audit(db, actor, null, Entity, s.Id, "Paused", new { status = "Active" }, new { status = "Paused", reason = why });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ScheduledReportView>.Ok((await ViewsAsync(db, [id], actor.UserId, ct))[0]);
        }, ct);

    public async Task<ServiceResult<ScheduledReportRecipientView>> AddRecipientAsync(string scheduleId, string? userId, string? address, Actor actor, CancellationToken ct = default)
    {
        userId = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim(); address = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
        if ((userId is null) == (address is null)) return ServiceResult<ScheduledReportRecipientView>.Fail(new GuardFailure(ScheduledReportGuards.BadAddress, "Name a person of this workspace or an email address, not both and not neither."));
        if (address is not null && !EmailGuards.IsAddress(address)) return ServiceResult<ScheduledReportRecipientView>.Fail(new GuardFailure(ScheduledReportGuards.BadAddress, "That is not one plain email address such as name@example.com."));
        return await RunAsync<ScheduledReportRecipientView>(async db =>
        {
            var s = await db.Set<ScheduledReports>().SingleOrDefaultAsync(x => x.Id == scheduleId, ct);
            if (s is null) return ServiceResult<ScheduledReportRecipientView>.NotFound("scheduled report");
            if (s.Status == "Completed") return ServiceResult<ScheduledReportRecipientView>.Fail(new GuardFailure(ScheduledReportGuards.WrongState, "A completed one-off schedule does not change."));
            if (userId is not null)
            {
                var role = await MemberRoleAsync(db, userId, s.WorkspaceId, ct);
                if (role is null) return ServiceResult<ScheduledReportRecipientView>.Fail(new GuardFailure(ScheduledReportGuards.NotMember, "That person is not an active member of this workspace."));
                if (!ScheduledReportAccess.MayRead(s.ReportKey, role)) return ServiceResult<ScheduledReportRecipientView>.Fail(new GuardFailure(ScheduledReportGuards.NotAllowed, "That person's role does not allow them to read this report, so it is not sent to them."));
            }
            var existing = await db.Set<ScheduledReportRecipients>().SingleOrDefaultAsync(r => r.ScheduleId == scheduleId && (userId != null ? r.UserId == userId : r.Address == address), ct);
            if (existing is not null)
                return ServiceResult<ScheduledReportRecipientView>.Fail(existing.UnsubscribedAt is not null
                    ? new GuardFailure(ScheduledReportGuards.Unsubscribed, "They unsubscribed themselves from this report. If they have asked to hear from it again, remove their entry first, then add them.")
                    : new GuardFailure(ScheduledReportGuards.AlreadyRecipient, "They already get this report."));
            var r = new ScheduledReportRecipients { WorkspaceId = s.WorkspaceId, ScheduleId = scheduleId, UserId = userId, Address = address, CreatedByUserId = actor.UserId, CreatedAt = Now };
            db.Set<ScheduledReportRecipients>().Add(r);
            Audit(db, actor, null, RecipientEntity, r.Id, "Added", null, new { schedule = scheduleId, kind = userId is null ? "External" : "Internal", userId, address });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ScheduledReportRecipientView>.Ok((await RecipientViewsAsync(db, scheduleId, ct)).Single(x => x.Id == r.Id));
        }, ct);
    }

    public async Task<ServiceResult<bool>> RemoveRecipientAsync(string scheduleId, string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        await RunAsync<bool>(async db =>
        {
            var r = await db.Set<ScheduledReportRecipients>().SingleOrDefaultAsync(x => x.Id == id && x.ScheduleId == scheduleId, ct);
            if (r is null) return ServiceResult<bool>.NotFound("recipient");
            if (VersionMismatch(expectedVersion, r.Version)) return ServiceResult<bool>.Conflict((await RecipientViewsAsync(db, scheduleId, ct)).Single(x => x.Id == id));
            var s = await db.Set<ScheduledReports>().SingleAsync(x => x.Id == scheduleId, ct);
            if (s.Status == "Active" && r.UnsubscribedAt is null && !await db.Set<ScheduledReportRecipients>().AnyAsync(x => x.ScheduleId == scheduleId && x.Id != id && x.UnsubscribedAt == null, ct))
                return ServiceResult<bool>.Fail(new GuardFailure(ScheduledReportGuards.NoRecipients, "This is the last recipient and the schedule is on. Pause the schedule first, or add another recipient."));
            db.Set<ScheduledReportRecipients>().Remove(r);
            Audit(db, actor, null, RecipientEntity, r.Id, "Removed", new { schedule = scheduleId, userId = r.UserId, address = r.Address, unsubscribed = r.UnsubscribedAt is not null }, null);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    private static async Task<string?> MemberRoleAsync(ReleaseDbContext db, string userId, string workspaceId, CancellationToken ct) =>
        await (from u in db.Set<Users>().AsNoTracking()
               join m in db.Set<WorkspaceMembers>().IgnoreQueryFilters().AsNoTracking() on u.Id equals m.UserId
               where u.Id == userId && u.IsActive && m.WorkspaceId == workspaceId
               select m.Role).SingleOrDefaultAsync(ct);

    // ---- building a copy -----------------------------------------------------------------------------------------------------------------

    private string SampleUnsubscribeUrl => links.To(UnsubscribePath + "?t=" + ScheduledReportEmail.SampleUnsubscribe) ?? "https://releaseos.invalid" + UnsubscribePath + "?t=" + ScheduledReportEmail.SampleUnsubscribe;

    private sealed record Snapshot(string ScheduleId, string WorkspaceId, string Name, string ReportKey, string? Section, string Format, string FiltersJson, string Subject, string ZoneId);
    private sealed record Copy(ReportModel Model, RenderedReport Rendered, int RowCount, EmailAttachmentFile? File);
    private sealed record EmailAttachmentFile(string Name, string ContentType, byte[] Bytes, string Sha256);

    private static Snapshot SnapshotOf(ScheduledReports s) => new(s.Id, s.WorkspaceId, s.Name, s.ReportKey, s.Section, s.Format, s.FiltersJson, s.Subject, s.ZoneId);

    private async Task<ServiceResult<Copy>> BuildCopyAsync(Snapshot s, string ownerUserId, bool isTest, CancellationToken ct)
    {
        var built = await source.BuildAsync(s.WorkspaceId, ownerUserId, s.ReportKey, FiltersOf(s.FiltersJson), ct);
        if (!built.IsOk) return ServiceResult<Copy>.Fail(new GuardFailure(built.Permanent ? ScheduledReportGuards.NoAccess : built.Guard ?? "ReportFailed", built.Message ?? "The report could not be built."));
        var model = built.Model!;
        ExecDigestSchedule.TryZone(s.ZoneId, out var zone);
        var section = s.Format == ScheduledReportFormats.Csv ? model.CsvSection(s.Section) : null;
        if (s.Format == ScheduledReportFormats.Csv && section is null) return ServiceResult<Copy>.Fail(new GuardFailure(ScheduledReportGuards.BadSection, $"This report has no table '{s.Section}'. Choose one of {string.Join(", ", model.Sections.Select(x => x.Key))}."));
        var rows = section is not null ? section.Rows.Count : (int)Math.Min(int.MaxValue, model.RowCount);

        EmailAttachmentFile? file = null;
        if (ScheduledReportFormats.IsAttachment(s.Format) && rows > 0)
        {
            byte[] bytes;
            if (s.Format == ScheduledReportFormats.Csv) bytes = ReportCsv.Write(section!);
            else
            {
                try { exportOptions.ApplyLicense(); bytes = new ReportPdfDocument(model, clock, exportOptions).GeneratePdf(); }
                catch (ExportConfigException ex) { return ServiceResult<Copy>.Fail(new GuardFailure(exportOptions.LicenseProblem is not null ? ExportGuards.Licence : ExportGuards.Config, ex.Message)); }
            }
            if (bytes.Length > options.MaxAttachmentBytes)
                return ServiceResult<Copy>.Fail(new GuardFailure(ScheduledReportGuards.TooLarge, $"The {s.Format.ToUpperInvariant()} is {bytes.Length / 1_048_576.0:0.0} MB and the limit for an attachment is {options.MaxAttachmentBytes / 1_048_576.0:0.0} MB. Narrow the filters, or send it as HTML in the email."));
            var name = $"{model.Key}{(section is not null && model.Sections.Count > 1 ? "-" + section.Key : "")}-{model.GeneratedAt:yyyyMMdd}.{ScheduledReportFormats.Extension(s.Format)}";
            file = new EmailAttachmentFile(name, ScheduledReportFormats.ContentType(s.Format).Split(';')[0], bytes, ReportExportService.Sha256Hex(bytes));
        }
        var note = file is null ? null : new AttachmentNote(file.Name, file.Bytes.Length, file.Sha256);
        var caps = s.Format == ScheduledReportFormats.Html ? ScheduledReportEmail.RowCaps : [ScheduledReportEmail.RowCaps[0]];
        foreach (var cap in caps)
        {
            var rendered = ScheduledReportEmail.Render(model, new ScheduledReportEmail.Spec(s.Subject, s.Name, s.Format, zone, SampleUnsubscribeUrl, note, cap, isTest));
            if (rendered.Html.Length <= 36_000 && rendered.Text.Length <= 18_000) return ServiceResult<Copy>.Ok(new Copy(model, rendered, rows, file));
        }
        return ServiceResult<Copy>.Fail(new GuardFailure(ScheduledReportGuards.TooLarge, "The report does not fit in one email even with the shortest lists. Narrow the filters, or send it as a PDF or CSV attachment."));
    }

    /// <summary>What would be sent right now if the owner asked for it: the same build and the same template as a send, with the unsubscribe address a placeholder. Reads only; nothing is stored. The owner only (the content is the owner's).</summary>
    public async Task<ServiceResult<ScheduledReportPreview>> PreviewAsync(string id, Actor actor, CancellationToken ct = default)
    {
        ScheduledReports? s; int count, external; string owner;
        await using (var db = await OpenAsync(ct))
        {
            s = await db.Set<ScheduledReports>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return ServiceResult<ScheduledReportPreview>.NotFound("scheduled report");
            var rs = await db.Set<ScheduledReportRecipients>().AsNoTracking().Where(r => r.ScheduleId == id && r.UnsubscribedAt == null).Select(r => r.UserId).ToListAsync(ct);
            count = rs.Count; external = rs.Count(u => u is null);
            owner = await db.Set<Users>().AsNoTracking().Where(u => u.Id == s.OwnerUserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? s.OwnerUserId;
        }
        if (s.OwnerUserId != actor.UserId) return ServiceResult<ScheduledReportPreview>.Fail(NotOwner());
        var built = await BuildCopyAsync(SnapshotOf(s), s.OwnerUserId, isTest: false, ct);
        if (!built.IsOk) return built.Failed<ScheduledReportPreview>();
        var c = built.Value!;
        return ServiceResult<ScheduledReportPreview>.Ok(new ScheduledReportPreview(c.Rendered.Subject, c.Rendered.Html, c.Rendered.Text, c.Rendered.Hash(), c.RowCount == 0, c.RowCount, c.File?.Name, c.File?.Bytes.Length, c.File?.Sha256,
            c.Model.GeneratedAt.ToString(Iso), count, external, owner, SampleUnsubscribeUrl));
    }

    // ---- sending -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Sends the report to every recipient now. The recipient count is what the screen's confirmation states. Same build, same copy, same audit as the schedule.</summary>
    public Task<ServiceResult<ScheduledReportSendView>> SendNowAsync(string id, Actor actor, CancellationToken ct = default) => StartAsync(id, "Manual", actor, ct);

    /// <summary>Sends the report to the person who asks, and nobody else.</summary>
    public Task<ServiceResult<ScheduledReportSendView>> SendTestAsync(string id, Actor actor, CancellationToken ct = default) => StartAsync(id, "Test", actor, ct);

    private async Task<ServiceResult<ScheduledReportSendView>> StartAsync(string scheduleId, string kind, Actor actor, CancellationToken ct)
    {
        if (!email.Enabled) return ServiceResult<ScheduledReportSendView>.Fail(new GuardFailure(ScheduledReportGuards.EmailOff, "Email delivery is off on this host (Notifications:Smtp:Enabled), so nothing is sent."));
        if (links.BaseUrl is null) return ServiceResult<ScheduledReportSendView>.Fail(new GuardFailure(ScheduledReportGuards.PublicUrlMissing, "App:PublicBaseUrl is not set, so a report has no unsubscribe link and is not sent."));
        var id = Ids.New();
        var claim = await RunAsync<string>(async db =>
        {
            var s = await db.Set<ScheduledReports>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == scheduleId, ct);
            if (s is null) return ServiceResult<string>.NotFound("scheduled report");
            if (s.OwnerUserId != actor.UserId) return ServiceResult<string>.Fail(NotOwner());
            if (kind == "Manual" && !await db.Set<ScheduledReportRecipients>().AnyAsync(r => r.ScheduleId == scheduleId && r.UnsubscribedAt == null, ct)) return ServiceResult<string>.Fail(new GuardFailure(ScheduledReportGuards.NoRecipients, "There is no recipient who has not unsubscribed."));
            var now = Now;
            db.Set<ScheduledReportSends>().Add(new ScheduledReportSends
            {
                Id = id, WorkspaceId = s.WorkspaceId, ScheduleId = s.Id, PeriodKey = (kind == "Manual" ? "manual:" : "test:") + id, Kind = kind, Status = "Pending", OwnerUserId = s.OwnerUserId, RequestedByUserId = actor.UserId, ReportKey = s.ReportKey,
                Format = s.Format, FiltersJson = s.FiltersJson, AttemptCount = 0, NextAttemptAt = now, CreatedAt = now,
            });
            Audit(db, actor, null, SendEntity, id, "Requested", null, new { kind, schedule = s.Id, report = s.ReportKey });
            await db.SaveChangesAsync(ct);
            return ServiceResult<string>.Ok(id);
        }, ct);
        if (!claim.IsOk) return claim.Failed<ScheduledReportSendView>();
        await ProcessAsync(id, ct);   // now; a failure leaves it Pending for the worker, and is alerted
        await using var rdb = await OpenAsync(ct);
        return ServiceResult<ScheduledReportSendView>.Ok((await SendViewsAsync(rdb, [id], ct))[0]);
    }

    /// <summary>
    /// One pass for the current workspace: claims each active schedule's send if its time has come (once, whatever else is running), then builds every Pending send that is due (a new claim, a retry, or one whose lease ran out).
    /// Returns how many sends were processed. Does nothing when email is off.
    /// </summary>
    public async Task<int> RunDueAsync(CancellationToken ct = default)
    {
        if (!email.Enabled) return 0;
        await ClaimSchedulesAsync(ct);
        List<string> due;
        await using (var db = await OpenAsync(ct))
        {
            var now = Now;
            due = await db.Set<ScheduledReportSends>().AsNoTracking().Where(s => s.Status == "Pending" && s.NextAttemptAt <= now).OrderBy(s => s.NextAttemptAt).ThenBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
        }
        var n = 0;
        foreach (var id in due) { ct.ThrowIfCancellationRequested(); if (await ProcessAsync(id, ct)) n++; }
        return n;
    }

    private async Task ClaimSchedulesAsync(CancellationToken ct)
    {
        List<ScheduledReports> active;
        await using (var db = await OpenAsync(ct)) active = await db.Set<ScheduledReports>().AsNoTracking().Where(s => s.Status == "Active").OrderBy(s => s.Id).ToListAsync(ct);
        foreach (var s in active)
        {
            if (s.ActivatedAt is null || !ExecDigestSchedule.TryZone(s.ZoneId, out var zone) || !ExecDigestSchedule.TryTime(s.SendTime, out var at)) continue;   // the service refuses a bad value on save
            var now = Now;
            if (ScheduledReportSchedule.LatestFire(s.Frequency, s.WeekDay, s.DayOfMonth, DayText(s.RunOn), at, zone, now) is not { } fire) continue;
            if (fire <= s.ActivatedAt.Value) continue;   // switched on after this time: the first send is the next one
            var key = ExecDigestSchedule.PeriodKey(fire);
            var missed = now - fire > TimeSpan.FromHours(options.CatchUpHours);
            try
            {
                var r = await RunAsync<string>(async db =>
                {
                    if (await db.Set<ScheduledReportSends>().AnyAsync(x => x.ScheduleId == s.Id && x.PeriodKey == key, ct)) return ServiceResult<string>.Ok("exists");
                    var row = new ScheduledReportSends { WorkspaceId = s.WorkspaceId, ScheduleId = s.Id, PeriodKey = key, Kind = "Schedule", OwnerUserId = s.OwnerUserId, ReportKey = s.ReportKey, Format = s.Format, FiltersJson = s.FiltersJson, CreatedAt = now };
                    if (missed)
                    {
                        row.Status = "Failed"; row.FinishedAt = now;
                        row.LastError = $"The host was not running to send this report within {options.CatchUpHours} hours of {fire.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC, so it was not sent late. The next one goes out on schedule.";
                    }
                    else { row.Status = "Pending"; row.NextAttemptAt = now; }
                    db.Set<ScheduledReportSends>().Add(row);
                    Audit(db, null, null, SendEntity, row.Id, missed ? "Missed" : "Claimed", null, new { key, schedule = s.Id, owner = s.OwnerUserId });
                    if (missed) await CompleteOnceAsync(db, s.Id, ct);
                    await db.SaveChangesAsync(ct);
                    return ServiceResult<string>.Ok(missed ? "missed:" + row.LastError : "claimed");
                }, ct);
                if (r.IsOk && r.Value!.StartsWith("missed:", StringComparison.Ordinal)) await RaiseAsync(s.WorkspaceId, s.Id, $"“{s.Name}”: " + r.Value["missed:".Length..], ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
            {
                // Another host claimed this period between our check and our insert (UNIQUE ScheduleId, PeriodKey): it sends it. Nothing to do here.
                log.LogInformation("The scheduled report {Schedule} for {Period} was claimed by another host", s.Id, key);
            }
        }
    }

    /// <summary>A one-off is finished once its scheduled send has an outcome: it is Completed (final), whatever the outcome, so it does not stay "on" with nothing left to do.</summary>
    private async Task CompleteOnceAsync(ReleaseDbContext db, string scheduleId, CancellationToken ct)
    {
        var s = await db.Set<ScheduledReports>().SingleOrDefaultAsync(x => x.Id == scheduleId, ct);
        if (s is null || s.Frequency != ScheduledReportSchedule.Once || s.Status != "Active") return;
        var now = Now;
        s.Status = "Completed"; s.ActivatedAt = null; s.CompletedAt = now; s.LastChangedAt = now; s.Version++;
        Audit(db, null, null, Entity, s.Id, "Completed", new { status = "Active" }, new { status = "Completed" });
    }

    /// <summary>Takes a Pending send over (a lease), builds it and queues the mail. Returns false when another host holds it or it was finished.</summary>
    private async Task<bool> ProcessAsync(string sendId, CancellationToken ct)
    {
        ScheduledReportSends? row; ScheduledReports? schedule;
        var now = Now;
        await using (var db = await OpenAsync(ct))
        {
            row = await db.Set<ScheduledReportSends>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == sendId && s.Status == "Pending", ct);
            if (row is null || row.NextAttemptAt > now) return false;
            schedule = await db.Set<ScheduledReports>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == row.ScheduleId, ct);
            // the lease: only one host moves NextAttemptAt from the value it read
            var lease = now.AddMinutes(options.LeaseMinutes);
            var won = await db.Set<ScheduledReportSends>().Where(s => s.Id == sendId && s.Status == "Pending" && s.Version == row.Version)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.NextAttemptAt, lease).SetProperty(s => s.AttemptCount, row.AttemptCount + 1).SetProperty(s => s.Version, row.Version + 1), ct);
            if (won == 0) return false;
            row.AttemptCount++; row.Version++;
        }
        try
        {
            if (schedule is null) { await FinishWithoutCopyAsync(row, "The schedule no longer exists.", ct); return true; }
            if (row.Kind == "Schedule" && schedule.Status != "Active") { await FinishWithoutCopyAsync(row, "The schedule was switched off before this was sent.", ct); return true; }
            // the report is built as the OWNER of the send (fixed when it was claimed), never as whoever runs the pass
            var built = await BuildCopyAsync(SnapshotOf(schedule) with { Format = row.Format, FiltersJson = row.FiltersJson, ReportKey = row.ReportKey }, row.OwnerUserId, row.Kind == "Test", ct);
            if (!built.IsOk)
            {
                var noAccess = built.Failures.Any(f => f.Guard == ScheduledReportGuards.NoAccess);
                var permanent = noAccess || built.Failures.Any(f => f.Guard is ScheduledReportGuards.TooLarge or ScheduledReportGuards.BadSection);
                await FailAsync(row, schedule.Name, string.Join(" ", built.Failures.Select(f => f.Message)), permanent, pauseSchedule: noAccess, ct);
                return true;
            }
            await FinishAsync(row, schedule, built.Value!, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "The scheduled report send {Send} could not be built", sendId);
            await FailAsync(row, schedule?.Name ?? row.ScheduleId, $"{ex.GetType().Name}: {ex.Message}", permanent: false, pauseSchedule: false, ct);
            return true;
        }
    }

    private async Task FinishWithoutCopyAsync(ScheduledReportSends row, string error, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var x = await db.Set<ScheduledReportSends>().SingleAsync(s => s.Id == row.Id, ct);
            if (x.Status != "Pending") return ServiceResult<bool>.Ok(false);
            x.Status = "Failed"; x.NextAttemptAt = null; x.FinishedAt = Now; x.LastError = error; x.Version++;
            Audit(db, null, null, SendEntity, x.Id, "Failed", null, new { x.Kind, error });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException($"Scheduled report send {row.Id} ended ({error}) and that could not be recorded: " + string.Join("; ", r.Failures.Select(f => f.Message)));
    }

    private async Task FailAsync(ScheduledReportSends row, string scheduleName, string reason, bool permanent, bool pauseSchedule, CancellationToken ct)
    {
        reason = reason.Length > 480 ? reason[..480] : reason;
        var last = permanent || row.AttemptCount >= options.MaxAttempts;
        var retryAt = Now.AddMinutes(options.RetryMinutes * Math.Pow(2, Math.Max(0, row.AttemptCount - 1)));
        var r = await RunAsync<bool>(async db =>
        {
            var x = await db.Set<ScheduledReportSends>().SingleAsync(s => s.Id == row.Id, ct);
            if (x.Status != "Pending") return ServiceResult<bool>.Ok(false);
            x.LastError = reason; x.Version++;
            if (last) { x.Status = "Failed"; x.NextAttemptAt = null; x.FinishedAt = Now; }
            else x.NextAttemptAt = retryAt;
            Audit(db, null, null, SendEntity, x.Id, last ? "Failed" : "Retry", null, new { attempt = x.AttemptCount, error = reason, x.Kind });
            if (last && pauseSchedule)
            {
                // the owner lost access (or the report is gone from them): the schedule pauses and says why, so nothing more is built on their behalf
                var s = await db.Set<ScheduledReports>().SingleOrDefaultAsync(y => y.Id == row.ScheduleId, ct);
                if (s is { Status: "Active" })
                {
                    var now = Now;
                    s.Status = "Paused"; s.ActivatedAt = null; s.PausedAt = now; s.PauseReason = ("Paused by the system: " + reason).Length > 300 ? ("Paused by the system: " + reason)[..300] : "Paused by the system: " + reason; s.LastChangedAt = now; s.Version++;
                    Audit(db, null, null, Entity, s.Id, "Paused", new { status = "Active" }, new { status = "Paused", reason = s.PauseReason, by = "system" });
                }
            }
            else if (last && x.Kind == "Schedule") await CompleteOnceAsync(db, row.ScheduleId, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException($"Scheduled report send {row.Id} failed ({reason}) and the failure could not be recorded: " + string.Join("; ", r.Failures.Select(f => f.Message)));
        await RaiseAsync(row.WorkspaceId, row.ScheduleId, last ? $"The scheduled report “{scheduleName}” could not be sent and was given up on after {row.AttemptCount} {(row.AttemptCount == 1 ? "attempt" : "attempts")}: {reason}"
            : $"The scheduled report “{scheduleName}” could not be built (attempt {row.AttemptCount} of {options.MaxAttempts}); it will be tried again at {retryAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC: {reason}", ct);
    }

    private async Task RaiseAsync(string workspaceId, string scheduleId, string message, CancellationToken ct)
    {
        try { using (WorkspaceScope.Enter(workspaceId)) await alerts.RaiseAsync("Notifications", "DeliveryFailed", "scheduled-report:" + scheduleId, message, ct: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The scheduled report failure ({Message}) could not be raised as an alert", message); }
    }

    private sealed record Target(string Key, string? RecipientId, string? UserId, string Address);

    /// <summary>Records the outcome and, for Queued, queues every recipient's message in the same transaction as the log row, its stored copy and its audit row.</summary>
    private async Task FinishAsync(ScheduledReportSends row, ScheduledReports schedule, Copy copy, CancellationToken ct)
    {
        var noData = copy.RowCount == 0 && row.Kind != "Test";
        var r = await RunAsync<int>(async db =>
        {
            var x = await db.Set<ScheduledReportSends>().SingleAsync(s => s.Id == row.Id, ct);
            if (x.Status != "Pending") return ServiceResult<int>.Ok(-1);
            var now = Now;
            x.Subject = copy.Rendered.Subject; x.BodyText = copy.Rendered.Text; x.BodyHtml = copy.Rendered.Html; x.BodyHash = copy.Rendered.Hash(); x.RowCount = copy.RowCount;
            if (copy.File is { } f) { x.AttachmentName = f.Name; x.AttachmentType = f.ContentType; x.AttachmentBase64 = Convert.ToBase64String(f.Bytes); x.AttachmentSha256 = f.Sha256; x.AttachmentSize = f.Bytes.Length; }
            x.NextAttemptAt = null; x.FinishedAt = now; x.LastError = null; x.Version++;
            var filters = FiltersOf(x.FiltersJson);
            if (noData)
            {
                x.Status = "NoData"; x.RecipientCount = 0; x.LastError = "The report had no rows, so nothing was sent.";
                Audit(db, null, null, SendEntity, x.Id, "NoData", null, new { x.Kind, report = x.ReportKey, filters, rows = 0, sha256 = x.BodyHash, owner = x.OwnerUserId });
                if (x.Kind == "Schedule") await CompleteOnceAsync(db, x.ScheduleId, ct);
                await db.SaveChangesAsync(ct);
                return ServiceResult<int>.Ok(0);
            }

            var (targets, skipped) = await RecipientsAsync(db, x, ct);
            if (targets.Count == 0)
            {
                x.Status = "Failed"; x.RecipientCount = 0; x.LastError = "There was nobody to send it to: every recipient has unsubscribed, left the workspace, may not read this report or has no usable address.";
                Audit(db, null, null, SendEntity, x.Id, "Failed", null, new { x.Kind, error = x.LastError, skipped });
                if (x.Kind == "Schedule") await CompleteOnceAsync(db, x.ScheduleId, ct);
                await db.SaveChangesAsync(ct);
                return ServiceResult<int>.Ok(-2);
            }
            var sample = SampleUnsubscribeUrl;
            var sent = new List<object>();
            foreach (var t in targets)
            {
                var url = t.RecipientId is null ? sample : links.To(UnsubscribePath + "?t=" + Uri.EscapeDataString(TokenFor(x.WorkspaceId, t.RecipientId)))!;
                var m = await queue.BuildRawAsync(db, t.UserId, t.Address, EmailCategories.ScheduledReport, x.Subject, x.BodyText.Replace(sample, url, StringComparison.Ordinal), x.BodyHtml.Replace(sample, url, StringComparison.Ordinal), SendEntity, x.Id, $"schedrep:{x.Id}:{t.Key}", now, ct);
                sent.Add(new { address = t.Address, outbox = m.Id, m.Status });
            }
            x.Status = "Queued"; x.RecipientCount = targets.Count;
            Audit(db, null, null, SendEntity, x.Id, "Queued", null, new
            {
                x.Kind, schedule = x.ScheduleId, report = x.ReportKey, format = x.Format, filters, rows = x.RowCount, owner = x.OwnerUserId, requestedBy = x.RequestedByUserId, sha256 = x.BodyHash,
                attachment = x.AttachmentName is null ? null : new { name = x.AttachmentName, size = x.AttachmentSize, sha256 = x.AttachmentSha256 }, recipients = sent, skipped,
            });
            if (x.Kind == "Schedule") await CompleteOnceAsync(db, x.ScheduleId, ct);
            await db.SaveChangesAsync(ct);
            return ServiceResult<int>.Ok(targets.Count);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException($"Scheduled report send {row.Id} was built but could not be recorded: " + string.Join("; ", r.Failures.Select(f => f.Message)));
        if (r.Value > 0) EmailSignal.Notify();
        if (r.Value >= 0 || noData) { try { using (WorkspaceScope.Enter(row.WorkspaceId)) await alerts.ResolveAsync("Notifications", "DeliveryFailed", "scheduled-report:" + row.ScheduleId, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The scheduled report alert could not be resolved"); } }
        if (r.Value == -2) await RaiseAsync(row.WorkspaceId, row.ScheduleId, $"The scheduled report “{schedule.Name}” was built but there was nobody to send it to: every recipient has unsubscribed, left the workspace, may not read it or has no usable address.", ct);
    }

    private static async Task<(List<Target> Targets, List<object> Skipped)> RecipientsAsync(ReleaseDbContext db, ScheduledReportSends send, CancellationToken ct)
    {
        var skipped = new List<object>();
        if (send.Kind == "Test")
        {
            var me = send.RequestedByUserId is null ? null : await EmailQueue.MemberAsync(db, send.RequestedByUserId, ct);
            return (me is not null && EmailGuards.IsAddress(me.Email) ? [new Target("test-" + me.Id, null, me.Id, me.Email)] : [], skipped);
        }
        var rows = await db.Set<ScheduledReportRecipients>().AsNoTracking().Where(r => r.ScheduleId == send.ScheduleId && r.UnsubscribedAt == null).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(ct);
        var result = new List<Target>();
        foreach (var r in rows)
        {
            if (r.UserId is null) { result.Add(new Target(r.Id, r.Id, null, r.Address!)); continue; }
            var p = await EmailQueue.MemberAsync(db, r.UserId, ct);
            var role = p is null ? null : await MemberRoleAsync(db, r.UserId, send.WorkspaceId, ct);
            if (p is null || role is null) { skipped.Add(new { userId = r.UserId, reason = "not an active member of the workspace" }); continue; }
            if (!ScheduledReportAccess.MayRead(send.ReportKey, role)) { skipped.Add(new { userId = r.UserId, reason = "their role may not read this report" }); continue; }
            if (!EmailGuards.IsAddress(p.Email)) { skipped.Add(new { userId = r.UserId, reason = "no usable address" }); continue; }
            result.Add(new Target(r.Id, r.Id, p.Id, p.Email));
        }
        return (result, skipped);
    }

    // ---- unsubscribe -------------------------------------------------------------------------------------------------------------------

    private IDataProtector Protector => dataProtection.CreateProtector(UnsubscribePurpose);

    /// <summary>The signed token in a recipient's unsubscribe link: Data Protection, so it cannot be forged or edited and holds no secret in the database.</summary>
    public string TokenFor(string workspaceId, string recipientId) => Protector.Protect(workspaceId + "|" + recipientId);

    private (string Workspace, string Recipient)? Open(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 400) return null;
        try
        {
            var parts = Protector.Unprotect(token).Split('|');
            return parts.Length == 2 ? (parts[0], parts[1]) : null;
        }
        catch (CryptographicException) { return null; }
    }

    /// <summary>Who a link is for, without changing anything (the page asks before it unsubscribes, so a mail scanner that opens links does not do it).</summary>
    public async Task<ScheduledReportUnsubscribed> LookUpAsync(string? token, CancellationToken ct = default)
    {
        if (Open(token) is not { } t) return new(false, false, "", "");
        using var _ = WorkspaceScope.Enter(t.Workspace);
        await using var db = await OpenAsync(ct);
        var r = await db.Set<ScheduledReportRecipients>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == t.Recipient, ct);
        if (r is null) return new(false, false, "", "");
        var schedule = await db.Set<ScheduledReports>().AsNoTracking().Where(s => s.Id == r.ScheduleId).Select(s => s.Name).SingleAsync(ct);
        return new(true, r.UnsubscribedAt is not null, r.UserId is null ? r.Address! : await db.Set<Users>().AsNoTracking().Where(u => u.Id == r.UserId).Select(u => u.DisplayName).SingleAsync(ct), schedule);
    }

    /// <summary>Unsubscribes the recipient the token names. Idempotent. The row is kept (so an administrator does not add them again by mistake); one audit row, with no actor.</summary>
    public async Task<ScheduledReportUnsubscribed> UnsubscribeAsync(string? token, CancellationToken ct = default)
    {
        if (Open(token) is not { } t) return new(false, false, "", "");
        using var _ = WorkspaceScope.Enter(t.Workspace);
        var r = await RunAsync<ScheduledReportUnsubscribed>(async db =>
        {
            var x = await db.Set<ScheduledReportRecipients>().SingleOrDefaultAsync(y => y.Id == t.Recipient, ct);
            if (x is null) return ServiceResult<ScheduledReportUnsubscribed>.Ok(new(false, false, "", ""));
            var schedule = await db.Set<ScheduledReports>().AsNoTracking().Where(s => s.Id == x.ScheduleId).Select(s => s.Name).SingleAsync(ct);
            var name = x.UserId is null ? x.Address! : await db.Set<Users>().AsNoTracking().Where(u => u.Id == x.UserId).Select(u => u.DisplayName).SingleAsync(ct);
            if (x.UnsubscribedAt is not null) return ServiceResult<ScheduledReportUnsubscribed>.Ok(new(true, true, name, schedule));
            x.UnsubscribedAt = Now; x.Version++;
            Audit(db, null, null, RecipientEntity, x.Id, "Unsubscribed", null, new { schedule = x.ScheduleId, userId = x.UserId, address = x.Address, via = "the link in the report" });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ScheduledReportUnsubscribed>.Ok(new(true, false, name, schedule));
        }, ct);
        return r.IsOk ? r.Value! : throw new InvalidOperationException("Could not record the unsubscribe: " + string.Join("; ", r.Failures.Select(f => f.Message)));
    }

    // ---- the log -----------------------------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<ScheduledReportSendView>> ListSendsAsync(string? scheduleId, int take, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var q = db.Set<ScheduledReportSends>().AsNoTracking().AsQueryable();
        if (scheduleId is not null) q = q.Where(s => s.ScheduleId == scheduleId);
        var ids = await q.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Take(Math.Clamp(take, 1, 200)).Select(s => s.Id).ToListAsync(ct);
        return await SendViewsAsync(db, ids, ct);
    }

    public async Task<ScheduledReportSendCopy?> GetSendAsync(string id, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var v = (await SendViewsAsync(db, [id], ct)).FirstOrDefault();
        if (v is null) return null;
        var s = await db.Set<ScheduledReportSends>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
        return new ScheduledReportSendCopy(v, s.Subject, s.BodyHtml, s.BodyText);
    }

    /// <summary>The stored PDF or CSV of a send, exactly the bytes that were mailed (its SHA-256 is in the log and the audit row).</summary>
    public async Task<ScheduledReportAttachment?> GetAttachmentAsync(string id, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var s = await db.Set<ScheduledReportSends>().AsNoTracking().Where(x => x.Id == id && x.AttachmentBase64 != null).Select(x => new { x.AttachmentName, x.AttachmentType, x.AttachmentBase64, x.AttachmentSha256 }).SingleOrDefaultAsync(ct);
        return s is null ? null : new ScheduledReportAttachment(s.AttachmentName!, s.AttachmentType!, Convert.FromBase64String(s.AttachmentBase64!), s.AttachmentSha256!);
    }

    private async Task<List<ScheduledReportSendView>> SendViewsAsync(ReleaseDbContext db, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var sends = await db.Set<ScheduledReportSends>().AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        var mail = (await db.Set<EmailOutbox>().AsNoTracking().Where(m => m.EntityType == SendEntity && ids.Contains(m.EntityId!)).Select(m => new { m.EntityId, m.Status }).ToListAsync(ct))
            .GroupBy(m => m.EntityId!).ToDictionary(g => g.Key, g => g.GroupBy(m => m.Status).ToDictionary(x => x.Key, x => x.Count()));
        var users = await db.Set<Users>().AsNoTracking().Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var names = await db.Set<ScheduledReports>().AsNoTracking().Select(s => new { s.Id, s.Name }).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        return [.. ids.Select(id => sends.FirstOrDefault(s => s.Id == id)).Where(s => s is not null).Select(s =>
        {
            var m = mail.GetValueOrDefault(s!.Id) ?? [];
            return new ScheduledReportSendView(s.Id, s.ScheduleId, names.GetValueOrDefault(s.ScheduleId, s.ScheduleId), s.Kind, s.Status, s.ReportKey, s.Format, FiltersOf(s.FiltersJson), users.GetValueOrDefault(s.OwnerUserId, s.OwnerUserId),
                s.RequestedByUserId is { } u ? users.GetValueOrDefault(u, u) : null, s.RowCount, s.RecipientCount, m.GetValueOrDefault("Sent"), m.GetValueOrDefault("Pending"), m.GetValueOrDefault("Bounced"), m.GetValueOrDefault("DeadLetter"),
                m.GetValueOrDefault("Suppressed"), s.BodyHash, s.AttachmentName, s.AttachmentSize, s.AttachmentSha256, s.AttemptCount, s.NextAttemptAt?.ToString(Iso), s.LastError, s.CreatedAt.ToString(Iso), s.FinishedAt?.ToString(Iso), s.PeriodKey, s.Version);
        })];
    }
}
