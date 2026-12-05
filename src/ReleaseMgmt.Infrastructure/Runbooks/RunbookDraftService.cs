using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Drafts;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Runbooks;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Runbooks;

public sealed record RunbookDraftApplied(DateTime At, string? ByName, int Steps);

/// <summary>A drafted runbook as a person reviews it. <c>Steps</c> are the plan being reviewed (the person's edit when there is one), each with its citations and flags; <c>Unprotected</c> lists the state-changing
/// steps with no usable undo path. <c>Label</c> is always "Draft (AI)": the plan is advisory until a person accepts it, and runnable for a Live run only after a rehearsal.</summary>
public sealed record RunbookDraftView(string Id, string TrainId, string? TrainTitle, string Label, string State, string Outcome, string? Detail, string Decision, bool Stale, int FactsGiven,
    bool Readable, string? ParseError, IReadOnlyList<CheckedStep> Steps, IReadOnlyList<DraftFlag> PlanFlags, int FlaggedCount, IReadOnlyList<CheckedStep> Unprotected, bool HasHardFault,
    IReadOnlyList<DraftSource> Sources, string? DraftText, string? FinalText, string? DecisionNote, string? Model, string PromptVersion, AiPersonRef? RequestedBy, DateTime RequestedAt,
    AiPersonRef? DecidedBy, DateTime? DecidedAt, RunbookDraftApplied? Applied, int Version, bool IntegrityOk);

public sealed record DraftSource(string Key, string Kind, string Text, bool Cited);

/// <summary>
/// REOS-191 (D58, D12): drafts a runbook and rollback plan. Same flow as REOS-188: read the release's source records (<see cref="RunbookDraftFactReader"/>, read-only), give each to the model as a labelled, fenced input
/// through the governed client (module guard, kill switches, opt-out, data rules, redaction, allowance and the audit row apply there), then check the answer step by step (<see cref="RunbookDraftChecker"/>). The draft is one
/// AiActions row; a person decides through the platform's AI decision (Accepted, Edited, Rejected). Nothing here writes to the runbook: turning an accepted draft into plan steps is <see cref="RunbookDraftApplyService"/>,
/// a separate human act. This class holds no domain service: only the AI client, the audit log and the read-only readers.
/// </summary>
public sealed class RunbookDraftService(IAiClient ai, IAiActionLog log, RunbookDraftFactReader reader, IDbContextFactory<ReleaseDbContext> dbf, ILogger<RunbookDraftService> logger)
{
    public const int MaxOutputTokens = 4000;
    private static readonly string[] Sources = [AiSources.Trains, AiSources.Runbooks];

