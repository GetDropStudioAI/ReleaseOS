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

public sealed record ServiceNowChangeView(string Id, string TrainId, string? ReleaseKey, string? Title, string ChangeType, string Operation, string? ChangeNumber, string Status, bool UpToDate, DateTime? ApprovedAt,
    string? ApprovedByUserId, int AttemptCount, DateTime? NextAttemptAt, string? LastError, DateTime? AppliedAt, DateTime? ClosedAt, int Version);

/// <summary>A CAB approval ServiceNow reported, as evidence. <see cref="EvidenceHash"/> ties it to the answer it was made from.</summary>
public sealed record CabObservationView(string Id, string ChangeNumber, string Approval, string RawApproval, string? ChangeState, string EvidenceHash, DateTime ObservedAt, string? GateId, string? GateName);

/// <summary>The CAB approval as an input to a gate: what ServiceNow says, and the gate it is shown against, whose status is whatever a person made it.</summary>
public sealed record CabGateInput(string GateId, string GateName, string GateStatus, string Approval, DateTime ObservedAt, string ChangeNumber, string EvidenceHash);

public sealed record TrainServiceNowView(ServiceNowChangeView? Change, IReadOnlyList<CabObservationView> Observations, CabGateInput? GateInput, bool WritebackOn);

public sealed record ServiceNowReconcileResult(int Queued, int Requeued, int Dropped);
public sealed record ServiceNowApplyResult(int Applied, int Failed, int Deferred, string? StoppedBy);
public sealed record ServiceNowCycleResult(string WorkspaceId, ServiceNowReconcileResult Reconcile, ServiceNowApplyResult Apply, int CabObserved);

