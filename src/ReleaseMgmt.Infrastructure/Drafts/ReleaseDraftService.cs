using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Drafts;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Infrastructure.Drafts;

public sealed record DraftSource(string Key, string Kind, string Text, bool Cited);
public sealed record DraftPerson(string Id, string Name);

/// <summary>A draft as a person reviews it. <c>Sentences</c> carry their citations and flags. <c>Stale</c>: the release data has changed since the draft was written (the checks then run against today's data).
/// <c>CleanText</c> is the approved text with citations removed, present only after a person has accepted or edited it; it is what they may paste into a message.</summary>
public sealed record DraftView(string Id, string Kind, string FeatureName, string TrainId, string? TrainTitle, string? TemplateId, string Outcome, string? Detail, string Decision, bool Stale, bool ManifestConnected,
    int FactsGiven, IReadOnlyList<DraftSentence> Sentences, int FlaggedCount, int UncitedCount, IReadOnlyList<DraftSentence> FinalSentences, int FinalFlaggedCount, IReadOnlyList<DraftSource> Sources,
    string? DraftText, string? FinalText, string? CleanText, string? DecisionNote, string? Model, string PromptVersion, AiPersonRef? RequestedBy, DateTime RequestedAt, AiPersonRef? DecidedBy, DateTime? DecidedAt,
    int Version, bool IntegrityOk);

/// <summary>
/// REOS-188 (D58, D12): drafts release notes and stakeholder messages. The flow: read the release's source records (<see cref="DraftFactReader"/>, read-only), give each to the model as a labelled, fenced input
/// through the governed client (module guard, kill switches, opt-out, data rules, redaction, allowance and the audit row all apply there), then check the answer sentence by sentence (<see cref="DraftChecker"/>).
/// The call is one AiActions row; the sources are its labelled inputs; a person decides through the existing AI decision (Accepted, Edited or Rejected), which keeps the draft and the human edit apart in the
/// audit trail. Nothing here sends, publishes or changes a status, and this class holds no domain service: only the AI client, the audit log and the read-only fact reader.
/// </summary>
public sealed class ReleaseDraftService(IAiClient ai, IAiActionLog log, DraftFactReader reader, PirFactReader pirReader, ILogger<ReleaseDraftService> logger)
{
    public const int MaxOutputTokens = 1500;

    /// <summary>The sources a draft reads, and the roles that may read each through the API: the same rule AI follows everywhere (REOS-186).</summary>
    private static readonly string[] Sources = [AiSources.Trains, AiSources.Gates, AiSources.Runbooks, AiSources.Blockers];
    /// <summary>REOS-192: a review draft also reads the release's audit timeline, so it needs the audit-read roles as well.</summary>
    private static readonly string[] PirSources = [.. Sources, AiSources.AuditLog];

    private async Task<(FactSheet? Sheet, string? PirStatus)> LoadAsync(string workspaceId, string trainId, string kind, string? templateId, CancellationToken ct)
    {
        if (kind != DraftKinds.Pir) return (await reader.LoadAsync(workspaceId, trainId, kind == DraftKinds.Comms ? templateId : null, ct), null);
        var p = await pirReader.LoadAsync(workspaceId, trainId, ct);
        return (p?.Sheet, p?.PirStatus);
    }

