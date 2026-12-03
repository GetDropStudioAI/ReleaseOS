using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Mcp;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Analytics;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Mcp;

/// <summary>Helpers the tools share: schema builders, argument readers, and the caps every tool obeys.</summary>
public static class ToolKit
{
    public const int DefaultLimit = 25, MaxLimit = 50, MaxCalendarRecords = 60, MaxMetricChars = 3000;
    public static readonly string[] ReadRoles = Roles.All;   // the same roles Policies.Read admits: every signed-in role
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    public static JsonObject Str(string description, int maxLength = 100, params string[] allowed)
    {
        var o = new JsonObject { ["type"] = "string", ["description"] = description, ["maxLength"] = maxLength };
        if (allowed.Length > 0) o["enum"] = new JsonArray([.. allowed.Select(a => (JsonNode?)a)]);
        return o;
    }

    public static JsonObject Int(string description, int min, int max) => new() { ["type"] = "integer", ["description"] = description, ["minimum"] = min, ["maximum"] = max };

    public static JsonObject Schema(JsonObject? props = null, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = props ?? new JsonObject(),
        ["required"] = new JsonArray([.. required.Select(r => (JsonNode?)r)]),
        ["additionalProperties"] = false,
    };

    public static string? S(JsonObject a, string key) => a[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
    public static int Limit(JsonObject a) => a["limit"] is JsonValue v && v.TryGetValue<int>(out var i) ? i : DefaultLimit;

    public static DateOnly Date(string? text, string name, DateOnly fallback)
    {
        if (text is null) return fallback;
        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) throw new ReadToolException(ReadToolOutcome.InvalidArguments, $"'{name}' is a date such as 2026-12-31");
        return d;
    }

    public static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string Name(ReleaseTrains t) => string.IsNullOrWhiteSpace(t.ReleaseKey) ? $"'{t.Title}'" : $"{t.ReleaseKey} '{t.Title}'";
    public static JsonObject Obj(object o) => JsonSerializer.SerializeToNode(o, Camel)!.AsObject();
}

/// <summary>list_releases: the open releases (or one status), soonest target first.</summary>
public sealed class ListReleasesTool(IDbContextFactory<ReleaseDbContext> dbf) : IReadTool
{
    private static readonly string[] Open = ["Planning", "Gated", "Executing"];
    public ReadToolSpec Spec { get; } = new("list_releases", "List releases in the workspace: those open (Planning, Gated, Executing) unless a status is given, soonest target date first.",
        ToolKit.Schema(new JsonObject { ["status"] = ToolKit.Str("Only releases in this status.", 20, "Planning", "Gated", "Executing", "Complete", "Aborted"), ["limit"] = ToolKit.Int("How many to return, 1 to 50; default 25.", 1, ToolKit.MaxLimit) }), ToolKit.ReadRoles);

    public async Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct)
    {
        var status = ToolKit.S(args, "status");
        var limit = ToolKit.Limit(args);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var q = db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.WorkspaceId == caller.WorkspaceId && t.ArchivedAt == null);
        q = status is null ? q.Where(t => Open.Contains(t.CurrentStatus)) : q.Where(t => t.CurrentStatus == status);
        var rows = await q.OrderBy(t => t.TargetReleaseDate).ThenBy(t => t.Title).Take(limit + 1).ToListAsync(ct);
        var more = rows.Count > limit;
        var records = rows.Take(limit).Select(t => new ReadRecord("Release", t.Id, ToolKit.Name(t),
            $"{ToolKit.Name(t)} is {t.CurrentStatus}, risk tier {t.RiskTier}, target release date {ToolKit.Day(t.TargetReleaseDate)}.",
            ToolKit.Obj(new { id = t.Id, key = t.ReleaseKey, title = t.Title, status = t.CurrentStatus, riskTier = t.RiskTier, targetReleaseDate = ToolKit.Day(t.TargetReleaseDate) }))).ToList();
        return new(records, more, more ? $"More releases exist than the {limit} returned." : null);
    }
}

