using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Infrastructure.Ai;

/// <param name="FromCache">The inputs have not changed since this wording was written, so no model was called and no allowance was used; <c>ActionId</c> is the audit row of the call that wrote it.</param>
public sealed record SummaryNarrative(string? ActionId, int? ActionVersion, string Outcome, string? Detail, string? Text, bool Withheld, string? WithheldReason, string? Model, DateTime At, bool FromCache);

public sealed record ReadinessSummaryResult(ReadinessSummaryFacts Facts, SummaryNarrative Narrative);

/// <summary>One line of a scheduled run: what happened for one release. <c>Attention</c> is the number of failed or attention claims the facts carry, so a run can never hide them.</summary>
public sealed record SummaryBatchItem(string TrainId, string Title, string Outcome, bool FromCache, bool Withheld, string? Detail, int Attention, string InputHash, string? ActionId);

public sealed record SummaryBatchResult(DateTime At, int Releases, int Cached, int Asked, IReadOnlyList<SummaryBatchItem> Items);

/// <summary>
/// What a model is given about a release's readiness (REOS-189): the numbered claims, each already in words, fenced as data because the titles and reasons inside them were written by people. Reads only through <see cref="IReadinessSummary"/>.
/// </summary>
public sealed class ReadinessSummarySource(IReadinessSummary summary) : IAiRetrievalSource
{
    public string Source => AiSources.ReadinessSummary;

    public async Task<IReadOnlyList<AiRetrievedItem>> ReadAsync(AiPrincipal principal, string? subjectId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subjectId)) return [];
        var r = await summary.GetAsync(subjectId, ct);
        if (!r.IsOk || r.Value is not { Summarised: true } f) return [];
        return
        [
            new(Source, f.WorkspaceId, "Release", $"Status: {f.Status}. Next move: {f.Target}. Ready for it: {(f.Ready ? "yes" : "no")}. Claims: {f.Claims.Count}, of which {f.AttentionCount} marked ATTENTION.", AiDataClass.ReleaseData, Untrusted: false),
            new(Source, f.WorkspaceId, "Claims", ReadinessSummarizerText.Claims(f), AiDataClass.FreeText, Untrusted: true),
        ];
    }
}

