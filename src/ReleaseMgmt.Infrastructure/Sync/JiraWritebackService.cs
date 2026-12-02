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

namespace ReleaseMgmt.Infrastructure.Sync;

public sealed record WritebackView(string Id, string TrainId, string IssueKey, string Kind, string DesiredValue, string Status, bool UpToDate, DateTime? ApprovedAt, string? ApprovedByUserId,
    int AttemptCount, DateTime? NextAttemptAt, string? LastError, DateTime? AppliedAt, int Version);

public sealed record ReconcileResult(int Queued, int Requeued, int Dropped);
public sealed record ApplyResult(int Applied, int Failed, int Deferred, string? StoppedBy);
public sealed record WritebackCycleResult(string WorkspaceId, ReconcileResult Reconcile, ApplyResult Apply);

/// <summary>
/// Jira write-back (REOS-168, D61): ReleaseOS updates the Jira issues linked to a release, not just reads them. Strictly opt-in: with no settings row, or <c>WriteEnabled</c> off, or the host switch
/// (<c>Connectors:Jira:Writeback:Enabled</c>) off, nothing is queued and nothing is sent; <c>trg_Jira_WritebackSwitchedOn</c> backs that up in the database. Approval is on by default: a queued write waits for a
/// person (<see cref="ApproveAsync"/>) unless the workspace switched approval off.
/// <para><b>Idempotent.</b> <c>JiraWritebacks</c> holds, per (release, issue, kind), the value Jira should hold and the hash Jira was last given; a value already applied is never sent again, a replay of a release
/// change finds the same hashes and changes nothing, and the three calls themselves are repeatable (see <see cref="IJiraWriter"/>).</para>
/// <para><b>Audited.</b> Every state change (queued, requeued, dropped, approved, applied, failed, retried, settings) writes one AuditEvents row in the same transaction as the row it describes (rule 3). A retry
/// bookkeeping update (attempt count, next attempt) bumps the Version but is not audited each time, like the poller's cycle counters (Q-039c); the alert carries the failure.</para>
/// <para><b>Never silent (rule 8).</b> A 401/403 (a revoked token) is an AuthFailed alert, a 429 a RateLimited alert with the row held until Retry-After has passed, an unreachable site Unreachable, a value Jira refuses
/// a Mismatch alert, an issue Jira does not know NotFound; each goes to SyncAlerts and is pushed over SignalR by <see cref="SyncAlertWriter"/>, and one clean cycle resolves the connector-wide ones.</para>
/// Time comes from the injected TimeProvider. No status is changed here: the release's status is only read.
/// </summary>
public sealed class JiraWritebackService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IJiraWriterFactory writers, ICredentialStore credentials, SyncAlertWriter alerts, IAlertSink sink, IConfiguration config,
    PublicLinks links, ILogger<JiraWritebackService> log, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    public const string Entity = "JiraWriteback", SettingsEntity = "JiraWritebackSettings", ConnectorKey = "writeback:connector";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _pausedUntil = [];   // per workspace after a 429 or an unreachable site; in memory, like the poller's back-off (Q-039d)
    private const int BatchSize = 50;
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;

    // ---- settings ------------------------------------------------------------------------------------------------------------------

    private static JiraWritebackSettingsView View(JiraWritebackSettings? s) =>
        s is null ? new(false, true, true, true, true, null, null, null) : new(s.WriteEnabled, s.RequireApproval, s.WriteStatus, s.WriteFixVersion, s.WriteComment, s.EnabledAt, s.EnabledByUserId, s.Version);

    public async Task<JiraWritebackSettingsView> GetSettingsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return View(await db.Set<JiraWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct));
    }

    /// <summary>Changes the workspace's write-back settings. The first save creates the row (off, approval required, all three writes on) and applies the change; later edits need the row's Version (If-Match).</summary>
    public async Task<ServiceResult<JiraWritebackSettingsView>> SaveSettingsAsync(bool? writeEnabled, bool? requireApproval, bool? writeStatus, bool? writeFixVersion, bool? writeComment,
        Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        var r = await RunAsync<JiraWritebackSettingsView>(async db =>
        {
            var s = await db.Set<JiraWritebackSettings>().SingleOrDefaultAsync(ct);
            var created = s is null;
            if (s is null) { s = new JiraWritebackSettings { WorkspaceId = Ws }; db.Set<JiraWritebackSettings>().Add(s); }
            else if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<JiraWritebackSettingsView>.Conflict(s);
            if (!created && writeEnabled == true && !s.WriteEnabled && !JiraWritebackConfig.HostEnabled(config))
                return ServiceResult<JiraWritebackSettingsView>.Fail(new GuardFailure(JiraWritebackGuards.WritebackOff, "Jira write-back is switched off for the whole host (Connectors:Jira:Writeback:Enabled is false)"));
            var before = created ? null : (object)View(s);
            var now = Now;
            if (writeEnabled is bool en && en != s.WriteEnabled) { s.WriteEnabled = en; s.EnabledAt = en ? now : null; s.EnabledByUserId = en ? actor.UserId : null; }
            if (requireApproval is bool ra) s.RequireApproval = ra;
            if (writeStatus is bool a) s.WriteStatus = a;
            if (writeFixVersion is bool b) s.WriteFixVersion = b;
            if (writeComment is bool c) s.WriteComment = c;
            s.LastChangedByUserId = actor.UserId; s.LastChangedAt = now;
            if (!created) s.Version++;
            Audit(db, actor, null, SettingsEntity, Ws, created ? "Create" : "Update", before, View(s));
            await db.SaveChangesAsync(ct);
            return ServiceResult<JiraWritebackSettingsView>.Ok(View(s));
        }, ct);
        return r;
    }

    // ---- credentials (write-only; the audit row names the kind, never a value) -------------------------------------------------------

    public async Task<bool> HasWriteCredentialsAsync(CancellationToken ct = default)
    {
        try { return await credentials.KindAsync(ExternalKeys.JiraWriteSlot, ct) is not null; }
        catch (ConnectorException) { return false; }
    }

    /// <summary>An account email and API token for a site that cannot use OAuth 3LO; only accepted when <c>Connectors:Jira:Writeback:Auth</c> is ApiToken.</summary>
    public async Task<ServiceResult<bool>> SetApiTokenAsync(string? email, string? token, Actor actor, CancellationToken ct = default)
    {
        if (JiraWritebackConfig.AuthMode(config) != JiraWritebackConfig.ApiToken)
            return ServiceResult<bool>.Fail(new GuardFailure(JiraWritebackGuards.WritebackInvalid, $"{JiraWritebackConfig.AuthKey} is {JiraWritebackConfig.OAuth3LO}: connect Jira with OAuth instead, or set it to {JiraWritebackConfig.ApiToken}"));
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(token) || email.Length > 256 || token.Length > 2048)
            return ServiceResult<bool>.Fail(new GuardFailure(JiraWritebackGuards.WritebackInvalid, "Enter the account email and the API token"));
        await credentials.SetAsync(ExternalKeys.JiraWriteSlot, new ConnectorCredentials(ConnectorCredentials.ApiToken, email.Trim(), token), ct);
        return await AuditCredentialsAsync("Set", ConnectorCredentials.ApiToken, actor, ct);
    }

    /// <summary>Records that an administrator completed the OAuth 3LO consent (the tokens are already in the credential store).</summary>
    public Task<ServiceResult<bool>> RecordOAuthConnectedAsync(string cloudId, Actor actor, CancellationToken ct = default) => AuditCredentialsAsync("Connected", ConnectorCredentials.OAuth, actor, ct, cloudId);

    public async Task<ServiceResult<bool>> ClearWriteCredentialsAsync(Actor actor, CancellationToken ct = default)
    {
        var had = await credentials.ClearAsync(ExternalKeys.JiraWriteSlot, ct);
        return await AuditCredentialsAsync("Cleared", null, actor, ct, had: had);
    }

    private Task<ServiceResult<bool>> AuditCredentialsAsync(string action, string? kind, Actor actor, CancellationToken ct, string? cloudId = null, bool? had = null) =>
        RunAsync<bool>(async db =>
        {
            Audit(db, actor, null, "ConnectorCredentials", ExternalKeys.JiraWriteSlot, action, after: new { slot = ExternalKeys.JiraWriteSlot, kind, cloudId, had });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    // ---- reading -------------------------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<WritebackView>> ListAsync(string? trainId, string? status, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var q = db.Set<JiraWritebacks>().AsNoTracking().AsQueryable();
        if (trainId is not null) q = q.Where(w => w.ReleaseTrainId == trainId);
        if (status is not null) q = q.Where(w => w.Status == status);
        var rows = await q.OrderBy(w => w.ReleaseTrainId).ThenBy(w => w.IssueKey).ThenBy(w => w.Kind).Take(500).ToListAsync(ct);
        return rows.Select(ToView).ToList();
    }

    private static WritebackView ToView(JiraWritebacks w) => new(w.Id, w.ReleaseTrainId, w.IssueKey, w.Kind, w.DesiredValue, w.Status, w.AppliedHash == w.DesiredHash, w.ApprovedAt, w.ApprovedByUserId,
        w.AttemptCount, w.NextAttemptAt, w.LastError, w.AppliedAt, w.Version);

    // ---- reconciling: what should Jira hold ----------------------------------------------------------------------------------------

    private sealed record LinkInfo(string TrainId, string IssueKey, string Title, string? ReleaseKey, string Status, string? Version);

    /// <summary>
    /// Compares what Jira should hold for every issue linked to a (non-archived) release with what the ledger says it was given, and queues the differences: a new row, or an existing row whose desired value changed
    /// (it goes back to Pending/Approved). Rows whose link is gone, or whose kind is switched off, are dropped unless Jira already holds them. Does nothing when write-back is off, so enabling it later starts from the
    /// state of that day and not from a backlog.
    /// </summary>
    public async Task<ServiceResult<ReconcileResult>> ReconcileAsync(CancellationToken ct = default)
    {
        if (!JiraWritebackConfig.HostEnabled(config)) return ServiceResult<ReconcileResult>.Ok(new(0, 0, 0));
        return await RunAsync<ReconcileResult>(async db =>
        {
            var settings = await db.Set<JiraWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (settings is not { WriteEnabled: true }) return ServiceResult<ReconcileResult>.Ok(new(0, 0, 0));
            var sv = View(settings);

            var infos = await (from l in db.Set<ExternalLinks>().AsNoTracking()
                               join t in db.Set<ReleaseTrains>().AsNoTracking() on l.ReleaseTrainId equals t.Id
                               join v in db.Set<ReleaseVersions>().AsNoTracking() on t.ReleaseVersionId equals v.Id into vs
                               from v in vs.DefaultIfEmpty()
                               where l.SourceSystem == "Jira" && t.ArchivedAt == null
                               select new LinkInfo(t.Id, l.ExternalKey, t.Title, t.ReleaseKey, t.CurrentStatus, v == null ? null : v.Name)).ToListAsync(ct);
            infos = infos.Where(i => ExternalKeys.IsJiraIssue(i.IssueKey)).DistinctBy(i => (i.TrainId, i.IssueKey)).ToList();

            var wanted = new Dictionary<(string Train, string Issue, string Kind), (string Value, string Hash)>();
            foreach (var i in infos)
                foreach (var d in JiraWritebackRules.Plan(sv, i.Title, i.ReleaseKey, i.Status, i.Version, links.Train(i.TrainId)))
                    wanted[(i.TrainId, i.IssueKey, d.Kind)] = (d.Value, JiraWritebackRules.Hash(d.Kind, d.Value));

            var existing = await db.Set<JiraWritebacks>().ToListAsync(ct);
            var now = Now;
            int queued = 0, requeued = 0, dropped = 0;

            foreach (var (key, w) in wanted)
            {
                var row = existing.FirstOrDefault(e => e.ReleaseTrainId == key.Train && e.IssueKey == key.Issue && e.Kind == key.Kind);
                if (row is null)
                {
                    row = new JiraWritebacks
                    {
                        WorkspaceId = Ws, ReleaseTrainId = key.Train, IssueKey = key.Issue, Kind = key.Kind, DesiredValue = w.Value, DesiredHash = w.Hash, CreatedAt = now, LastChangedAt = now,
                    };
                    Stamp(row, settings.RequireApproval, null, now);
                    db.Set<JiraWritebacks>().Add(row);
                    Audit(db, null, key.Train, Entity, row.Id, "Queued", null, new { key.Issue, key.Kind, status = row.Status, hash = w.Hash });
                    queued++;
                }
                else if (row.DesiredHash != w.Hash)
                {
                    if (row.AppliedHash == w.Hash)
                    {
                        // The release is back to what Jira already holds (A to B to A before B was sent): nothing to send.
                        var was = new { row.Status, hash = row.DesiredHash };
                        row.DesiredValue = w.Value; row.DesiredHash = w.Hash; row.Status = JiraWritebackStatuses.Applied; row.ApprovedAt ??= now; row.AppliedAt ??= now;
                        row.AttemptCount = 0; row.NextAttemptAt = null; row.LastError = null; row.LastChangedAt = now; row.Version++;
                        Audit(db, null, key.Train, Entity, row.Id, "Requeued", was, new { row.Status, hash = w.Hash, note = "Jira already holds this value" });
                    }
                    else
                    {
                        var was = new { row.Status, hash = row.DesiredHash };
                        row.DesiredValue = w.Value; row.DesiredHash = w.Hash;
                        Stamp(row, settings.RequireApproval, null, now);
                        row.AttemptCount = 0; row.NextAttemptAt = null; row.LastError = null; row.LastChangedAt = now; row.Version++;
                        Audit(db, null, key.Train, Entity, row.Id, "Requeued", was, new { row.Status, hash = w.Hash });
                        requeued++;
                    }
                }
            }

            foreach (var row in existing)
            {
                if (wanted.ContainsKey((row.ReleaseTrainId, row.IssueKey, row.Kind)) || row.Status == JiraWritebackStatuses.Applied) continue;
                db.Set<JiraWritebacks>().Remove(row);
                Audit(db, null, row.ReleaseTrainId, Entity, row.Id, "Dropped", new { row.IssueKey, row.Kind, row.Status }, new { reason = "the link or the kind is no longer in scope" });
                dropped++;
            }

            await db.SaveChangesAsync(ct);
            return ServiceResult<ReconcileResult>.Ok(new(queued, requeued, dropped));
        }, ct);
    }

    /// <summary>A row that Jira does not hold yet is Pending until a person approves it, or Approved straight away (no approver) when the workspace switched approval off.</summary>
    private static void Stamp(JiraWritebacks row, bool requireApproval, string? approver, DateTime now)
    {
        if (requireApproval && approver is null) { row.Status = JiraWritebackStatuses.Pending; row.ApprovedAt = null; row.ApprovedByUserId = null; }
        else { row.Status = JiraWritebackStatuses.Approved; row.ApprovedAt = now; row.ApprovedByUserId = approver; }
    }

    // ---- approving, retrying -------------------------------------------------------------------------------------------------------

    /// <summary>Approves the Pending write-backs: the given ids, or every Pending one of a release, or all of them. Returns how many were approved.</summary>
    public async Task<ServiceResult<int>> ApproveAsync(IReadOnlyCollection<string>? ids, string? trainId, Actor actor, CancellationToken ct = default) =>
        await RunAsync<int>(async db =>
        {
            if (!View(await db.Set<JiraWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct)).WriteEnabled)
                return ServiceResult<int>.Fail(new GuardFailure(JiraWritebackGuards.WritebackOff, "Jira write-back is switched off for this workspace; there is nothing to approve"));
            var q = db.Set<JiraWritebacks>().Where(w => w.Status == JiraWritebackStatuses.Pending);
            if (ids is { Count: > 0 }) q = q.Where(w => ids.Contains(w.Id));
            if (trainId is not null) q = q.Where(w => w.ReleaseTrainId == trainId);
            var rows = await q.ToListAsync(ct);
            var now = Now;
            foreach (var w in rows)
            {
                w.Status = JiraWritebackStatuses.Approved; w.ApprovedAt = now; w.ApprovedByUserId = actor.UserId; w.NextAttemptAt = null; w.LastChangedByUserId = actor.UserId; w.LastChangedAt = now; w.Version++;
                Audit(db, actor, w.ReleaseTrainId, Entity, w.Id, "Approved", new { status = JiraWritebackStatuses.Pending }, new { w.Status, w.IssueKey, w.Kind, hash = w.DesiredHash });
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<int>.Ok(rows.Count);
        }, ct);

    /// <summary>A person sends a Failed write-back again (after fixing the cause, such as creating the fix version in Jira). Its approval stands.</summary>
    public async Task<ServiceResult<WritebackView>> RetryAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        await RunAsync<WritebackView>(async db =>
        {
            var w = await db.Set<JiraWritebacks>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (w is null) return ServiceResult<WritebackView>.NotFound("Jira write-back");
            if (VersionMismatch(expectedVersion, w.Version)) return ServiceResult<WritebackView>.Conflict(ToView(w));
            if (w.Status != JiraWritebackStatuses.Failed) return ServiceResult<WritebackView>.Fail(new GuardFailure(JiraWritebackGuards.WritebackState, $"Only a failed write-back can be retried; this one is {w.Status}"));
            var now = Now;
            w.Status = JiraWritebackStatuses.Approved; w.AttemptCount = 0; w.NextAttemptAt = null; w.LastError = null; w.LastChangedByUserId = actor.UserId; w.LastChangedAt = now; w.Version++;
            Audit(db, actor, w.ReleaseTrainId, Entity, w.Id, "Retry", new { status = JiraWritebackStatuses.Failed }, new { w.Status, w.IssueKey, w.Kind });
            await db.SaveChangesAsync(ct);
            return ServiceResult<WritebackView>.Ok(ToView(w));
        }, ct);

    // ---- applying: the only place anything is sent to Jira -------------------------------------------------------------------------

    /// <summary>One pass in the current workspace: reconcile, then send what is approved and due. See the class remarks for the failure handling.</summary>
    public async Task<WritebackCycleResult> RunOnceAsync(CancellationToken ct = default)
    {
        var rec = await ReconcileAsync(ct);
        if (!rec.IsOk) throw new InvalidOperationException("Could not queue the Jira write-backs: " + (rec.Failures.Count > 0 ? rec.Failures[0].Message : rec.Missing));
        var apply = await ApplyDueAsync(ct);
        return new(Ws, rec.Value!, apply);
    }

    public async Task<ApplyResult> ApplyDueAsync(CancellationToken ct = default)
    {
        if (!JiraWritebackConfig.HostEnabled(config)) return new(0, 0, 0, null);
        var now = Now;
        if (_pausedUntil.TryGetValue(Ws, out var until) && now < until) return new(0, 0, 0, "paused");

        List<JiraWritebacks> due; string baseUrl;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            var settings = await db.Set<JiraWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (settings is not { WriteEnabled: true }) return new(0, 0, 0, null);   // nothing is sent while write-back is off
            due = await db.Set<JiraWritebacks>().AsNoTracking().Where(w => w.Status == JiraWritebackStatuses.Approved && (w.NextAttemptAt == null || w.NextAttemptAt <= now))
                .OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Take(BatchSize).ToListAsync(ct);
            baseUrl = (await db.Set<ConnectorState>().AsNoTracking().SingleOrDefaultAsync(s => s.SourceSystem == "Jira", ct))?.BaseUrl ?? "";
        }
        if (due.Count == 0) return new(0, 0, 0, null);

        IJiraWriter writer;
        try { writer = await writers.CreateAsync(baseUrl, ct); }
        catch (ConnectorException ex) { await WideFailureAsync(ex, due[0], ct); return new(0, 0, due.Count, ex.Kind.ToString()); }

        int applied = 0, failed = 0, deferred = 0;
        foreach (var row in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var remoteId = await SendAsync(writer, row, ct);
                if (await MarkAppliedAsync(row, remoteId, ct)) { applied++; await ResolveRowAlertsAsync(row, ct); }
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
        if (applied > 0)
        {
            _pausedUntil.TryRemove(Ws, out _);
            await alerts.ResolveAsync([("Jira", "AuthFailed", ConnectorKey), ("Jira", "RateLimited", ConnectorKey), ("Jira", "Unreachable", ConnectorKey)], ct);
        }
        return new(applied, failed, deferred, null);
    }

    private static bool IsConnectorWide(ConnectorException ex) => ex.Kind is ConnectorErrorKind.Auth or ConnectorErrorKind.RateLimited or ConnectorErrorKind.Network or ConnectorErrorKind.Timeout;

    private async Task<string?> SendAsync(IJiraWriter w, JiraWritebacks row, CancellationToken ct)
    {
        switch (row.Kind)
        {
            case JiraWritebackKinds.Status:
                await w.SetReleasePropertyAsync(row.IssueKey, row.DesiredValue, await ReleaseKeyAsync(row.ReleaseTrainId, ct), ct);
                return null;
            case JiraWritebackKinds.FixVersion:
                await w.AddFixVersionAsync(row.IssueKey, row.DesiredValue, ct);
                return null;
            default:
                return await w.AddCommentOnceAsync(row.IssueKey, JiraWritebackRules.Marker(row.ReleaseTrainId, row.DesiredHash), row.DesiredValue, ct);
        }
    }

    private async Task<string?> ReleaseKeyAsync(string trainId, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.Id == trainId).Select(t => t.ReleaseKey).SingleOrDefaultAsync(ct);
    }

    /// <summary>Records that Jira accepted <paramref name="sent"/>'s value. If the desired value moved while it was being sent, only the hash Jira was given is kept: the row is not Applied.</summary>
    private async Task<bool> MarkAppliedAsync(JiraWritebacks sent, string? remoteId, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<JiraWritebacks>().SingleOrDefaultAsync(x => x.Id == sent.Id, ct);
            if (w is null) return ServiceResult<bool>.Ok(false);   // the link was removed while it was being sent; the call was idempotent and harmless
            var now = Now;
            w.AppliedHash = sent.DesiredHash; w.RemoteId = remoteId ?? w.RemoteId; w.AttemptCount = 0; w.NextAttemptAt = null; w.LastError = null; w.LastChangedAt = now; w.Version++;
            var current = w.DesiredHash == sent.DesiredHash;
            if (current) { w.Status = JiraWritebackStatuses.Applied; w.AppliedAt = now; }
            Audit(db, null, w.ReleaseTrainId, Entity, w.Id, current ? "Applied" : "AppliedSuperseded", new { status = JiraWritebackStatuses.Approved }, new { w.Status, w.IssueKey, w.Kind, hash = sent.DesiredHash, remoteId = w.RemoteId });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(current);
        }, ct);
        if (r.IsOk) return r.Value;
        // Write-back was switched off between the check and the commit: Jira holds the value already, so a later pass finds it applied by the idempotent calls.
        log.LogWarning("A Jira write-back for {Issue} ({Kind}) was sent but could not be recorded: {Message}", sent.IssueKey, sent.Kind, r.Failures.FirstOrDefault()?.Message);
        return false;
    }

    /// <summary>A failure that stops the whole pass (a revoked token, throttling, an unreachable site): the row is held, the pass pauses, one alert is raised.</summary>
    private async Task WideFailureAsync(ConnectorException ex, JiraWritebacks row, CancellationToken ct)
    {
        var now = Now;
        var attempt = row.AttemptCount + 1;
        var wait = ex.Kind switch
        {
            ConnectorErrorKind.RateLimited => JiraWritebackRules.Backoff(attempt, TimeSpan.FromSeconds(30), ex.RetryAfter, TimeSpan.FromHours(1)),
            ConnectorErrorKind.Auth => JiraWritebackRules.Backoff(attempt, TimeSpan.FromMinutes(1), null, TimeSpan.FromMinutes(15)),
            _ => JiraWritebackRules.Backoff(attempt, TimeSpan.FromSeconds(30), null, TimeSpan.FromMinutes(10)),
        };
        _pausedUntil[Ws] = now + wait;
        await HoldAsync(row, now + wait, ex.Message, ct);
        log.LogWarning("Jira write-back stopped: {Kind} {Message}", ex.Kind, ex.Message);
        await RaiseAsync(ConnectorErrorClassifier.AlertKind(ex.Kind), ConnectorKey, ex.Message, null, ct);
    }

    private async Task HoldAsync(JiraWritebacks row, DateTime next, string error, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<JiraWritebacks>().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (w is null || w.Status != JiraWritebackStatuses.Approved) return ServiceResult<bool>.Ok(false);
            w.AttemptCount++; w.NextAttemptAt = next; w.LastError = Cut(error); w.LastChangedAt = Now; w.Version++;
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("Could not record the retry of Jira write-back {Id}: {Message}", row.Id, r.Failures.FirstOrDefault()?.Message);
    }

    /// <summary>A failure that concerns one row. Returns true when the row is now Failed for good, false when it will be retried.</summary>
    private async Task<bool> RowFailureAsync(JiraWritebacks row, ConnectorException ex, CancellationToken ct)
    {
        var permanent = ex.Kind is ConnectorErrorKind.NotFound or ConnectorErrorKind.Parse || ex.HttpStatus is 400 or 409 or 422
            || row.AttemptCount + 1 >= JiraWritebackConfig.MaxAttempts(config);
        if (!permanent)
        {
            await HoldAsync(row, Now + JiraWritebackRules.Backoff(row.AttemptCount + 1, TimeSpan.FromSeconds(30), null, TimeSpan.FromMinutes(10)), ex.Message, ct);
            return false;
        }
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<JiraWritebacks>().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (w is null || w.Status != JiraWritebackStatuses.Approved) return ServiceResult<bool>.Ok(false);
            w.Status = JiraWritebackStatuses.Failed; w.AttemptCount++; w.NextAttemptAt = null; w.LastError = Cut(ex.Message); w.LastChangedAt = Now; w.Version++;
            Audit(db, null, w.ReleaseTrainId, Entity, w.Id, "Failed", new { status = JiraWritebackStatuses.Approved }, new { w.Status, w.IssueKey, w.Kind, error = w.LastError });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("Could not record the failure of Jira write-back {Id}: {Message}", row.Id, r.Failures.FirstOrDefault()?.Message);
        var kind = ex.Kind == ConnectorErrorKind.NotFound ? "NotFound" : ex.Kind == ConnectorErrorKind.Parse ? "ParseError" : ex.HttpStatus is 400 or 409 or 422 ? "Mismatch" : "Unreachable";
        await RaiseAsync(kind, row.Id, $"Jira write-back for {row.IssueKey} ({row.Kind}) failed: {ex.Message}", row.ReleaseTrainId, ct);
        return true;
    }

    private async Task ResolveRowAlertsAsync(JiraWritebacks row, CancellationToken ct) =>
        await alerts.ResolveAsync([("Jira", "NotFound", row.Id), ("Jira", "ParseError", row.Id), ("Jira", "Mismatch", row.Id), ("Jira", "Unreachable", row.Id)], ct);

    private async Task RaiseAsync(string kind, string key, string message, string? trainId, CancellationToken ct)
    {
        try
        {
            await sink.RaiseAsync("Jira", kind, key, message, ct);
            await alerts.RaiseAsync("Jira", kind, key, message, trainId, ct);   // SyncAlerts row + the SignalR push
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The Jira write-back alert ({Kind}) could not be raised", kind); }
    }

    private static string Cut(string s) => s.Length <= 500 ? s : s[..500];
}