    public async Task<ServiceResult<DraftView>> GenerateAsync(AiPrincipal who, string trainId, string kind, string? templateId, CancellationToken ct = default)
    {
        var isPir = kind == DraftKinds.Pir;
        if (!DraftKinds.IsKnown(kind) && !isPir) return Fail(DraftGuards.DraftKind, "A draft is release-notes or comms");
        if (kind == DraftKinds.Comms && string.IsNullOrWhiteSpace(templateId)) return Fail(DraftGuards.DraftTemplate, "A stakeholder message draft starts from one of the release's message templates");
        if (kind != DraftKinds.Comms && templateId is not null) return Fail(DraftGuards.DraftTemplate, isPir ? "A review summary does not use a message template" : "Release notes do not use a message template");
        if (string.IsNullOrWhiteSpace(who.WorkspaceId) || string.IsNullOrWhiteSpace(who.UserId)) return Fail(DraftGuards.DraftRefused, "There is no signed-in person or workspace for this request");
        var feature = DraftKinds.Feature(kind);
        var meta = new AiCallMeta(who.UserId, "Train", trainId, trainId, DraftPrompts.Version(kind) + "+" + AiSafetyPrompt.Version);

        // 1. Would a call be made at all? If not, the governed client records the refusal and nothing is read.
        var pre = await ai.PreflightAsync(who.WorkspaceId, feature, ct);
        if (!pre.Allowed) return Refused(await ai.CompleteAsync(new AiRequest(who.WorkspaceId, feature, "", DraftPrompts.Instruction(kind), null, MaxOutputTokens, false, meta), ct));

        // 2. The person's role must be able to read every source (the same table as the API), before anything is read.
        foreach (var s in isPir ? PirSources : Sources)
            if (!AiReadPolicy.Allows(who.Role, s)) return Fail(DraftGuards.DraftRefused, $"The role {who.Role ?? "(none)"} may not read '{s}', so AI may not either");

        // 3. Read the facts, as the person's workspace.
        var (sheet, pirStatus) = await LoadAsync(who.WorkspaceId, trainId, kind, templateId, ct);
        if (sheet is null) return ServiceResult<DraftView>.NotFound(kind == DraftKinds.Comms ? "release or message template" : "release");
        if (isPir && pirStatus is null) return Fail(DraftGuards.PirDraftNoPir, "This release has no post-implementation review yet, so there is nothing to draft a summary for. Start the review first.");
        if (isPir && pirStatus == "Closed") return Fail(DraftGuards.PirDraftClosed, "This review is closed, so its summary can no longer change. A draft would have nowhere to go.");

        // 4. One labelled, fenced input per source record. The label is the citation key, so the trail records exactly what was given; text people wrote is fenced as data.
        var nonce = AiUntrusted.NewNonce();
        var context = new List<AiContextItem> { new(FactSheet.SnapshotPrefix + sheet.Digest, $"{sheet.Facts.Count} source records follow. Cite them by key.", AiDataClass.ReleaseData) };
        context.AddRange(sheet.Facts.Select(f => new AiContextItem(AiUntrusted.Label(f.Key), AiUntrusted.Wrap(f.Key, f.Text, nonce, out _), AiDataClass.FreeText)));
        if (!isPir && !sheet.ManifestConnected) context.Add(new AiContextItem("Manifest:none", "No GitHub manifest is connected for this workspace, so no change list is available. Do not describe individual changes.", AiDataClass.ReleaseData));

        // 5. The governed client applies the data rules, redaction, the allowance and the audit record.
        var result = await ai.CompleteAsync(new AiRequest(who.WorkspaceId, feature, AiSafetyPrompt.Preamble(nonce) + "\n\n" + DraftPrompts.System(kind), DraftPrompts.Instruction(kind), context, MaxOutputTokens, false, meta), ct);
        if (!result.IsCompleted || result.ActionId is null) return Refused(result);
        logger.LogInformation("Draft {Kind} for train {Train} in workspace {Workspace}: {Facts} source records, action {Action}", kind, trainId, who.WorkspaceId, sheet.Facts.Count, result.ActionId);
        var view = await GetScopedAsync(who.WorkspaceId, result.ActionId, isPir, ct);
        return view is null ? Fail(DraftGuards.DraftRefused, "The draft was recorded but could not be read back") : ServiceResult<DraftView>.Ok(view);
    }

    private static ServiceResult<DraftView> Fail(string guard, string message) => ServiceResult<DraftView>.Fail(new GuardFailure(guard, message));

