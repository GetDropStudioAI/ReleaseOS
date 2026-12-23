using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.GitHub.Protection;

public sealed record ProtectionOutcome(string DecisionId, string State, string Reason, bool Duplicate, string CallbackStatus);
public sealed record ProtectionPassResult(int Rechecked, int Decided, int Expired, int Delivered, int DeliveryFailed);

/// <summary>
/// REOS-171: ReleaseOS as the approval gate of a GitHub Environment. A verified <c>deployment_protection_rule</c> request is placed (which release does the deployment belong to? the commit or tag a release manifest ends at),
/// judged by <see cref="GitHubProtectionDecider"/> against the rule's gate, recorded, and answered: Certified approves, Failed rejects with a readable reason, anything else HOLDS (nothing is sent; <see cref="RunOnceAsync"/> answers
/// when the gate moves). <b>Read-only on gates</b>: this class never writes a gate, a release or any status; the only things it writes are its own decision rows and the audit rows beside them (CLAUDE.md rules 2 and 3), and a database
/// rule refuses an approval unless the gate is Certified or Waived at that moment. Every decision is one AuditEvents row (the system is the actor), filed under the release when there is one. A failure to answer GitHub is a
/// SyncAlerts row (rule 8), retried by the pass until <c>GitHubProtection:MaxCallbackAttempts</c>, and then left Failed with the reason; a request GitHub no longer waits for (404 or 422) is not retried.
/// </summary>
public sealed class GitHubProtectionDecisionService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IGitHubProtectionApi api, IGitHubProtectionCredentials credentials, PublicLinks links, GitHubProtectionOptions options,
    GitHubProtectionService apps, SyncAlertWriter alerts, ILogger<GitHubProtectionDecisionService> log, IRealtimePublisher? realtime = null)
    : ServiceBase(dbf, time, realtime)
{
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private static readonly string[] AlertKinds = ["AuthFailed", "NotFound", "RateLimited", "ParseError", "Unreachable"];

    private sealed record Judged(string? RuleId, string? TrainId, string? TrainTitle, ProtectedGate? Gate, ProtectionVerdict Verdict);

    // ---- a request from GitHub --------------------------------------------------------------------------------------------------------

    public async Task<ProtectionOutcome> HandleAsync(string appRowId, string deliveryId, DeploymentRequest req, CancellationToken ct = default)
    {
        if (await DuplicateAsync(appRowId, deliveryId, req, ct) is { } dup) return dup;
        Judged j;
        string workspaceId, tenantId;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            var app = await db.Set<GitHubProtectionApps>().AsNoTracking().SingleAsync(a => a.Id == appRowId, ct);
            (workspaceId, tenantId) = (app.WorkspaceId, app.TenantId);
            j = await JudgeNewAsync(db, appRowId, req, ct);
        }
        var final = j.Verdict.State != GitHubProtectionStates.Held;
        var comment = final ? GitHubProtectionDecider.Comment(j.Verdict, j.TrainTitle ?? "(no release found)", j.TrainId is null ? null : links.Train(j.TrainId)) : null;
        string? id = null;
        try
        {
            var r = await RunAsync<string>(async db =>
            {
                var now = Now;
                var d = new GitHubProtectionDecisions
                {
                    WorkspaceId = workspaceId, TenantId = tenantId, AppRowId = appRowId, RuleId = j.RuleId, DeliveryId = deliveryId, DeploymentId = req.DeploymentId, RunId = req.RunId, InstallationId = req.InstallationId,
                    Repository = req.Repository, EnvironmentName = req.EnvironmentName, Ref = req.Ref, Sha = req.Sha, ReleaseTrainId = j.TrainId, GateId = j.Gate?.GateId, GateName = j.Gate?.GateName, GateStatusSeen = j.Verdict.GateStatus,
                    State = j.Verdict.State, Reason = Cut(j.Verdict.Reason, 500), Comment = comment, CallbackStatus = final ? "Pending" : "None", ReceivedAt = now, LastCheckedAt = now, DecidedAt = final ? now : null,
                };
                db.Set<GitHubProtectionDecisions>().Add(d);
                Audit(db, null, j.TrainId, GitHubProtectionService.DecisionEntity, d.Id, Verb(d.State), null, Image(d));
                await db.SaveChangesAsync(ct);
                return ServiceResult<string>.Ok(d.Id);
            }, ct);
            if (!r.IsOk) { log.LogError("A deployment protection decision could not be recorded for {Repository}/{Environment}: {Message}", req.Repository, req.EnvironmentName, r.Failures.FirstOrDefault()?.Message); throw new InvalidOperationException("The decision could not be recorded: " + r.Failures.FirstOrDefault()?.Message); }
            id = r.Value;
        }
        catch (DbUpdateException ex) when (ReleaseMgmt.Infrastructure.Services.DbRules.IsUniqueViolation(ex))
        {
            // Two deliveries of the same request at once: the first recorded it, this one is a repeat.
            return await DuplicateAsync(appRowId, deliveryId, req, ct) ?? throw new InvalidOperationException("The decision could not be recorded: a repeat was expected");
        }
        await apps.TouchAsync(appRowId, decided: final, ct);
        var callback = "None";
        if (final) callback = await DeliverAsync(id!, ct);
        return new(id!, j.Verdict.State, j.Verdict.Reason, false, callback);
    }

    private async Task<ProtectionOutcome?> DuplicateAsync(string appRowId, string deliveryId, DeploymentRequest req, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var envLower = req.EnvironmentName.ToLowerInvariant();
        var d = await db.Set<GitHubProtectionDecisions>().AsNoTracking().FirstOrDefaultAsync(x => x.AppRowId == appRowId && (x.DeliveryId == deliveryId
            || (x.State == GitHubProtectionStates.Held && x.DeploymentId == req.DeploymentId && x.Repository == req.Repository && x.EnvironmentName.ToLower() == envLower)), ct);
        if (d is null) return null;
        await db.Set<GitHubProtectionDecisions>().Where(x => x.Id == d.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DuplicateCount, x => x.DuplicateCount + 1), ct);   // a repeat is counted, never run again
        return new(d.Id, d.State, d.Reason, true, d.CallbackStatus);
    }

    // ---- placing a deployment and reading its gate ---------------------------------------------------------------------------------------

    private async Task<Judged> JudgeNewAsync(ReleaseDbContext db, string appRowId, DeploymentRequest req, CancellationToken ct)
    {
        var env = req.EnvironmentName;
        var rule = await (from r in db.Set<GitHubProtectionRules>().AsNoTracking()
                          join repo in db.Set<GitHubRepositories>().AsNoTracking() on r.RepositoryId equals repo.Id
                          where r.AppRowId == appRowId && r.Status == "Active" && repo.Status == "Active" && repo.FullName == req.Repository && r.EnvironmentName == env
                          select r).FirstOrDefaultAsync(ct);
        if (rule is null) return new(null, null, null, null, GitHubProtectionDecider.NoRule(req.Repository, env));
        // INTEG-01 (REOS-237): the commit decides, never the name. The ref is only used to FIND the manifests worth reading (and to say why a commit is refused);
        // a deployment is placed only on a release whose latest manifest for this repository ends at exactly this commit. No SHA, or another SHA: rejected.
        var sha = req.Sha;
        if (sha is null) return new(rule.Id, null, null, null, GitHubProtectionDecider.NoSha(req.Ref));
        var tag = req.Ref is { } rf ? (rf.StartsWith("refs/tags/", StringComparison.Ordinal) ? rf["refs/tags/".Length..] : rf) : null;
        var candidateTrainIds = await db.Set<GitHubManifests>().AsNoTracking().Where(m => m.RepositoryId == rule.RepositoryId && ((tag != null && m.ToTag == tag) || m.ToSha == sha)).Select(m => m.ReleaseTrainId).Distinct().ToListAsync(ct);
        var manifests = await db.Set<GitHubManifests>().AsNoTracking().Where(m => m.RepositoryId == rule.RepositoryId && candidateTrainIds.Contains(m.ReleaseTrainId)).ToListAsync(ct);
        // Only a release's newest manifest is the one its gate certifies: an older build of the same release does not vouch for an older commit.
        var latest = manifests.GroupBy(m => m.ReleaseTrainId).Select(g => g.OrderByDescending(m => m.BuiltAt).ThenByDescending(m => m.Id, StringComparer.Ordinal).First()).ToList();
        var live = (await db.Set<ReleaseTrains>().AsNoTracking().Where(t => candidateTrainIds.Contains(t.Id) && t.ArchivedAt == null).ToListAsync(ct)).ToDictionary(t => t.Id);
        var matching = latest.Where(m => live.ContainsKey(m.ReleaseTrainId) && string.Equals(m.ToSha, sha, StringComparison.OrdinalIgnoreCase)).ToList();
        var trains = matching.Select(m => live[m.ReleaseTrainId]).ToList();
        if (trains.Count == 0)
        {
            var other = latest.Where(m => live.ContainsKey(m.ReleaseTrainId) && tag != null && m.ToTag == tag).ToList();
            return other.Count > 0
                ? new(rule.Id, null, null, null, GitHubProtectionDecider.CommitMismatch(tag!, sha, other.Select(m => m.ToSha).Distinct().ToList()))
                : new(rule.Id, null, null, null, GitHubProtectionDecider.NoRelease(req.Ref, req.Sha));
        }
        if (trains.Count > 1) return new(rule.Id, null, null, null, GitHubProtectionDecider.Ambiguous(req.Ref, req.Sha, trains.Count));
        var t0 = trains[0];
        var gates = await db.Set<StageGates>().AsNoTracking().Where(g => g.ReleaseTrainId == t0.Id).OrderBy(g => g.SequenceOrder).ToListAsync(ct);
        var gate = gates.FirstOrDefault(g => string.Equals(g.GateName, rule.GateName, StringComparison.OrdinalIgnoreCase));
        if (gate is null) return new(rule.Id, t0.Id, t0.Title, null, GitHubProtectionDecider.NoGate(t0.Title, rule.GateName));
        var pg = new ProtectedGate(t0.Id, t0.Title, t0.CurrentStatus, gate.Id, gate.GateName, gate.Status);
        return new(rule.Id, t0.Id, t0.Title, pg, GitHubProtectionDecider.WithCommit(GitHubProtectionDecider.Decide(pg), sha));
    }

    /// <summary>A held deployment, looked at again: the same release and gate it waited for, read now. A gate or release that has gone rejects (nothing is left to wait for).</summary>
    private static async Task<(ProtectionVerdict Verdict, string? Title)> JudgeHeldAsync(ReleaseDbContext db, GitHubProtectionDecisions d, CancellationToken ct)
    {
        var t = d.ReleaseTrainId is null ? null : await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == d.ReleaseTrainId, ct);
        var g = d.GateId is null ? null : await db.Set<StageGates>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == d.GateId, ct);
        if (t is null || g is null) return (new(GitHubProtectionStates.Rejected, "The release or the gate this deployment was waiting for no longer exists in ReleaseOS.", null), t?.Title);
        return (GitHubProtectionDecider.WithCommit(GitHubProtectionDecider.Decide(new ProtectedGate(t.Id, t.Title, t.CurrentStatus, g.Id, g.GateName, g.Status)), d.Sha), t.Title);
    }

    // ---- the pass: held deployments and unanswered decisions ----------------------------------------------------------------------------

    /// <summary>One pass for the context's workspace: held deployments are judged again (answered when the gate moved, Expired after GitHub's 30 days), and answers GitHub did not take are tried again. Does nothing unless the App is Active.</summary>
    public async Task<ProtectionPassResult> RunOnceAsync(CancellationToken ct = default)
    {
        string appId;
        List<string> held, undelivered;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            var app = await db.Set<GitHubProtectionApps>().AsNoTracking().Where(a => a.Status == GitHubProtectionStates.AppActive).SingleOrDefaultAsync(ct);
            if (app is null) return new(0, 0, 0, 0, 0);
            appId = app.Id;
            held = await db.Set<GitHubProtectionDecisions>().AsNoTracking().Where(d => d.AppRowId == appId && d.State == GitHubProtectionStates.Held).OrderBy(d => d.ReceivedAt).Select(d => d.Id).ToListAsync(ct);
            undelivered = await db.Set<GitHubProtectionDecisions>().AsNoTracking().Where(d => d.AppRowId == appId && (d.CallbackStatus == "Pending" || d.CallbackStatus == "Failed") && d.CallbackAttempts < options.MaxCallbackAttempts)
                .OrderBy(d => d.DecidedAt).Select(d => d.Id).ToListAsync(ct);
        }
        int decided = 0, expired = 0, delivered = 0, failed = 0;
        foreach (var id in held)
        {
            ct.ThrowIfCancellationRequested();
            var r = await RecheckAsync(id, ct);
            if (r == "Expired") expired++; else if (r is "Approved" or "Rejected") decided++;
        }
        foreach (var id in undelivered.Concat(await NewlyPendingAsync(appId, undelivered, ct)).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var s = await DeliverAsync(id, ct);
            if (s == "Sent") delivered++; else if (s == "Failed") failed++;
        }
        return new(held.Count, decided, expired, delivered, failed);
    }

    private async Task<List<string>> NewlyPendingAsync(string appId, List<string> already, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await db.Set<GitHubProtectionDecisions>().AsNoTracking().Where(d => d.AppRowId == appId && d.CallbackStatus == "Pending" && !already.Contains(d.Id)).Select(d => d.Id).ToListAsync(ct);
    }

    /// <summary>Returns the state the decision is in afterwards ("Held" when it keeps waiting).</summary>
    private async Task<string> RecheckAsync(string decisionId, CancellationToken ct)
    {
        string state = GitHubProtectionStates.Held;
        var r = await RunAsync<string>(async db =>
        {
            var d = await db.Set<GitHubProtectionDecisions>().SingleOrDefaultAsync(x => x.Id == decisionId, ct);
            if (d is null || d.State != GitHubProtectionStates.Held) return ServiceResult<string>.Ok(d?.State ?? "Gone");
            var now = Now; var before = Image(d);
            if (now - d.ReceivedAt > GitHubProtectionLimits.HoldLimit)
            {
                d.State = GitHubProtectionStates.Expired; d.Reason = "GitHub stopped waiting for an answer after 30 days, so this deployment failed on GitHub without one."; d.DecidedAt = now; d.LastCheckedAt = now; d.Version++;
                Audit(db, null, d.ReleaseTrainId, GitHubProtectionService.DecisionEntity, d.Id, "Expire", before, Image(d));
                await db.SaveChangesAsync(ct);
                return ServiceResult<string>.Ok(d.State);
            }
            var (v, title) = await JudgeHeldAsync(db, d, ct);
            if (v.State == GitHubProtectionStates.Held)
            {
                if (v.GateStatus != d.GateStatusSeen || v.Reason != d.Reason) { d.GateStatusSeen = v.GateStatus; d.Reason = Cut(v.Reason, 500); d.LastCheckedAt = now; d.Version++; Audit(db, null, d.ReleaseTrainId, GitHubProtectionService.DecisionEntity, d.Id, "Recheck", before, Image(d)); }
                else d.LastCheckedAt = now;   // unchanged: a heartbeat, no new version and no audit row
                await db.SaveChangesAsync(ct);
                return ServiceResult<string>.Ok(d.State);
            }
            d.State = v.State; d.Reason = Cut(v.Reason, 500); d.GateStatusSeen = v.GateStatus; d.DecidedAt = now; d.LastCheckedAt = now; d.CallbackStatus = "Pending";
            d.Comment = GitHubProtectionDecider.Comment(v, title ?? "(release gone)", d.ReleaseTrainId is null ? null : links.Train(d.ReleaseTrainId));
            d.Version++;
            Audit(db, null, d.ReleaseTrainId, GitHubProtectionService.DecisionEntity, d.Id, Verb(d.State), before, Image(d));
            await db.SaveChangesAsync(ct);
            return ServiceResult<string>.Ok(d.State);
        }, ct);
        if (!r.IsOk)
        {
            // A rule of the database refused (the gate moved between the read and the write): the next pass reads it again.
            log.LogWarning("A held deployment ({DecisionId}) could not be judged this pass: {Message}", decisionId, r.Failures.FirstOrDefault()?.Message);
            return state;
        }
        state = r.Value!;
        if (state is "Approved" or "Rejected") await apps.TouchAsync(await AppOfAsync(decisionId, ct), decided: true, ct);
        return state;
    }

    private async Task<string> AppOfAsync(string decisionId, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await db.Set<GitHubProtectionDecisions>().AsNoTracking().Where(d => d.Id == decisionId).Select(d => d.AppRowId).SingleAsync(ct);
    }

    // ---- telling GitHub ------------------------------------------------------------------------------------------------------------------

    /// <summary>Sends the answer of a decided deployment. Returns the callback state afterwards: Sent, Failed (it will be tried again until the attempt limit) or None when there was nothing to send.</summary>
    public async Task<string> DeliverAsync(string decisionId, CancellationToken ct = default)
    {
        GitHubProtectionDecisions d; long appId;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            d = await db.Set<GitHubProtectionDecisions>().AsNoTracking().SingleAsync(x => x.Id == decisionId, ct);
            appId = (await db.Set<GitHubProtectionApps>().AsNoTracking().SingleAsync(a => a.Id == d.AppRowId, ct)).AppId;
        }
        if (d.State is not (GitHubProtectionStates.Approved or GitHubProtectionStates.Rejected) || d.CallbackStatus == "Sent") return d.CallbackStatus;
        string? error = null; bool gone = false; ConnectorException? failure = null;
        try
        {
            var secret = await credentials.GetAsync(d.AppRowId, ct) ?? throw new ConnectorException(ConnectorErrorKind.Auth, "No credentials are stored for the protection App; enter them again");
            await api.ReviewAsync(appId, secret.PrivateKeyPem, d.InstallationId, d.Repository, d.RunId, d.EnvironmentName, d.State == GitHubProtectionStates.Approved, d.Comment ?? d.Reason, ct);
        }
        catch (InvalidOperationException ex) { error = ex.Message; failure = new ConnectorException(ConnectorErrorKind.Auth, ex.Message); }
        catch (ConnectorException ex) { error = ex.Message; failure = ex; gone = ex.HttpStatus is 404 or 422; }
        var attempts = d.CallbackAttempts + 1;
        var r = await RunAsync<string>(async db =>
        {
            var x = await db.Set<GitHubProtectionDecisions>().SingleAsync(y => y.Id == decisionId, ct);
            if (x.CallbackStatus == "Sent") return ServiceResult<string>.Ok("Sent");
            var now = Now;
            x.CallbackAttempts = gone ? Math.Max(attempts, options.MaxCallbackAttempts) : attempts;
            if (error is null) { x.CallbackStatus = "Sent"; x.CallbackAt = now; x.LastError = null; }
            else { x.CallbackStatus = "Failed"; x.LastError = Cut(error, 500); }
            x.Version++;
            Audit(db, null, x.ReleaseTrainId, GitHubProtectionService.DecisionEntity, x.Id, error is null ? "Delivered" : "DeliveryFailed", null, new { x.State, x.CallbackStatus, x.CallbackAttempts, error = x.LastError });
            await db.SaveChangesAsync(ct);
            return ServiceResult<string>.Ok(x.CallbackStatus);
        }, ct);
        var status = r.IsOk ? r.Value! : "Failed";
        if (failure is not null) await FailAsync(failure, d, gone, ct);
        else await ResolveAsync(d.AppRowId, ct);
        return status;
    }

    private async Task FailAsync(ConnectorException ex, GitHubProtectionDecisions d, bool gone, CancellationToken ct)
    {
        var kind = ConnectorErrorClassifier.AlertKind(ex.Kind);
        log.LogWarning("The answer to GitHub for a deployment protection decision failed: {Kind}", kind);
        var what = gone ? $"GitHub no longer waits for the deployment to {d.Repository} / {d.EnvironmentName}: ReleaseOS's {d.State.ToLowerInvariant()} answer could not be taken" : $"The {d.State.ToLowerInvariant()} answer for {d.Repository} / {d.EnvironmentName} could not be sent to GitHub";
        try { await alerts.RaiseAsync("SyncEngine", kind, $"github-protection:{d.AppRowId}:{kind}", $"{what}: {ex.Message}", d.ReleaseTrainId, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "The GitHub protection alert could not be recorded"); }
    }

    private async Task ResolveAsync(string appRowId, CancellationToken ct)
    {
        try { await alerts.ResolveAsync([.. AlertKinds.Select(k => ("SyncEngine", k, $"github-protection:{appRowId}:{k}"))], ct); }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "The GitHub protection alerts of {AppRowId} could not be resolved", appRowId); }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------------------

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
    private static string Verb(string state) => state switch { GitHubProtectionStates.Approved => "Approve", GitHubProtectionStates.Rejected => "Reject", GitHubProtectionStates.Expired => "Expire", _ => "Hold" };

    /// <summary>What an audit row says about a decision: never the comment's whole text, a token or the callback address.</summary>
    private static object Image(GitHubProtectionDecisions d) => new
    {
        d.State, d.Reason, repository = d.Repository, environment = d.EnvironmentName, reference = d.Ref, sha = d.Sha, deploymentId = d.DeploymentId, runId = d.RunId,
        releaseId = d.ReleaseTrainId, gateId = d.GateId, gate = d.GateName, gateStatus = d.GateStatusSeen, callback = d.CallbackStatus,
    };
}
