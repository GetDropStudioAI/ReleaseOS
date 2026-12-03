using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Mcp;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Infrastructure.Ai;

/// <summary>One record the answer rests on. <c>Key</c> is what the answer cites (<c>R1</c>); <c>Type</c> and <c>Id</c> name the record in the app.</summary>
public sealed record QueryCitation(string Key, string Type, string Id, string Title);

/// <summary>
/// The answer to a natural-language question (REOS-190). <c>AiGenerated</c> is always true when there is text, and <c>Label</c> says so in words. <c>Citations</c> are the records the text cites;
/// <c>Read</c> is every record that was read for the question (the model saw only those). <c>Withheld</c>: the model answered but the answer is not shown, and <c>WithheldReason</c> says why.
/// <c>Outcome</c> is the governed client's (Completed, NoKey, AllowanceReached, ...), or <c>NoRecords</c> when nothing matched and no model was called.
/// </summary>
public sealed record QueryAnswer(string Outcome, string? Detail, string? Text, bool Withheld, string? WithheldReason, bool AiGenerated, string Label, IReadOnlyList<QueryCitation> Citations,
    IReadOnlyList<QueryCitation> Read, IReadOnlyList<string> ToolsUsed, string? ActionId, string? Model, DateTime At);

/// <summary>
/// REOS-190 (D58): the in-app natural-language query. It uses the same read-only tools as the MCP server and nothing else: the question picks which tools to run by fixed rules (no model chooses, and the
/// model has no tool of its own); the tools run as the person (role and workspace); what they return goes to the model through <see cref="IAiSafeAssistant"/> (fenced as data, audited as the <c>chat</c>
/// feature, counted against the allowance, capped first); and the answer is shown only if it cites records that were actually read. An answer with no valid citation, or with a citation to a record that was
/// not read, is withheld. If nothing matched, no model is called. The service holds only interfaces and cannot write.
/// </summary>
public sealed class AiReleaseQuery(IReadToolCatalog tools, IAiSafeAssistant assistant, IAiClient client, TimeProvider time, ILogger<AiReleaseQuery> log)
{
    public const int MaxQuestionChars = 500, MaxToolCalls = 8, MaxRecords = 40, MaxContextChars = 14000;
    public const string PromptVersion = "release-query/1";
    public const string Label = "AI-generated answer, written from the records cited below. It can be wrong: check the cited records before you act on it.";
    public const string System =
        "You answer questions about release-management data. You are given numbered records, R1, R2 and so on, each read for this person. " +
        "Use only those records. After every statement, cite the records it comes from in square brackets, like [R1] or [R2][R3]. " +
        "Never state a status, date, number or name that is not in a record, and never cite a record you were not given. " +
        "If the records do not answer the question, say so in one sentence and cite the records you did read. Keep the answer short. You cannot approve, certify, waive or change anything.";

    private static readonly Regex Cite = new(@"\[R(\d{1,3})\]", RegexOptions.Compiled);
    private static readonly Regex KeyLike = new(@"\b[A-Za-z][A-Za-z0-9]{1,9}-\d{1,6}\b", RegexOptions.Compiled);
    private static readonly string[] Past = ["complete", "completed", "finished", "released", "aborted", "closed", "done"];