/// <summary>
/// ServiceNow write-back (REOS-169, D61, D64): for customers who keep ServiceNow as the system of record for change, ReleaseOS creates a change request from a release (on an explicit change model and type), keeps it
/// current and closes it, and reads the CAB approval back as an input to a gate. Strictly opt-in: with no settings row, or <c>WriteEnabled</c> off, or the host switch (<c>Connectors:ServiceNow:Writeback:Enabled</c>) off,
/// nothing is queued, sent or read; <c>trg_SN_ChangeSwitchedOn</c> backs that up in the database. Approval is on by default: a queued write waits for a person unless the workspace switched approval off. A change request
/// exists only because a person asked for one (<see cref="RequestAsync"/>); after that updates and the close follow the release by themselves.
/// <para><b>A CAB approval is an input, never a certification.</b> The observation is stored as evidence (<c>ServiceNowCabObservations</c>, append-only, with a hash of the answer) and shown against the gate named in the
/// settings. Nothing here reads or writes a gate's status: only a person certifies a gate. An open mismatch never blocks either (D9).</para>
/// <para><b>Idempotent.</b> <c>ServiceNowChanges</c> holds, per release, the hash of what ServiceNow was last given; a value already applied is never sent again, a replay finds the same hash and changes nothing,
/// and a Create whose answer was lost finds its change request by the correlation id before it makes another.</para>
/// <para><b>Audited and never silent</b> exactly as the Jira write-back is: every state change writes an AuditEvents row in the same transaction; a 401/403 is an AuthFailed alert, a 429 a RateLimited alert with the row held until
/// Retry-After, an unreachable instance Unreachable, a value ServiceNow refuses a Mismatch alert; each goes to SyncAlerts and over SignalR.</para>
/// Time comes from the injected TimeProvider. No release status is changed here: the release is only read.
/// </summary>
public sealed class ServiceNowWritebackService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IServiceNowWriterFactory writers, ICredentialStore credentials, SyncAlertWriter alerts, IAlertSink sink,
    IConfiguration config, PublicLinks links, ILogger<ServiceNowWritebackService> log, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    public const string Entity = "ServiceNowChange", SettingsEntity = "ServiceNowWritebackSettings", ObservationEntity = "ServiceNowCabObservation", ConnectorKey = "writeback:connector";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _pausedUntil = [];   // per workspace after a 429 or an unreachable instance; in memory, like the poller's back-off (Q-039d)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _observedAt = [];   // per change request: when its CAB approval was last read
    private const int BatchSize = 50;
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;

    // ---- settings ------------------------------------------------------------------------------------------------------------------

    private static ServiceNowWritebackSettingsView View(ServiceNowWritebackSettings? s) =>
        s is null ? new(false, true, null, null, null, null, null, null, null) : new(s.WriteEnabled, s.RequireApproval, s.ChangeType, s.ChangeModel, s.StandardTemplateId, s.CabGateName, s.EnabledAt, s.EnabledByUserId, s.Version);

    public async Task<ServiceNowWritebackSettingsView> GetSettingsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return View(await db.Set<ServiceNowWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct));
    }

    /// <summary>
    /// Changes the workspace's write-back settings. The first save creates the row (off, approval required, no change model). Switching write-back on needs an explicit change type and change model (and the template for a
    /// standard change): there is no default model. Later edits need the row's Version (If-Match). <paramref name="clearGate"/> removes the CAB gate name.
    /// </summary>
    public async Task<ServiceResult<ServiceNowWritebackSettingsView>> SaveSettingsAsync(bool? writeEnabled, bool? requireApproval, string? changeType, string? changeModel, string? standardTemplateId, string? cabGateName,
        Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        string? problem = null;
        if (changeType is not null && !ServiceNowChangeTypes.All.Contains(changeType)) problem = "The change type is normal, standard or emergency";
        else if (changeModel is not null && changeModel.Length > 0 && !ServiceNowWritebackRules.IsSysId(changeModel.Trim().ToLowerInvariant())) problem = "The change model is the 32-character sys_id of a change model (chg_model) in ServiceNow";
        else if (standardTemplateId is not null && standardTemplateId.Length > 0 && !ServiceNowWritebackRules.IsSysId(standardTemplateId.Trim().ToLowerInvariant())) problem = "The standard change template is the 32-character sys_id of the template";
        else if (cabGateName is not null && cabGateName.Trim().Length > 100) problem = "The CAB gate name is at most 100 characters";
        if (problem is not null) return ServiceResult<ServiceNowWritebackSettingsView>.Fail(new GuardFailure(ServiceNowGuards.SettingsInvalid, problem));

        return await RunAsync<ServiceNowWritebackSettingsView>(async db =>
        {
            var s = await db.Set<ServiceNowWritebackSettings>().SingleOrDefaultAsync(ct);
            var created = s is null;
            if (s is null) { s = new ServiceNowWritebackSettings { WorkspaceId = Ws }; db.Set<ServiceNowWritebackSettings>().Add(s); }
            else if (VersionMismatch(expectedVersion, s.Version)) return ServiceResult<ServiceNowWritebackSettingsView>.Conflict(s);
            var before = created ? null : (object)View(s);
            var now = Now;
            if (changeType is not null) s.ChangeType = changeType.Length == 0 ? null : changeType;
            if (changeModel is not null) s.ChangeModel = changeModel.Trim().Length == 0 ? null : changeModel.Trim().ToLowerInvariant();
            if (standardTemplateId is not null) s.StandardTemplateId = standardTemplateId.Trim().Length == 0 ? null : standardTemplateId.Trim().ToLowerInvariant();
            if (cabGateName is not null) s.CabGateName = cabGateName.Trim().Length == 0 ? null : cabGateName.Trim();
            if (requireApproval is bool ra) s.RequireApproval = ra;
            var turningOn = writeEnabled == true && !s.WriteEnabled;
            if (turningOn && !ServiceNowWritebackConfig.HostEnabled(config))
                return ServiceResult<ServiceNowWritebackSettingsView>.Fail(new GuardFailure(ServiceNowGuards.WritebackOff, "ServiceNow write-back is switched off for the whole host (Connectors:ServiceNow:Writeback:Enabled is false)"));
            if ((turningOn || (writeEnabled is null && s.WriteEnabled)) && (s.ChangeType is null || s.ChangeModel is null))
                return ServiceResult<ServiceNowWritebackSettingsView>.Fail(new GuardFailure(ServiceNowGuards.ModelRequired, "Choose the change type and enter the change model before write-back is on: ReleaseOS never picks a default model"));
            if ((turningOn || (writeEnabled is null && s.WriteEnabled)) && s.ChangeType == ServiceNowChangeTypes.Standard && s.StandardTemplateId is null)
                return ServiceResult<ServiceNowWritebackSettingsView>.Fail(new GuardFailure(ServiceNowGuards.ModelRequired, "A standard change is made from a template: enter the template's sys_id"));
            if (writeEnabled is bool en && en != s.WriteEnabled) { s.WriteEnabled = en; s.EnabledAt = en ? now : null; s.EnabledByUserId = en ? actor.UserId : null; }
            s.LastChangedByUserId = actor.UserId; s.LastChangedAt = now;
            if (!created) s.Version++;
            Audit(db, actor, null, SettingsEntity, Ws, created ? "Create" : "Update", before, View(s));
            await db.SaveChangesAsync(ct);
            return ServiceResult<ServiceNowWritebackSettingsView>.Ok(View(s));
        }, ct);
    }

    // ---- credentials (write-only; the audit row names the kind, never a value) -------------------------------------------------------

    public async Task<bool> HasWriteCredentialsAsync(CancellationToken ct = default)
    {
        try { return await credentials.KindAsync(ExternalKeys.ServiceNowWriteSlot, ct) is not null; }
        catch (ConnectorException) { return false; }
    }

    /// <summary>The OAuth client (id and secret) of a ServiceNow application registry entry with the client-credentials grant. Stored in Data Protection only.</summary>
    public async Task<ServiceResult<bool>> SetClientCredentialsAsync(string? clientId, string? clientSecret, Actor actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrEmpty(clientSecret) || clientId.Length > 256 || clientSecret.Length > 2048)
            return ServiceResult<bool>.Fail(new GuardFailure(ServiceNowGuards.CredentialsInvalid, "Enter the OAuth client id and the client secret"));
        await credentials.SetAsync(ExternalKeys.ServiceNowWriteSlot, new ConnectorCredentials(ConnectorCredentials.OAuth, clientId.Trim(), clientSecret), ct);
        return await AuditCredentialsAsync("Set", ConnectorCredentials.OAuth, actor, ct);
    }

    public async Task<ServiceResult<bool>> ClearWriteCredentialsAsync(Actor actor, CancellationToken ct = default)
    {
        var had = await credentials.ClearAsync(ExternalKeys.ServiceNowWriteSlot, ct);
        return await AuditCredentialsAsync("Cleared", null, actor, ct, had);
    }

    private Task<ServiceResult<bool>> AuditCredentialsAsync(string action, string? kind, Actor actor, CancellationToken ct, bool? had = null) =>
        RunAsync<bool>(async db =>
        {
            Audit(db, actor, null, "ConnectorCredentials", ExternalKeys.ServiceNowWriteSlot, action, after: new { slot = ExternalKeys.ServiceNowWriteSlot, kind, had });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    // ---- reading -------------------------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<ServiceNowChangeView>> ListAsync(string? trainId, string? status, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var q = from c in db.Set<ServiceNowChanges>().AsNoTracking()
                join t in db.Set<ReleaseTrains>().AsNoTracking() on c.ReleaseTrainId equals t.Id
                where (trainId == null || c.ReleaseTrainId == trainId) && (status == null || c.Status == status)
                orderby c.CreatedAt, c.Id
                select new { c, t.ReleaseKey, t.Title };
        var rows = await q.Take(500).ToListAsync(ct);
        return rows.Select(r => ToView(r.c, r.ReleaseKey, r.Title)).ToList();
    }

    private static ServiceNowChangeView ToView(ServiceNowChanges c, string? key, string? title) => new(c.Id, c.ReleaseTrainId, key, title, c.ChangeType, c.Operation, c.ChangeNumber, c.Status, c.AppliedHash == c.DesiredHash,
        c.ApprovedAt, c.ApprovedByUserId, c.AttemptCount, c.NextAttemptAt, c.LastError, c.AppliedAt, c.ClosedAt, c.Version);

    /// <summary>The release's change request, its CAB approval history (newest first) and the gate input. Readable by every role: it is information about the release.</summary>
    public async Task<ServiceResult<TrainServiceNowView>> GetForTrainAsync(string trainId, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var train = await db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.Id == trainId).Select(t => new { t.ReleaseKey, t.Title }).SingleOrDefaultAsync(ct);
        if (train is null) return ServiceResult<TrainServiceNowView>.NotFound("train");
        var on = View(await db.Set<ServiceNowWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct)).WriteEnabled && ServiceNowWritebackConfig.HostEnabled(config);
        var change = await db.Set<ServiceNowChanges>().AsNoTracking().SingleOrDefaultAsync(c => c.ReleaseTrainId == trainId, ct);
        var obs = await (from o in db.Set<ServiceNowCabObservations>().AsNoTracking()
                         join g in db.Set<StageGates>().AsNoTracking() on o.StageGateId equals g.Id into gs
                         from g in gs.DefaultIfEmpty()
                         where o.ReleaseTrainId == trainId
                         orderby o.ObservedAt descending, o.Id descending
                         select new { o, g.Id, g.GateName, g.Status }).Take(50).ToListAsync(ct);
        var views = obs.Select(x => new CabObservationView(x.o.Id, x.o.ChangeNumber, x.o.Approval, x.o.RawApproval, x.o.ChangeState, x.o.EvidenceHash, x.o.ObservedAt, x.Id, x.GateName)).ToList();
        CabGateInput? input = null;
        if (obs.FirstOrDefault(x => x.Id is not null) is { } latest && obs[0].o.Id == latest.o.Id)   // the newest observation is the one that names a gate
            input = new(latest.Id!, latest.GateName!, latest.Status!, latest.o.Approval, latest.o.ObservedAt, latest.o.ChangeNumber, latest.o.EvidenceHash);
        return ServiceResult<TrainServiceNowView>.Ok(new(change is null ? null : ToView(change, train.ReleaseKey, train.Title), views, input, on));
    }

    // ---- requesting: a person decides a release gets a change request ---------------------------------------------------------------

    /// <summary>
    /// A person asks for a ServiceNow change request for a release. Queues a Create (Pending until approved, or Approved at once when the workspace does not require approval). One change request per release; a finished
    /// release (Complete or Aborted) gets none.
    /// </summary>
    public async Task<ServiceResult<ServiceNowChangeView>> RequestAsync(string trainId, Actor actor, CancellationToken ct = default) =>
        await RunAsync<ServiceNowChangeView>(async db =>
        {
            var s = await db.Set<ServiceNowWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (s is not { WriteEnabled: true } || !ServiceNowWritebackConfig.HostEnabled(config))
                return ServiceResult<ServiceNowChangeView>.Fail(new GuardFailure(ServiceNowGuards.WritebackOff, "ServiceNow write-back is switched off for this workspace; switch it on (with the change model) before asking for a change request"));
            var t = await db.Set<ReleaseTrains>().SingleOrDefaultAsync(x => x.Id == trainId, ct);
            if (t is null) return ServiceResult<ServiceNowChangeView>.NotFound("train");
            if (t.ArchivedAt is not null || t.CurrentStatus is "Complete" or "Aborted")
                return ServiceResult<ServiceNowChangeView>.Fail(new GuardFailure(ServiceNowGuards.ChangeInvalid, $"A release that is {(t.ArchivedAt is not null ? "archived" : t.CurrentStatus)} does not get a new change request"));
            if (await db.Set<ServiceNowChanges>().AnyAsync(c => c.ReleaseTrainId == trainId, ct))
                return ServiceResult<ServiceNowChangeView>.Fail(new GuardFailure(ServiceNowGuards.AlreadyRequested, "This release already has a ServiceNow change request"));
            var win = await db.Set<DeploymentWindows>().AsNoTracking().SingleOrDefaultAsync(w => w.ReleaseTrainId == trainId, ct);
            var d = ServiceNowWritebackRules.Plan(t.Title, t.ReleaseKey, t.CurrentStatus, t.CloseCode, links.Train(t.Id), win?.StartsAt, win?.EndsAt);
            var now = Now;
            var row = new ServiceNowChanges
            {
                WorkspaceId = Ws, ReleaseTrainId = t.Id, RequestedByUserId = actor.UserId, ChangeType = s.ChangeType!, ChangeModel = s.ChangeModel!, StandardTemplateId = s.StandardTemplateId,
                Operation = ServiceNowOperations.Create, CorrelationId = ServiceNowWritebackRules.CorrelationId(t.Id), DesiredValue = d.Value, DesiredHash = ServiceNowWritebackRules.Hash(ServiceNowOperations.Create, d.Value),
                CreatedAt = now, LastChangedAt = now, LastChangedByUserId = actor.UserId,
            };
            Stamp(row, s.RequireApproval, null, now);
            db.Set<ServiceNowChanges>().Add(row);
            Audit(db, actor, t.Id, Entity, row.Id, "Requested", null, new { row.ChangeType, row.Status, hash = row.DesiredHash });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ServiceNowChangeView>.Ok(ToView(row, t.ReleaseKey, t.Title));
        }, ct);

    /// <summary>A write ServiceNow does not hold yet is Pending until a person approves it, or Approved straight away (no approver) when the workspace switched approval off.</summary>
    private static void Stamp(ServiceNowChanges row, bool requireApproval, string? approver, DateTime now)
    {
        if (requireApproval && approver is null) { row.Status = ServiceNowChangeStatuses.Pending; row.ApprovedAt = null; row.ApprovedByUserId = null; }
        else { row.Status = ServiceNowChangeStatuses.Approved; row.ApprovedAt = now; row.ApprovedByUserId = approver; }
    }

    // ---- reconciling: what should ServiceNow hold ----------------------------------------------------------------------------------

    private sealed record TrainFacts(string Id, string Title, string? Key, string Status, string? CloseCode, bool Archived, DateTime? WindowStart, DateTime? WindowEnd);

    /// <summary>
    /// Compares what ServiceNow should hold for every release that has a change request with what the ledger says it was given, and queues the differences as an Update (or the Close once the release is Complete or Aborted).
    /// A Create that has not been sent yet follows the release's current text; if the release finished first it is dropped (nothing was written). Does nothing when write-back is off, so enabling it later starts from
    /// the state of that day.
    /// </summary>
    public async Task<ServiceResult<ServiceNowReconcileResult>> ReconcileAsync(CancellationToken ct = default)
    {
        if (!ServiceNowWritebackConfig.HostEnabled(config)) return ServiceResult<ServiceNowReconcileResult>.Ok(new(0, 0, 0));
        return await RunAsync<ServiceNowReconcileResult>(async db =>
        {
            var settings = await db.Set<ServiceNowWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (settings is not { WriteEnabled: true }) return ServiceResult<ServiceNowReconcileResult>.Ok(new(0, 0, 0));

            var rows = await db.Set<ServiceNowChanges>().Where(c => c.ClosedAt == null).ToListAsync(ct);
            var ids = rows.Select(r => r.ReleaseTrainId).ToList();
            var facts = (await (from t in db.Set<ReleaseTrains>().AsNoTracking()
                                join w in db.Set<DeploymentWindows>().AsNoTracking() on t.Id equals w.ReleaseTrainId into ws
                                from w in ws.DefaultIfEmpty()
                                where ids.Contains(t.Id)
                                select new TrainFacts(t.Id, t.Title, t.ReleaseKey, t.CurrentStatus, t.CloseCode, t.ArchivedAt != null, w == null ? null : w.StartsAt, w == null ? null : w.EndsAt)).ToListAsync(ct))
                .ToDictionary(f => f.Id);
            var now = Now;
            int queued = 0, requeued = 0, dropped = 0;

            foreach (var row in rows)
            {
                if (!facts.TryGetValue(row.ReleaseTrainId, out var f) || f.Archived) continue;
                var d = ServiceNowWritebackRules.Plan(f.Title, f.Key, f.Status, f.CloseCode, links.Train(f.Id), f.WindowStart, f.WindowEnd);
                var finished = d.Operation == ServiceNowOperations.Close;

                if (row.ChangeNumber is null && finished)
                {
                    db.Set<ServiceNowChanges>().Remove(row);   // nothing was ever written: the release ended before its change request was made
                    Audit(db, null, row.ReleaseTrainId, Entity, row.Id, "Dropped", new { row.Operation, row.Status }, new { reason = "the release finished before the change request was created" });
                    dropped++;
                    continue;
                }
                var op = row.ChangeNumber is null ? ServiceNowOperations.Create : d.Operation;
                var hash = ServiceNowWritebackRules.Hash(op, d.Value);
                if (row.DesiredHash == hash) continue;   // a Create and an Update send the same fields, so a change request just made is not "updated" with what it was made with
                var was = new { row.Status, row.Operation, hash = row.DesiredHash };
                row.Operation = op; row.DesiredValue = d.Value; row.DesiredHash = hash;
                Stamp(row, settings.RequireApproval, null, now);
                row.AttemptCount = 0; row.NextAttemptAt = null; row.LastError = null; row.LastChangedAt = now; row.Version++;
                Audit(db, null, row.ReleaseTrainId, Entity, row.Id, "Requeued", was, new { row.Status, row.Operation, hash });
                if (op == ServiceNowOperations.Close) queued++; else requeued++;
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<ServiceNowReconcileResult>.Ok(new(queued, requeued, dropped));
        }, ct);
    }

    // ---- approving, retrying -------------------------------------------------------------------------------------------------------

    /// <summary>Approves the Pending writes: the given ids, or every Pending one of a release, or all of them. Returns how many were approved.</summary>
    public async Task<ServiceResult<int>> ApproveAsync(IReadOnlyCollection<string>? ids, string? trainId, Actor actor, CancellationToken ct = default) =>
        await RunAsync<int>(async db =>
        {
            if (!View(await db.Set<ServiceNowWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct)).WriteEnabled)
                return ServiceResult<int>.Fail(new GuardFailure(ServiceNowGuards.WritebackOff, "ServiceNow write-back is switched off for this workspace; there is nothing to approve"));
            var q = db.Set<ServiceNowChanges>().Where(w => w.Status == ServiceNowChangeStatuses.Pending);
            if (ids is { Count: > 0 }) q = q.Where(w => ids.Contains(w.Id));
            if (trainId is not null) q = q.Where(w => w.ReleaseTrainId == trainId);
            var rows = await q.ToListAsync(ct);
            var now = Now;
            foreach (var w in rows)
            {
                w.Status = ServiceNowChangeStatuses.Approved; w.ApprovedAt = now; w.ApprovedByUserId = actor.UserId; w.NextAttemptAt = null; w.LastChangedByUserId = actor.UserId; w.LastChangedAt = now; w.Version++;
                Audit(db, actor, w.ReleaseTrainId, Entity, w.Id, "Approved", new { status = ServiceNowChangeStatuses.Pending }, new { w.Status, w.Operation, hash = w.DesiredHash });
            }
            await db.SaveChangesAsync(ct);
            return ServiceResult<int>.Ok(rows.Count);
        }, ct);

    /// <summary>A person sends a Failed write again (after fixing the cause). Its approval stands.</summary>
    public async Task<ServiceResult<ServiceNowChangeView>> RetryAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        await RunAsync<ServiceNowChangeView>(async db =>
        {
            var w = await db.Set<ServiceNowChanges>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (w is null) return ServiceResult<ServiceNowChangeView>.NotFound("ServiceNow change request");
            if (VersionMismatch(expectedVersion, w.Version)) return ServiceResult<ServiceNowChangeView>.Conflict(ToView(w, null, null));
            if (w.Status != ServiceNowChangeStatuses.Failed) return ServiceResult<ServiceNowChangeView>.Fail(new GuardFailure(ServiceNowGuards.ChangeState, $"Only a failed write can be retried; this one is {w.Status}"));
            var now = Now;
            w.Status = ServiceNowChangeStatuses.Approved; w.AttemptCount = 0; w.NextAttemptAt = null; w.LastError = null; w.LastChangedByUserId = actor.UserId; w.LastChangedAt = now; w.Version++;
            Audit(db, actor, w.ReleaseTrainId, Entity, w.Id, "Retry", new { status = ServiceNowChangeStatuses.Failed }, new { w.Status, w.Operation });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ServiceNowChangeView>.Ok(ToView(w, null, null));
        }, ct);

    // ---- applying: the only place anything is sent to ServiceNow -----------------------------------------------------------------

    /// <summary>One pass in the current workspace: reconcile, send what is approved and due, then read the CAB approvals back. See the class remarks for the failure handling.</summary>
    public async Task<ServiceNowCycleResult> RunOnceAsync(CancellationToken ct = default)
    {
        var rec = await ReconcileAsync(ct);
        if (!rec.IsOk) throw new InvalidOperationException("Could not queue the ServiceNow write-backs: " + (rec.Failures.Count > 0 ? rec.Failures[0].Message : rec.Missing));
        var apply = await ApplyDueAsync(ct);
        var cab = apply.StoppedBy is null ? await ObserveCabAsync(ct) : 0;
        return new(Ws, rec.Value!, apply, cab);
    }

    private async Task<(ServiceNowWritebackSettings? Settings, string BaseUrl)> LoadAsync(CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var settings = await db.Set<ServiceNowWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
        var cs = await db.Set<ConnectorState>().AsNoTracking().SingleOrDefaultAsync(s => s.SourceSystem == "ServiceNow", ct);
        if (cs is { IsEnabled: false }) return (null, "");   // the connector itself is switched off (Integrations): nothing is read either
        return (settings, cs?.BaseUrl ?? "");
    }

    public async Task<ServiceNowApplyResult> ApplyDueAsync(CancellationToken ct = default)
    {
        if (!ServiceNowWritebackConfig.HostEnabled(config)) return new(0, 0, 0, null);
        var now = Now;
        if (_pausedUntil.TryGetValue(Ws, out var until) && now < until) return new(0, 0, 0, "paused");

        List<ServiceNowChanges> due; string baseUrl;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            var settings = await db.Set<ServiceNowWritebackSettings>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (settings is not { WriteEnabled: true }) return new(0, 0, 0, null);   // nothing is sent while write-back is off
            due = await db.Set<ServiceNowChanges>().AsNoTracking().Where(w => w.Status == ServiceNowChangeStatuses.Approved && (w.NextAttemptAt == null || w.NextAttemptAt <= now))
                .OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Take(BatchSize).ToListAsync(ct);
            var cs = await db.Set<ConnectorState>().AsNoTracking().SingleOrDefaultAsync(s => s.SourceSystem == "ServiceNow", ct);
            if (cs is { IsEnabled: false }) return new(0, 0, 0, null);   // a disabled connector writes nothing (REOS-169 acceptance); queued rows wait
            baseUrl = cs?.BaseUrl ?? "";
        }
        if (due.Count == 0) return new(0, 0, 0, null);

        IServiceNowWriter writer;
        try { writer = await writers.CreateAsync(baseUrl, ct); }
        catch (ConnectorException ex) { await WideFailureAsync(ex, due[0], ct); return new(0, 0, due.Count, ex.Kind.ToString()); }

        int applied = 0, failed = 0, deferred = 0;
        foreach (var row in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var change = await SendAsync(writer, row, ct);
                if (await MarkAppliedAsync(row, change, ct)) { applied++; await ResolveRowAlertsAsync(row, ct); }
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
        await alerts.ResolveAsync([("ServiceNow", "AuthFailed", ConnectorKey), ("ServiceNow", "RateLimited", ConnectorKey), ("ServiceNow", "Unreachable", ConnectorKey)], ct);
    }

    private static bool IsConnectorWide(ConnectorException ex) => ex.Kind is ConnectorErrorKind.Auth or ConnectorErrorKind.RateLimited or ConnectorErrorKind.Network or ConnectorErrorKind.Timeout;

    /// <summary>Sends one write. Returns the change request ServiceNow answered with for a Create (or the one found by its correlation id), null for an Update and a Close.</summary>
    private static async Task<ServiceNowChange?> SendAsync(IServiceNowWriter w, ServiceNowChanges row, CancellationToken ct)
    {
        if (row.ChangeNumber is null)
        {
            // A Create: a change request that carries this release's correlation id exists if an earlier answer was lost (or this is a replay). Use it, make no second one.
            return await w.FindAsync(row.CorrelationId, ct)
                ?? await w.CreateAsync(row.ChangeType, row.StandardTemplateId, row.ChangeModel, row.DesiredValue, row.CorrelationId, ct);
        }
        await w.PatchAsync(row.SysId!, row.DesiredValue, ct);
        return null;
    }

    /// <summary>Records that ServiceNow accepted <paramref name="sent"/>'s value. If the desired value moved while it was being sent, only the hash ServiceNow was given is kept: the row is not Applied.</summary>
    private async Task<bool> MarkAppliedAsync(ServiceNowChanges sent, ServiceNowChange? change, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<ServiceNowChanges>().SingleOrDefaultAsync(x => x.Id == sent.Id, ct);
            if (w is null) return ServiceResult<bool>.Ok(false);   // the release was removed while it was being sent; the call was idempotent and harmless
            var now = Now;
            if (change is not null && w.ChangeNumber is null)
            {
                w.ChangeNumber = change.Number; w.SysId = change.SysId;
                await EnsureLinkAsync(db, w, now, ct);
            }
            w.AppliedHash = sent.DesiredHash; w.AttemptCount = 0; w.NextAttemptAt = null; w.LastError = null; w.LastChangedAt = now; w.Version++;
            var current = w.DesiredHash == sent.DesiredHash && w.Operation == sent.Operation;
            if (current)
            {
                w.Status = ServiceNowChangeStatuses.Applied; w.AppliedAt = now;
                if (w.Operation == ServiceNowOperations.Close) w.ClosedAt = now;
            }
            Audit(db, null, w.ReleaseTrainId, Entity, w.Id, current ? "Applied" : "AppliedSuperseded", new { status = ServiceNowChangeStatuses.Approved },
                new { w.Status, sent.Operation, w.ChangeNumber, hash = sent.DesiredHash });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(current);
        }, ct);
        if (r.IsOk) return r.Value;
        // Write-back was switched off between the check and the commit: ServiceNow holds the value already, and the next pass finds the change request by its correlation id.
        log.LogWarning("A ServiceNow write for release {Train} ({Operation}) was sent but could not be recorded: {Message}", sent.ReleaseTrainId, sent.Operation, r.Failures.FirstOrDefault()?.Message);
        return false;
    }

    /// <summary>The new change request is linked to its release, so the ServiceNow poller reads its state and the mismatch rules apply (a mismatch is shown, never blocks: D9).</summary>
    private async Task EnsureLinkAsync(ReleaseDbContext db, ServiceNowChanges w, DateTime now, CancellationToken ct)
    {
        if (await db.Set<ExternalLinks>().AnyAsync(l => l.SourceSystem == "ServiceNow" && l.ExternalKey == w.ChangeNumber && l.EntityType == "Train" && l.EntityId == w.ReleaseTrainId, ct)) return;
        var link = new ExternalLinks { ReleaseTrainId = w.ReleaseTrainId, EntityType = "Train", EntityId = w.ReleaseTrainId, SourceSystem = "ServiceNow", ExternalKey = w.ChangeNumber! };
        db.Set<ExternalLinks>().Add(link);
        Audit(db, null, w.ReleaseTrainId, "ExternalLink", link.Id, "Add", after: new { entityType = "Train", entityId = w.ReleaseTrainId, source = "ServiceNow", key = w.ChangeNumber, note = "made by ServiceNow write-back" });
    }

    /// <summary>A failure that stops the whole pass (a refused client, throttling, an unreachable instance): the row is held, the pass pauses, one alert is raised.</summary>
    private async Task WideFailureAsync(ConnectorException ex, ServiceNowChanges row, CancellationToken ct)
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
        log.LogWarning("ServiceNow write-back stopped: {Kind} {Message}", ex.Kind, ex.Message);
        await RaiseAsync(ConnectorErrorClassifier.AlertKind(ex.Kind), ConnectorKey, ex.Message, null, ct);
    }

    private async Task HoldAsync(ServiceNowChanges row, DateTime next, string error, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<ServiceNowChanges>().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (w is null || w.Status != ServiceNowChangeStatuses.Approved) return ServiceResult<bool>.Ok(false);
            w.AttemptCount++; w.NextAttemptAt = next; w.LastError = Cut(error); w.LastChangedAt = Now; w.Version++;
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("Could not record the retry of ServiceNow write {Id}: {Message}", row.Id, r.Failures.FirstOrDefault()?.Message);
    }

    /// <summary>A failure that concerns one row. Returns true when the row is now Failed for good, false when it will be retried.</summary>
    private async Task<bool> RowFailureAsync(ServiceNowChanges row, ConnectorException ex, CancellationToken ct)
    {
        var permanent = ex.Kind is ConnectorErrorKind.NotFound or ConnectorErrorKind.Parse || ex.HttpStatus is 400 or 409 or 422
            || row.AttemptCount + 1 >= ServiceNowWritebackConfig.MaxAttempts(config);
        if (!permanent)
        {
            await HoldAsync(row, Now + JiraWritebackRules.Backoff(row.AttemptCount + 1, TimeSpan.FromSeconds(30), null, TimeSpan.FromMinutes(10)), ex.Message, ct);
            return false;
        }
        var r = await RunAsync<bool>(async db =>
        {
            var w = await db.Set<ServiceNowChanges>().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (w is null || w.Status != ServiceNowChangeStatuses.Approved) return ServiceResult<bool>.Ok(false);
            w.Status = ServiceNowChangeStatuses.Failed; w.AttemptCount++; w.NextAttemptAt = null; w.LastError = Cut(ex.Message); w.LastChangedAt = Now; w.Version++;
            Audit(db, null, w.ReleaseTrainId, Entity, w.Id, "Failed", new { status = ServiceNowChangeStatuses.Approved }, new { w.Status, w.Operation, error = w.LastError });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("Could not record the failure of ServiceNow write {Id}: {Message}", row.Id, r.Failures.FirstOrDefault()?.Message);
        var kind = ex.Kind == ConnectorErrorKind.NotFound ? "NotFound" : ex.Kind == ConnectorErrorKind.Parse ? "ParseError" : ex.HttpStatus is 400 or 409 or 422 ? "Mismatch" : "Unreachable";
        await RaiseAsync(kind, row.Id, $"ServiceNow write-back ({row.Operation}) for a release failed: {ex.Message}", row.ReleaseTrainId, ct);
        return true;
    }

    private async Task ResolveRowAlertsAsync(ServiceNowChanges row, CancellationToken ct) =>
        await alerts.ResolveAsync([("ServiceNow", "NotFound", row.Id), ("ServiceNow", "ParseError", row.Id), ("ServiceNow", "Mismatch", row.Id), ("ServiceNow", "Unreachable", row.Id)], ct);

    private async Task RaiseAsync(string kind, string key, string message, string? trainId, CancellationToken ct)
    {
        try
        {
            await sink.RaiseAsync("ServiceNow", kind, key, message, ct);
            await alerts.RaiseAsync("ServiceNow", kind, key, message, trainId, ct);   // SyncAlerts row + the SignalR push
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The ServiceNow write-back alert ({Kind}) could not be raised", kind); }
    }

    private static string Cut(string s) => s.Length <= 500 ? s : s[..500];

    // ---- CAB approval: an input to a gate, never a certification ---------------------------------------------------------------------

    /// <summary>
    /// Reads the approval of every open change request ReleaseOS made (at most once per <c>CabIntervalSeconds</c> each) and stores an observation when it differs from the latest one: append-only evidence with a hash of
    /// ServiceNow's answer, shown against the gate named in the settings. A gate's status is never touched. Does nothing while write-back is off. Returns how many observations were stored.
    /// </summary>
    public async Task<int> ObserveCabAsync(CancellationToken ct = default)
    {
        if (!ServiceNowWritebackConfig.HostEnabled(config)) return 0;
        var (settings, baseUrl) = await LoadAsync(ct);
        if (settings is not { WriteEnabled: true }) return 0;
        var now = Now;
        var every = ServiceNowWritebackConfig.CabInterval(config);
        List<ServiceNowChanges> open;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
            open = await db.Set<ServiceNowChanges>().AsNoTracking().Where(c => c.ChangeNumber != null && c.ClosedAt == null).OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Take(BatchSize).ToListAsync(ct);
        open = open.Where(c => !_observedAt.TryGetValue(c.Id, out var last) || now - last >= every).ToList();
        if (open.Count == 0) return 0;

        IServiceNowWriter writer;
        try { writer = await writers.CreateAsync(baseUrl, ct); }
        catch (ConnectorException ex) { await RaiseAsync(ConnectorErrorClassifier.AlertKind(ex.Kind), ConnectorKey, ex.Message, null, ct); return 0; }

        var stored = 0;
        foreach (var row in open)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var c = await writer.GetAsync(row.SysId!, ct);
                _observedAt[row.Id] = now;
                if (await StoreObservationAsync(row, settings.CabGateName, c, ct)) stored++;
            }
            catch (ConnectorException ex) when (IsConnectorWide(ex))
            {
                _pausedUntil[Ws] = now + JiraWritebackRules.Backoff(1, TimeSpan.FromSeconds(30), ex.RetryAfter, TimeSpan.FromMinutes(15));
                await RaiseAsync(ConnectorErrorClassifier.AlertKind(ex.Kind), ConnectorKey, ex.Message, null, ct);
                return stored;
            }
            catch (ConnectorException ex)
            {
                _observedAt[row.Id] = now;
                await RaiseAsync(ex.Kind == ConnectorErrorKind.NotFound ? "NotFound" : "ParseError", "cab:" + row.Id, $"The CAB approval of a ServiceNow change request could not be read: {ex.Message}", row.ReleaseTrainId, ct);
            }
        }
        if (stored > 0 || open.Count > 0) await ResolveConnectorAlertsAsync(ct);
        return stored;
    }

    private async Task<bool> StoreObservationAsync(ServiceNowChanges row, string? gateName, ServiceNowChange c, CancellationToken ct)
    {
        var raw = ServiceNowWritebackRules.Plain(c.Approval, 40);
        var approval = ServiceNowCabApprovals.Normalize(raw);
        if (raw is null || approval is null)
        {
            // Mismatch never blocks (D9): an approval value ReleaseOS does not know is shown as a problem and nothing is recorded as an approval.
            await RaiseAsync("ParseError", "cab:" + row.Id, "ServiceNow reported a CAB approval value ReleaseOS does not recognise; it was not recorded", row.ReleaseTrainId, ct);
            return false;
        }
        await alerts.ResolveAsync([("ServiceNow", "ParseError", "cab:" + row.Id), ("ServiceNow", "NotFound", "cab:" + row.Id)], ct);
        var state = ServiceNowWritebackRules.Plain(c.State, 100);
        var evidence = ServiceNowWritebackRules.EvidenceHash(c.Number, c.SysId, raw, state);
        var r = await RunAsync<bool>(async db =>
        {
            var last = await db.Set<ServiceNowCabObservations>().AsNoTracking().Where(o => o.ReleaseTrainId == row.ReleaseTrainId)
                .OrderByDescending(o => o.ObservedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct);
            if (last is not null && last.Approval == approval && last.ChangeNumber == c.Number) return ServiceResult<bool>.Ok(false);   // nothing new: a replay stores nothing
            var gateId = gateName is null ? null
                : await db.Set<StageGates>().AsNoTracking().Where(g => g.ReleaseTrainId == row.ReleaseTrainId && g.GateName == gateName).Select(g => g.Id).FirstOrDefaultAsync(ct);
            var o = new ServiceNowCabObservations
            {
                WorkspaceId = Ws, ReleaseTrainId = row.ReleaseTrainId, StageGateId = gateId, ChangeNumber = c.Number, Approval = approval, RawApproval = raw, ChangeState = state, EvidenceHash = evidence, ObservedAt = Now,
            };
            db.Set<ServiceNowCabObservations>().Add(o);
            Audit(db, null, row.ReleaseTrainId, ObservationEntity, o.Id, "Observed", last is null ? null : new { last.Approval }, new { o.ChangeNumber, o.Approval, o.RawApproval, o.ChangeState, gateId, hash = evidence, note = "an input to the gate: it does not certify it" });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("Could not record the CAB observation of {Train}: {Message}", row.ReleaseTrainId, r.Failures.FirstOrDefault()?.Message);
        return r.IsOk && r.Value;
    }
}