    public async Task<ServiceResult<RunbookDraftView>> GenerateAsync(AiPrincipal who, string trainId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trainId)) return Fail(RunbookDraftGuards.RunbookDraftTrain, "Say which release to draft a runbook for");
        if (string.IsNullOrWhiteSpace(who.WorkspaceId) || string.IsNullOrWhiteSpace(who.UserId)) return Fail(RunbookDraftGuards.RunbookDraftRefused, "There is no signed-in person or workspace for this request");
        var meta = new AiCallMeta(who.UserId, "Train", trainId, trainId, RunbookDraftPrompts.Version + "+" + AiSafetyPrompt.Version);

        var pre = await ai.PreflightAsync(who.WorkspaceId, AiFeatures.RunbookDraft, ct);
        if (!pre.Allowed) return Refused(await ai.CompleteAsync(new AiRequest(who.WorkspaceId, AiFeatures.RunbookDraft, "", RunbookDraftPrompts.Instruction, null, MaxOutputTokens, false, meta), ct));
        foreach (var s in Sources)
            if (!AiReadPolicy.Allows(who.Role, s)) return Fail(RunbookDraftGuards.RunbookDraftRefused, $"The role {who.Role ?? "(none)"} may not read '{s}', so AI may not either");

        var sheet = await reader.LoadAsync(who.WorkspaceId, trainId, ct);
        if (sheet is null) return ServiceResult<RunbookDraftView>.NotFound("release");

        var nonce = AiUntrusted.NewNonce();
        var context = new List<AiContextItem> { new(FactSheet.SnapshotPrefix + sheet.Digest, $"{sheet.Facts.Count} source records follow. Cite them by key.", AiDataClass.ReleaseData) };
        context.AddRange(sheet.Facts.Select(f => new AiContextItem(AiUntrusted.Label(f.Key), AiUntrusted.Wrap(f.Key, f.Text, nonce, out _), AiDataClass.FreeText)));
        if (sheet.Facts.All(f => f.Kind == "Train")) context.Add(new AiContextItem("Records:thin", "There is no template and no similar completed release to draw on. Reply {\"steps\":[]} rather than inventing steps.", AiDataClass.ReleaseData));

        var result = await ai.CompleteAsync(new AiRequest(who.WorkspaceId, AiFeatures.RunbookDraft, AiSafetyPrompt.Preamble(nonce) + "\n\n" + RunbookDraftPrompts.System, RunbookDraftPrompts.Instruction, context, MaxOutputTokens, false, meta), ct);
        if (!result.IsCompleted || result.ActionId is null) return Refused(result);
        logger.LogInformation("Runbook draft for train {Train} in workspace {Workspace}: {Facts} source records, action {Action}", trainId, who.WorkspaceId, sheet.Facts.Count, result.ActionId);
        var view = await GetAsync(who.WorkspaceId, result.ActionId, ct);
        return view is null ? Fail(RunbookDraftGuards.RunbookDraftRefused, "The draft was recorded but could not be read back") : ServiceResult<RunbookDraftView>.Ok(view);
    }

    private static ServiceResult<RunbookDraftView> Fail(string guard, string message) => ServiceResult<RunbookDraftView>.Fail(new GuardFailure(guard, message));
    private static ServiceResult<RunbookDraftView> Refused(AiResult r) =>
        Fail(RunbookDraftGuards.RunbookDraftRefused, r.Outcome switch
        {
            AiOutcome.Completed => "The model answered but the draft could not be recorded",
            AiOutcome.AuditFailed => "The draft was withheld because it could not be recorded in the audit trail",
            _ => string.IsNullOrWhiteSpace(r.Detail) ? $"AI did not draft this ({r.Outcome})" : r.Detail,
        });

    public async Task<RunbookDraftView?> GetAsync(string workspaceId, string actionId, CancellationToken ct = default)
    {
        var a = await log.GetAsync(actionId, ct);
        return a is null || a.Feature != AiFeatures.RunbookDraft || a.SubjectId is null ? null : await ViewAsync(workspaceId, a, ct);
    }

    public async Task<IReadOnlyList<AiActionSummary>> ListAsync(string trainId, CancellationToken ct = default) =>
        [.. (await log.ListAsync(new AiActionFilter(Feature: AiFeatures.RunbookDraft, SubjectType: "Train", SubjectId: trainId, Limit: 100), ct))];

    private async Task<RunbookDraftView> ViewAsync(string workspaceId, AiActionView a, CancellationToken ct)
    {
        var sheet = await reader.LoadAsync(workspaceId, a.SubjectId!, ct);
        var facts = (sheet?.Facts ?? []).ToDictionary(f => f.Key, f => f.Text, StringComparer.Ordinal);
        var snapshot = a.Inputs.FirstOrDefault(i => i.Label.StartsWith(FactSheet.SnapshotPrefix, StringComparison.Ordinal))?.Label[FactSheet.SnapshotPrefix.Length..];
        var stale = sheet is null || snapshot is null || sheet.Digest != snapshot;
        var given = a.Inputs.Where(i => !i.Label.StartsWith(FactSheet.SnapshotPrefix, StringComparison.Ordinal) && i.Label != "Records:thin").Select(i => i.Label).ToHashSet(StringComparer.Ordinal);
        var completed = a.Outcome == nameof(AiOutcome.Completed) && a.OutputText is not null;
        var draftText = completed ? AiOutputSanitizer.Sanitise(a.OutputText) : null;
        var allowed = facts.Where(f => given.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        var reviewed = a.FinalText ?? draftText;
        var plan = completed || a.FinalText is not null ? RunbookDraftParser.Parse(reviewed) : RunbookPlan.Unreadable(a.Detail ?? "AI did not draft this");
        var check = RunbookDraftChecker.Check(plan, allowed);
        var cited = check.Steps.SelectMany(s => s.Citations).Where(c => c.Known).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var sources = allowed.Select(f => new DraftSource(f.Key, f.Key[..f.Key.IndexOf(':')], f.Value, cited.Contains(f.Key))).OrderByDescending(s => s.Cited).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();

        await using var db = await dbf.CreateDbContextAsync(ct);
        var title = a.SubjectId is null ? null : sheet?.TrainTitle;
        var applied = await db.Set<AuditEvents>().AsNoTracking().Where(x => x.EntityType == RunbookDraftEntity.AuditType && x.EntityId == a.Id && x.Action == RunbookDraftEntity.ApplyAction).OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        RunbookDraftApplied? appliedView = null;
        if (applied is not null)
        {
            var by = applied.ActorUserId is null ? null : await db.Set<Users>().AsNoTracking().Where(u => u.Id == applied.ActorUserId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct);
            appliedView = new RunbookDraftApplied(applied.OccurredAt, by, check.Plan.Steps.Count);
        }
        var approved = a.Decision is AiDecisions.Accepted or AiDecisions.Edited;
        var state = a.Decision == AiDecisions.Rejected ? "Rejected" : !approved ? RunbookDraftEntity.Label : appliedView is null ? "Reviewed, not yet in the runbook" : "Reviewed and in the runbook (see rehearsal status)";
        return new RunbookDraftView(a.Id, a.SubjectId!, title, RunbookDraftEntity.Label, state, a.Outcome, a.Detail, a.Decision, stale, given.Count, check.Plan.Readable, check.Plan.ParseError, check.Steps, check.PlanFlags,
            check.FlaggedCount, check.Unprotected, check.HasHardFault, sources, draftText, a.FinalText, a.DecisionNote, a.Model, a.PromptTemplateVersion, a.RequestedBy, a.RequestedAt, a.DecidedBy, a.DecidedAt, appliedView, a.Version, a.Integrity.Ok);
    }

    /// <summary>
    /// A person's decision on a draft. Reject is always allowed. Accepting or editing needs the release data to be what the draft was written from (<see cref="RunbookDraftGuards.RunbookDraftStale"/>), a plan that can be
    /// applied (no <see cref="RunbookFlagCodes.Hard"/> fault: <see cref="RunbookDraftGuards.RunbookDraftInvalid"/>), and, while any step is flagged (no undo path, no or unknown citation, the model unsure), the person's
    /// confirmation that they have looked (<paramref name="acknowledgeFlags"/>, <see cref="RunbookDraftGuards.RunbookDraftFlagsOpen"/>, which lists the flagged steps). What was flagged at that moment is written into the
    /// decision's note, so the audit view shows what the named person accepted. The decision itself is the platform's: who may decide, once, with If-Match, both texts kept.
    /// </summary>
    public async Task<ServiceResult<RunbookDraftView>> DecideAsync(string workspaceId, string actionId, string decision, string? finalText, string? note, bool acknowledgeFlags, Actor actor, bool isAdmin, int? expectedVersion, CancellationToken ct = default)
    {
        var before = await GetAsync(workspaceId, actionId, ct);
        if (before is null) return ServiceResult<RunbookDraftView>.NotFound("runbook draft");
        var d = decision?.Trim() ?? "";
        var approving = string.Equals(d, AiDecisions.Accepted, StringComparison.OrdinalIgnoreCase) || string.Equals(d, AiDecisions.Edited, StringComparison.OrdinalIgnoreCase);
        var noteText = note;
        if (approving && before.Decision == AiDecisions.Pending)
        {
            if (before.Stale) return Fail(RunbookDraftGuards.RunbookDraftStale, "The release data has changed since this runbook was drafted. Draft it again, or reject this one.");
            var edited = string.Equals(d, AiDecisions.Edited, StringComparison.OrdinalIgnoreCase);
            var facts = before.Sources.ToDictionary(s => s.Key, s => s.Text, StringComparer.Ordinal);
            var check = edited ? RunbookDraftChecker.Check(RunbookDraftParser.Parse(finalText), facts) : RunbookDraftChecker.Check(RunbookDraftParser.Parse(before.DraftText), facts);
            if (check.HasHardFault)
                return ServiceResult<RunbookDraftView>.Fail(new GuardFailure(RunbookDraftGuards.RunbookDraftInvalid, "This runbook plan cannot be applied as it stands. Fix it with an edit, or draft it again.",
                    [.. (check.Plan.Readable ? Array.Empty<string>() : [check.Plan.ParseError!]), .. check.PlanFlags.Where(f => RunbookFlagCodes.Hard.Contains(f.Code)).Select(f => f.Message),
                        .. check.Steps.Where(s => s.Hard).Select(s => $"{s.Step.Code}: {string.Join("; ", s.Flags.Where(f => RunbookFlagCodes.Hard.Contains(f.Code)).Select(f => f.Message))}")]));
            var flaggedSteps = check.Steps.Where(s => s.Flagged).ToList();
            if (check.FlaggedCount > 0 && !acknowledgeFlags)
                return ServiceResult<RunbookDraftView>.Fail(new GuardFailure(RunbookDraftGuards.RunbookDraftFlagsOpen, $"{check.FlaggedCount} item(s) are flagged for review. Fix or remove them, or confirm that you have reviewed them.",
                    [.. check.PlanFlags.Select(f => f.Message), .. flaggedSteps.Select(s => $"{s.Step.Code} {s.Step.Title} ({string.Join("; ", s.Flags.Select(f => f.Message))})")]));
            var totals = check.FlagTotals.Select(g => $"{g.Key} {g.Value}");
            var summary = $"Checks at decision: {check.Steps.Count} steps, {check.FlaggedCount} flagged{(check.FlaggedCount > 0 ? " (" + string.Join(", ", totals) + "), reviewed by the approver" : "")}; {check.Unprotected.Count} state-changing step(s) without an undo path{(check.Unprotected.Count > 0 ? ": " + string.Join(", ", check.Unprotected.Select(u => u.Step.Code)) : "")}.";
            noteText = string.IsNullOrWhiteSpace(note) ? summary : (note.Trim().Length > 800 ? note.Trim()[..800] : note.Trim()) + "\n" + summary;
        }
        var r = await log.DecideAsync(actionId, decision ?? "", finalText, noteText, actor, isAdmin, expectedVersion, ct);
        if (r.Kind == ResultKind.Conflict) return ServiceResult<RunbookDraftView>.Conflict((await GetAsync(workspaceId, actionId, ct))!);
        if (!r.IsOk) return r.Failed<RunbookDraftView>();
        return ServiceResult<RunbookDraftView>.Ok((await GetAsync(workspaceId, actionId, ct))!);
    }
}

