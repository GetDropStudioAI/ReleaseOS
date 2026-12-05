using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Drafts;

/// <summary>
/// REOS-192 (D58): reads the held and closed post-implementation reviews of the person's workspace and hands their text to <see cref="PirClusterer"/>. It reads through the context's query filters inside
/// <see cref="WorkspaceScope"/>, so a person only ever gets patterns from reviews of releases in their own workspace (the same rows <c>GET /trains/{id}/pir</c> shows them). No model is called and nothing is written.
/// The minimum number of reviews behind a pattern is <c>Pir:ClusterMinReviews</c> (default 3, 2 to 50; anything else is an error, never a silent default).
/// </summary>
public sealed class PirClusterService(IDbContextFactory<ReleaseDbContext> dbf, IConfiguration config, TimeProvider time)
{
    public const int MaxReviews = 500;
    private static readonly string[] Reviewed = ["Held", "Closed"];

    public int MinReviews
    {
        get
        {
            var raw = config["Pir:ClusterMinReviews"];
            if (string.IsNullOrWhiteSpace(raw)) return PirClusterRules.DefaultMinReviews;
            if (int.TryParse(raw, out var n) && n is >= PirClusterRules.MinAllowed and <= PirClusterRules.MaxAllowed) return n;
            throw new InvalidOperationException($"Pir:ClusterMinReviews '{raw}' must be a whole number from {PirClusterRules.MinAllowed} to {PirClusterRules.MaxAllowed}");
        }
    }

    public async Task<PirClusterResult> GetAsync(string workspaceId, CancellationToken ct = default)
    {
        var min = MinReviews;
        using var _ = WorkspaceScope.Enter(workspaceId);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var pirs = await db.Set<PostImplementationReviews>().AsNoTracking().Where(p => Reviewed.Contains(p.Status)).OrderByDescending(p => p.Id).Take(MaxReviews).ToListAsync(ct);
        var trainIds = pirs.Select(p => p.ReleaseTrainId).ToList();
        var pirIds = pirs.Select(p => p.Id).ToList();
        var trains = await db.Set<ReleaseTrains>().AsNoTracking().Where(t => trainIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Title, ct);
        var actions = (await db.Set<PirActions>().AsNoTracking().Where(a => pirIds.Contains(a.PirId)).ToListAsync(ct)).ToLookup(a => a.PirId);
        var blockers = (await db.Set<Blockers>().AsNoTracking().Where(b => trainIds.Contains(b.ReleaseTrainId)).ToListAsync(ct)).ToLookup(b => b.ReleaseTrainId);
        var issues = (await db.Set<KnownIssues>().AsNoTracking().Where(k => trainIds.Contains(k.ReleaseTrainId)).ToListAsync(ct)).ToLookup(k => k.ReleaseTrainId);
        var alerts = (await db.Set<SyncAlerts>().AsNoTracking().Where(a => a.ReleaseTrainId != null && trainIds.Contains(a.ReleaseTrainId)).ToListAsync(ct)).ToLookup(a => a.ReleaseTrainId!);
        var runs = await db.Set<RunbookRuns>().AsNoTracking().Where(r => trainIds.Contains(r.ReleaseTrainId)).Select(r => new { r.Id, r.ReleaseTrainId }).ToListAsync(ct);
        var runIds = runs.Select(r => r.Id).ToList();
        var failed = await db.Set<StepExecutions>().AsNoTracking().Where(e => runIds.Contains(e.RunId) && e.Status == "Failed").ToListAsync(ct);
        var stepIds = failed.Select(f => f.StepId).Distinct().ToList();
        var steps = await db.Set<RunbookSteps>().AsNoTracking().Where(s => stepIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var trainOfRun = runs.ToDictionary(r => r.Id, r => r.ReleaseTrainId);
        var failedByTrain = failed.ToLookup(f => trainOfRun[f.RunId]);

        var inputs = new List<PirClusterInput>();
        foreach (var p in pirs)
        {
            var fields = new List<PirField>();
            if (!string.IsNullOrWhiteSpace(p.Summary)) fields.Add(new(PirClusterRules.FieldSummary, p.Summary));
            fields.AddRange(actions[p.Id].OrderBy(a => a.Id).Select(a => new PirField(PirClusterRules.FieldAction, a.Text)));
            fields.AddRange(failedByTrain[p.ReleaseTrainId].OrderBy(f => f.Id).Select(f => new PirField(PirClusterRules.FieldStep, $"{steps[f.StepId].Title}. {f.Note}")));
            fields.AddRange(blockers[p.ReleaseTrainId].OrderBy(b => b.Id).Select(b => new PirField(PirClusterRules.FieldBlocker, b.Title)));
            fields.AddRange(issues[p.ReleaseTrainId].OrderBy(k => k.Id).Select(k => new PirField(PirClusterRules.FieldIssue, k.Title)));
            fields.AddRange(alerts[p.ReleaseTrainId].OrderBy(a => a.Id).Select(a => new PirField(PirClusterRules.FieldAlert, $"{a.SourceSystem} {a.Kind}")));
            inputs.Add(new(p.Id, p.ReleaseTrainId, trains.GetValueOrDefault(p.ReleaseTrainId, p.ReleaseTrainId), p.Status, p.RequiredReason, $"/trains/{Uri.EscapeDataString(p.ReleaseTrainId)}", fields));
        }
        return PirClusterer.Build(inputs, min, time.GetUtcNow().UtcDateTime);
    }
}