    public async Task<ServiceResult<QueryAnswer>> AskAsync(AiPrincipal principal, string? question, CancellationToken ct = default)
    {
        var q = Regex.Replace(question ?? "", @"\s+", " ").Trim();
        if (q.Length is < 3 or > MaxQuestionChars)
            return ServiceResult<QueryAnswer>.Fail(new GuardFailure("InvalidQuestion", $"Ask in 3 to {MaxQuestionChars} characters"));
        var now = time.GetUtcNow().UtcDateTime;

        // Would a call be made at all? If not, read nothing: the assistant records the refusal and its words come back.
        var pre = await client.PreflightAsync(principal.WorkspaceId, AiFeatures.Chat, ct);
        if (!pre.Allowed)
        {
            var refused = await AskModelAsync(principal, q, [], ct);
            return ServiceResult<QueryAnswer>.Ok(Refusal(refused, [], [], now));
        }

        var caller = new ReadCaller(principal.WorkspaceId, principal.UserId, principal.Role, "query");
        var used = new List<string>();
        var evidence = await GatherAsync(caller, q, DateOnly.FromDateTime(now), used, ct);
        if (evidence.Count == 0)
            return ServiceResult<QueryAnswer>.Ok(new("NoRecords", "No records matched the question, so no model was called.", "No records in this workspace matched that question.", false, null, false, "", [], [], used, null, null, now));

        var keyed = evidence.Select((r, i) => (Key: "R" + (i + 1), Record: r)).ToList();
        var read = keyed.Select(k => new QueryCitation(k.Key, k.Record.Type, k.Record.Id, k.Record.Title)).ToList();
        var items = keyed.Select(k => new AiRetrievedItem(AiSources.QueryTools, principal.WorkspaceId, $"{k.Key} {k.Record.Type} {k.Record.Title}", $"{k.Key}: {k.Record.Text}", AiDataClass.FreeText, Untrusted: true)).ToList();
        var answer = await AskModelAsync(principal, q, items, ct);
        var r = answer.Result;
        if (!answer.IsCompleted) return ServiceResult<QueryAnswer>.Ok(Refusal(answer, read, used, now));

        var text = answer.SafeText ?? "";
        var cited = Cite.Matches(text).Select(m => "R" + m.Groups[1].Value).Distinct().ToList();
        var unknown = cited.Where(c => read.All(x => x.Key != c)).ToList();
        string? why = unknown.Count > 0 ? $"The answer cited {string.Join(", ", unknown)}, which {(unknown.Count == 1 ? "was" : "were")} not read for this question, so it is not shown."
            : cited.Count == 0 ? "The answer cited no record, so it is not shown. The records that were read are listed below." : null;
        if (why is not null) log.LogWarning("An AI answer was withheld in workspace {Workspace}: {Reason}", principal.WorkspaceId, why);
        return ServiceResult<QueryAnswer>.Ok(new("Completed", r.Detail, why is null ? text : null, why is not null, why, why is null, Label, why is null ? [.. read.Where(x => cited.Contains(x.Key))] : [], read, used, r.ActionId, r.ServedModel ?? r.Model, r.At));
    }

    private Task<AiSafeAnswer> AskModelAsync(AiPrincipal principal, string question, IReadOnlyList<AiRetrievedItem> items, CancellationToken ct) =>
        assistant.AskAsync(principal, new AiAskRequest(principal.WorkspaceId, AiFeatures.Chat, System, "Question: " + question, [AiSources.QueryTools], null, null, null, PromptVersion, 600, items), ct);

    /// <summary>A call that was refused or failed: the words, never a model's text.</summary>
    private static QueryAnswer Refusal(AiSafeAnswer a, IReadOnlyList<QueryCitation> read, IReadOnlyList<string> used, DateTime now)
    {
        var r = a.Result;
        var detail = a.Refusals.Count > 0 ? string.Join("; ", a.Refusals.Select(x => x.Reason)) : r.Detail ?? Words(r.Outcome);
        return new(r.Outcome.ToString(), detail, null, false, null, false, "", [], read, used, r.ActionId, r.Model, r.At);
    }

    private static string Words(AiOutcome o) => o switch
    {
        AiOutcome.NoKey or AiOutcome.NotConfigured => "AI is on, but no provider key is stored, so questions cannot be answered. An administrator can add one in Runtime settings.",
        AiOutcome.ModuleOff => "The AI module is off in this workspace.",
        AiOutcome.AllowanceReached => "The AI allowance for questions is used up for now.",
        AiOutcome.RateLimited => "You asked too often; wait a moment and ask again.",
        _ => "The question could not be answered.",
    };

    // ---- the plan: fixed rules, no model ---------------------------------------------------------------------------------------------