/// <summary>
/// The human act that puts an accepted draft into a release's runbook as ordinary plan steps (RunbookSteps and StepDependencies; actuals are untouched, rule 7). It refuses, with a readable 422, a draft nobody has
/// accepted (<see cref="RunbookDraftGuards.RunbookDraftNotAccepted"/>), one already applied, a release that already has steps (it never overwrites a plan), a release with no deployment window, and a plan with a hard
/// fault. Every step and the apply itself are audited in the same transaction; the apply's audit row is the marker the Live-run rule (<see cref="RunbookReviewGate"/>) reads. It sets no status: the runbook then
/// stays "Draft (AI)" for a Live run until a Rehearsal run has completed. Owners default to the person applying it (a runbook step must have one); they re-assign in the Runbook panel.
/// </summary>
public sealed class RunbookDraftApplyService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, RunbookDraftService drafts, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    public async Task<ServiceResult<RunbookDraftView>> ApplyAsync(string workspaceId, string actionId, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        var view = await drafts.GetAsync(workspaceId, actionId, ct);
        if (view is null) return ServiceResult<RunbookDraftView>.NotFound("runbook draft");
        if (VersionMismatch(expectedVersion, view.Version)) return ServiceResult<RunbookDraftView>.Conflict(view);
        if (view.Decision is not (AiDecisions.Accepted or AiDecisions.Edited))
            return Fail(RunbookDraftGuards.RunbookDraftNotAccepted, view.Decision == AiDecisions.Pending
                ? "This runbook is an AI draft that no person has reviewed. It cannot become part of the release until a named person reviews and accepts it."
                : $"This runbook draft was {view.Decision.ToLowerInvariant()}, so it cannot be applied.");
        if (view.Applied is not null) return Fail(RunbookDraftGuards.RunbookDraftApplied, $"This draft was already applied on {view.Applied.At:yyyy-MM-dd HH:mm}Z");

        var result = await RunAsync(async db =>
        {
            var train = await db.Set<ReleaseTrains>().SingleOrDefaultAsync(t => t.Id == view.TrainId, ct);
            if (train is null) return ServiceResult<int>.NotFound("release");
            if (train.CurrentStatus is "Complete" or "Aborted") return ServiceResult<int>.Fail(new GuardFailure(Guards.TrainClosed, $"The train is {train.CurrentStatus}; its runbook can no longer be edited"));
            if (await db.Set<AuditEvents>().AnyAsync(x => x.EntityType == RunbookDraftEntity.AuditType && x.EntityId == actionId && x.Action == RunbookDraftEntity.ApplyAction, ct))
                return ServiceResult<int>.Fail(new GuardFailure(RunbookDraftGuards.RunbookDraftApplied, "This draft was already applied"));
            var existing = await db.Set<RunbookSteps>().CountAsync(s => s.ReleaseTrainId == train.Id, ct);
            if (existing > 0) return ServiceResult<int>.Fail(new GuardFailure(RunbookDraftGuards.RunbookDraftHasSteps, $"This release already has {existing} runbook step(s). A draft never overwrites a plan: clear the runbook first, or add the steps you want by hand."));
            var window = await db.Set<DeploymentWindows>().AsNoTracking().SingleOrDefaultAsync(w => w.ReleaseTrainId == train.Id, ct);
            if (window is null) return ServiceResult<int>.Fail(new GuardFailure(RunbookDraftGuards.RunbookDraftNoWindow, "Set the release's deployment window first: the steps are planned from its start"));
            if (view.HasHardFault || !view.Readable || view.Steps.Count == 0)
                return ServiceResult<int>.Fail(new GuardFailure(RunbookDraftGuards.RunbookDraftInvalid, "This runbook plan cannot be applied as it stands", [.. view.PlanFlags.Select(f => f.Message), .. view.Steps.Where(s => s.Hard).Select(s => s.Step.Code)]));
            var reviewer = view.DecidedBy?.Name ?? "a person";
            var reviewedOn = view.DecidedAt?.ToString("yyyy-MM-dd HH:mm") + "Z";

            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            var rows = new List<RunbookSteps>();
            foreach (var c in view.Steps)
            {
                var s = c.Step;
                var text = new List<string>();
                if (s.Instructions.Length > 0) text.Add(s.Instructions);
                if (s.UndoStep is not null) text.Add($"Undo: step {s.UndoStep}" + (s.UndoNote is null ? "." : $": {s.UndoNote}"));
                else if (c.NeedsUndo) text.Add("No undo path: this step changes state and the draft names none." + (s.UndoNote is null ? "" : $" {s.UndoNote}"));
                text.Add($"AI-drafted ({RunbookDraftPrompts.Version}), reviewed and accepted by {reviewer} on {reviewedOn}. Sources: {string.Join(", ", s.Sources)}.");
                var row = new RunbookSteps
                {
                    Id = Ids.New(), ReleaseTrainId = train.Id, StepCode = s.Code, Section = s.Section, Title = s.Title, Instructions = string.Join("\n", text), OwnerUserId = actor.UserId,
                    PlannedStartAt = window.StartsAt.AddMinutes(s.OffsetMinutes), PlannedDurationMin = s.DurationMin,
                };
                ids[s.Code] = row.Id; rows.Add(row);
                db.Set<RunbookSteps>().Add(row);
            }
            await db.SaveChangesAsync(ct);   // steps before the rows that reference them
            foreach (var c in view.Steps)
                foreach (var dep in c.Step.DependsOn.Distinct())
                    db.Set<StepDependencies>().Add(new StepDependencies { StepId = ids[c.Step.Code], DependsOnStepId = ids[dep] });
            foreach (var (c, row) in view.Steps.Zip(rows))
                Audit(db, actor, train.Id, "RunbookStep", row.Id, "Add", null, new { row.StepCode, row.Section, row.Title, plannedStartAt = row.PlannedStartAt, row.PlannedDurationMin, fromDraft = actionId, dependsOn = c.Step.DependsOn, c.Step.ChangesState, c.Step.UndoStep, flags = c.Flags.Select(f => f.Code) });
            Audit(db, actor, train.Id, RunbookDraftEntity.AuditType, actionId, RunbookDraftEntity.ApplyAction, null,
                new { steps = rows.Count, acceptedBy = view.DecidedBy?.Name, acceptedAt = view.DecidedAt, decision = view.Decision, flagged = view.FlaggedCount, unprotected = view.Unprotected.Select(u => u.Step.Code), rehearsalRequiredBeforeLive = true });
            await db.SaveChangesAsync(ct);
            return ServiceResult<int>.Ok(rows.Count);
        }, ct);
        if (!result.IsOk) return result.Failed<RunbookDraftView>();
        return ServiceResult<RunbookDraftView>.Ok((await drafts.GetAsync(workspaceId, actionId, ct))!);
    }

    private static ServiceResult<RunbookDraftView> Fail(string guard, string message) => ServiceResult<RunbookDraftView>.Fail(new GuardFailure(guard, message));
}
