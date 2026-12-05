using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Microsoft365;

/// <summary>The settings a person saves. A null field is left as it is; an empty string clears a text field.</summary>
public sealed record Microsoft365SettingsInput(bool? WriteEnabled, bool? RequireApproval, bool? OutlookEnabled, bool? TeamsEnabled, string? EntraTenantId, string? ClientId, string? CalendarId, string? CalendarLabel,
    string? TeamId, string? ChannelId, string? ChannelLabel);

/// <summary>One event or post, for the screen. <see cref="Audience"/> says who sees it, so a confirmation can state who gets it.</summary>
public sealed record Microsoft365ItemView(string Id, string Target, string SubjectType, string SubjectId, string? TrainId, string? ReleaseKey, string Summary, string Operation, string Status, bool UpToDate, DateTime? ApprovedAt,
    string? ApprovedByUserId, int AttemptCount, DateTime? NextAttemptAt, string? LastError, DateTime? AppliedAt, DateTime? ClosedAt, string Audience, int Version);

public sealed record Microsoft365ReconcileResult(int Queued, int Requeued, int Dropped);
public sealed record Microsoft365ApplyResult(int Applied, int Failed, int Deferred, string? StoppedBy);
public sealed record Microsoft365CycleResult(string WorkspaceId, Microsoft365ReconcileResult Reconcile, Microsoft365ApplyResult Apply);