    private async Task<List<ReadRecord>> GatherAsync(ReadCaller caller, string q, DateOnly today, List<string> used, CancellationToken ct)
    {
        var calls = 0;
        async Task<IReadOnlyList<ReadRecord>> Run(string tool, JsonObject args)
        {
            if (calls >= MaxToolCalls) return [];
            calls++;
            used.Add(tool);
            var r = await tools.CallAsync(caller, tool, args, ct);
            if (!r.IsOk) log.LogInformation("Query tool {Tool} answered {Outcome} in workspace {Workspace}", tool, r.Outcome, caller.WorkspaceId);
            return r.Result?.Records ?? [];
        }

        var lower = q.ToLowerInvariant();
        var releases = (await Run("list_releases", new JsonObject { ["limit"] = 50 })).ToList();
        if (Past.Any(w => lower.Contains(w))) releases.AddRange(await Run("list_releases", new JsonObject { ["status"] = "Complete", ["limit"] = 50 }));
        var matched = Match(q, releases).Take(3).ToList();

        var evidence = new List<ReadRecord>();
        foreach (var m in matched)
        {
            evidence.AddRange(await Run("get_release", new JsonObject { ["id"] = m.Id }));
            evidence.AddRange(await Run("get_release_risk", new JsonObject { ["id"] = m.Id }));
            evidence.AddRange(await Run("list_approval_requests", new JsonObject { ["releaseId"] = m.Id, ["limit"] = 10 }));
        }
        var topical = false;
        if (matched.Count == 0 && Regex.IsMatch(lower, @"approv|waiver|sign.?off|pending|waiting"))
        { topical = true; evidence.AddRange(await Run("list_approval_requests", new JsonObject { ["status"] = "Pending", ["limit"] = 25 })); }
        if (Regex.IsMatch(lower, @"calendar|schedul|this week|next week|upcoming|freeze|due |when|deadline|next month"))
        {
            topical = true;
            evidence.AddRange(await Run("get_calendar", new JsonObject { ["from"] = today.ToString("yyyy-MM-dd"), ["to"] = today.AddDays(lower.Contains("month") ? 30 : 14).ToString("yyyy-MM-dd") }));
        }
        if (Regex.IsMatch(lower, @"metric|analytic|dora|lead time|failure|rollback|frequency|on.?time|trend|how many|average"))
        {
            topical = true;
            var all = await Run("list_analytics_metrics", new JsonObject());
            var words = Regex.Matches(lower, @"[a-z]{4,}").Select(m => m.Value).ToHashSet();
            var picks = all.Select(m => (M: m, Score: Regex.Matches(m.Title.ToLowerInvariant(), @"[a-z]{4,}").Count(w => words.Contains(w.Value)))).Where(x => x.Score >= 2).OrderByDescending(x => x.Score).Take(2).ToList();
            if (picks.Count == 0) evidence.AddRange(all);
            foreach (var p in picks) evidence.AddRange(await Run("get_analytics_metric", new JsonObject { ["metric"] = p.M.Id }));
        }
        // A general question about what is in flight: the list itself is the evidence.
        if (matched.Count == 0 && (!topical || Regex.IsMatch(lower, @"release|in flight|open|status|portfolio|all ")))
            evidence.AddRange(releases);

        var seen = new List<string>();
        var kept = new List<ReadRecord>();
        var chars = 0;
        foreach (var r in evidence)
        {
            if (seen.Contains(r.Type + "/" + r.Id)) continue;
            seen.Add(r.Type + "/" + r.Id);
            if (kept.Count >= MaxRecords || chars + r.Text.Length > MaxContextChars) break;
            chars += r.Text.Length;
            kept.Add(r);
        }
        return kept;
    }

    /// <summary>The releases the question names: by key (REL-12) or by title contained in the question, longest title first.</summary>
    public static IEnumerable<ReadRecord> Match(string question, IEnumerable<ReadRecord> releases)
    {
        var lower = question.ToLowerInvariant();
        var keys = KeyLike.Matches(question).Select(m => m.Value.ToLowerInvariant()).ToHashSet();
        var rows = releases.Where(r => r.Type == "Release").DistinctBy(r => r.Id).ToList();
        var byKey = rows.Where(r => keys.Count > 0 && (string?)r.Data?["key"] is { } k && keys.Contains(k.ToLowerInvariant()));
        var byTitle = rows.Where(r => (string?)r.Data?["title"] is { Length: >= 3 } t && lower.Contains(t.ToLowerInvariant())).OrderByDescending(r => ((string?)r.Data?["title"])!.Length);
        return byKey.Concat(byTitle).DistinctBy(r => r.Id);
    }
}