/// <summary>get_release: one release, its gates, and what stands between it and Executing (the readiness blockers).</summary>
public sealed class GetReleaseTool(IDbContextFactory<ReleaseDbContext> dbf, IReadinessService readiness) : IReadTool
{
    public ReadToolSpec Spec { get; } = new("get_release", "One release with its gates and the readiness blockers (what stands between it and Executing).",
        ToolKit.Schema(new JsonObject { ["id"] = ToolKit.Str("The release id.", 64) }, "id"), ToolKit.ReadRoles);

    public async Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct)
    {
        var id = ToolKit.S(args, "id") ?? throw new ReadToolException(ReadToolOutcome.InvalidArguments, "'id' is required");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var t = await db.Set<ReleaseTrains>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.WorkspaceId == caller.WorkspaceId, ct)
            ?? throw new ReadToolException(ReadToolOutcome.NotFound, "There is no release with that id in this workspace");
        var gates = await db.Set<StageGates>().AsNoTracking().Where(g => g.ReleaseTrainId == id).OrderBy(g => g.SequenceOrder).ToListAsync(ct);
        var gateIds = gates.Select(g => g.Id).ToList();
        var tasks = (await db.Set<ChecklistTasks>().AsNoTracking().Where(k => gateIds.Contains(k.StageGateId)).Select(k => new { k.StageGateId, k.IsCompleted }).ToListAsync(ct)).ToLookup(k => k.StageGateId);
        var records = new List<ReadRecord>
        {
            new("Release", t.Id, ToolKit.Name(t), $"{ToolKit.Name(t)} is {t.CurrentStatus}, risk tier {t.RiskTier}, target release date {ToolKit.Day(t.TargetReleaseDate)}" +
                (t.CloseCode is null ? "." : $", closed with code {t.CloseCode}."),
                ToolKit.Obj(new { id = t.Id, key = t.ReleaseKey, title = t.Title, status = t.CurrentStatus, riskTier = t.RiskTier, targetReleaseDate = ToolKit.Day(t.TargetReleaseDate), rollbackRehearsed = t.RollbackRehearsedAt != null })),
        };
        foreach (var g in gates)
        {
            var done = tasks[g.Id].Count(k => k.IsCompleted);
            var total = tasks[g.Id].Count();
            records.Add(new("Gate", g.Id, $"{g.GateName} ({ToolKit.Name(t)})", $"Gate '{g.GateName}' of {ToolKit.Name(t)} is {g.Status}, class {g.GateClass}, due {ToolKit.Day(g.DueOn)}, required before {g.RequiredBeforeStatus}; {done} of {total} tasks done.",
                ToolKit.Obj(new { id = g.Id, trainId = t.Id, name = g.GateName, @class = g.GateClass, status = g.Status, dueOn = ToolKit.Day(g.DueOn), requiredBeforeStatus = g.RequiredBeforeStatus, tasksDone = done, tasksTotal = total })));
        }
        if (t.CurrentStatus is "Planning" or "Gated" or "Executing")
        {
            var r = await readiness.GetAsync(id, "Executing", ct);
            if (r.IsOk && r.Value is { } v)
            {
                var text = v.Ready ? $"Nothing stands between {ToolKit.Name(t)} and Executing."
                    : $"Between {ToolKit.Name(t)} and Executing: " + string.Join(" ", v.Blockers.Take(20).Select(b => $"[{b.Hop}] {b.Failure.Message}"));
                records.Add(new("Readiness", t.Id, $"Readiness of {ToolKit.Name(t)}", text, ToolKit.Obj(new { trainId = t.Id, target = v.Target, ready = v.Ready, blockers = v.Blockers.Take(20).Select(b => new { hop = b.Hop, guard = b.Failure.Guard, message = b.Failure.Message }) })));
            }
        }
        return new(records);
    }
}

/// <summary>get_gate: one gate with its checklist state and certifier.</summary>
public sealed class GetGateTool(IDbContextFactory<ReleaseDbContext> dbf) : IReadTool
{
    public ReadToolSpec Spec { get; } = new("get_gate", "One gate with its checklist tasks and who certified it.", ToolKit.Schema(new JsonObject { ["id"] = ToolKit.Str("The gate id.", 64) }, "id"), ToolKit.ReadRoles);