/// <summary>
/// Microsoft 365 write-back (REOS-172, D61): release windows, freezes and CAB meetings go to one shared Outlook calendar, announcements and approval requests to one Teams channel. Strictly opt-in: with no settings row, or
/// <c>WriteEnabled</c> off, or the host switch (<c>Connectors:Microsoft365:Writeback:Enabled</c>) off, nothing is queued, sent or read; <c>trg_M365_ItemSwitchedOn</c>, <c>_ItemConsentGranted</c> and <c>_ItemTargetEnabled</c> back that up in
/// the database. Approval is on by default: a queued write waits for a person unless the workspace switched approval off. Microsoft 365 is a destination only: nothing is read from it, so a mismatch has nothing to block (D9), and no release
/// or gate status is touched here.
/// <para><b>Idempotent.</b> <c>Microsoft365Items</c> holds, per event or post, the hash of what Microsoft was last given. A value already applied is never sent again, a replay finds the same hash and changes nothing, a moved date is an Update of
/// the same event (never a second one), and a Create whose answer was lost finds its event by the ICS UID (an extended property) before it makes another. A Teams post cannot be read back (that would need a wider permission), so a post is marked
/// Sending before the request; a crash leaves it there and a person decides, rather than the system posting twice.</para>
/// <para><b>Audited and never silent</b> as the other write-backs are: every state change writes an AuditEvents row in the same transaction; a refused token (consent withdrawn) marks consent Revoked, pauses every write and raises an AuthFailed alert; a 429 is a RateLimited
/// alert with the item held until Retry-After; an unreachable Microsoft is Unreachable; a value Microsoft refuses is a Mismatch alert; each goes to SyncAlerts (source SyncEngine, Q-172b) and over SignalR.</para>
/// The calendar events are those of the ICS feed (<see cref="Microsoft365Planner"/>). Time comes from the injected TimeProvider. Credentials only in the per-tenant secrets store.
/// </summary>
public sealed class Microsoft365Service(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IGraphClientFactory graph, ICredentialStore credentials, Microsoft365Planner planner, SyncAlertWriter alerts,
    IConfiguration config, PublicLinks links, ILogger<Microsoft365Service> log, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    public const string Entity = "Microsoft365Item", SettingsEntity = "Microsoft365Settings", ConnectorKey = "m365:connector", AlertSource = "SyncEngine";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _pausedUntil = [];   // per workspace after a 429 or an unreachable Microsoft; in memory, like the poller's back-off
    private const int BatchSize = 50;
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;

    // ---- settings ------------------------------------------------------------------------------------------------------------------

    private static Microsoft365SettingsView View(Microsoft365Settings? s) =>
        s is null ? new(false, true, false, false, null, null, null, null, null, null, null, Microsoft365Consent.NotConnected, null, null, null, null, null)
            : new(s.WriteEnabled, s.RequireApproval, s.OutlookEnabled, s.TeamsEnabled, s.EntraTenantId, s.ClientId, s.CalendarId, s.CalendarLabel, s.TeamId, s.ChannelId, s.ChannelLabel, s.ConsentStatus, s.ConsentedAt, s.ConsentedByUserId,
                s.EnabledAt, s.EnabledByUserId, s.Version);

    public async Task<Microsoft365SettingsView> GetSettingsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return View(await db.Set<Microsoft365Settings>().AsNoTracking().SingleOrDefaultAsync(ct));
    }

    private static string? Clean(string? s, int max) => s is null ? null : Microsoft365Rules.Plain(s, max) ?? "";

    /// <summary>
    /// Changes the workspace's Microsoft 365 settings. The first save creates the row (off, approval required, nothing connected). Switching write-back on needs a connected, consented Entra app, the directory and app ids and, per target switched
    /// on, a named calendar label or a team, channel and channel label: there is no default target. The directory and the app cannot change while connected (disconnect first). Later edits need the row's Version (If-Match).
    /// </summary>
    public async Task<ServiceResult<Microsoft365SettingsView>> SaveSettingsAsync(Microsoft365SettingsInput i, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        var tenant = i.EntraTenantId?.Trim().ToLowerInvariant(); var client = i.ClientId?.Trim().ToLowerInvariant();
        var team = i.TeamId?.Trim().ToLowerInvariant(); var channel = i.ChannelId?.Trim();
        string? problem = null;
        if (!string.IsNullOrEmpty(tenant) && !Microsoft365Rules.IsGuid(tenant)) problem = "The directory (tenant) id is the GUID shown on the Entra overview page";
        else if (!string.IsNullOrEmpty(client) && !Microsoft365Rules.IsGuid(client)) problem = "The client id is the application (client) id GUID of the app registration";
        else if (!string.IsNullOrEmpty(team) && !Microsoft365Rules.IsGuid(team)) problem = "The team id is a GUID (the groupId in the link to the team)";
        else if (!string.IsNullOrEmpty(channel) && !Microsoft365Rules.IsChannelId(channel)) problem = "The channel id looks like 19:abc123@thread.tacv2 (from the link to the channel)";
        else if (i.CalendarId is { Length: > 400 }) problem = "The calendar id is at most 400 characters";
        else if (i.CalendarId is not null && i.CalendarId.Any(char.IsControl)) problem = "The calendar id has a control character";
        else if (i.CalendarLabel is { Length: > 200 } || i.ChannelLabel is { Length: > 200 }) problem = "The labels are at most 200 characters";
        if (problem is not null) return ServiceResult<Microsoft365SettingsView>.Fail(new GuardFailure(Microsoft365Guards.SettingsInvalid, problem));

        return await RunAsync<Microsoft365SettingsView>(async db =>
        {
            var s = await db.Set<Microsoft365Settings>().SingleOrDefaultAsync(ct);
            var created = s is null;
            if (s is null) { s = new Microsoft365Settings { WorkspaceId = Ws }; db.Set<Microsoft365Settings>().Add(s); }
            else if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<Microsoft365SettingsView>.Conflict(s);
            var before = created ? null : (object)View(s);
            var now = Now;

            if (i.EntraTenantId is not null || i.ClientId is not null)
            {
                var newTenant = i.EntraTenantId is null ? s.EntraTenantId : (tenant.NullIfEmpty());
                var newClient = i.ClientId is null ? s.ClientId : (client.NullIfEmpty());
                if (s.ConsentStatus != Microsoft365Consent.NotConnected && (newTenant != s.EntraTenantId || newClient != s.ClientId))
                    return ServiceResult<Microsoft365SettingsView>.Fail(new GuardFailure(Microsoft365Guards.SettingsInvalid, "Disconnect Microsoft 365 before changing the directory or the app: the saved sign-in belongs to them"));
                s.EntraTenantId = newTenant; s.ClientId = newClient;
            }
            if (i.CalendarId is not null) s.CalendarId = i.CalendarId.Trim().NullIfEmpty();
            if (i.CalendarLabel is not null) s.CalendarLabel = Clean(i.CalendarLabel, 200).NullIfEmpty();
            if (i.TeamId is not null) s.TeamId = team.NullIfEmpty();
            if (i.ChannelId is not null) s.ChannelId = channel.NullIfEmpty();
            if (i.ChannelLabel is not null) s.ChannelLabel = Clean(i.ChannelLabel, 200).NullIfEmpty();
            if (i.RequireApproval is bool ra) s.RequireApproval = ra;
            if (i.OutlookEnabled is bool oe) s.OutlookEnabled = oe;
            if (i.TeamsEnabled is bool te) s.TeamsEnabled = te;

            var turningOn = i.WriteEnabled == true && !s.WriteEnabled;
            var staysOn = s.WriteEnabled && i.WriteEnabled != false;
            if (turningOn && !Microsoft365Config.HostEnabled(config))
                return ServiceResult<Microsoft365SettingsView>.Fail(new GuardFailure(Microsoft365Guards.WritebackOff, "Microsoft 365 write-back is switched off for the whole host (Connectors:Microsoft365:Writeback:Enabled is false)"));
            if (turningOn || staysOn)
            {
                var why = s.ConsentStatus != Microsoft365Consent.Granted ? (s.ConsentStatus == Microsoft365Consent.Revoked ? "Microsoft withdrew the consent: connect Microsoft 365 again before write-back is on" : "Connect Microsoft 365 (client secret, then sign in and consent) before write-back is on")
                    : s.EntraTenantId is null || s.ClientId is null ? "Enter the directory id and the client id of the Entra app"
                    : !s.OutlookEnabled && !s.TeamsEnabled ? "Choose what to write: the calendar, the Teams channel, or both"
                    : s.OutlookEnabled && s.CalendarLabel is null ? "Name the calendar (its label is shown in every confirmation that says who sees an event)"
                    : s.TeamsEnabled && (s.TeamId is null || s.ChannelId is null || s.ChannelLabel is null) ? "Name the team, the channel and the channel label: ReleaseOS never posts to a default channel"
                    : null;
                if (why is not null) return ServiceResult<Microsoft365SettingsView>.Fail(new GuardFailure(why.StartsWith("Connect") || why.StartsWith("Microsoft withdrew") ? Microsoft365Guards.NotConnected : Microsoft365Guards.SettingsInvalid, why));
            }
            if (i.WriteEnabled is bool en && en != s.WriteEnabled) { s.WriteEnabled = en; s.EnabledAt = en ? now : null; s.EnabledByUserId = en ? actor.UserId : null; }
            s.LastChangedByUserId = actor.UserId; s.LastChangedAt = now;
            if (!created) s.Version++;
            Audit(db, actor, null, SettingsEntity, Ws, created ? "Create" : "Update", before, View(s));
            await db.SaveChangesAsync(ct);
            return ServiceResult<Microsoft365SettingsView>.Ok(View(s));
        }, ct);
    }

    // ---- credentials (write-only; the audit row names the kind, never a value) -------------------------------------------------------

    public async Task<bool> HasClientSecretAsync(CancellationToken ct = default)
    {
        try { return await credentials.KindAsync(ExternalKeys.Microsoft365ClientSlot, ct) is not null; }
        catch (ConnectorException) { return false; }
    }

    public async Task<bool> HasSignInAsync(CancellationToken ct = default)
    {
        try { return await credentials.KindAsync(ExternalKeys.Microsoft365TokenSlot, ct) is not null; }
        catch (ConnectorException) { return false; }
    }

    /// <summary>The Entra app's client secret (write-only). The client id must be saved first; it is the credential's user name. Stored in the per-tenant secrets store only.</summary>
    public async Task<ServiceResult<bool>> SetClientSecretAsync(string? clientSecret, Actor actor, CancellationToken ct = default)
    {
        var s = await GetSettingsAsync(ct);
        if (s.ClientId is null) return ServiceResult<bool>.Fail(new GuardFailure(Microsoft365Guards.CredentialsInvalid, "Save the client id of the Entra app first"));
        if (string.IsNullOrWhiteSpace(clientSecret) || clientSecret.Length > 2048) return ServiceResult<bool>.Fail(new GuardFailure(Microsoft365Guards.CredentialsInvalid, "Enter the Entra app's client secret (its value, not its id)"));
        await credentials.SetAsync(ExternalKeys.Microsoft365ClientSlot, new ConnectorCredentials(ConnectorCredentials.OAuth, s.ClientId, clientSecret.Trim()), ct);
        return await AuditCredentialsAsync("SecretSet", actor, ct);
    }

    private Task<ServiceResult<bool>> AuditCredentialsAsync(string action, Actor? actor, CancellationToken ct, object? after = null) =>
        RunAsync<bool>(async db =>
        {
            Audit(db, actor, null, "ConnectorCredentials", ExternalKeys.Microsoft365ClientSlot, action, after: after ?? new { slot = ExternalKeys.Microsoft365ClientSlot });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    /// <summary>Removes the client secret and the saved sign-in and switches write-back off. Items already queued stay (they are not sent). Nothing is read from or sent to Microsoft.</summary>
    public async Task<ServiceResult<bool>> DisconnectAsync(Actor actor, CancellationToken ct = default)
    {
        await credentials.ClearAsync(ExternalKeys.Microsoft365TokenSlot, ct);
        await credentials.ClearAsync(ExternalKeys.Microsoft365ClientSlot, ct);
        _pausedUntil.TryRemove(Ws, out _);
        return await RunAsync<bool>(async db =>
        {
            var s = await db.Set<Microsoft365Settings>().SingleOrDefaultAsync(ct);
            var before = View(s);
            if (s is not null)
            {
                s.ConsentStatus = Microsoft365Consent.NotConnected; s.ConsentedAt = null; s.ConsentedByUserId = null;
                s.WriteEnabled = false; s.EnabledAt = null; s.EnabledByUserId = null;
                s.LastChangedByUserId = actor.UserId; s.LastChangedAt = Now; s.Version++;
            }
            Audit(db, actor, null, SettingsEntity, Ws, "Disconnected", before, View(s));
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
    }

    /// <summary>Records that an administrator consented and the sign-in is stored: consent is Granted (the scopes granted are audited by name), and the connector's failure alerts are resolved.</summary>
    public async Task<ServiceResult<Microsoft365SettingsView>> RecordConnectedAsync(IReadOnlyList<string> grantedScopes, Actor actor, CancellationToken ct = default)
    {
        var r = await RunAsync<Microsoft365SettingsView>(async db =>
        {
            var s = await db.Set<Microsoft365Settings>().SingleOrDefaultAsync(ct);
            if (s is null || s.EntraTenantId is null || s.ClientId is null)
                return ServiceResult<Microsoft365SettingsView>.Fail(new GuardFailure(Microsoft365Guards.SettingsInvalid, "Save the directory id and the client id before connecting"));
            var before = View(s);
            var now = Now;
            s.ConsentStatus = Microsoft365Consent.Granted; s.ConsentedAt = now; s.ConsentedByUserId = actor.UserId; s.LastChangedByUserId = actor.UserId; s.LastChangedAt = now; s.Version++;
            Audit(db, actor, null, SettingsEntity, Ws, "Connected", before, new { View(s).ConsentStatus, scopes = grantedScopes, mode = "delegated" });
            await db.SaveChangesAsync(ct);
            return ServiceResult<Microsoft365SettingsView>.Ok(View(s));
        }, ct);
        if (r.IsOk) { _pausedUntil.TryRemove(Ws, out _); await ResolveConnectorAlertsAsync(ct); }
        return r;
    }

    // ---- reading -------------------------------------------------------------------------------------------------------------------

    private static string AudienceOf(Microsoft365Settings? s, string target) => target == Microsoft365Targets.OutlookEvent
        ? $"Everyone who can see the calendar \"{s?.CalendarLabel ?? "not named"}\". No invitation is sent: the event has no attendees."
        : $"Everyone in the Teams channel \"{s?.ChannelLabel ?? "not named"}\".";

    public async Task<IReadOnlyList<Microsoft365ItemView>> ListAsync(string? status, string? target, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var s = await db.Set<Microsoft365Settings>().AsNoTracking().SingleOrDefaultAsync(ct);
        var q = from c in db.Set<Microsoft365Items>().AsNoTracking()
                join t in db.Set<ReleaseTrains>().AsNoTracking() on c.ReleaseTrainId equals t.Id into ts
                from t in ts.DefaultIfEmpty()
                where (status == null || c.Status == status) && (target == null || c.Target == target)
                orderby c.CreatedAt descending, c.Id
                select new { c, t.ReleaseKey };
        var rows = await q.Take(500).ToListAsync(ct);
        return rows.Select(r => ToView(r.c, r.ReleaseKey, s)).ToList();
    }

    private static string SummaryOf(Microsoft365Items c)
    {
        try
        {
            using var d = System.Text.Json.JsonDocument.Parse(c.DesiredValue);
            foreach (var n in new[] { "subject", "title" })
                if (d.RootElement.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String) return v.GetString() ?? "";
        }
        catch (System.Text.Json.JsonException) { /* the column is checked json_valid; a value of another shape is shown by its subject */ }
        return c.SubjectType;
    }

    private static Microsoft365ItemView ToView(Microsoft365Items c, string? key, Microsoft365Settings? s) => new(c.Id, c.Target, c.SubjectType, c.SubjectId, c.ReleaseTrainId, key, SummaryOf(c), c.Operation, c.Status, c.AppliedHash == c.DesiredHash,
        c.ApprovedAt, c.ApprovedByUserId, c.AttemptCount, c.NextAttemptAt, c.LastError, c.AppliedAt, c.ClosedAt, AudienceOf(s, c.Target), c.Version);

    // ---- announcements: a person writes a post --------------------------------------------------------------------------------------

    /// <summary>A person writes an announcement for the Teams channel (optionally about a release, with a deep link back). It is queued Pending until approved, or Approved at once when the workspace does not require approval. It is made once.</summary>
    public async Task<ServiceResult<Microsoft365ItemView>> AnnounceAsync(string? trainId, string? title, string? text, Actor actor, CancellationToken ct = default)
    {
        var t = Microsoft365Rules.Plain(title, Microsoft365Rules.MaxTitle); var body = Microsoft365Rules.Plain(text, Microsoft365Rules.MaxText);
        if (t is null || body is null) return ServiceResult<Microsoft365ItemView>.Fail(new GuardFailure(Microsoft365Guards.AnnouncementInvalid, $"An announcement needs a title (at most {Microsoft365Rules.MaxTitle} characters) and a text (at most {Microsoft365Rules.MaxText})"));
        if ((title?.Length ?? 0) > Microsoft365Rules.MaxTitle * 2 || (text?.Length ?? 0) > Microsoft365Rules.MaxText * 2) return ServiceResult<Microsoft365ItemView>.Fail(new GuardFailure(Microsoft365Guards.AnnouncementInvalid, "The announcement is too long"));
        return await RunAsync<Microsoft365ItemView>(async db =>
        {
            var s = await db.Set<Microsoft365Settings>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (s is not { WriteEnabled: true } || !Microsoft365Config.HostEnabled(config))
                return ServiceResult<Microsoft365ItemView>.Fail(new GuardFailure(Microsoft365Guards.WritebackOff, "Microsoft 365 write-back is switched off for this workspace; switch it on before announcing"));
            if (!s.TeamsEnabled) return ServiceResult<Microsoft365ItemView>.Fail(new GuardFailure(Microsoft365Guards.TargetOff, "Posting to Teams is switched off for this workspace"));
            ReleaseTrains? train = null;
            if (trainId is not null)
            {
                train = await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == trainId, ct);
                if (train is null) return ServiceResult<Microsoft365ItemView>.NotFound("train");
            }
            var id = Guid.CreateVersion7().ToString();
            var d = Microsoft365Rules.PlanPost(new("announcement", t, body, train is null ? null : links.Train(train.Id)));
            var now = Now;
            var row = NewRow(Microsoft365Subjects.ReleaseAnnouncement, id, train?.Id, Microsoft365Rules.PostKey(id), d, actor.UserId, now);
            Stamp(row, s.RequireApproval, null, now);
            db.Set<Microsoft365Items>().Add(row);
            Audit(db, actor, train?.Id, Entity, row.Id, "Requested", null, new { row.SubjectType, row.Status, hash = row.DesiredHash });
            await db.SaveChangesAsync(ct);
            return ServiceResult<Microsoft365ItemView>.Ok(ToView(row, train?.ReleaseKey, s));
        }, ct);
    }

    private static Microsoft365Items NewRow(string subjectType, string subjectId, string? trainId, string key, Microsoft365Desired d, string? requestedBy, DateTime now) => new()
    {
        WorkspaceId = Ws, Target = Microsoft365Subjects.TargetOf(subjectType), SubjectType = subjectType, SubjectId = subjectId, ReleaseTrainId = trainId, RequestedByUserId = requestedBy, Operation = Microsoft365Operations.Create,
        CorrelationKey = key, DesiredValue = d.Value, DesiredHash = Microsoft365Rules.Hash(Microsoft365Operations.Create, d.Value), CreatedAt = now, LastChangedAt = now, LastChangedByUserId = requestedBy,
    };

    /// <summary>A write Microsoft does not hold yet is Pending until a person approves it, or Approved straight away (no approver) when the workspace switched approval off.</summary>
    private static void Stamp(Microsoft365Items row, bool requireApproval, string? approver, DateTime now)
    {
        if (requireApproval && approver is null) { row.Status = Microsoft365Statuses.Pending; row.ApprovedAt = null; row.ApprovedByUserId = null; }
        else { row.Status = Microsoft365Statuses.Approved; row.ApprovedAt = now; row.ApprovedByUserId = approver; }
    }

    // ---- reconciling: what should Microsoft hold -----------------------------------------------------------------------------------

    /// <summary>
    /// Compares what Microsoft should hold (the ICS-derived events, and the approval requests asked for since write-back was switched on) with what the ledger says it was given, and queues the differences: a new event, an Update when
    /// its ICS event changed (a moved date), a Delete when its subject is gone or cancelled. An event not yet sent follows its subject; if the subject vanished first it is dropped (nothing was written). Does nothing when write-back is off or
    /// consent is not granted, so enabling it later starts from the state of that day.
    /// </summary>
    public async Task<ServiceResult<Microsoft365ReconcileResult>> ReconcileAsync(CancellationToken ct = default)
    {
        if (!Microsoft365Config.HostEnabled(config)) return ServiceResult<Microsoft365ReconcileResult>.Ok(new(0, 0, 0));
        Microsoft365Settings? settings;
        await using (var db0 = await _dbf.CreateDbContextAsync(ct)) settings = await db0.Set<Microsoft365Settings>().AsNoTracking().SingleOrDefaultAsync(ct);
        if (settings is not { WriteEnabled: true } || settings.ConsentStatus != Microsoft365Consent.Granted) return ServiceResult<Microsoft365ReconcileResult>.Ok(new(0, 0, 0));
        var plan = settings.OutlookEnabled ? await planner.PlanAsync(ct) : [];

        return await RunAsync<Microsoft365ReconcileResult>(async db =>
        {
            var now = Now;
            int queued = 0, requeued = 0, dropped = 0;
            if (settings.OutlookEnabled)
            {
                var rows = await db.Set<Microsoft365Items>().Where(c => c.Target == Microsoft365Targets.OutlookEvent).ToListAsync(ct);
                var byKey = rows.ToDictionary(r => (r.SubjectType, r.SubjectId));
                var windowTrain = await db.Set<DeploymentWindows>().AsNoTracking().Select(w => new { w.Id, w.ReleaseTrainId }).ToDictionaryAsync(w => w.Id, w => w.ReleaseTrainId, ct);
                var seen = new HashSet<(string, string)>();
                foreach (var e in plan)
                {
                    var key = (e.SubjectType, e.SubjectId);
                    seen.Add(key);
                    byKey.TryGetValue(key, out var row);
                    if (e.Cancelled) { seen.Remove(key); continue; }   // a cancelled event is a subject that is gone: handled below
                    if (row is not null && row.ClosedAt is not null) continue;   // it was removed from Outlook; a removed event is not made again
                    var value = e.Value with { Uid = row?.CorrelationKey ?? e.Uid };
                    if (row is null)
                    {
                        var d = Microsoft365Rules.PlanEvent(value, cancelled: false);
                        var train = e.SubjectType == Microsoft365Subjects.ReleaseTargetDate ? e.SubjectId : e.SubjectType == Microsoft365Subjects.DeploymentWindow && windowTrain.TryGetValue(e.SubjectId, out var t) ? t : null;
                        var nr = NewRow(e.SubjectType, e.SubjectId, train, e.Uid, d, null, now);
                        Stamp(nr, settings.RequireApproval, null, now);
                        db.Set<Microsoft365Items>().Add(nr);
                        Audit(db, null, train, Entity, nr.Id, "Queued", null, new { nr.SubjectType, nr.Status, hash = nr.DesiredHash });
                        queued++;
                        continue;
                    }
                    var desired = Microsoft365Rules.PlanEvent(value, cancelled: false);
                    var op = row.ExternalId is null ? Microsoft365Operations.Create : Microsoft365Operations.Update;
                    var hash = Microsoft365Rules.Hash(op, desired.Value);
                    if (row.DesiredHash == hash && row.Operation != Microsoft365Operations.Delete) continue;   // a Create and an Update send the same fields
                    Requeue(db, row, op, desired.Value, hash, settings.RequireApproval, now);
                    requeued++;
                }
                foreach (var row in rows.Where(r => r.ClosedAt is null && !seen.Contains((r.SubjectType, r.SubjectId))))
                {
                    if (row.ExternalId is null)
                    {
                        db.Set<Microsoft365Items>().Remove(row);   // nothing was ever written: the subject went before its event was made
                        Audit(db, null, row.ReleaseTrainId, Entity, row.Id, "Dropped", new { row.Operation, row.Status }, new { reason = "the subject is gone or cancelled before its event was created" });
                        dropped++;
                        continue;
                    }
                    var d = Microsoft365Rules.PlanEvent(new(row.CorrelationKey, "", "", "", false, null, [], null, "busy", 0), cancelled: true);
                    var hash = Microsoft365Rules.Hash(Microsoft365Operations.Delete, d.Value);
                    if (row.Operation == Microsoft365Operations.Delete && row.DesiredHash == hash) continue;
                    Requeue(db, row, Microsoft365Operations.Delete, d.Value, hash, settings.RequireApproval, now);
                    queued++;
                }
            }
            if (settings.TeamsEnabled && settings.EnabledAt is { } since)
            {
                var asks = await (from a in db.Set<Approvals>().AsNoTracking()
                                  join t in db.Set<ReleaseTrains>().AsNoTracking() on a.ReleaseTrainId equals t.Id
                                  join e in db.Set<Environments>().AsNoTracking() on a.EnvironmentId equals e.Id
                                  where a.Status == "Pending" && a.RequestedAt >= since
                                  select new { a.Id, a.Round, a.DueAt, TrainId = t.Id, t.ReleaseKey, t.Title, Environment = e.Name }).ToListAsync(ct);
                var have = (await db.Set<Microsoft365Items>().AsNoTracking().Where(c => c.SubjectType == Microsoft365Subjects.ApprovalRequest).Select(c => c.SubjectId).ToListAsync(ct)).ToHashSet();
                foreach (var a in asks.Where(a => !have.Contains(a.Id)))
                {
                    var label = a.ReleaseKey is null ? a.Title : $"{a.ReleaseKey} {a.Title}";
                    var d = Microsoft365Rules.PlanPost(new("approval", Microsoft365Rules.Plain($"Approval requested: {label} to {a.Environment}", Microsoft365Rules.MaxTitle)!,
                        $"Round {a.Round}, due {a.DueAt:yyyy-MM-dd HH:mm} UTC.\nDecide in ReleaseOS: approving or requesting changes is recorded there, not in Teams.", links.Train(a.TrainId)));
                    var nr = NewRow(Microsoft365Subjects.ApprovalRequest, a.Id, a.TrainId, Microsoft365Rules.PostKey(a.Id), d, null, now);
                    Stamp(nr, settings.RequireApproval, null, now);
                    db.Set<Microsoft365Items>().Add(nr);
                    Audit(db, null, a.TrainId, Entity, nr.Id, "Queued", null, new { nr.SubjectType, nr.Status, hash = nr.DesiredHash });
                    queued++;
                }
                // An approval decided (or withdrawn) before its request was posted is stale: it is not posted.
                var unsent = await db.Set<Microsoft365Items>().Where(c => c.SubjectType == Microsoft365Subjects.ApprovalRequest && c.ExternalId == null && (c.Status == Microsoft365Statuses.Pending || c.Status == Microsoft365Statuses.Approved)).ToListAsync(ct);
                var ids = unsent.Select(c => c.SubjectId).ToList();
                var stillPending = (await db.Set<Approvals>().AsNoTracking().Where(a => ids.Contains(a.Id) && a.Status == "Pending").Select(a => a.Id).ToListAsync(ct)).ToHashSet();
                foreach (var c in unsent.Where(c => !stillPending.Contains(c.SubjectId)))
                {
                    db.Set<Microsoft365Items>().Remove(c);
                    Audit(db, null, c.ReleaseTrainId, Entity, c.Id, "Dropped", new { c.Operation, c.Status }, new { reason = "the approval was decided or withdrawn before its request was posted" });
                    dropped++;
                }
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<Microsoft365ReconcileResult>.Ok(new(queued, requeued, dropped));
        }, ct);
    }

    private void Requeue(ReleaseDbContext db, Microsoft365Items row, string op, string value, string hash, bool requireApproval, DateTime now)
    {
        var was = new { row.Status, row.Operation, hash = row.DesiredHash };
        row.Operation = op; row.DesiredValue = value; row.DesiredHash = hash;
        Stamp(row, requireApproval, null, now);
        row.AttemptCount = 0; row.NextAttemptAt = null; row.LastError = null; row.LastChangedAt = now; row.Version++;
        Audit(db, null, row.ReleaseTrainId, Entity, row.Id, "Requeued", was, new { row.Status, row.Operation, hash });
    }

    // ---- approving, retrying -------------------------------------------------------------------------------------------------------

    /// <summary>Approves the Pending writes: the given ids, or every Pending one (of a target, when given). Returns how many were approved.</summary>
    public async Task<ServiceResult<int>> ApproveAsync(IReadOnlyCollection<string>? ids, string? target, Actor actor, CancellationToken ct = default) =>
        await RunAsync<int>(async db =>
        {
            if (!View(await db.Set<Microsoft365Settings>().AsNoTracking().SingleOrDefaultAsync(ct)).WriteEnabled)
                return ServiceResult<int>.Fail(new GuardFailure(Microsoft365Guards.WritebackOff, "Microsoft 365 write-back is switched off for this workspace; there is nothing to approve"));
            var q = db.Set<Microsoft365Items>().Where(w => w.Status == Microsoft365Statuses.Pending);
            if (ids is { Count: > 0 }) q = q.Where(w => ids.Contains(w.Id));
            if (target is not null) q = q.Where(w => w.Target == target);
            var rows = await q.ToListAsync(ct);
            var now = Now;
            foreach (var w in rows)
            {
                w.Status = Microsoft365Statuses.Approved; w.ApprovedAt = now; w.ApprovedByUserId = actor.UserId; w.NextAttemptAt = null; w.LastChangedByUserId = actor.UserId; w.LastChangedAt = now; w.Version++;
                Audit(db, actor, w.ReleaseTrainId, Entity, w.Id, "Approved", new { status = Microsoft365Statuses.Pending }, new { w.Status, w.Operation, hash = w.DesiredHash });
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<int>.Ok(rows.Count);
        }, ct);

    /// <summary>A person sends a Failed write again (after fixing the cause), or decides a post that was Sending when the process died did not reach the channel. Its approval stands.</summary>
    public async Task<ServiceResult<Microsoft365ItemView>> RetryAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        var r = await RunAsync<Microsoft365ItemView>(async db =>
        {
            var w = await db.Set<Microsoft365Items>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (w is null) return ServiceResult<Microsoft365ItemView>.NotFound("Microsoft 365 item");
            if (VersionMismatch(expectedVersion, w.Version)) return ServiceResult<Microsoft365ItemView>.Conflict(ToView(w, null, null));
            if (w.Status != Microsoft365Statuses.Failed) return ServiceResult<Microsoft365ItemView>.Fail(new GuardFailure(Microsoft365Guards.ItemState, $"Only a failed write can be retried; this one is {w.Status}"));
            var now = Now;
            w.Status = Microsoft365Statuses.Approved; w.AttemptCount = 0; w.NextAttemptAt = null; w.LastError = null; w.LastChangedByUserId = actor.UserId; w.LastChangedAt = now; w.Version++;
            Audit(db, actor, w.ReleaseTrainId, Entity, w.Id, "Retry", new { status = Microsoft365Statuses.Failed }, new { w.Status, w.Operation });
            await db.SaveChangesAsync(ct);
            return ServiceResult<Microsoft365ItemView>.Ok(ToView(w, null, null));
        }, ct);
        if (r.IsOk) await alerts.ResolveAsync([(AlertSource, "Stalled", "m365:item:" + id), (AlertSource, "Mismatch", "m365:item:" + id), (AlertSource, "NotFound", "m365:item:" + id)], ct);   // after the commit: the alert writer has its own transaction
        return r;
    }

    // ---- applying: the only place anything is sent to Microsoft ------------------------------------------------------------------

    /// <summary>One pass in the current workspace: reconcile, then send what is approved and due. See the class remarks for the failure handling.</summary>
    public async Task<Microsoft365CycleResult> RunOnceAsync(CancellationToken ct = default)
    {
        var rec = await ReconcileAsync(ct);
        if (!rec.IsOk) throw new InvalidOperationException("Could not queue the Microsoft 365 writes: " + (rec.Failures.Count > 0 ? rec.Failures[0].Message : rec.Missing));
        await SweepLostPostsAsync(ct);
        var apply = await ApplyDueAsync(ct);
        return new(Ws, rec.Value!, apply);
    }

    /// <summary>A post left Sending for longer than the grace period: the process died between the request and the answer. It is not sent again by itself (Microsoft cannot be asked whether it arrived): it fails with that reason and an alert, and a person decides.</summary>
    private async Task SweepLostPostsAsync(CancellationToken ct)
    {
        var cutoff = Now - Microsoft365Config.SendingGrace(config);
        var r = await RunAsync<List<(string Id, string? Train)>>(async db =>
        {
            var lost = await db.Set<Microsoft365Items>().Where(c => c.Status == Microsoft365Statuses.Sending && c.LastChangedAt <= cutoff).ToListAsync(ct);
            var now = Now;
            foreach (var w in lost)
            {
                w.Status = Microsoft365Statuses.Failed; w.LastError = "It is not known whether this post reached the channel (the process stopped while sending). Look in the channel, then retry only if it is not there";
                w.LastChangedAt = now; w.Version++;
                Audit(db, null, w.ReleaseTrainId, Entity, w.Id, "Failed", new { status = Microsoft365Statuses.Sending }, new { w.Status, error = w.LastError });
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<List<(string, string?)>>.Ok(lost.Select(w => (w.Id, w.ReleaseTrainId)).ToList());
        }, ct);
        if (!r.IsOk) { log.LogError("Could not sweep the Microsoft 365 posts that were in flight: {Message}", r.Failures.FirstOrDefault()?.Message); return; }
        foreach (var (id, train) in r.Value!) await RaiseAsync("Stalled", "m365:item:" + id, "A Teams post may or may not have been made: the process stopped while sending it. Check the channel, then retry or leave it", train, ct);
    }

    public async Task<Microsoft365ApplyResult> ApplyDueAsync(CancellationToken ct = default)
    {
        if (!Microsoft365Config.HostEnabled(config)) return new(0, 0, 0, null);
        var now = Now;
        if (_pausedUntil.TryGetValue(Ws, out var until) && now < until) return new(0, 0, 0, "paused");

        List<Microsoft365Items> due; Microsoft365Settings settings;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            settings = await db.Set<Microsoft365Settings>().AsNoTracking().SingleOrDefaultAsync(ct) ?? new Microsoft365Settings();
            if (!settings.WriteEnabled) return new(0, 0, 0, null);   // nothing is sent while write-back is off
            if (settings.ConsentStatus != Microsoft365Consent.Granted) return new(0, 0, 0, "consent");   // nor while Microsoft's consent is withdrawn
            var q = db.Set<Microsoft365Items>().AsNoTracking().Where(w => w.Status == Microsoft365Statuses.Approved && (w.NextAttemptAt == null || w.NextAttemptAt <= now));
            if (!settings.OutlookEnabled) q = q.Where(w => w.Target != Microsoft365Targets.OutlookEvent);
            if (!settings.TeamsEnabled) q = q.Where(w => w.Target != Microsoft365Targets.TeamsPost);
            due = await q.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Take(BatchSize).ToListAsync(ct);
        }
        if (due.Count == 0) return new(0, 0, 0, null);

        IGraphClient client;
        try { client = await graph.CreateAsync(settings.EntraTenantId!, settings.ClientId!, ct); }
        catch (ConnectorException ex) { await WideFailureAsync(ex, due[0], ct); return new(0, 0, due.Count, ex.Kind.ToString()); }

        int applied = 0, failed = 0, deferred = 0;
        foreach (var row in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var id = await SendAsync(client, settings, row, ct);
                if (id is not null && await MarkAppliedAsync(row, id, ct)) { applied++; await ResolveRowAlertsAsync(row, ct); }
            }
            catch (ConsentRevokedException ex)
            {
                await ConsentRevokedAsync(ex, ct);
                return new(applied, failed, due.Count - applied - failed, "ConsentRevoked");
            }
            catch (ConnectorException ex) when (IsConnectorWide(ex))
            {
                await WideFailureAsync(ex, row, ct);
                return new(applied, failed, due.Count - applied - failed, ex.Kind.ToString());
            }
            catch (ConnectorException ex)
            {
                if (await RowFailureAsync(row, ex, ct)) failed++; else deferred++;
            }
        }
        if (applied > 0) await ResolveConnectorAlertsAsync(ct);
        return new(applied, failed, deferred, null);
    }

    private async Task ResolveConnectorAlertsAsync(CancellationToken ct)
    {
        _pausedUntil.TryRemove(Ws, out _);
        await alerts.ResolveAsync([(AlertSource, "AuthFailed", ConnectorKey), (AlertSource, "RateLimited", ConnectorKey), (AlertSource, "Unreachable", ConnectorKey)], ct);
    }

    private static bool IsConnectorWide(ConnectorException ex) => ex.Kind is ConnectorErrorKind.Auth or ConnectorErrorKind.RateLimited or ConnectorErrorKind.Network or ConnectorErrorKind.Timeout;

    /// <summary>Sends one write. Returns Microsoft's id of the event or message (the one it already had for an Update, a Delete) to record, or null when nothing was sent (a post another pass took).</summary>
    private async Task<string?> SendAsync(IGraphClient g, Microsoft365Settings s, Microsoft365Items row, CancellationToken ct)
    {
        if (row.Target == Microsoft365Targets.TeamsPost)
        {
            if (!await MarkSendingAsync(row, ct)) return null;   // not Approved any more, or another pass has it
            var post = Microsoft365Rules.Deserialize<Microsoft365PostValue>(row.DesiredValue) ?? throw new ConnectorException(ConnectorErrorKind.Parse, "The stored post is not readable");
            return await g.PostChannelMessageAsync(s.TeamId!, s.ChannelId!, post, ct);
        }
        if (row.Operation == Microsoft365Operations.Delete)
        {
            try { await g.DeleteEventAsync(row.ExternalId!, ct); }
            catch (ConnectorException ex) when (ex.Kind == ConnectorErrorKind.NotFound) { /* already gone: the goal is met */ }
            return row.ExternalId;
        }
        var value = Microsoft365Rules.Deserialize<Microsoft365EventValue>(row.DesiredValue) ?? throw new ConnectorException(ConnectorErrorKind.Parse, "The stored event is not readable");
        value = value with { Uid = row.CorrelationKey };
        if (row.Operation == Microsoft365Operations.Update)
        {
            await g.UpdateEventAsync(row.ExternalId!, value, ct);
            return row.ExternalId;
        }
        // A Create: an event that carries this UID exists if an earlier answer was lost (or this is a replay). Use it, make no second one.
        var existing = await g.FindEventAsync(s.CalendarId, row.CorrelationKey, ct);
        if (existing is not null) { await g.UpdateEventAsync(existing, value, ct); return existing; }
        return await g.CreateEventAsync(s.CalendarId, value, ct);
    }

    /// <summary>Approved to Sending in its own transaction before a post goes out: if the process dies after the request, the row says so.</summary>
    private async Task<bool> MarkSendingAsync(Microsoft365Items sent, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<Microsoft365Items>().SingleOrDefaultAsync(x => x.Id == sent.Id, ct);
            if (w is null || w.Status != Microsoft365Statuses.Approved) return ServiceResult<bool>.Ok(false);
            w.Status = Microsoft365Statuses.Sending; w.LastChangedAt = Now; w.Version++;
            Audit(db, null, w.ReleaseTrainId, Entity, w.Id, "Sending", new { status = Microsoft365Statuses.Approved }, new { w.Status, w.SubjectType });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) { log.LogWarning("A Microsoft 365 post could not be marked Sending, so it was not sent: {Message}", r.Failures.FirstOrDefault()?.Message); return false; }
        return r.Value;
    }

    /// <summary>Records that Microsoft accepted <paramref name="sent"/>'s value. If the desired value moved while it was being sent, only the hash Microsoft was given is kept: the row is not Applied.</summary>
    private async Task<bool> MarkAppliedAsync(Microsoft365Items sent, string externalId, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<Microsoft365Items>().SingleOrDefaultAsync(x => x.Id == sent.Id, ct);
            if (w is null) return ServiceResult<bool>.Ok(false);   // the item was dropped while it was being sent; the call was idempotent and harmless
            var now = Now;
            if (w.ExternalId is null) w.ExternalId = externalId;
            w.AppliedHash = sent.DesiredHash; w.AttemptCount = 0; w.NextAttemptAt = null; w.LastError = null; w.LastChangedAt = now; w.Version++;
            var current = w.DesiredHash == sent.DesiredHash && w.Operation == sent.Operation;
            var from = w.Status;
            if (current)
            {
                w.Status = Microsoft365Statuses.Applied; w.AppliedAt = now;
                if (w.Operation == Microsoft365Operations.Delete || w.Target == Microsoft365Targets.TeamsPost) w.ClosedAt = now;
            }
            else if (w.Status == Microsoft365Statuses.Sending) w.Status = Microsoft365Statuses.Approved;
            Audit(db, null, w.ReleaseTrainId, Entity, w.Id, current ? "Applied" : "AppliedSuperseded", new { status = from }, new { w.Status, sent.Operation, w.SubjectType, hash = sent.DesiredHash });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(current);
        }, ct);
        if (r.IsOk) return r.Value;
        // Write-back was switched off (or consent withdrawn) between the check and the commit: Microsoft holds the value already, and the next pass finds the event by its UID.
        log.LogWarning("A Microsoft 365 write ({Subject}) was sent but could not be recorded: {Message}", sent.SubjectType, r.Failures.FirstOrDefault()?.Message);
        return false;
    }

    /// <summary>A failure that stops the whole pass (throttling, an unreachable Microsoft, a refused request): the row is held, the pass pauses, one alert is raised.</summary>
    private async Task WideFailureAsync(ConnectorException ex, Microsoft365Items row, CancellationToken ct)
    {
        var now = Now;
        var attempt = row.AttemptCount + 1;
        var wait = ex.Kind switch
        {
            ConnectorErrorKind.RateLimited => Microsoft365Rules.Backoff(attempt, TimeSpan.FromSeconds(30), ex.RetryAfter, TimeSpan.FromHours(1)),
            ConnectorErrorKind.Auth => Microsoft365Rules.Backoff(attempt, TimeSpan.FromMinutes(1), null, TimeSpan.FromMinutes(15)),
            _ => Microsoft365Rules.Backoff(attempt, TimeSpan.FromSeconds(30), null, TimeSpan.FromMinutes(10)),
        };
        _pausedUntil[Ws] = now + wait;
        await HoldAsync(row, now + wait, ex.Message, ct);
        log.LogWarning("Microsoft 365 write-back stopped: {Kind} {Message}", ex.Kind, ex.Message);
        await RaiseAsync(ConnectorErrorClassifier.AlertKind(ex.Kind), ConnectorKey, "Microsoft 365 write-back stopped: " + ex.Message, null, ct);
    }

    /// <summary>Microsoft refused to renew the sign-in: consent is marked Revoked (so nothing is sent, in the database too), the pass stops and an AuthFailed alert tells an administrator to connect again. The queued items keep their place.</summary>
    private async Task ConsentRevokedAsync(ConsentRevokedException ex, CancellationToken ct)
    {
        _pausedUntil[Ws] = Now + TimeSpan.FromMinutes(15);
        var r = await RunAsync<bool>(async db =>
        {
            var s = await db.Set<Microsoft365Settings>().SingleOrDefaultAsync(ct);
            if (s is null || s.ConsentStatus != Microsoft365Consent.Granted) return ServiceResult<bool>.Ok(false);
            var now = Now;
            s.ConsentStatus = Microsoft365Consent.Revoked; s.LastChangedAt = now; s.Version++;
            Audit(db, null, null, SettingsEntity, Ws, "ConsentRevoked", new { ConsentStatus = Microsoft365Consent.Granted }, new { s.ConsentStatus, reason = "Microsoft refused to renew the sign-in", httpStatus = ex.HttpStatus });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("Could not record that Microsoft 365 consent was withdrawn: {Message}", r.Failures.FirstOrDefault()?.Message);
        log.LogWarning("Microsoft 365 consent withdrawn: {Message}", ex.Message);
        await RaiseAsync("AuthFailed", ConnectorKey, ex.Message, null, ct);
    }

    private async Task HoldAsync(Microsoft365Items row, DateTime next, string error, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<Microsoft365Items>().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (w is null || w.Status is not (Microsoft365Statuses.Approved or Microsoft365Statuses.Sending)) return ServiceResult<bool>.Ok(false);
            if (w.Status == Microsoft365Statuses.Sending) w.Status = Microsoft365Statuses.Approved;   // the request did not go out (it was refused or throttled before an answer): safe to send again
            w.AttemptCount++; w.NextAttemptAt = next; w.LastError = Cut(error); w.LastChangedAt = Now; w.Version++;
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("Could not record the retry of Microsoft 365 write {Id}: {Message}", row.Id, r.Failures.FirstOrDefault()?.Message);
    }

    /// <summary>A failure that concerns one row. Returns true when the row is now Failed for good, false when it will be retried.</summary>
    private async Task<bool> RowFailureAsync(Microsoft365Items row, ConnectorException ex, CancellationToken ct)
    {
        // A post whose request ended in a server error or an unreadable answer may have been made: it is not retried by itself (Microsoft cannot be asked), a person decides.
        var maybeMade = row.Target == Microsoft365Targets.TeamsPost && ex.Kind is ConnectorErrorKind.Server or ConnectorErrorKind.Parse && ex.HttpStatus is not (400 or 403 or 404 or 409 or 422);
        var permanent = maybeMade || ex.Kind is ConnectorErrorKind.NotFound or ConnectorErrorKind.Parse || ex.HttpStatus is 400 or 409 or 422
            || row.AttemptCount + 1 >= Microsoft365Config.MaxAttempts(config);
        if (!permanent)
        {
            await HoldAsync(row, Now + Microsoft365Rules.Backoff(row.AttemptCount + 1, TimeSpan.FromSeconds(30), null, TimeSpan.FromMinutes(10)), ex.Message, ct);
            return false;
        }
        var reason = maybeMade ? ex.Message + ". It may have been made: look in the channel, then retry only if it is not there" : ex.Message;
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<Microsoft365Items>().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (w is null || w.Status is not (Microsoft365Statuses.Approved or Microsoft365Statuses.Sending)) return ServiceResult<bool>.Ok(false);
            var from = w.Status;
            w.Status = Microsoft365Statuses.Failed; w.AttemptCount++; w.NextAttemptAt = null; w.LastError = Cut(reason); w.LastChangedAt = Now; w.Version++;
            Audit(db, null, w.ReleaseTrainId, Entity, w.Id, "Failed", new { status = from }, new { w.Status, w.Operation, w.SubjectType, error = w.LastError });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("Could not record the failure of Microsoft 365 write {Id}: {Message}", row.Id, r.Failures.FirstOrDefault()?.Message);
        var kind = maybeMade ? "Stalled" : ex.Kind == ConnectorErrorKind.NotFound ? "NotFound" : ex.Kind == ConnectorErrorKind.Parse ? "ParseError" : ex.HttpStatus is 400 or 409 or 422 ? "Mismatch" : "Unreachable";
        await RaiseAsync(kind, "m365:item:" + row.Id, $"Microsoft 365 write-back ({row.SubjectType}) failed: {reason}", row.ReleaseTrainId, ct);
        return true;
    }

    private async Task ResolveRowAlertsAsync(Microsoft365Items row, CancellationToken ct) =>
        await alerts.ResolveAsync([(AlertSource, "NotFound", "m365:item:" + row.Id), (AlertSource, "ParseError", "m365:item:" + row.Id), (AlertSource, "Mismatch", "m365:item:" + row.Id), (AlertSource, "Unreachable", "m365:item:" + row.Id), (AlertSource, "Stalled", "m365:item:" + row.Id)], ct);

    private async Task RaiseAsync(string kind, string key, string message, string? trainId, CancellationToken ct)
    {
        try { await alerts.RaiseAsync(AlertSource, kind, key, message, trainId, ct); }   // SyncAlerts row + the SignalR push
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The Microsoft 365 write-back alert ({Kind}) could not be raised", kind); }
    }

    private static string Cut(string s) => s.Length <= 500 ? s : s[..500];
}

internal static class StringExt
{
    public static string? NullIfEmpty(this string? s) => string.IsNullOrEmpty(s) ? null : s;
}