    /// <summary>A refusal is shown in words. The governed client's detail is already written for a person (no key, allowance used, module off).</summary>
    private static ServiceResult<DraftView> Refused(AiResult r) =>
        Fail(DraftGuards.DraftRefused, r.Outcome switch
        {
            AiOutcome.Completed => "The model answered but the draft could not be recorded",
            AiOutcome.AuditFailed => "The draft was withheld because it could not be recorded in the audit trail",
            _ => string.IsNullOrWhiteSpace(r.Detail) ? $"AI did not draft this ({r.Outcome})" : r.Detail,
        });

    /// <summary>A release-notes or message draft. A review draft is not visible here (it is read through <see cref="GetPirAsync"/>, by the audit-read roles only).</summary>
    public Task<DraftView?> GetAsync(string workspaceId, string actionId, CancellationToken ct = default) => GetScopedAsync(workspaceId, actionId, false, ct);

    /// <summary>REOS-192: a post-implementation review draft; null for any other kind of action.</summary>
    public Task<DraftView?> GetPirAsync(string workspaceId, string actionId, CancellationToken ct = default) => GetScopedAsync(workspaceId, actionId, true, ct);

    private async Task<DraftView?> GetScopedAsync(string workspaceId, string actionId, bool pir, CancellationToken ct)
    {
        var a = await log.GetAsync(actionId, ct);
        if (a is null || DraftKinds.KindOf(a.Feature) is not { } kind || (kind == DraftKinds.Pir) != pir || a.SubjectId is null) return null;
        return await ViewAsync(workspaceId, a, kind, ct);
    }

    public async Task<IReadOnlyList<AiActionSummary>> ListAsync(string trainId, CancellationToken ct = default, bool pir = false) =>
        [.. (await log.ListAsync(new AiActionFilter(SubjectType: "Train", SubjectId: trainId, Limit: 100), ct)).Where(s => DraftKinds.KindOf(s.Feature) is { } k && (k == DraftKinds.Pir) == pir)];

