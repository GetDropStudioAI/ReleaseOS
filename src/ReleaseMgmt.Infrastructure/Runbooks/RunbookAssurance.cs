using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Runbooks;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Runbooks;

public sealed record RehearsalRun(string RunId, DateTime StartedAt, DateTime? EndedAt, string? Outcome, string StartedById, string StartedByName);
public sealed record AiRunbookProvenance(string ActionId, DateTime AppliedAt, string? AppliedByName, string? AcceptedByName, DateTime? AcceptedAt, string Decision);

/// <summary>
/// Rehearsal tracking for one release's runbook: when it was last rehearsed and by whom, whether a rehearsal is open, and, for a runbook that came from an AI draft, whether the person-reviewed draft has since been
/// rehearsed (the condition for its first Live run). Everything is read from the existing RunbookRuns, AiActions and AuditEvents rows. <c>State</c> is one plain label, never a colour:
/// "Draft (AI)" is shown until a person has accepted the draft; "Reviewed, awaiting rehearsal" until a Rehearsal run has completed after the draft was applied.
/// </summary>
public sealed record RehearsalStatus(string TrainId, int StepCount, RehearsalRun? LastCompleted, RehearsalRun? LastAttempt, RehearsalRun? InProgress, int CompletedRehearsals,
    AiRunbookProvenance? AiDrafted, bool RehearsedSinceDraft, bool LiveAllowed, string? LiveBlockedReason, string State);

public sealed class RunbookAssurance(IDbContextFactory<ReleaseDbContext> dbf)
{
    public async Task<RehearsalStatus?> GetAsync(string trainId, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (!await db.Set<ReleaseTrains>().AnyAsync(t => t.Id == trainId, ct)) return null;
        var steps = await db.Set<RunbookSteps>().CountAsync(s => s.ReleaseTrainId == trainId, ct);
        var rehearsals = await db.Set<RunbookRuns>().AsNoTracking().Where(r => r.ReleaseTrainId == trainId && r.Mode == "Rehearsal").ToListAsync(ct);
        var names = await db.Set<Users>().AsNoTracking().Where(u => rehearsals.Select(r => r.StartedByUserId).Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        RehearsalRun? Of(RunbookRuns? r) => r is null ? null : new RehearsalRun(r.Id, r.StartedAt, r.EndedAt, r.Outcome, r.StartedByUserId, names.GetValueOrDefault(r.StartedByUserId, r.StartedByUserId));
        var completed = rehearsals.Where(r => r.Outcome == "Completed" && r.EndedAt != null).OrderByDescending(r => r.EndedAt).ThenByDescending(r => r.Id).ToList();
        var ended = rehearsals.Where(r => r.EndedAt != null).OrderByDescending(r => r.EndedAt).ThenByDescending(r => r.Id).FirstOrDefault();
        var open = rehearsals.Where(r => r.EndedAt == null).OrderByDescending(r => r.StartedAt).FirstOrDefault();

        var prov = await ProvenanceAsync(db, trainId, ct);
        var since = prov is null || completed.Any(r => r.StartedAt >= prov.AppliedAt);
        var fail = await RunbookReviewGate.CheckLiveAsync(db, trainId, ct);
        var state = prov is null
            ? completed.Count > 0 ? "Rehearsed" : "Not rehearsed"
            : prov.Decision is not (AiDecisions.Accepted or AiDecisions.Edited) ? RunbookDraftEntity.Label
            : since ? "Reviewed and rehearsed" : "Reviewed, awaiting rehearsal";
        return new RehearsalStatus(trainId, steps, Of(completed.FirstOrDefault()), Of(ended), Of(open), completed.Count, prov, since, fail is null, fail?.Message, state);
    }

    internal static async Task<AiRunbookProvenance?> ProvenanceAsync(ReleaseDbContext db, string trainId, CancellationToken ct)
    {
        var apply = await db.Set<AuditEvents>().AsNoTracking().Where(a => a.ReleaseTrainId == trainId && a.EntityType == RunbookDraftEntity.AuditType && a.Action == RunbookDraftEntity.ApplyAction)
            .OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);
        if (apply is null) return null;
        var action = await db.Set<AiActions>().AsNoTracking().SingleOrDefaultAsync(a => a.Id == apply.EntityId, ct);
        string? Name(string? id) => id is null ? null : db.Set<Users>().AsNoTracking().Where(u => u.Id == id).Select(u => u.DisplayName).FirstOrDefault();
        return new AiRunbookProvenance(apply.EntityId, apply.OccurredAt, Name(apply.ActorUserId), Name(action?.DecidedByUserId), action?.DecidedAt, action?.Decision ?? "Missing");
    }
}

/// <summary>
/// The Live-run rule for a runbook that came from an AI draft (REOS-191): the draft must have a named person's acceptance on record, and a Rehearsal run must have completed after the draft was applied. Called by
/// <c>RunService</c> before it creates a Live run, inside its transaction: the service gives the readable 422, as for every rule. It is read-only, and it holds whether or not the AI module is on:
/// switching the module off never makes an unreviewed draft runnable. A hand-written runbook has no marker and is not affected. (No database trigger backs this rule: the story asked for one, but it needs a column
/// or table the schema does not have; see docs/QUESTIONS.md Q-191a.)
/// </summary>
public static class RunbookReviewGate
{
    public static async Task<GuardFailure?> CheckLiveAsync(ReleaseDbContext db, string trainId, CancellationToken ct)
    {
        var prov = await RunbookAssurance.ProvenanceAsync(db, trainId, ct);
        if (prov is null) return null;
        if (prov.Decision is not (AiDecisions.Accepted or AiDecisions.Edited))
            return new GuardFailure(RunbookDraftGuards.RunbookUnreviewed, "This runbook came from an AI draft that no person has reviewed and accepted. It cannot be used for a live run until one has");
        var rehearsed = await db.Set<RunbookRuns>().AnyAsync(r => r.ReleaseTrainId == trainId && r.Mode == "Rehearsal" && r.Outcome == "Completed" && r.EndedAt != null && r.StartedAt >= prov.AppliedAt, ct);
        return rehearsed ? null : new GuardFailure(RunbookDraftGuards.RunbookNotRehearsed,
            $"This runbook is still \"{RunbookDraftEntity.Label}\": {prov.AcceptedByName ?? "a person"} accepted it on {prov.AcceptedAt:yyyy-MM-dd HH:mm}Z, but no Rehearsal run has completed since it was applied ({prov.AppliedAt:yyyy-MM-dd HH:mm}Z). Rehearse it, then start the live run");
    }
}
