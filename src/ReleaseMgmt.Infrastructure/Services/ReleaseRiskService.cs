using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>REOS-187: reads the <c>Ai:RiskScore:*</c> keys. A value outside its range stops the start rather than being guessed (rule 8).</summary>
public static class ReleaseRiskConfig
{
    public static ReleaseRiskOptions From(IConfiguration c)
    {
        var d = new ReleaseRiskOptions();
        int Read(string name, int fallback, int min, int max)
        {
            var text = c[$"{ReleaseRiskOptions.Section}:{name}"];
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            return int.TryParse(text, out var v) && v >= min && v <= max ? v : throw new InvalidOperationException($"{ReleaseRiskOptions.Section}:{name} must be a whole number from {min} to {max}, not \"{text}\"");
        }
        var o = new ReleaseRiskOptions
        {
            NearFreezeHours = Read(nameof(ReleaseRiskOptions.NearFreezeHours), d.NearFreezeHours, 1, 10000),
            PriorFailureLookbackDays = Read(nameof(ReleaseRiskOptions.PriorFailureLookbackDays), d.PriorFailureLookbackDays, 1, 3650),
            MinHistory = Read(nameof(ReleaseRiskOptions.MinHistory), d.MinHistory, 1, 10000),
            HistoryHighRatePercent = Read(nameof(ReleaseRiskOptions.HistoryHighRatePercent), d.HistoryHighRatePercent, 1, 100),
            HistoryMediumRatePercent = Read(nameof(ReleaseRiskOptions.HistoryMediumRatePercent), d.HistoryMediumRatePercent, 1, 100),
        };
        if (o.HistoryMediumRatePercent > o.HistoryHighRatePercent) throw new InvalidOperationException($"{ReleaseRiskOptions.Section}:HistoryMediumRatePercent cannot be above HistoryHighRatePercent");
        return o;
    }
}