    private async Task<DraftView> ViewAsync(string workspaceId, AiActionView a, string kind, CancellationToken ct)
    {
        var templateKey = a.Inputs.FirstOrDefault(i => i.Label.StartsWith("Template:", StringComparison.Ordinal))?.Label;
        var templateId = templateKey?["Template:".Length..];
        var sheet = a.SubjectId is null ? null : (await LoadAsync(workspaceId, a.SubjectId, kind, templateId, ct)).Sheet;
        var facts = (sheet?.Facts ?? []).ToDictionary(f => f.Key, f => f.Text, StringComparer.Ordinal);
        var snapshot = a.Inputs.FirstOrDefault(i => i.Label.StartsWith(FactSheet.SnapshotPrefix, StringComparison.Ordinal))?.Label[FactSheet.SnapshotPrefix.Length..];
        var stale = sheet is null || snapshot is null || sheet.Digest != snapshot;
        var given = a.Inputs.Where(i => !i.Label.StartsWith(FactSheet.SnapshotPrefix, StringComparison.Ordinal) && i.Label != "Manifest:none").Select(i => i.Label).ToHashSet(StringComparer.Ordinal);

        var completed = a.Outcome == nameof(AiOutcome.Completed) && a.OutputText is not null;
        // The model's own text is in the trail untouched; the screen shows the sanitised one (REOS-186), and the checks read the same text.
        var draftText = completed ? AiOutputSanitizer.Sanitise(a.OutputText) : null;
        // Only records the call was actually given can be cited: a key that exists today but was not given is unknown to this draft.
        var allowed = facts.Where(f => given.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        var check = completed ? DraftChecker.Check(draftText, allowed) : new CheckedDraft([]);
        var final = a.FinalText is null ? new CheckedDraft([]) : DraftChecker.Check(a.FinalText, allowed);
        var cited = check.Sentences.Concat(final.Sentences).SelectMany(s => s.Citations).Where(c => c.Known).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var sources = allowed.Select(f => new DraftSource(f.Key, f.Key[..f.Key.IndexOf(':')], f.Value, cited.Contains(f.Key))).OrderByDescending(s => s.Cited).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();
        var approved = a.Decision is AiDecisions.Accepted or AiDecisions.Edited;
        var clean = approved ? DraftChecker.Clean(a.FinalText ?? draftText) : null;
        return new DraftView(a.Id, kind, a.FeatureName, a.SubjectId!, sheet?.TrainTitle, templateId, a.Outcome, a.Detail, a.Decision, stale, sheet?.ManifestConnected ?? false, given.Count, check.Sentences, check.FlaggedCount, check.UncitedCount,
            final.Sentences, final.FlaggedCount, sources, draftText, a.FinalText, clean, a.DecisionNote, a.Model, a.PromptTemplateVersion, a.RequestedBy, a.RequestedAt, a.DecidedBy, a.DecidedAt, a.Version, a.Integrity.Ok);
    }

    /// <summary>
    /// A person's decision on a draft. Reject is always allowed. Accepting or editing needs the release data to be what the draft was written from (<see cref="DraftGuards.DraftStale"/>: draft again), and a draft
    /// or edit that still has flagged sentences needs the person to say they have looked (<paramref name="acknowledgeFlags"/>, <see cref="DraftGuards.DraftFlagsOpen"/>). The counts of what was flagged at
    /// that moment are written into the decision's note, so the audit view shows what the person approved. The decision itself is the platform's (who may decide, once, with If-Match, both texts kept).
    /// </summary>
    public async Task<ServiceResult<DraftView>> DecideAsync(string workspaceId, string actionId, string decision, string? finalText, string? note, bool acknowledgeFlags, Actor actor, bool isAdmin, int? expectedVersion, CancellationToken ct = default, bool pir = false)
    {
        var before = await GetScopedAsync(workspaceId, actionId, pir, ct);
        if (before is null) return ServiceResult<DraftView>.NotFound("draft");
        var approving = string.Equals(decision?.Trim(), AiDecisions.Accepted, StringComparison.OrdinalIgnoreCase) || string.Equals(decision?.Trim(), AiDecisions.Edited, StringComparison.OrdinalIgnoreCase);
        var noteText = note;
        if (approving && before.Decision == AiDecisions.Pending)
        {
            if (before.Stale) return Fail(DraftGuards.DraftStale, "The release data has changed since this draft was written. Draft it again, or reject this one.");
            var edited = string.Equals(decision!.Trim(), AiDecisions.Edited, StringComparison.OrdinalIgnoreCase);
            var sentences = edited ? DraftChecker.Check(finalText, before.Sources.ToDictionary(s => s.Key, s => s.Text, StringComparer.Ordinal)).Sentences : before.Sentences;
            var flagged = sentences.Where(s => s.Flagged).ToList();
            if (flagged.Count > 0 && !acknowledgeFlags)
                return ServiceResult<DraftView>.Fail(new GuardFailure(DraftGuards.DraftFlagsOpen, $"{flagged.Count} sentence(s) are flagged for review. Fix or remove them, or confirm that you have reviewed them.", [.. flagged.Select(s => $"{s.Text} ({string.Join("; ", s.Flags.Select(f => f.Message))})")]));
            var totals = flagged.SelectMany(s => s.Flags).GroupBy(f => f.Code).Select(g => $"{g.Key} {g.Count()}");
            var summary = $"Checks at decision: {sentences.Count(s => !s.Heading)} sentences, {flagged.Count} flagged{(flagged.Count > 0 ? " (" + string.Join(", ", totals) + "), reviewed by the approver" : "")}.";
            noteText = string.IsNullOrWhiteSpace(note) ? summary : (note.Trim().Length > 800 ? note.Trim()[..800] : note.Trim()) + "\n" + summary;
        }
        var r = await log.DecideAsync(actionId, decision ?? "", finalText, noteText, actor, isAdmin, expectedVersion, ct);
        if (r.Kind == ResultKind.Conflict) return ServiceResult<DraftView>.Conflict((await GetScopedAsync(workspaceId, actionId, pir, ct))!);
        if (!r.IsOk) return r.Failed<DraftView>();
        return ServiceResult<DraftView>.Ok((await GetScopedAsync(workspaceId, actionId, pir, ct))!);
    }
}
