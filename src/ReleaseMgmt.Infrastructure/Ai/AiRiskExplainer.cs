using System.Text;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Infrastructure.Ai;

/// <summary>
/// The AI wording of a release risk score, as shown beside the factor list. <c>Text</c> is the answer made safe to show (null when the call did not complete or the words contradicted the score);
/// <c>Withheld</c> says it was held back and <c>WithheldReason</c> why. <c>ActionId</c> and <c>ActionVersion</c> are what the person's decision on the wording (<c>:decide</c>) needs.
/// </summary>
public sealed record RiskExplanation(string? ActionId, int? ActionVersion, string Outcome, string? Detail, string? Text, bool Withheld, string? WithheldReason, string? Model, DateTime At);

public sealed record RiskExplainResult(ReleaseRiskView Risk, RiskExplanation Explanation);

/// <summary>
/// REOS-187 (D58): asks a model to put a finished risk score into plain language. The model never sets, changes or sees a way to change the score: the level, the score and the factor list come from the rules
/// (<see cref="IReleaseRisk"/>), reach the model only through <see cref="IAiSafeAssistant"/> (role-scoped, fenced, audited, metered by the allowance), and the answer is checked against the computed level and score
/// before it is shown. The score is recorded as a snapshot whatever the model answers, so the accuracy report can compare it with the outcome later. Nothing here changes a release.
/// </summary>
public sealed class AiRiskExplainer(IAiSafeAssistant assistant, IReleaseRisk risk, IAiActionLog actions)
{
    public async Task<ServiceResult<RiskExplainResult>> ExplainAsync(AiPrincipal principal, string trainId, CancellationToken ct = default)
    {
        var scored = await risk.GetAsync(trainId, ct);
        if (!scored.IsOk) return scored.Failed<RiskExplainResult>();
        var view = scored.Value!;
        if (!view.Scored || view.Level is null || view.Score is null) return ServiceResult<RiskExplainResult>.Fail(new GuardFailure(RiskGuards.RiskNotScored, view.Message ?? "This release is no longer scored"));

        var ask = new AiAskRequest(principal.WorkspaceId, AiFeatures.RiskScore, RiskPrompts.System, RiskPrompts.Instruction, [AiSources.RiskScore], "Train", trainId, trainId, RiskPrompts.Version, MaxOutputTokens: 600);
        var answer = await assistant.AskAsync(principal, ask, ct);
        await risk.RecordSnapshotAsync(view, answer.Result.ActionId, new Actor(principal.UserId), ct);

        var r = answer.Result;
        if (!answer.IsCompleted)
        {
            var detail = answer.Refusals.Count > 0 ? string.Join("; ", answer.Refusals.Select(x => x.Reason)) : r.Detail;
            return ServiceResult<RiskExplainResult>.Ok(new(view, new(r.ActionId, null, r.Outcome.ToString(), detail, null, false, null, r.Model, r.At)));
        }
        var version = r.ActionId is null ? (int?)null : (await actions.GetAsync(r.ActionId, ct))?.Version;
        var reason = RiskExplanationCheck.Contradiction(answer.SafeText, view.Level, view.Score.Value);
        return ServiceResult<RiskExplainResult>.Ok(new(view, new(r.ActionId, version, r.Outcome.ToString(), r.Detail, reason is null ? answer.SafeText : null, reason is not null, reason, r.ServedModel ?? r.Model, r.At)));
    }
}

/// <summary>
/// What a model is given about a release's score (REOS-187): the computed level and score (the system's own numbers) and the factor list. The factor texts carry names people wrote (gate names, release titles, window names),
/// so they are marked untrusted and fenced as data. It reads only through <see cref="IReleaseRisk"/>, never the tables.
/// </summary>
public sealed class RiskScoreSource(IReleaseRisk risk) : IAiRetrievalSource
{
    public string Source => AiSources.RiskScore;

    public async Task<IReadOnlyList<AiRetrievedItem>> ReadAsync(AiPrincipal principal, string? subjectId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subjectId)) return [];
        var r = await risk.GetAsync(subjectId, ct);
        if (!r.IsOk || r.Value is not { Scored: true } v) return [];
        var factors = new StringBuilder();
        foreach (var f in v.Factors)
            factors.AppendLine(f.Applied ? $"- {f.Label} ({f.Points} of {f.MaxPoints} points): {f.Why}" : $"- {f.Label} (0 points): not applied");
        return
        [
            new(Source, v.WorkspaceId, "Computed score", $"Risk level: {v.Level}. Score: {v.Score}. Rules: {v.RulesVersion}. {v.LevelRule}", AiDataClass.ReleaseData, Untrusted: false),
            new(Source, v.WorkspaceId, "History", v.HistoryNote, AiDataClass.ReleaseData, Untrusted: false),
            new(Source, v.WorkspaceId, "Factors", factors.ToString().TrimEnd(), AiDataClass.FreeText, Untrusted: true),
        ];
    }
}