/// <summary>
/// REOS-187 (D58): the release risk score. It gathers the stored inputs (the same readiness guards as Advance, gate due dates and the baseline, waivers, freeze windows, the rollback attestation, prior failures on the same
/// services, the version chain, and closed releases of the same tier), hands them to the pure rules (<see cref="ReleaseRiskRules"/>) and returns the factor list. It reads and never changes a release. The only write is
/// <see cref="RecordSnapshotAsync"/>: one audit row saying what the score was, so the accuracy report can compare it with what happened. This class is deliberately not AI code: it reads the tables so the AI code never has to.
/// </summary>
public sealed class ReleaseRiskService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IReadinessService readiness, AdvisoryService advisories, DisplayClock display,
    ReleaseRiskOptions options, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime), IReleaseRisk
{
    private static readonly string[] Open = ["Planning", "Gated", "Executing"];
    private static readonly string[] HopAfter = ["Gated", "Executing", "Complete"];

    public async Task<ServiceResult<ReleaseRiskView>> GetAsync(string trainId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var t = await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == trainId, ct);
        if (t is null) return ServiceResult<ReleaseRiskView>.NotFound("release");
        if (!Open.Contains(t.CurrentStatus) || t.ArchivedAt is not null)
            return ServiceResult<ReleaseRiskView>.Ok(new(t.Id, t.Title, t.CurrentStatus, false, null, null, ReleaseRiskRules.LevelRuleText, ReleaseRiskRules.RulesVersion, Now, "", [], "",
                ReleaseRiskRules.Advisory, t.ArchivedAt is not null ? "This release is archived, so it is no longer scored." : $"This release is {t.CurrentStatus}, so it is no longer scored.") { WorkspaceId = t.WorkspaceId });
        var (view, _, _) = await BuildAsync(db, t, ct);
        return ServiceResult<ReleaseRiskView>.Ok(view);
    }

    public async Task<ServiceResult<ReleaseRiskComputation>> ComputationAsync(string trainId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var t = await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == trainId, ct);
        if (t is null) return ServiceResult<ReleaseRiskComputation>.NotFound("release");
        if (!Open.Contains(t.CurrentStatus) || t.ArchivedAt is not null)
            return ServiceResult<ReleaseRiskComputation>.Fail(new GuardFailure(RiskGuards.RiskNotScored, t.ArchivedAt is not null ? "This release is archived, so it is no longer scored" : $"This release is {t.CurrentStatus}, so it is no longer scored"));
        var (view, input, _) = await BuildAsync(db, t, ct);
        return ServiceResult<ReleaseRiskComputation>.Ok(new(view, input, ReleaseRiskRules.Canonicalise(input), ReleaseRiskRules.Catalogue(options)));
    }

    private async Task<(ReleaseRiskView View, ReleaseRiskInput Input, ReleaseRiskAssessment Assessment)> BuildAsync(ReleaseDbContext db, ReleaseTrains t, CancellationToken ct)
    {
        var ws = t.WorkspaceId;
        var now = Now;
        var today = display.LocalDate(now);
        var from = Array.IndexOf(Open, t.CurrentStatus);
        var nextHop = HopAfter[from];

        // 1. Readiness for the next move only: the same guards Advance runs.
        var ready = await readiness.GetAsync(t.Id, nextHop, ct);
        var blockers = ready.IsOk ? ready.Value!.Blockers.Select(b => new RiskBlockerInput(b.Hop, b.Failure.Guard, b.Failure.Message)).ToList()
            : throw new InvalidOperationException($"Readiness could not be read for release {t.Id}: {string.Join("; ", ready.Failures.Select(f => f.Message))}");

        // 2. Gates, the baseline, waivers.
        var gates = await db.Set<StageGates>().AsNoTracking().Where(g => g.ReleaseTrainId == t.Id).OrderBy(g => g.SequenceOrder).ToListAsync(ct);
        var baseline = await db.Set<Baselines>().AsNoTracking().SingleOrDefaultAsync(b => b.ReleaseTrainId == t.Id, ct);
        var baseDue = baseline is null ? [] : BaselineDueDates(baseline.SnapshotJson);
        var gateInputs = gates.Select(g => new RiskGateInput(g.Id, g.GateName, g.Status, g.DueOn, baseDue.TryGetValue(g.GateName, out var b) ? b : null)).ToList();
        var gateIds = gates.Select(g => g.Id).ToList();
        var gateNames = gates.ToDictionary(g => g.Id, g => g.GateName);
        var waivers = (await db.Set<GateWaivers>().AsNoTracking().Where(w => gateIds.Contains(w.StageGateId)).OrderBy(w => w.RequestedAt).ToListAsync(ct))
            .Where(w => w.DeclinedAt is null)
            .Select(w => new RiskWaiverInput(w.Id, w.StageGateId, gateNames[w.StageGateId], w.ApprovedAt is null ? "Pending" : "Approved")).ToList();

        // 3. Freeze windows that cover this release's products, near its deployment window.
        var products = await db.Set<BundledProducts>().AsNoTracking().Where(p => p.ReleaseTrainId == t.Id).Select(p => new { p.ProductName, p.CatalogServiceId }).ToListAsync(ct);
        var window = await db.Set<DeploymentWindows>().AsNoTracking().SingleOrDefaultAsync(w => w.ReleaseTrainId == t.Id, ct);
        var freezes = new List<RiskFreezeInput>();
        if (window is not null)
        {
            var near = TimeSpan.FromHours(options.NearFreezeHours);
            var lo = window.StartsAt - near; var hi = window.EndsAt + near;
            var windows = await db.Set<FreezeWindows>().AsNoTracking().Where(f => f.WorkspaceId == ws && f.StartsAt < hi && f.EndsAt > lo).OrderBy(f => f.StartsAt).ThenBy(f => f.Id).ToListAsync(ct);
            foreach (var f in windows)
                if (f.ProductPattern is null || await db.Set<BundledProducts>().AnyAsync(p => p.ReleaseTrainId == t.Id && EF.Functions.Glob(p.ProductName, f.ProductPattern), ct))
                    freezes.Add(new RiskFreezeInput(f.Id, f.Name, f.Kind, f.StartsAt, f.EndsAt));
        }

        // 4. Prior failures on a service this release ships.
        var failures = new List<RiskPriorFailureInput>();
        var services = products.Select(p => p.CatalogServiceId).OfType<string>().Distinct().ToList();
        if (services.Count > 0)
        {
            var since = now.AddDays(-options.PriorFailureLookbackDays);
            var others = await db.Set<ReleaseTrains>().AsNoTracking().Where(o => o.Id != t.Id && (o.CloseCode == "Unsuccessful" || o.CurrentStatus == "Aborted"))
                .Select(o => new { o.Id, o.Title, o.CurrentStatus, At = o.ActualEndAt ?? o.LastChangedAt ?? o.CreatedAt }).ToListAsync(ct);
            foreach (var o in others.Where(x => x.At >= since).OrderBy(x => x.At).ThenBy(x => x.Id))
            {
                var shared = await db.Set<BundledProducts>().AsNoTracking().Where(p => p.ReleaseTrainId == o.Id && p.CatalogServiceId != null && services.Contains(p.CatalogServiceId))
                    .Join(db.Set<CatalogServices>().AsNoTracking(), p => p.CatalogServiceId, sv => sv.Id, (p, sv) => sv.Name).OrderBy(n => n).FirstOrDefaultAsync(ct);
                if (shared is not null) failures.Add(new RiskPriorFailureInput(o.Id, o.Title, shared, o.CurrentStatus == "Aborted" ? "Aborted" : "Unsuccessful", o.At));
            }
        }

        // 5. The version chain.
        RiskChainInput? chain = null;
        if (t.ReleaseVersionId is not null && (await advisories.VersionWarningsAsync(db, [t.ReleaseVersionId], ct)).TryGetValue(t.Id, out var w))
            chain = new RiskChainInput(w.AfterTrainId, w.Message, w.ShortByDays);

        // 6. History: closed releases of the same risk tier.
        var closed = await db.Set<ReleaseTrains>().AsNoTracking().Where(o => o.Id != t.Id && o.RiskTier == t.RiskTier && (o.CurrentStatus == "Complete" || o.CurrentStatus == "Aborted"))
            .Select(o => new { o.CurrentStatus, o.CloseCode }).ToListAsync(ct);
        var history = new RiskHistoryInput(t.RiskTier, closed.Count, closed.Count(o => o.CurrentStatus == "Aborted" || o.CloseCode == "Unsuccessful"));

        var input = new ReleaseRiskInput(t.Id, t.Title, t.CurrentStatus, t.RiskTier, today, t.TargetReleaseDate, baseline?.PlannedReleaseDate, nextHop, blockers, gateInputs, waivers,
            window?.StartsAt, window?.EndsAt, freezes, t.RollbackRehearsedAt is not null, t.RollbackRehearsedAt, failures, chain, history);
        var a = ReleaseRiskRules.Assess(input, options);
        var view = new ReleaseRiskView(t.Id, t.Title, t.CurrentStatus, true, a.Level, a.Score, a.LevelRule, a.RulesVersion, now, ReleaseRiskRules.Hash(input, options), a.Factors, a.HistoryNote, ReleaseRiskRules.Advisory) { WorkspaceId = ws };
        return (view, input, a);
    }

    /// <summary>Gate name to due date in the baseline captured at code freeze. The snapshot is written by the capture trigger (<c>{gates:[{name,dueOn}]}</c>); a snapshot of another shape is an error, not an empty list.</summary>
    private static Dictionary<string, DateOnly> BaselineDueDates(string snapshotJson)
    {
        using var doc = JsonDocument.Parse(snapshotJson);
        var result = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        if (!doc.RootElement.TryGetProperty("gates", out var gates) || gates.ValueKind != JsonValueKind.Array) return result;
        foreach (var g in gates.EnumerateArray())
            if (g.TryGetProperty("name", out var n) && g.TryGetProperty("dueOn", out var d) && n.GetString() is { } name && DateOnly.TryParse(d.GetString(), out var due)) result[name] = due;
        return result;
    }

    // ---- accuracy ---------------------------------------------------------------------------------------------------------------------

    public async Task RecordSnapshotAsync(ReleaseRiskView view, string? aiActionId, Actor actor, CancellationToken ct = default)
    {
        if (!view.Scored || view.Level is null || view.Score is null) return;   // a closed release has no score to record
        var result = await RunAsync<bool>(async db =>
        {
            Audit(db, actor, view.TrainId, SnapshotEntity, view.TrainId, SnapshotAction, null, new { level = view.Level, score = view.Score, rulesVersion = view.RulesVersion, inputHash = view.InputHash, aiActionId,
                factors = view.Factors.Where(f => f.Applied).Select(f => new { f.Rule, f.Points }) });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!result.IsOk) throw new InvalidOperationException("The risk score snapshot could not be recorded: " + string.Join("; ", result.Failures.Select(f => f.Message)));
    }

    public const string SnapshotEntity = "RiskScore", SnapshotAction = "Scored";

    private sealed record Stored(string Level, int Score, string RulesVersion);

    public async Task<RiskAccuracyReport> AccuracyAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var ws = Memberships.WorkspaceOf(db);
        var rows = await db.Set<AuditEvents>().AsNoTracking().Where(a => a.WorkspaceId == ws && a.EntityType == SnapshotEntity && a.Action == SnapshotAction && a.ReleaseTrainId != null && a.AfterJson != null)
            .OrderBy(a => a.Id).Select(a => new { a.ReleaseTrainId, a.OccurredAt, a.AfterJson }).ToListAsync(ct);
        var snaps = new List<RiskSnapshotPoint>();
        foreach (var r in rows)
        {
            var s = JsonSerializer.Deserialize<Stored>(r.AfterJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException("A risk score audit row has no content");
            snaps.Add(new(r.ReleaseTrainId!, r.OccurredAt, s.Level, s.Score, s.RulesVersion));
        }
        var closed = (await db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.CurrentStatus == "Complete" || t.CurrentStatus == "Aborted")
            .Select(t => new { t.Id, t.Title, t.CurrentStatus, t.CloseCode, At = t.ActualEndAt ?? t.LastChangedAt ?? t.UpdatedAt }).ToListAsync(ct))
            .Select(t => new RiskOutcome(t.Id, t.Title, t.At, t.CurrentStatus == "Aborted" ? "Aborted" : t.CloseCode ?? "Successful")).ToList();
        return RiskAccuracy.Build(snaps, closed, Now);
    }
}
