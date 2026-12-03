using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Email;

/// <summary>REOS-214: <c>Notifications:ExecDigest:*</c>. <c>MaxAttempts</c> 3 builds of one digest, the wait before a retry <c>RetryMinutes</c> 5 doubling, <c>LeaseMinutes</c> 10 (how long a host that claimed a digest keeps it before another may take it over), <c>CatchUpHours</c> 12 (a scheduled digest not started within this long of its time is recorded as missed, never sent late), <c>PollSeconds</c> 30.</summary>
public sealed record ExecDigestOptions(int MaxAttempts, int RetryMinutes, int LeaseMinutes, int CatchUpHours, TimeSpan Poll, bool WorkerEnabled)
{
    public static ExecDigestOptions From(IConfiguration c)
    {
        static double D(IConfiguration c, string key, double def, double min, double max) =>
            Math.Clamp(double.TryParse(c[key], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def, min, max);
        return new((int)D(c, "Notifications:ExecDigest:MaxAttempts", 3, 1, 10), (int)D(c, "Notifications:ExecDigest:RetryMinutes", 5, 0, 1440), (int)D(c, "Notifications:ExecDigest:LeaseMinutes", 10, 1, 1440),
            (int)D(c, "Notifications:ExecDigest:CatchUpHours", 12, 1, 168), TimeSpan.FromSeconds(D(c, "Notifications:ExecDigest:PollSeconds", 30, 0.05, 3600)),
            !string.Equals(c["Notifications:ExecDigest:Worker:Enabled"], "false", StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record ExecDigestSettingsView(bool Configured, bool Enabled, string Scope, int WeekDay, string WeekDayName, string SendTime, string ZoneId, string Subject, string? SenderUserId, string? SenderName, string? EnabledAt, string? NextFireAt, int? Version);
public sealed record ExecDigestRecipientView(string Id, string Kind, string? UserId, string Name, string Address, bool Unsubscribed, string? UnsubscribedAt, string CreatedAt, int Version);
public sealed record ExecDigestStatusView(bool EmailEnabled, bool PublicUrlSet, bool CanSend, string? CannotSendBecause, int RecipientCount, int ActiveRecipientCount, string AsOf);
public sealed record ExecDigestOverview(ExecDigestSettingsView Settings, IReadOnlyList<ExecDigestRecipientView> Recipients, ExecDigestStatusView Status);
public sealed record ExecDigestPreview(string Subject, string Html, string Text, string BodyHash, bool NothingToReport, string? NothingToReportReason, IReadOnlyList<string> Workspaces, string GeneratedAt, int RecipientCount, string UnsubscribePlaceholder);
public sealed record ExecDigestSendView(string Id, string Kind, string Status, string Scope, IReadOnlyList<string> Workspaces, string? RequestedBy, int? RecipientCount, int Sent, int Waiting, int Bounced, int GivenUp, int Suppressed,
    string? BodyHash, int AttemptCount, string? NextAttemptAt, string? LastError, string CreatedAt, string? FinishedAt, string PeriodKey, int Version);
public sealed record ExecDigestSendCopy(ExecDigestSendView Send, string? Subject, string? Html, string? Text);
public sealed record ExecDigestUnsubscribed(bool Found, bool AlreadyUnsubscribed, string Name);

/// <summary>
/// REOS-214 (D61): the executive weekly digest. <b>Opt-in</b> (no settings row, or Enabled off: nothing is built or sent). The content is built by <see cref="ExecDigestBuilder"/> from what the app already computes and
/// rendered by <see cref="ExecDigestTemplate"/>; each recipient's copy is an <c>EmailOutbox</c> row (category ExecDigest), so retries, bounces, the suppression list and the per-address alerts are the email feature's own.
/// <para><b>Exactly once.</b> A scheduled digest is claimed by inserting its <c>ExecDigestSends</c> row, and <c>UNIQUE (WorkspaceId, PeriodKey)</c> lets exactly one host win; the winner holds a lease (<c>NextAttemptAt</c>) while it builds. If it
/// dies, the lease runs out and any host takes the row over (an optimistic <c>Version</c> update decides who); each recipient's message has a dedup key, so a digest built twice still mails once. Time comes from the injected clock.</para>
/// <para><b>Never silent.</b> A failed build is retried with growing waits and, at the last attempt, given up on; every failure raises a <c>Notifications/DeliveryFailed</c> alert (and its live push) that resolves on the next success. A digest with
/// nothing to report is recorded as NoData and not mailed. Every send is audited (recipients, scope, SHA-256 of the body) and a copy is stored.</para>
/// <para><b>Who can read what.</b> The content is bounded by the sender's own memberships (<see cref="ExecDigestBuilder.ResolveScopeAsync"/>): the person who last saved the settings for the schedule, the person who asks for a send now or a test.</para>
/// </summary>
public sealed class ExecDigestService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ExecDigestBuilder builder, EmailQueue queue, EmailOptions email, ExecDigestOptions options, PublicLinks links,
    IDataProtectionProvider dataProtection, SyncAlertWriter alerts, ILogger<ExecDigestService> log, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    public const string Entity = "ExecDigest", RecipientEntity = "ExecDigestRecipient", SendEntity = "ExecDigestSend", UnsubscribePurpose = "ReleaseMgmt.ExecDigest.Unsubscribe.v1", UnsubscribePath = "/api/v1/exec-digest/unsubscribe";
    private const string Iso = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    // ---- settings and recipients -------------------------------------------------------------------------------------------------------

    public async Task<ExecDigestOverview> GetAsync(string? defaultZoneId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var s = await db.Set<ExecDigestSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
        var recipients = await RecipientViewsAsync(db, ct);
        return new ExecDigestOverview(await SettingsViewAsync(db, s, defaultZoneId, ct), recipients, Status(recipients));
    }

    private ExecDigestStatusView Status(IReadOnlyList<ExecDigestRecipientView> recipients)
    {
        var active = recipients.Count(r => !r.Unsubscribed);
        var because = !email.Enabled ? "Email delivery is off on this host (Notifications:Smtp:Enabled), so nothing can be sent."
            : links.BaseUrl is null ? "App:PublicBaseUrl is not set, so the digest has no link to the portfolio and no unsubscribe link, and is not sent."
            : active == 0 ? "There is no recipient who has not unsubscribed." : null;
        return new ExecDigestStatusView(email.Enabled, links.BaseUrl is not null, because is null, because, recipients.Count, active, Now.ToString(Iso));
    }

    private async Task<ExecDigestSettingsView> SettingsViewAsync(ReleaseDbContext db, ExecDigestSettings? s, string? defaultZoneId, CancellationToken ct)
    {
        if (s is null)
            return new ExecDigestSettingsView(false, false, "Workspace", ExecDigestSchedule.DefaultWeekDay, ExecDigestSchedule.WeekDayName(ExecDigestSchedule.DefaultWeekDay), ExecDigestSchedule.DefaultTime, defaultZoneId ?? "UTC", ExecDigestSchedule.DefaultSubject, null, null, null, null, null);
        var sender = await db.Set<Users>().AsNoTracking().Where(u => u.Id == s.SenderUserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct);
        string? next = null;
        if (s.Enabled && ExecDigestSchedule.TryZone(s.ZoneId, out var zone) && ExecDigestSchedule.TryTime(s.SendTime, out var t))
            next = ExecDigestSchedule.NextFire(s.WeekDay, t, zone, Now).ToString(Iso);
        return new ExecDigestSettingsView(true, s.Enabled, s.Scope, s.WeekDay, ExecDigestSchedule.WeekDayName(s.WeekDay), s.SendTime, s.ZoneId, s.Subject, s.SenderUserId, sender, s.EnabledAt?.ToString(Iso), next, s.Version);
    }

    private static async Task<List<ExecDigestRecipientView>> RecipientViewsAsync(ReleaseDbContext db, CancellationToken ct)
    {
        var rows = await (from r in db.Set<ExecDigestRecipients>().AsNoTracking()
                          join u in db.Set<Users>().AsNoTracking() on r.UserId equals u.Id into us
                          from u in us.DefaultIfEmpty()
                          orderby r.CreatedAt, r.Id
                          select new { r, u }).ToListAsync(ct);
        return rows.Select(x => new ExecDigestRecipientView(x.r.Id, x.r.UserId is null ? "External" : "Internal", x.r.UserId, x.u?.DisplayName ?? x.r.Address!, x.u?.Email ?? x.r.Address!, x.r.UnsubscribedAt is not null,
            x.r.UnsubscribedAt?.ToString(Iso), x.r.CreatedAt.ToString(Iso), x.r.Version)).ToList();
    }

    /// <summary>Saves what the schedule, the scope and the subject are. It does not switch the digest on (<see cref="SetEnabledAsync"/>). The person saving becomes the sender whose access bounds the content.</summary>
    public async Task<ServiceResult<ExecDigestSettingsView>> SaveSettingsAsync(string? scope, int? weekDay, string? sendTime, string? zoneId, string? subject, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        var fail = new List<GuardFailure>();
        scope ??= "Workspace"; weekDay ??= ExecDigestSchedule.DefaultWeekDay; sendTime ??= ExecDigestSchedule.DefaultTime; subject = (subject ?? ExecDigestSchedule.DefaultSubject).Trim();
        if (scope is not ("Workspace" or "AllReadable")) fail.Add(new(ExecDigestGuards.BadScope, "The scope is this workspace or every workspace you can read"));
        if (weekDay is < 0 or > 6) fail.Add(new(ExecDigestGuards.BadWeekDay, "The day is Sunday to Saturday"));
        if (!ExecDigestSchedule.TryTime(sendTime, out _)) fail.Add(new(ExecDigestGuards.BadTime, "The time is hours and minutes, such as 08:00"));
        if (!ExecDigestSchedule.TryZone(zoneId, out _)) fail.Add(new(ExecDigestGuards.BadZone, "The time zone is not one this host knows; use its name, such as America/Chicago or Europe/London"));
        if (subject.Length is < 1 or > 150 || subject.IndexOfAny(['\r', '\n']) >= 0) fail.Add(new(ExecDigestGuards.BadSubject, "The subject is 1 to 150 characters on one line"));
        if (fail.Count > 0) return ServiceResult<ExecDigestSettingsView>.Fail(fail);

        return await RunAsync<ExecDigestSettingsView>(async db =>
        {
            var now = Now;
            var s = await db.Set<ExecDigestSettings>().SingleOrDefaultAsync(ct);
            if (s is null)
            {
                if (expectedVersion is not null) return ServiceResult<ExecDigestSettingsView>.Conflict(await SettingsViewAsync(db, null, zoneId, ct));
                s = new ExecDigestSettings { WorkspaceId = Memberships.WorkspaceOf(db) };
                db.Set<ExecDigestSettings>().Add(s);
            }
            else if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<ExecDigestSettingsView>.Conflict(await SettingsViewAsync(db, s, zoneId, ct));
            var before = new { s.Scope, s.WeekDay, s.SendTime, s.ZoneId, s.Subject, s.SenderUserId, s.Enabled };
            s.Scope = scope; s.WeekDay = weekDay.Value; s.SendTime = sendTime; s.ZoneId = zoneId!; s.Subject = subject; s.SenderUserId = actor.UserId;
            s.LastChangedByUserId = actor.UserId; s.LastChangedAt = now;
            if (db.Entry(s).State != EntityState.Added) s.Version++;
            Audit(db, actor, null, Entity, s.WorkspaceId, "SettingsSaved", before, new { s.Scope, s.WeekDay, s.SendTime, s.ZoneId, s.Subject, sender = s.SenderUserId, s.Enabled });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ExecDigestSettingsView>.Ok(await SettingsViewAsync(db, s, zoneId, ct));
        }, ct);
    }

    /// <summary>The opt-in. Switching on needs email delivery on, <c>App:PublicBaseUrl</c> set (the unsubscribe link needs it), saved settings and a recipient who has not unsubscribed. The person switching on becomes the sender.</summary>
    public async Task<ServiceResult<ExecDigestSettingsView>> SetEnabledAsync(bool enabled, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        if (enabled && !email.Enabled) return ServiceResult<ExecDigestSettingsView>.Fail(new GuardFailure(ExecDigestGuards.EmailOff, "Email delivery is off on this host (Notifications:Smtp:Enabled), so the digest cannot be switched on."));
        if (enabled && links.BaseUrl is null) return ServiceResult<ExecDigestSettingsView>.Fail(new GuardFailure(ExecDigestGuards.PublicUrlMissing, "App:PublicBaseUrl is not set. The digest links to the portfolio and every copy carries an unsubscribe link, so it cannot be switched on without it."));
        return await RunAsync<ExecDigestSettingsView>(async db =>
        {
            var s = await db.Set<ExecDigestSettings>().SingleOrDefaultAsync(ct);
            if (s is null) return ServiceResult<ExecDigestSettingsView>.Fail(new GuardFailure(ExecDigestGuards.NotSet, "Save the schedule first, then switch the digest on."));
            if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<ExecDigestSettingsView>.Conflict(await SettingsViewAsync(db, s, null, ct));
            if (s.Enabled == enabled) return ServiceResult<ExecDigestSettingsView>.Ok(await SettingsViewAsync(db, s, null, ct));
            if (enabled && !await db.Set<ExecDigestRecipients>().AnyAsync(r => r.UnsubscribedAt == null, ct))
                return ServiceResult<ExecDigestSettingsView>.Fail(new GuardFailure(ExecDigestGuards.NoRecipients, "Add at least one recipient who has not unsubscribed before switching the digest on."));
            var now = Now;
            s.Enabled = enabled; s.EnabledAt = enabled ? now : null; s.LastChangedByUserId = actor.UserId; s.LastChangedAt = now; s.Version++;
            if (enabled) s.SenderUserId = actor.UserId;
            Audit(db, actor, null, Entity, s.WorkspaceId, enabled ? "Enabled" : "Disabled", new { enabled = !enabled }, new { enabled, sender = s.SenderUserId });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ExecDigestSettingsView>.Ok(await SettingsViewAsync(db, s, null, ct));
        }, ct);
    }

    public async Task<ServiceResult<ExecDigestRecipientView>> AddRecipientAsync(string? userId, string? address, Actor actor, CancellationToken ct = default)
    {
        userId = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim(); address = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
        if ((userId is null) == (address is null)) return ServiceResult<ExecDigestRecipientView>.Fail(new GuardFailure(ExecDigestGuards.BadAddress, "Name a person of this workspace or an email address, not both and not neither."));
        if (address is not null && !EmailGuards.IsAddress(address)) return ServiceResult<ExecDigestRecipientView>.Fail(new GuardFailure(ExecDigestGuards.BadAddress, "That is not one plain email address such as name@example.com."));
        return await RunAsync<ExecDigestRecipientView>(async db =>
        {
            if (userId is not null && await EmailQueue.MemberAsync(db, userId, ct) is null) return ServiceResult<ExecDigestRecipientView>.Fail(new GuardFailure(ExecDigestGuards.NotMember, "That person is not an active member of this workspace."));
            var existing = await db.Set<ExecDigestRecipients>().SingleOrDefaultAsync(r => userId != null ? r.UserId == userId : r.Address == address, ct);
            if (existing is not null)
                return ServiceResult<ExecDigestRecipientView>.Fail(existing.UnsubscribedAt is not null
                    ? new GuardFailure(ExecDigestGuards.Unsubscribed, "They unsubscribed themselves from the digest. If they have asked to hear from it again, remove their entry first, then add them.")
                    : new GuardFailure(ExecDigestGuards.AlreadyRecipient, "They already get the digest."));
            var r = new ExecDigestRecipients { WorkspaceId = Memberships.WorkspaceOf(db), UserId = userId, Address = address, CreatedByUserId = actor.UserId, CreatedAt = Now };
            db.Set<ExecDigestRecipients>().Add(r);
            Audit(db, actor, null, RecipientEntity, r.Id, "Added", null, new { kind = userId is null ? "External" : "Internal", userId, address });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ExecDigestRecipientView>.Ok((await RecipientViewsAsync(db, ct)).Single(x => x.Id == r.Id));
        }, ct);
    }

    public async Task<ServiceResult<bool>> RemoveRecipientAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        await RunAsync<bool>(async db =>
        {
            var r = await db.Set<ExecDigestRecipients>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return ServiceResult<bool>.NotFound("recipient");
            if (VersionMismatch(expectedVersion, r.Version)) return ServiceResult<bool>.Conflict((await RecipientViewsAsync(db, ct)).Single(x => x.Id == id));
            var s = await db.Set<ExecDigestSettings>().SingleOrDefaultAsync(ct);
            if (s is { Enabled: true } && r.UnsubscribedAt is null && !await db.Set<ExecDigestRecipients>().AnyAsync(x => x.Id != id && x.UnsubscribedAt == null, ct))
                return ServiceResult<bool>.Fail(new GuardFailure(ExecDigestGuards.NoRecipients, "This is the last recipient and the digest is on. Switch the digest off first, or add another recipient."));
            db.Set<ExecDigestRecipients>().Remove(r);
            Audit(db, actor, null, RecipientEntity, r.Id, "Removed", new { userId = r.UserId, address = r.Address, unsubscribed = r.UnsubscribedAt is not null }, null);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    // ---- preview -----------------------------------------------------------------------------------------------------------------------

    private string SampleUnsubscribeUrl => links.To(UnsubscribePath + "?t=" + ExecDigestTemplate.SampleUnsubscribe) ?? "https://releaseos.invalid" + UnsubscribePath + "?t=" + ExecDigestTemplate.SampleUnsubscribe;

    private sealed record Config(string Scope, string ZoneId, string Subject);

    private async Task<Config> ConfigAsync(string? defaultZoneId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var s = await db.Set<ExecDigestSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
        return s is null ? new Config("Workspace", defaultZoneId ?? "UTC", ExecDigestSchedule.DefaultSubject) : new Config(s.Scope, s.ZoneId, s.Subject);
    }

    /// <summary>What would be sent right now if the person asked for it: the same build and the same template as a send, with the unsubscribe address a placeholder. Reads only; nothing is stored.</summary>
    public async Task<ServiceResult<ExecDigestPreview>> PreviewAsync(Actor actor, string? defaultZoneId, CancellationToken ct = default)
    {
        var cfg = await ConfigAsync(defaultZoneId, ct);
        var built = await BuildCopyAsync(cfg, WorkspaceScope.Current ?? WorkspaceIds.Default, actor.UserId, Now, ct);
        if (!built.IsOk) return built.Failed<ExecDigestPreview>();
        var c = built.Value!;
        int count;
        await using (var db = await OpenAsync(ct)) count = await db.Set<ExecDigestRecipients>().AsNoTracking().CountAsync(r => r.UnsubscribedAt == null, ct);
        return ServiceResult<ExecDigestPreview>.Ok(new ExecDigestPreview(c.Rendered.Subject, c.Rendered.Html, c.Rendered.Text, c.Rendered.Hash(), c.Model.NothingToReport, c.Model.NoDataReason, c.Scope.Names, c.Model.GeneratedAtUtc.ToString(Iso), count, SampleUnsubscribeUrl));
    }

    private sealed record Copy(DigestScope Scope, DigestModel Model, RenderedDigest Rendered);

    private async Task<ServiceResult<Copy>> BuildCopyAsync(Config cfg, string homeWorkspace, string senderUserId, DateTime now, CancellationToken ct)
    {
        var scope = await builder.ResolveScopeAsync(cfg.Scope, homeWorkspace, senderUserId, ct);
        if (!scope.IsOk) return scope.Failed<Copy>();
        PreviousDigest? previous;
        await using (var db = await OpenAsync(ct))
        {
            var last = await db.Set<ExecDigestSends>().AsNoTracking().Where(s => s.Status == "Queued" && s.Kind != "Test" && s.SnapshotJson != null).OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct);
            previous = null;
            if (last is not null)
            {
                using var doc = JsonDocument.Parse(last.SnapshotJson!);
                var r = doc.RootElement;
                previous = new PreviousDigest(last.CreatedAt, r.GetProperty("inFlight").GetInt32(), r.GetProperty("onTrack").GetInt32(), r.GetProperty("atRisk").GetInt32(), r.GetProperty("offTrack").GetInt32());
            }
        }
        ExecDigestSchedule.TryZone(cfg.ZoneId, out var zone);
        foreach (var cap in ExecDigestBuilder.ReleaseCaps)
        {
            var model = await builder.BuildAsync(scope.Value!, cfg.ZoneId, now, previous, cap, ct);
            var rendered = ExecDigestTemplate.Render(model, cfg.Subject, zone, SampleUnsubscribeUrl);
            if (rendered.Html.Length <= 36_000 && rendered.Text.Length <= 18_000) return ServiceResult<Copy>.Ok(new Copy(scope.Value!, model, rendered));
        }
        return ServiceResult<Copy>.Fail(new GuardFailure("DigestTooLarge", "The digest does not fit in one email even with the shortest lists. Narrow the scope."));
    }

    // ---- sending -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Sends the digest to every recipient now. The recipient count is what the screen's confirmation states. Same build, same copy, same audit as the schedule.</summary>
    public Task<ServiceResult<ExecDigestSendView>> SendNowAsync(Actor actor, CancellationToken ct = default) => StartAsync("Manual", actor, ct);

    /// <summary>Sends the digest to the person who asks, and nobody else. A test never counts as the previous digest.</summary>
    public Task<ServiceResult<ExecDigestSendView>> SendTestAsync(Actor actor, CancellationToken ct = default) => StartAsync("Test", actor, ct);

    private async Task<ServiceResult<ExecDigestSendView>> StartAsync(string kind, Actor actor, CancellationToken ct)
    {
        if (!email.Enabled) return ServiceResult<ExecDigestSendView>.Fail(new GuardFailure(ExecDigestGuards.EmailOff, "Email delivery is off on this host (Notifications:Smtp:Enabled), so nothing is sent."));
        if (links.BaseUrl is null) return ServiceResult<ExecDigestSendView>.Fail(new GuardFailure(ExecDigestGuards.PublicUrlMissing, "App:PublicBaseUrl is not set, so the digest has no portfolio link and no unsubscribe link and is not sent."));
        var id = Ids.New();
        var claim = await RunAsync<string>(async db =>
        {
            var s = await db.Set<ExecDigestSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (s is null) return ServiceResult<string>.Fail(new GuardFailure(ExecDigestGuards.NotSet, "Save the schedule first; the digest needs a scope and a subject."));
            if (kind == "Manual" && !await db.Set<ExecDigestRecipients>().AnyAsync(r => r.UnsubscribedAt == null, ct)) return ServiceResult<string>.Fail(new GuardFailure(ExecDigestGuards.NoRecipients, "There is no recipient who has not unsubscribed."));
            var now = Now;
            db.Set<ExecDigestSends>().Add(new ExecDigestSends { Id = id, WorkspaceId = Memberships.WorkspaceOf(db), PeriodKey = (kind == "Manual" ? "manual:" : "test:") + id, Kind = kind, Status = "Pending", Scope = s.Scope, SenderUserId = actor.UserId,
                RequestedByUserId = actor.UserId, AttemptCount = 0, NextAttemptAt = now, CreatedAt = now });
            Audit(db, actor, null, SendEntity, id, "Requested", null, new { kind, scope = s.Scope });
            await db.SaveChangesAsync(ct);
            return ServiceResult<string>.Ok(id);
        }, ct);
        if (!claim.IsOk) return claim.Failed<ExecDigestSendView>();
        await ProcessAsync(id, ct);   // now; a failure leaves it Pending for the worker, and is alerted
        await using var rdb = await OpenAsync(ct);
        return ServiceResult<ExecDigestSendView>.Ok((await SendViewsAsync(rdb, [id], ct))[0]);
    }

    /// <summary>
    /// One pass for the current workspace: claims the schedule's digest if its time has come (once, whatever else is running), then builds every Pending digest that is due (a new claim, a retry, or one whose lease ran out).
    /// Returns how many digests were processed. Does nothing when email is off.
    /// </summary>
    public async Task<int> RunDueAsync(CancellationToken ct = default)
    {
        if (!email.Enabled) return 0;
        await ClaimScheduleAsync(ct);
        List<string> due;
        await using (var db = await OpenAsync(ct))
        {
            var now = Now;
            due = await db.Set<ExecDigestSends>().AsNoTracking().Where(s => s.Status == "Pending" && s.NextAttemptAt <= now).OrderBy(s => s.NextAttemptAt).ThenBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
        }
        var n = 0;
        foreach (var id in due) { ct.ThrowIfCancellationRequested(); if (await ProcessAsync(id, ct)) n++; }
        return n;
    }

    private async Task ClaimScheduleAsync(CancellationToken ct)
    {
        ExecDigestSettings? s;
        await using (var db = await OpenAsync(ct)) s = await db.Set<ExecDigestSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
        if (s is null || !s.Enabled || s.EnabledAt is null) return;
        if (!ExecDigestSchedule.TryZone(s.ZoneId, out var zone) || !ExecDigestSchedule.TryTime(s.SendTime, out var at)) return;   // the service refuses a bad value on save
        var now = Now;
        var fire = ExecDigestSchedule.LatestFire(s.WeekDay, at, zone, now);
        if (fire <= s.EnabledAt.Value) return;   // switched on after this time: the first digest is the next one
        var key = ExecDigestSchedule.PeriodKey(fire);
        var missed = now - fire > TimeSpan.FromHours(options.CatchUpHours);
        try
        {
            var r = await RunAsync<string>(async db =>
            {
                if (await db.Set<ExecDigestSends>().AnyAsync(x => x.PeriodKey == key, ct)) return ServiceResult<string>.Ok("exists");
                var row = new ExecDigestSends { WorkspaceId = s.WorkspaceId, PeriodKey = key, Kind = "Schedule", Scope = s.Scope, SenderUserId = s.SenderUserId, CreatedAt = now };
                if (missed) { row.Status = "Failed"; row.FinishedAt = now; row.LastError = $"The host was not running to send this digest within {options.CatchUpHours} hours of {fire.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC, so it was not sent late. The next one goes out on schedule."; }
                else { row.Status = "Pending"; row.NextAttemptAt = now; }
                db.Set<ExecDigestSends>().Add(row);
                Audit(db, null, null, SendEntity, row.Id, missed ? "Missed" : "Claimed", null, new { key, scope = s.Scope, sender = s.SenderUserId });
                await db.SaveChangesAsync(ct);
                return ServiceResult<string>.Ok(missed ? "missed:" + row.LastError : "claimed");
            }, ct);
            if (r.IsOk && r.Value!.StartsWith("missed:", StringComparison.Ordinal)) await RaiseAsync(s.WorkspaceId, r.Value["missed:".Length..], ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
        {
            // Another host claimed this period between our check and our insert (UNIQUE WorkspaceId, PeriodKey): it sends it. Nothing to do here.
            log.LogInformation("The executive digest for {Period} was claimed by another host", key);
        }
    }

    /// <summary>Takes a Pending digest over (a lease), builds it and queues the mail. Returns false when another host holds it or it was finished.</summary>
    private async Task<bool> ProcessAsync(string sendId, CancellationToken ct)
    {
        ExecDigestSends? row; Config cfg; ExecDigestSettings? settings;
        var now = Now;
        await using (var db = await OpenAsync(ct))
        {
            row = await db.Set<ExecDigestSends>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == sendId && s.Status == "Pending", ct);
            if (row is null || row.NextAttemptAt > now) return false;
            settings = await db.Set<ExecDigestSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
            // the lease: only one host moves NextAttemptAt from the value it read
            var lease = now.AddMinutes(options.LeaseMinutes);
            var won = await db.Set<ExecDigestSends>().Where(s => s.Id == sendId && s.Status == "Pending" && s.Version == row.Version)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.NextAttemptAt, lease).SetProperty(s => s.AttemptCount, row.AttemptCount + 1).SetProperty(s => s.Version, row.Version + 1), ct);
            if (won == 0) return false;
            row.AttemptCount++; row.Version++;
        }
        cfg = settings is null ? new Config(row.Scope, "UTC", ExecDigestSchedule.DefaultSubject) : new Config(row.Scope, settings.ZoneId, settings.Subject);
        try
        {
            if (row.Kind == "Schedule" && settings is not { Enabled: true })
            {
                await FinishAsync(row, "Failed", null, "The digest was switched off before it was sent.", ct);
                return true;
            }
            var built = await BuildCopyAsync(cfg, row.WorkspaceId, row.SenderUserId, now, ct);
            if (!built.IsOk) { await FailAsync(row, string.Join(" ", built.Failures.Select(f => f.Message)), permanent: built.Failures.Any(f => f.Guard == ExecDigestGuards.NoAccess), ct); return true; }
            await FinishAsync(row, "Queued", built.Value!, null, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "The executive digest {Send} could not be built", sendId);
            await FailAsync(row, $"{ex.GetType().Name}: {ex.Message}", permanent: false, ct);
            return true;
        }
    }

    private async Task FailAsync(ExecDigestSends row, string reason, bool permanent, CancellationToken ct)
    {
        reason = reason.Length > 480 ? reason[..480] : reason;
        var last = permanent || row.AttemptCount >= options.MaxAttempts;
        var retryAt = Now.AddMinutes(options.RetryMinutes * Math.Pow(2, Math.Max(0, row.AttemptCount - 1)));
        var r = await RunAsync<bool>(async db =>
        {
            var x = await db.Set<ExecDigestSends>().SingleAsync(s => s.Id == row.Id, ct);
            if (x.Status != "Pending") return ServiceResult<bool>.Ok(false);
            x.LastError = reason; x.Version++;
            if (last) { x.Status = "Failed"; x.NextAttemptAt = null; x.FinishedAt = Now; }
            else x.NextAttemptAt = retryAt;
            Audit(db, null, null, SendEntity, x.Id, last ? "Failed" : "Retry", null, new { attempt = x.AttemptCount, error = reason, x.Kind });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException($"Digest {row.Id} failed ({reason}) and the failure could not be recorded: " + string.Join("; ", r.Failures.Select(f => f.Message)));
        await RaiseAsync(row.WorkspaceId, last ? $"The executive digest could not be sent and was given up on after {row.AttemptCount} {(row.AttemptCount == 1 ? "attempt" : "attempts")}: {reason}"
            : $"The executive digest could not be built (attempt {row.AttemptCount} of {options.MaxAttempts}); it will be tried again at {retryAt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC: {reason}", ct);
    }

    private async Task RaiseAsync(string workspaceId, string message, CancellationToken ct)
    {
        try { using (WorkspaceScope.Enter(workspaceId)) await alerts.RaiseAsync("Notifications", "DeliveryFailed", "exec-digest:" + workspaceId, message, ct: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The executive digest failure ({Message}) could not be raised as an alert", message); }
    }

    /// <summary>Records the outcome and, for Queued, queues every recipient's message in the same transaction as the log row and its audit row.</summary>
    private async Task FinishAsync(ExecDigestSends row, string status, Copy? copy, string? error, CancellationToken ct)
    {
        var noData = copy is not null && copy.Model.NothingToReport && row.Kind != "Test";
        var r = await RunAsync<int>(async db =>
        {
            var x = await db.Set<ExecDigestSends>().SingleAsync(s => s.Id == row.Id, ct);
            if (x.Status != "Pending") return ServiceResult<int>.Ok(-1);
            var now = Now;
            if (copy is null) { x.Status = status; x.NextAttemptAt = null; x.FinishedAt = now; x.LastError = error; x.Version++; Audit(db, null, null, SendEntity, x.Id, status, null, new { x.Kind, error }); await db.SaveChangesAsync(ct); return ServiceResult<int>.Ok(0); }

            x.Subject = copy.Rendered.Subject; x.BodyText = copy.Rendered.Text; x.BodyHtml = copy.Rendered.Html; x.BodyHash = copy.Rendered.Hash();
            x.ScopeWorkspaceIds = JsonSerializer.Serialize(copy.Scope.WorkspaceIds); x.SnapshotJson = ExecDigestBuilder.SnapshotJson(copy.Model);
            x.NextAttemptAt = null; x.FinishedAt = now; x.LastError = null; x.Version++;
            if (noData)
            {
                x.Status = "NoData"; x.RecipientCount = 0; x.LastError = copy.Model.NoDataReason;
                Audit(db, null, null, SendEntity, x.Id, "NoData", null, new { x.Kind, scope = x.Scope, workspaces = copy.Scope.WorkspaceIds, sha256 = x.BodyHash, reason = copy.Model.NoDataReason });
                await db.SaveChangesAsync(ct);
                return ServiceResult<int>.Ok(0);
            }

            var targets = await RecipientsAsync(db, x, ct);
            if (targets.Count == 0)
            {
                x.Status = "Failed"; x.RecipientCount = 0; x.LastError = "There was nobody to send it to: every recipient has unsubscribed, left the workspace or has no usable address.";
                Audit(db, null, null, SendEntity, x.Id, "Failed", null, new { x.Kind, error = x.LastError });
                await db.SaveChangesAsync(ct);
                return ServiceResult<int>.Ok(-2);
            }
            var sample = SampleUnsubscribeUrl;
            var sent = new List<object>();
            foreach (var t in targets)
            {
                var url = t.RecipientId is null ? sample : links.To(UnsubscribePath + "?t=" + Uri.EscapeDataString(TokenFor(x.WorkspaceId, t.RecipientId)))!;
                var m = await queue.BuildRawAsync(db, t.UserId, t.Address, EmailCategories.ExecDigest, x.Subject, x.BodyText.Replace(sample, url, StringComparison.Ordinal), x.BodyHtml.Replace(sample, url, StringComparison.Ordinal), SendEntity, x.Id, $"execdigest:{x.Id}:{t.Key}", now, ct);
                sent.Add(new { address = t.Address, outbox = m.Id, m.Status });
            }
            x.Status = "Queued"; x.RecipientCount = targets.Count;
            Audit(db, null, null, SendEntity, x.Id, "Queued", null, new { x.Kind, scope = x.Scope, workspaces = copy.Scope.WorkspaceIds, requestedBy = x.RequestedByUserId, sender = x.SenderUserId, sha256 = x.BodyHash, recipients = sent });
            await db.SaveChangesAsync(ct);
            return ServiceResult<int>.Ok(targets.Count);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException($"Digest {row.Id} was built but could not be recorded: " + string.Join("; ", r.Failures.Select(f => f.Message)));
        if (r.Value > 0) EmailSignal.Notify();
        if (r.Value >= 0 || noData) { try { using (WorkspaceScope.Enter(row.WorkspaceId)) await alerts.ResolveAsync("Notifications", "DeliveryFailed", "exec-digest:" + row.WorkspaceId, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The digest alert could not be resolved"); } }
        if (r.Value == -2) await RaiseAsync(row.WorkspaceId, "The executive digest was built but there was nobody to send it to: every recipient has unsubscribed, left the workspace or has no usable address.", ct);
    }

    private sealed record Target(string Key, string? RecipientId, string? UserId, string Address);

    private static async Task<List<Target>> RecipientsAsync(ReleaseDbContext db, ExecDigestSends send, CancellationToken ct)
    {
        if (send.Kind == "Test")
        {
            var me = send.RequestedByUserId is null ? null : await EmailQueue.MemberAsync(db, send.RequestedByUserId, ct);
            return me is not null && EmailGuards.IsAddress(me.Email) ? [new Target("test-" + me.Id, null, me.Id, me.Email)] : [];
        }
        var rows = await db.Set<ExecDigestRecipients>().AsNoTracking().Where(r => r.UnsubscribedAt == null).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(ct);
        var result = new List<Target>();
        foreach (var r in rows)
        {
            if (r.UserId is null) { result.Add(new Target(r.Id, r.Id, null, r.Address!)); continue; }
            var p = await EmailQueue.MemberAsync(db, r.UserId, ct);
            if (p is not null && EmailGuards.IsAddress(p.Email)) result.Add(new Target(r.Id, r.Id, p.Id, p.Email));
        }
        return result;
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
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    /// <summary>Who a link is for, without changing anything (the page asks before it unsubscribes, so a mail scanner that opens links does not do it).</summary>
    public async Task<ExecDigestUnsubscribed> LookUpAsync(string? token, CancellationToken ct = default)
    {
        if (Open(token) is not { } t) return new(false, false, "");
        using var _ = WorkspaceScope.Enter(t.Workspace);
        await using var db = await OpenAsync(ct);
        var r = await db.Set<ExecDigestRecipients>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == t.Recipient, ct);
        return r is null ? new(false, false, "") : new(true, r.UnsubscribedAt is not null, r.UserId is null ? r.Address! : await db.Set<Users>().AsNoTracking().Where(u => u.Id == r.UserId).Select(u => u.DisplayName).SingleAsync(ct));
    }

    /// <summary>Unsubscribes the recipient the token names. Idempotent. The row is kept (so an administrator does not add them again by mistake); one audit row, with no actor.</summary>
    public async Task<ExecDigestUnsubscribed> UnsubscribeAsync(string? token, CancellationToken ct = default)
    {
        if (Open(token) is not { } t) return new(false, false, "");
        using var _ = WorkspaceScope.Enter(t.Workspace);
        var r = await RunAsync<ExecDigestUnsubscribed>(async db =>
        {
            var x = await db.Set<ExecDigestRecipients>().SingleOrDefaultAsync(y => y.Id == t.Recipient, ct);
            if (x is null) return ServiceResult<ExecDigestUnsubscribed>.Ok(new(false, false, ""));
            var name = x.UserId is null ? x.Address! : await db.Set<Users>().AsNoTracking().Where(u => u.Id == x.UserId).Select(u => u.DisplayName).SingleAsync(ct);
            if (x.UnsubscribedAt is not null) return ServiceResult<ExecDigestUnsubscribed>.Ok(new(true, true, name));
            x.UnsubscribedAt = Now; x.Version++;
            Audit(db, null, null, RecipientEntity, x.Id, "Unsubscribed", null, new { userId = x.UserId, address = x.Address, via = "the link in the digest" });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ExecDigestUnsubscribed>.Ok(new(true, false, name));
        }, ct);
        return r.IsOk ? r.Value! : throw new InvalidOperationException("Could not record the unsubscribe: " + string.Join("; ", r.Failures.Select(f => f.Message)));
    }

    // ---- the log -----------------------------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<ExecDigestSendView>> ListSendsAsync(int take, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var ids = await db.Set<ExecDigestSends>().AsNoTracking().OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Take(Math.Clamp(take, 1, 200)).Select(s => s.Id).ToListAsync(ct);
        return await SendViewsAsync(db, ids, ct);
    }

    public async Task<ExecDigestSendCopy?> GetSendAsync(string id, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var v = (await SendViewsAsync(db, [id], ct)).FirstOrDefault();
        if (v is null) return null;
        var s = await db.Set<ExecDigestSends>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
        return new ExecDigestSendCopy(v, s.Subject, s.BodyHtml, s.BodyText);
    }

    private async Task<List<ExecDigestSendView>> SendViewsAsync(ReleaseDbContext db, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var sends = await db.Set<ExecDigestSends>().AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        var mail = (await db.Set<EmailOutbox>().AsNoTracking().Where(m => m.EntityType == SendEntity && ids.Contains(m.EntityId!)).Select(m => new { m.EntityId, m.Status }).ToListAsync(ct))
            .GroupBy(m => m.EntityId!).ToDictionary(g => g.Key, g => g.GroupBy(m => m.Status).ToDictionary(x => x.Key, x => x.Count()));
        var names = await db.Set<Workspaces>().AsNoTracking().Select(w => new { w.Id, w.Name }).ToDictionaryAsync(w => w.Id, w => w.Name, ct);
        var users = await db.Set<Users>().AsNoTracking().Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        return [.. ids.Select(id => sends.FirstOrDefault(s => s.Id == id)).Where(s => s is not null).Select(s =>
        {
            var m = mail.GetValueOrDefault(s!.Id) ?? [];
            var ws = s.ScopeWorkspaceIds is null ? [] : (JsonSerializer.Deserialize<string[]>(s.ScopeWorkspaceIds) ?? []).Select(w => names.GetValueOrDefault(w, w)).ToList();
            return new ExecDigestSendView(s.Id, s.Kind, s.Status, s.Scope, ws, s.RequestedByUserId is { } u ? users.GetValueOrDefault(u, u) : null, s.RecipientCount, m.GetValueOrDefault("Sent"), m.GetValueOrDefault("Pending"), m.GetValueOrDefault("Bounced"),
                m.GetValueOrDefault("DeadLetter"), m.GetValueOrDefault("Suppressed"), s.BodyHash, s.AttemptCount, s.NextAttemptAt?.ToString(Iso), s.LastError, s.CreatedAt.ToString(Iso), s.FinishedAt?.ToString(Iso), s.PeriodKey, s.Version);
        })];
    }
}