    public async Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct)
    {
        var id = ToolKit.S(args, "id") ?? throw new ReadToolException(ReadToolOutcome.InvalidArguments, "'id' is required");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var g = await db.Set<StageGates>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        var t = g is null ? null : await db.Set<ReleaseTrains>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == g.ReleaseTrainId && x.WorkspaceId == caller.WorkspaceId, ct);
        if (g is null || t is null) throw new ReadToolException(ReadToolOutcome.NotFound, "There is no gate with that id in this workspace");
        var tasks = await db.Set<ChecklistTasks>().AsNoTracking().Where(k => k.StageGateId == id).OrderBy(k => k.SequenceOrder).Take(50).ToListAsync(ct);
        var by = g.CertifiedByUserId is null ? null : (await db.Set<Users>().AsNoTracking().Where(u => u.Id == g.CertifiedByUserId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct));
        var done = tasks.Count(k => k.IsCompleted);
        var text = $"Gate '{g.GateName}' of {ToolKit.Name(t)} is {g.Status}, class {g.GateClass}, due {ToolKit.Day(g.DueOn)}, required before {g.RequiredBeforeStatus}; {done} of {tasks.Count} tasks done" +
                   (by is null ? "." : $"; certified by {by}.");
        var rec = new ReadRecord("Gate", g.Id, $"{g.GateName} ({ToolKit.Name(t)})", text,
            ToolKit.Obj(new { id = g.Id, trainId = t.Id, name = g.GateName, @class = g.GateClass, status = g.Status, dueOn = ToolKit.Day(g.DueOn), certifiedBy = by, tasks = tasks.Select(k => new { id = k.Id, description = k.TaskDescription, done = k.IsCompleted }) }));
        return new([rec], tasks.Count == 50);
    }
}

/// <summary>get_release_risk: the computed risk score and its factors (the rules' numbers; never a model's).</summary>
public sealed class GetReleaseRiskTool(IReleaseRisk risk) : IReadTool
{
    public ReadToolSpec Spec { get; } = new("get_release_risk", "The computed risk level and score of one release with the factors that add to it. Computed by rules, not by a model.",
        ToolKit.Schema(new JsonObject { ["id"] = ToolKit.Str("The release id.", 64) }, "id"), ToolKit.ReadRoles);

    public async Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct)
    {
        var id = ToolKit.S(args, "id") ?? throw new ReadToolException(ReadToolOutcome.InvalidArguments, "'id' is required");
        var r = await risk.GetAsync(id, ct);
        if (!r.IsOk || r.Value is not { } v || !string.Equals(v.WorkspaceId, caller.WorkspaceId, StringComparison.Ordinal)) throw new ReadToolException(ReadToolOutcome.NotFound, "There is no release with that id in this workspace");
        if (!v.Scored) return new([new("RiskScore", v.TrainId, $"Risk of '{v.Title}'", v.Message ?? "This release is no longer scored.")]);
        var applied = v.Factors.Where(f => f.Applied).ToList();
        var text = $"Risk of '{v.Title}': level {v.Level}, score {v.Score} (rules {v.RulesVersion}). " + (applied.Count == 0 ? "No factor applies." : string.Join(" ", applied.Select(f => $"{f.Label} ({f.Points} of {f.MaxPoints}): {f.Why}")));
        return new([new("RiskScore", v.TrainId, $"Risk of '{v.Title}'", text, ToolKit.Obj(new { trainId = v.TrainId, level = v.Level, score = v.Score, rulesVersion = v.RulesVersion, factors = v.Factors.Select(f => new { f.Rule, f.Label, f.Applied, f.Points, f.MaxPoints, f.Why }) }))]);
    }
}

/// <summary>list_approval_requests: environment approvals, pending first.</summary>
public sealed class ListApprovalRequestsTool(IDbContextFactory<ReleaseDbContext> dbf) : IReadTool
{
    public ReadToolSpec Spec { get; } = new("list_approval_requests", "List approval requests to take a release to an environment, pending ones first.",
        ToolKit.Schema(new JsonObject
        {
            ["status"] = ToolKit.Str("Only requests in this status.", 20, "Pending", "ChangesRequested", "Approved", "Declined", "Cancelled"),
            ["releaseId"] = ToolKit.Str("Only requests for this release.", 64),
            ["limit"] = ToolKit.Int("How many to return, 1 to 50; default 25.", 1, ToolKit.MaxLimit),
        }), ToolKit.ReadRoles);

