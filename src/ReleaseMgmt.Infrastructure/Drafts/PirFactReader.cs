using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Drafts;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Drafts;

/// <summary>The facts for a review draft and the state of the review they are for. <c>PirStatus</c> is null when the release has no review.</summary>
public sealed record PirFactSheet(FactSheet Sheet, string? PirStatus);

/// <summary>
/// REOS-192: the facts a post-implementation review draft may cite, read-only, as the workspace the person works in. It starts from everything the release drafts read (<see cref="DraftFactReader"/>: release, gates, blockers,
/// known issues, runs and failed steps, ticket keys) and adds what a review is about: the review itself and its actions, the release's audit timeline (<c>Timeline:</c>), steps that were skipped or ran well over their plan
/// (<c>StepSkip:</c>, <c>StepActual:</c>: the actuals, never the plan), rolled-back runs (<c>Rollback:</c>) and the alerts raised for the release (<c>Alert:</c>). Free text a person wrote is classed and fenced by the
/// caller. It opens no write path and calls no domain service.
/// </summary>
public sealed class PirFactReader(IDbContextFactory<ReleaseDbContext> dbf, DraftFactReader baseReader)
{
    public const int MaxTimeline = 40, MaxAlerts = 20, MaxSteps = 20, MaxActions = 20;
    /// <summary>The entity types whose audit rows tell the story of the release; step rows are left out because the run facts carry the actuals.</summary>
    private static readonly string[] TimelineTypes = ["ReleaseTrain", "StageGate", "RunbookRun", "PostImplementationReview", "GoNoGoDecision"];
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string Cut(string s) => s.Length <= DraftFactReader.MaxFactChars ? s : s[..(DraftFactReader.MaxFactChars - 1)] + "…";
    private static string Line(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    private static string Utc(DateTime t) => DraftFactReader.Utc(t);

    /// <summary>Null when the release is not in the workspace.</summary>
    public async Task<PirFactSheet?> LoadAsync(string workspaceId, string trainId, CancellationToken ct = default)
    {
        var baseSheet = await baseReader.LoadAsync(workspaceId, trainId, null, ct);
        if (baseSheet is null) return null;
        using var _ = WorkspaceScope.Enter(workspaceId);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var pir = await db.Set<PostImplementationReviews>().AsNoTracking().SingleOrDefaultAsync(p => p.ReleaseTrainId == trainId, ct);
        var facts = new List<DraftFact>();

        if (pir is not null)
        {
            facts.Add(new($"Pir:{pir.Id}", Cut(Line($"Post-implementation review: required because {pir.RequiredReason}. Status: {pir.Status}." + (pir.HeldAt is { } h ? $" Held {Utc(h)}." : "")))));
            var actions = await db.Set<PirActions>().AsNoTracking().Where(a => a.PirId == pir.Id).OrderBy(a => a.DueOn).ThenBy(a => a.Id).Take(MaxActions).ToListAsync(ct);
            foreach (var a in actions)
                facts.Add(new($"PirAction:{a.Id}", Cut(Line($"Review action: \"{a.Text}\", due {a.DueOn.ToString("yyyy-MM-dd", Inv)}, {(a.DoneAt is { } d ? $"done {Utc(d)}" : "not done")}."))));
        }

        // Timeline: the newest rows, shown oldest first. A value in AfterJson is quoted only when it is one of the short words the services write (status, outcome, mode, reason).
        var audit = (await db.Set<AuditEvents>().AsNoTracking().Where(a => a.ReleaseTrainId == trainId && TimelineTypes.Contains(a.EntityType)).OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Take(MaxTimeline).ToListAsync(ct))
            .OrderBy(a => a.OccurredAt).ThenBy(a => a.Id).ToList();
        foreach (var a in audit) facts.Add(new($"Timeline:{a.Id.ToString(Inv)}", Cut(Line($"{Utc(a.OccurredAt)}: {a.EntityType} {a.Action}{AfterWords(a.AfterJson)}."))));

        // Runs that were rolled back, and steps that were skipped or took well over their plan (actuals only).
        var runs = await db.Set<RunbookRuns>().AsNoTracking().Where(r => r.ReleaseTrainId == trainId).OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).Take(DraftFactReader.MaxRuns).ToListAsync(ct);
        foreach (var r in runs.Where(r => r.Outcome == "RolledBack"))
            facts.Add(new($"Rollback:{r.Id}", Cut(Line($"The {r.Mode} runbook run started {Utc(r.StartedAt)} was rolled back{(r.EndedAt is { } e ? $" at {Utc(e)}" : "")}."))));
        var runIds = runs.Select(r => r.Id).ToList();
        var execs = await db.Set<StepExecutions>().AsNoTracking().Where(e => runIds.Contains(e.RunId)).ToListAsync(ct);
        var stepIds = execs.Select(e => e.StepId).Distinct().ToList();
        var steps = await db.Set<RunbookSteps>().AsNoTracking().Where(s => stepIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var modes = runs.ToDictionary(r => r.Id, r => r.Mode);
        foreach (var x in execs.Where(x => x.Status == "Skipped").OrderBy(x => x.Id).Take(MaxSteps))
            facts.Add(new($"StepSkip:{x.Id}", Cut(Line($"In the {modes[x.RunId]} run, step {steps[x.StepId].StepCode} \"{steps[x.StepId].Title}\" was skipped. Note: {x.Note}"))));
        var overruns = execs.Where(x => x.Status == "Done" && x.ActualStartAt is not null && x.ActualEndAt is not null)
            .Select(x => (x, mins: (int)Math.Round((x.ActualEndAt!.Value - x.ActualStartAt!.Value).TotalMinutes), plan: steps[x.StepId].PlannedDurationMin))
            .Where(t => t.plan > 0 && t.mins > t.plan * 1.25 && t.mins >= t.plan + 5).OrderByDescending(t => t.mins - t.plan).ThenBy(t => t.x.Id).Take(MaxSteps);
        foreach (var (x, mins, plan) in overruns)
            facts.Add(new($"StepActual:{x.Id}", Cut(Line($"In the {modes[x.RunId]} run, step {steps[x.StepId].StepCode} \"{steps[x.StepId].Title}\" took {mins.ToString(Inv)} minutes against {plan.ToString(Inv)} planned."))));

        // Alerts raised for this release (a background failure: source, kind, the message the system wrote).
        var alerts = await db.Set<SyncAlerts>().AsNoTracking().Where(a => a.ReleaseTrainId == trainId).OrderBy(a => a.FirstOccurredAt).ThenBy(a => a.Id).Take(MaxAlerts).ToListAsync(ct);
        foreach (var a in alerts)
            facts.Add(new($"Alert:{a.Id}", Cut(Line($"Alert from {a.SourceSystem}: {a.Kind}, first {Utc(a.FirstOccurredAt)}, last {Utc(a.LastOccurredAt)}, seen {a.OccurrenceCount.ToString(Inv)} time(s), {(a.IsResolved ? "resolved" : "still open")}. Message: {a.ErrorMessage}"))));

        var all = new List<DraftFact>(facts);
        all.AddRange(baseSheet.Facts.Take(Math.Max(0, DraftFactReader.MaxFacts - facts.Count)));
        return new PirFactSheet(new FactSheet(baseSheet.TrainId, baseSheet.TrainTitle, baseSheet.TrainVersion, all, FactSheet.DigestOf(all), baseSheet.ManifestConnected), pir?.Status);
    }

    private static string AfterWords(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind != JsonValueKind.Object) return "";
            var parts = new List<string>();
            foreach (var key in new[] { "status", "outcome", "mode", "reason" })
                if (d.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) parts.Add($"{key} {Line(s)}");
            return parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + ")";
        }
        catch (JsonException) { return ""; }   // an audit row whose JSON is not an object adds no words; the row itself is still on the timeline
    }
}
