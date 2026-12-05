using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Drafts;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Runbooks;

/// <summary>
/// REOS-191: reads what a runbook draft may cite, read-only, as the workspace the person works in (the context's query filters apply, so another workspace's runbooks are never seen). Each source row becomes one fact
/// keyed <c>Kind:id</c>: the release (<c>Train</c>), the steps of the template it was made from (<c>TemplateStep</c>), and up to <see cref="MaxPastReleases"/> similar completed releases of the same workspace (the same
/// template, else the same release type, else the newest completed ones) with their runbook steps (<c>PastStep</c>), live run results (<c>PastRun</c>) and failed steps (<c>PastFailure</c>). Only plan rows and run
/// outcomes: no ticket text (D12). It has no way to change a row.
/// </summary>
public sealed class RunbookDraftFactReader(IDbContextFactory<ReleaseDbContext> dbf)
{
    public const int MaxFacts = 150, MaxFactChars = 800, MaxPastReleases = 3, MaxStepsPerRelease = 25, MaxTemplateSteps = 60;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string Cut(string s) => s.Length <= MaxFactChars ? s : s[..(MaxFactChars - 1)] + "…";
    private static string Line(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    private static string Utc(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm", Inv) + " UTC";

    public async Task<FactSheet?> LoadAsync(string workspaceId, string trainId, CancellationToken ct = default)
    {
        using var _ = WorkspaceScope.Enter(workspaceId);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var train = await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == trainId, ct);
        if (train is null) return null;
        var window = await db.Set<DeploymentWindows>().AsNoTracking().SingleOrDefaultAsync(w => w.ReleaseTrainId == trainId, ct);
        var template = train.TemplateId is null ? null : await db.Set<TrainTemplates>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == train.TemplateId, ct);
        var products = await db.Set<BundledProducts>().AsNoTracking().CountAsync(p => p.ReleaseTrainId == trainId, ct);

        var facts = new List<DraftFact>
        {
            new($"Train:{train.Id}", Cut(Line($"Release \"{train.Title}\"{(train.ReleaseKey is null ? "" : $" (key {train.ReleaseKey})")}. Status: {train.CurrentStatus}. Risk tier: {train.RiskTier}. Target release date: {train.TargetReleaseDate:yyyy-MM-dd}." +
                (window is null ? " No deployment window is set." : $" Deployment window: {Utc(window.StartsAt)} to {Utc(window.EndsAt)}.") + $" Bundled products: {products}." +
                (template is null ? " It was not made from a template." : $" Made from the template \"{template.Name}\"."))))
        };

        if (template is not null)
            foreach (var s in await db.Set<TemplateSteps>().AsNoTracking().Where(s => s.TemplateId == template.Id).OrderBy(s => s.OffsetMinutes).ThenBy(s => s.StepCode).Take(MaxTemplateSteps).ToListAsync(ct))
                facts.Add(new($"TemplateStep:{s.Id}", Cut(Line($"Template step {s.StepCode} ({s.Section}) \"{s.Title}\": starts {s.OffsetMinutes} minutes from the deployment window start, lasts {s.PlannedDurationMin} minutes."))));

        var past = db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.Id != trainId && t.CurrentStatus == "Complete" && db.Set<RunbookSteps>().Any(s => s.ReleaseTrainId == t.Id));
        var similar = train.TemplateId is not null ? past.Where(t => t.TemplateId == train.TemplateId) : train.ReleaseTypeId is not null ? past.Where(t => t.ReleaseTypeId == train.ReleaseTypeId) : past;
        var chosen = await similar.OrderByDescending(t => t.TargetReleaseDate).ThenByDescending(t => t.Id).Take(MaxPastReleases).ToListAsync(ct);
        foreach (var p in chosen)
        {
            var pw = await db.Set<DeploymentWindows>().AsNoTracking().SingleOrDefaultAsync(w => w.ReleaseTrainId == p.Id, ct);
            var steps = await db.Set<RunbookSteps>().AsNoTracking().Where(s => s.ReleaseTrainId == p.Id).OrderBy(s => s.PlannedStartAt).ThenBy(s => s.StepCode).Take(MaxStepsPerRelease).ToListAsync(ct);
            var origin = pw?.StartsAt ?? steps.Min(s => s.PlannedStartAt);
            facts.Add(new($"PastRelease:{p.Id}", Cut(Line($"Earlier release \"{p.Title}\" (target {p.TargetReleaseDate:yyyy-MM-dd}) closed as {p.CloseCode}; its runbook had {steps.Count} steps."))));
            foreach (var s in steps)
                facts.Add(new($"PastStep:{s.Id}", Cut(Line($"In the earlier release \"{p.Title}\", step {s.StepCode} ({s.Section}) \"{s.Title}\" started {(int)(s.PlannedStartAt - origin).TotalMinutes} minutes from the deployment window start and lasted {s.PlannedDurationMin} minutes." +
                    (string.IsNullOrWhiteSpace(s.Instructions) ? "" : $" Instructions: {s.Instructions}")))));
            var live = await db.Set<RunbookRuns>().AsNoTracking().Where(r => r.ReleaseTrainId == p.Id && r.Mode == "Live").OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
            if (live is null) continue;
            var execs = await db.Set<StepExecutions>().AsNoTracking().Where(e => e.RunId == live.Id).ToListAsync(ct);
            facts.Add(new($"PastRun:{live.Id}", Cut(Line($"The live run of the earlier release \"{p.Title}\" started {Utc(live.StartedAt)} and " + (live.EndedAt is null ? "was not finished." : $"ended with outcome {live.Outcome}.") +
                $" Steps done: {execs.Count(e => e.Status == "Done")}, failed: {execs.Count(e => e.Status == "Failed")}, skipped: {execs.Count(e => e.Status == "Skipped")}."))));
            var failedIds = execs.Where(e => e.Status == "Failed").Take(10).ToList();
            var failedSteps = failedIds.Count == 0 ? [] : await db.Set<RunbookSteps>().AsNoTracking().Where(s => failedIds.Select(f => f.StepId).Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
            foreach (var f in failedIds)
                facts.Add(new($"PastFailure:{f.Id}", Cut(Line($"In that live run step {failedSteps[f.StepId].StepCode} \"{failedSteps[f.StepId].Title}\" failed." + (string.IsNullOrWhiteSpace(f.Note) ? "" : $" Note: {f.Note}")))));
        }

        facts = [.. facts.Take(MaxFacts)];
        return new FactSheet(train.Id, train.Title, train.Version, facts, FactSheet.DigestOf(facts), ManifestConnected: false);
    }
}