    public async Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct)
    {
        var status = ToolKit.S(args, "status");
        var releaseId = ToolKit.S(args, "releaseId");
        var limit = ToolKit.Limit(args);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var q = db.Set<Approvals>().AsNoTracking().Where(a => a.WorkspaceId == caller.WorkspaceId);
        if (status is not null) q = q.Where(a => a.Status == status);
        if (releaseId is not null) q = q.Where(a => a.ReleaseTrainId == releaseId);
        var rows = await q.OrderBy(a => a.Status == "Pending" ? 0 : a.Status == "ChangesRequested" ? 1 : 2).ThenBy(a => a.DueAt).ThenBy(a => a.Id).Take(limit + 1).ToListAsync(ct);
        var more = rows.Count > limit;
        rows = [.. rows.Take(limit)];
        var trainIds = rows.Select(a => a.ReleaseTrainId).Distinct().ToList();
        var envIds = rows.Select(a => a.EnvironmentId).Distinct().ToList();
        var ids = rows.Select(a => a.Id).ToList();
        var trains = await db.Set<ReleaseTrains>().AsNoTracking().Where(t => trainIds.Contains(t.Id) && t.WorkspaceId == caller.WorkspaceId).ToDictionaryAsync(t => t.Id, ct);
        var envs = await db.Set<ReleaseMgmt.Domain.Entities.Environments>().AsNoTracking().Where(e => envIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Name, ct);
        var seats = (await db.Set<ApprovalDecisions>().AsNoTracking().Where(s => ids.Contains(s.ApprovalId)).Select(s => new { s.ApprovalId, s.Decision }).ToListAsync(ct)).ToLookup(s => s.ApprovalId);
        var records = rows.Select(a =>
        {
            var name = trains.TryGetValue(a.ReleaseTrainId, out var t) ? ToolKit.Name(t) : "a release";
            var env = envs.GetValueOrDefault(a.EnvironmentId, "an environment");
            var waiting = seats[a.Id].Count(s => s.Decision is null);
            return new ReadRecord("ApprovalRequest", a.Id, $"Approval of {name} for {env}",
                $"Approval of {name} to {env} is {a.Status} (round {a.Round}), due {a.DueAt:yyyy-MM-dd'T'HH:mm:ss'Z'}; {waiting} of {seats[a.Id].Count()} seats still to decide.",
                ToolKit.Obj(new { id = a.Id, trainId = a.ReleaseTrainId, environment = env, status = a.Status, round = a.Round, dueAt = a.DueAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), seatsWaiting = waiting }));
        }).ToList();
        return new(records, more, more ? $"More requests exist than the {limit} returned." : null);
    }
}

/// <summary>get_calendar: releases, gate due dates, milestones and freeze windows between two dates.</summary>
public sealed class GetCalendarTool(CalendarService calendar, TimeProvider time) : IReadTool
{
    public ReadToolSpec Spec { get; } = new("get_calendar", "Releases, gate due dates, milestones and freeze windows between two dates (default: today to 14 days ahead; at most 90 days).",
        ToolKit.Schema(new JsonObject { ["from"] = ToolKit.Str("First day, yyyy-MM-dd.", 10), ["to"] = ToolKit.Str("Last day, yyyy-MM-dd.", 10) }), ToolKit.ReadRoles);

