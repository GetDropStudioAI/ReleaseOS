using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Drafts;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Drafts;

/// <summary>
/// REOS-188: reads the release data a draft may cite, read-only, in one read pass, as the workspace the person works in (the context's query filters apply). Each source row becomes one fact keyed
/// <c>Kind:id</c>. What it reads: the release, its products, gates, checklist counts, open blockers, known issues, the latest Go/No-Go, the newest runbook runs with their failed steps, the links to Jira and
/// ServiceNow items (the key and sync state only, never a ticket summary: D12), and, for a stakeholder message, the train's message template. It opens no write path and calls no domain service: this class
/// has no way to change a row. Caps keep a draft's input well under the platform's limit.
/// </summary>
public sealed class DraftFactReader(IDbContextFactory<ReleaseDbContext> dbf, IEnumerable<IReleaseManifestSource> manifests)
{
    public const int MaxFacts = 150;
    public const int MaxFactChars = 1000;
    public const int MaxRuns = 5;
    public const int MaxFailedSteps = 20;
    public const int MaxLinks = 30;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Utc(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm", Inv) + " UTC";
    private static string Cut(string s) => s.Length <= MaxFactChars ? s : s[..(MaxFactChars - 1)] + "…";
    private static string Line(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Null when the train is not in the workspace. <paramref name="templateId"/> adds the message template (a stakeholder draft); a template that is not the train's is also null.</summary>
    public async Task<FactSheet?> LoadAsync(string workspaceId, string trainId, string? templateId, CancellationToken ct = default)
    {
        using var _ = WorkspaceScope.Enter(workspaceId);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var train = await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == trainId, ct);
        if (train is null) return null;

        var facts = new List<DraftFact>();
        var window = await db.Set<DeploymentWindows>().AsNoTracking().SingleOrDefaultAsync(w => w.ReleaseTrainId == trainId, ct);
        var products = await db.Set<BundledProducts>().AsNoTracking().Where(p => p.ReleaseTrainId == trainId).OrderBy(p => p.ProductName).ToListAsync(ct);
        var gates = await db.Set<StageGates>().AsNoTracking().Where(g => g.ReleaseTrainId == trainId).OrderBy(g => g.SequenceOrder).ToListAsync(ct);
        var gateIds = gates.Select(g => g.Id).ToList();
        var tasksTotal = await db.Set<ChecklistTasks>().CountAsync(t => gateIds.Contains(t.StageGateId), ct);
        var tasksDone = await db.Set<ChecklistTasks>().CountAsync(t => gateIds.Contains(t.StageGateId) && t.IsCompleted, ct);
        var blockers = await db.Set<Blockers>().AsNoTracking().Where(b => b.ReleaseTrainId == trainId && b.ResolvedAt == null).OrderBy(b => b.RaisedAt).ToListAsync(ct);
        var issues = await db.Set<KnownIssues>().AsNoTracking().Where(k => k.ReleaseTrainId == trainId).OrderBy(k => k.RaisedAt).ToListAsync(ct);
        var decision = await db.Set<GoNoGoDecisions>().AsNoTracking().Where(d => d.ReleaseTrainId == trainId).OrderByDescending(d => d.DecidedAt).ThenByDescending(d => d.Id).FirstOrDefaultAsync(ct);
        var runs = await db.Set<RunbookRuns>().AsNoTracking().Where(r => r.ReleaseTrainId == trainId).OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).Take(MaxRuns).ToListAsync(ct);
        var links = await db.Set<ExternalLinks>().AsNoTracking().Where(l => l.ReleaseTrainId == trainId).OrderBy(l => l.SourceSystem).ThenBy(l => l.ExternalKey).Take(MaxLinks).ToListAsync(ct);

        var certified = gates.Count(g => g.Status is "Certified" or "Waived");
        facts.Add(new($"Train:{train.Id}", Cut(Line(
            $"Release \"{train.Title}\"{(train.ReleaseKey is null ? "" : $" (key {train.ReleaseKey})")}. Status: {train.CurrentStatus}. Risk tier: {train.RiskTier}. Target release date: {train.TargetReleaseDate:yyyy-MM-dd}." +
            (window is null ? " No deployment window is set." : $" Deployment window: {Utc(window.StartsAt)} to {Utc(window.EndsAt)}.") +
            $" Gates certified or waived: {certified} of {gates.Count}. Checklist tasks done: {tasksDone} of {tasksTotal}. Open blockers: {blockers.Count}. Known issues logged: {issues.Count}." +
            (train.ChangeTicketNumber is null ? "" : $" Change ticket: {train.ChangeTicketNumber}.")))));
        foreach (var p in products) facts.Add(new($"Product:{p.Id}", Cut(Line($"Product \"{p.ProductName}\" version {p.VersionTag} (project {p.ProjectCode})."))));
        foreach (var g in gates)
            facts.Add(new($"Gate:{g.Id}", Cut(Line($"Gate {g.SequenceOrder} \"{g.GateName}\" ({g.GateClass}): status {g.Status}, due {g.DueOn:yyyy-MM-dd}" + (g.CertifiedAt is { } c ? $", certified {Utc(c)}." : ".")))));
        if (decision is not null)
            facts.Add(new($"Decision:{decision.Id}", Cut(Line($"Go/No-Go decision: {decision.Decision}, recorded {Utc(decision.DecidedAt)}." + (string.IsNullOrWhiteSpace(decision.Notes) ? "" : $" Notes: {decision.Notes}")))));
        foreach (var b in blockers) facts.Add(new($"Blocker:{b.Id}", Cut(Line($"Open blocker ({b.Severity}): \"{b.Title}\". Raised {Utc(b.RaisedAt)}."))));
        foreach (var k in issues)
            facts.Add(new($"KnownIssue:{k.Id}", Cut(Line($"Known issue ({k.Severity}, {k.Status}): \"{k.Title}\". Workaround: {(string.IsNullOrWhiteSpace(k.Workaround) ? "none recorded" : k.Workaround)}." + (k.ExternalKey is null ? "" : $" Ticket {k.ExternalKey}.")))));

        foreach (var r in runs)
        {
            var execs = await db.Set<StepExecutions>().AsNoTracking().Where(e => e.RunId == r.Id).ToListAsync(ct);
            var total = await db.Set<RunbookSteps>().CountAsync(s => s.ReleaseTrainId == trainId, ct);
            facts.Add(new($"Run:{r.Id}", Cut(Line(
                $"Runbook {r.Mode} run started {Utc(r.StartedAt)}; " + (r.EndedAt is { } e ? $"ended {Utc(e)} with outcome {r.Outcome}." : "still in progress.") +
                $" Steps done: {execs.Count(x => x.Status == "Done")}, failed: {execs.Count(x => x.Status == "Failed")}, skipped: {execs.Count(x => x.Status == "Skipped")} of {total} planned."))));
            var failed = execs.Where(x => x.Status == "Failed").Take(MaxFailedSteps).ToList();
            if (failed.Count == 0) continue;
            var steps = await db.Set<RunbookSteps>().AsNoTracking().Where(s => failed.Select(f => f.StepId).Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
            foreach (var f in failed)
                facts.Add(new($"Step:{f.Id}", Cut(Line($"In the {r.Mode} run started {Utc(r.StartedAt)}, step {steps[f.StepId].StepCode} \"{steps[f.StepId].Title}\" failed{(f.ActualEndAt is { } fe ? $" at {Utc(fe)}" : "")}." + (string.IsNullOrWhiteSpace(f.Note) ? "" : $" Note: {f.Note}")))));
        }
        foreach (var l in links) facts.Add(new($"Link:{l.Id}", Cut(Line($"{l.SourceSystem} item {l.ExternalKey} is linked to this release's {l.EntityType} (sync state {l.SyncState})."))));

        var manifestConnected = false;
        foreach (var m in manifests)
        {
            var read = await m.ReadAsync(workspaceId, trainId, ct);
            manifestConnected = true;
            facts.AddRange(read.Where(f => f.Key.StartsWith("Manifest:", StringComparison.Ordinal)).Select(f => f with { Text = Cut(Line(f.Text)) }));
        }

        if (templateId is not null)
        {
            var t = await db.Set<CommTemplates>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == templateId && x.ReleaseTrainId == trainId, ct);
            if (t is null) return null;
            facts.Add(new($"Template:{t.Id}", Cut(Line($"Message template for audience \"{t.Audience}\" ({t.TemplateType}). Subject: {t.SubjectLine}. Body: {t.MarkdownBody}"))));
        }

        facts = [.. facts.Take(MaxFacts)];
        return new FactSheet(train.Id, train.Title, train.Version, facts, FactSheet.DigestOf(facts), manifestConnected);
    }
}