public static class ReadinessSummarizerText
{
    public static string Claims(ReadinessSummaryFacts f)
    {
        var sb = new StringBuilder();
        foreach (var c in f.Claims) sb.AppendLine($"[{c.Id}] {(c.IsAttention ? "ATTENTION" : c.State.ToUpperInvariant())} - {c.Section}: {c.Text}");
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// REOS-189 (D58): the AI wording of a readiness summary. The facts page (<see cref="IReadinessSummary"/>) is the summary; the model only puts its numbered claims into words, and the answer is held back when it leaves
/// out a failed or attention claim or cites one that does not exist (<see cref="ReadinessNarrativeCheck"/>), so a failure can never be omitted. A person's request goes through <see cref="IAiSafeAssistant"/> (role-scoped,
/// fenced, audited, metered). A scheduled run goes through <see cref="IAiClient.CompleteBatchAsync"/> with a cached system prompt (half price), audited the same way with no person as the requester, and skips a release
/// whose stored inputs have not changed since its wording was last written (the cache is keyed by the inputs' hash, so a changed input always asks again). Nothing here changes a release.
/// </summary>
public sealed class AiReadinessSummarizer(IAiSafeAssistant assistant, IAiClient client, IReadinessSummary summary, IAiActionLog actions, TimeProvider time, ILogger<AiReadinessSummarizer> log)
{
    private sealed record Cached(string InputHash, SummaryNarrative Narrative);
    private readonly ConcurrentDictionary<string, Cached> _cache = new(StringComparer.Ordinal);   // one entry per release: the latest accepted wording

    private static string Key(string workspaceId, string trainId) => workspaceId + "|" + trainId;

    public async Task<ServiceResult<ReadinessSummaryResult>> SummariseAsync(AiPrincipal principal, string trainId, CancellationToken ct = default)
    {
        var got = await summary.GetAsync(trainId, ct);
        if (!got.IsOk) return got.Failed<ReadinessSummaryResult>();
        var facts = got.Value!;
        if (!facts.Summarised) return ServiceResult<ReadinessSummaryResult>.Fail(new GuardFailure("SummaryNotAvailable", facts.Message ?? "This release is not summarised"));

        if (_cache.TryGetValue(Key(principal.WorkspaceId, trainId), out var hit) && hit.InputHash == facts.InputHash)
            return ServiceResult<ReadinessSummaryResult>.Ok(new(facts, hit.Narrative with { FromCache = true }));

        var ask = new AiAskRequest(principal.WorkspaceId, AiFeatures.GateSummary, ReadinessPrompts.System, ReadinessPrompts.Instruction, [AiSources.ReadinessSummary], "Train", trainId, trainId, ReadinessPrompts.Version, MaxOutputTokens: 900);
        var answer = await assistant.AskAsync(principal, ask, ct);
        var r = answer.Result;
        if (!answer.IsCompleted)
        {
            var detail = answer.Refusals.Count > 0 ? string.Join("; ", answer.Refusals.Select(x => x.Reason)) : r.Detail;
            return ServiceResult<ReadinessSummaryResult>.Ok(new(facts, new(r.ActionId, null, r.Outcome.ToString(), detail, null, false, null, r.Model, r.At, false)));
        }
        var version = r.ActionId is null ? (int?)null : (await actions.GetAsync(r.ActionId, ct))?.Version;
        var problem = ReadinessNarrativeCheck.Problem(answer.SafeText, facts.Claims);
        var n = new SummaryNarrative(r.ActionId, version, r.Outcome.ToString(), r.Detail, problem is null ? answer.SafeText : null, problem is not null, problem, r.ServedModel ?? r.Model, r.At, false);
        if (problem is null) _cache[Key(principal.WorkspaceId, trainId)] = new(facts.InputHash, n);
        else log.LogWarning("The AI readiness wording for release {Train} in workspace {Workspace} was held back: {Reason}", trainId, principal.WorkspaceId, problem);
        return ServiceResult<ReadinessSummaryResult>.Ok(new(facts, n));
    }

    /// <summary>
    /// The scheduled path: summarise every open release of the workspace in one batch. Preflight comes first so nothing is read for a call that would be refused. A person who requests a run is recorded as the asker of
    /// nothing: the batch has no requester (it is the system), like every scheduled AI call.
    /// </summary>
    public async Task<SummaryBatchResult> RunBatchAsync(string workspaceId, CancellationToken ct = default)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ids = await summary.OpenTrainIdsAsync(ct);
        var items = new List<SummaryBatchItem>();
        var pending = new List<(ReadinessSummaryFacts Facts, AiRequest Request)>();
        var nonce = AiUntrusted.NewNonce();   // one per run, so the (large, stable) system prompt is identical across the run and the provider can cache it

        var pre = await client.PreflightAsync(workspaceId, AiFeatures.GateSummary, ct);
        foreach (var id in ids)
        {
            var got = await summary.GetAsync(id, ct);
            if (!got.IsOk) throw new InvalidOperationException($"The summary for release {id} could not be read: {string.Join("; ", got.Failures.Select(f => f.Message))}");   // fail fast: a silent skip would hide a release
            var f = got.Value!;
            if (!f.Summarised) continue;
            if (_cache.TryGetValue(Key(workspaceId, id), out var hit) && hit.InputHash == f.InputHash)
            { items.Add(new(id, f.Title, "Completed", true, false, null, f.AttentionCount, f.InputHash, hit.Narrative.ActionId)); continue; }
            if (!pre.Allowed) { items.Add(new(id, f.Title, pre.Outcome.ToString(), false, false, pre.Detail, f.AttentionCount, f.InputHash, null)); continue; }

            var header = $"Status: {f.Status}. Next move: {f.Target}. Ready for it: {(f.Ready ? "yes" : "no")}. Claims: {f.Claims.Count}, of which {f.AttentionCount} marked ATTENTION.";
            var context = new List<AiContextItem>
            {
                new("Release", header),
                new(AiUntrusted.Label("Claims"), AiUntrusted.Wrap("Claims", ReadinessSummarizerText.Claims(f), nonce, out _), AiDataClass.FreeText),
            };
            var meta = new AiCallMeta(null, "Train", id, id, ReadinessPrompts.Version + "+" + AiSafetyPrompt.Version);
            pending.Add((f, new AiRequest(workspaceId, AiFeatures.GateSummary, AiSafetyPrompt.Preamble(nonce) + "\n\n" + ReadinessPrompts.System, ReadinessPrompts.Instruction, context, 900, CacheSystemPrompt: true, meta)));
        }

        if (pending.Count > 0)
        {
            var results = await client.CompleteBatchAsync(pending.Select(p => p.Request).ToList(), ct);
            for (var i = 0; i < pending.Count; i++)
            {
                var (f, _) = pending[i];
                var r = results[i];
                if (!r.IsCompleted) { items.Add(new(f.TrainId, f.Title, r.Outcome.ToString(), false, false, r.Detail, f.AttentionCount, f.InputHash, r.ActionId)); continue; }
                var text = AiOutputSanitizer.Sanitise(r.Text);
                var problem = ReadinessNarrativeCheck.Problem(text, f.Claims);
                if (problem is null)
                {
                    var version = r.ActionId is null ? (int?)null : (await actions.GetAsync(r.ActionId, ct))?.Version;
                    _cache[Key(workspaceId, f.TrainId)] = new(f.InputHash, new SummaryNarrative(r.ActionId, version, r.Outcome.ToString(), r.Detail, text, false, null, r.ServedModel ?? r.Model, r.At, false));
                }
                else log.LogWarning("The scheduled AI readiness wording for release {Train} in workspace {Workspace} was held back: {Reason}", f.TrainId, workspaceId, problem);
                items.Add(new(f.TrainId, f.Title, r.Outcome.ToString(), false, problem is not null, problem, f.AttentionCount, f.InputHash, r.ActionId));
            }
        }
        return new SummaryBatchResult(now, items.Count, items.Count(x => x.FromCache), pending.Count, items.OrderBy(x => ids.ToList().IndexOf(x.TrainId)).ToList());
    }
}