    public async Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var from = ToolKit.Date(ToolKit.S(args, "from"), "from", today);
        var to = ToolKit.Date(ToolKit.S(args, "to"), "to", from.AddDays(14));
        if (to < from) throw new ReadToolException(ReadToolOutcome.InvalidArguments, "'from' must not be after 'to'");
        if (to.DayNumber - from.DayNumber > 90) throw new ReadToolException(ReadToolOutcome.InvalidArguments, "The calendar window is at most 90 days");
        var p = await calendar.GetAsync(from, to, null, null, ct);
        var all = new List<ReadRecord>();
        all.AddRange(p.Trains.Select(t => new ReadRecord("Release", t.Id, t.Title, $"Release '{t.Title}' is {t.Status}, risk tier {t.RiskTier}, target date {t.TargetDate}.")));
        all.AddRange(p.Gates.Select(g => new ReadRecord("Gate", g.Id, $"{g.Name} ({g.TrainTitle})", $"Gate '{g.Name}' of '{g.TrainTitle}' ({g.TrainStatus}) is {g.Status}, due {g.DueOn}.")));
        all.AddRange(p.Milestones.Select(m => new ReadRecord("Milestone", m.Id, $"{m.Name} ({m.TrainTitle})", $"Milestone '{m.Name}' of '{m.TrainTitle}' is due {m.DueOn} and is {(m.Done ? "done" : "not done")}.")));
        all.AddRange(p.FreezeWindows.Select(f => new ReadRecord("FreezeWindow", f.Id, f.Name, $"{f.Kind} window '{f.Name}' ({f.Scope}) runs {f.StartsAt} to {f.EndsAt}.")));
        var more = all.Count > ToolKit.MaxCalendarRecords;
        return new([.. all.Take(ToolKit.MaxCalendarRecords)], more, more ? $"The calendar has {all.Count} entries; the first {ToolKit.MaxCalendarRecords} are returned. Ask for a shorter window." : $"Calendar {ToolKit.Day(from)} to {ToolKit.Day(to)}.");
    }
}

/// <summary>list_analytics_metrics + get_analytics_metric: the core analytics (M1 to M24), this workspace only.</summary>
public sealed class ListAnalyticsMetricsTool : IReadTool
{
    public ReadToolSpec Spec { get; } = new("list_analytics_metrics", "The analytics metrics (M1 to M24) with their titles and units.", ToolKit.Schema(), ToolKit.ReadRoles);

    public Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct) =>
        Task.FromResult(new ReadToolResult([.. AnalyticsService.Visible(false).Select(m => new ReadRecord("Metric", m.Id, m.Title, $"{m.Id} {m.Title} ({m.Unit}).", ToolKit.Obj(new { id = m.Id, name = m.Name, title = m.Title, unit = m.Unit })))]));
}

public sealed class GetAnalyticsMetricTool(AnalyticsService analytics, TimeProvider time) : IReadTool
{
    public ReadToolSpec Spec { get; } = new("get_analytics_metric", "One analytics metric's rows for this workspace over a period (default: the last 90 days).",
        ToolKit.Schema(new JsonObject { ["metric"] = ToolKit.Str("A metric id, M1 to M24.", 4), ["from"] = ToolKit.Str("First day, yyyy-MM-dd.", 10), ["to"] = ToolKit.Str("Last day, yyyy-MM-dd.", 10) }, "metric"), ToolKit.ReadRoles);

    public async Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct)
    {
        var info = AnalyticsService.Find(ToolKit.S(args, "metric"));
        if (info is null || info.Module is not null) throw new ReadToolException(ReadToolOutcome.NotFound, "Unknown metric; list_analytics_metrics names M1 to M24");
        var now = time.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now);
        var to = ToolKit.Date(ToolKit.S(args, "to"), "to", today);
        var from = ToolKit.Date(ToolKit.S(args, "from"), "from", to.AddDays(-90));
        if (from > to) throw new ReadToolException(ReadToolOutcome.InvalidArguments, "'from' must not be after 'to'");
        var rows = await analytics.RunAsync(info.Id, new AnalyticsWindow(from, to, now) { WorkspaceId = caller.WorkspaceId, Workspaces = [caller.WorkspaceId] }, ct);
        var json = JsonSerializer.Serialize(rows, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var cut = json.Length > ToolKit.MaxMetricChars;
        return new([new("Metric", info.Id, info.Title, $"{info.Id} {info.Title} ({info.Unit}) for {ToolKit.Day(from)} to {ToolKit.Day(to)}: {(cut ? json[..ToolKit.MaxMetricChars] + " …" : json)}")], cut, cut ? "The rows were cut; ask for a shorter period." : null);
    }
}
