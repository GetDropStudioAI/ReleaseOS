using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>
/// REOS-189 (D58): builds the readiness and gate-evidence summary from stored rows. It reads and never writes. Like <see cref="ReleaseRiskService"/> it is deliberately not AI code: the AI wording reads only through
/// <see cref="IReadinessSummary"/>. Readiness comes from the same guards <c>:advance</c> runs (<see cref="IReadinessService"/>), so the summary and the Advance action cannot disagree. Nothing is left out: each unresolved
/// blocker, each gate, each waiver, each attachment on a gate and each open known issue is a claim with the row it came from; anything failed, late, declined, unmet or missing is marked Attention.
/// </summary>
public sealed class ReadinessSummaryService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IReadinessService readiness, DisplayClock display) : IReadinessSummary
{
    private static readonly string[] Open = ["Planning", "Gated", "Executing"];
    private static readonly string[] HopAfter = ["Gated", "Executing", "Complete"];

    private static string Utc(DateTime t) => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string One(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));   // a title or reason is one line in a claim

    public async Task<IReadOnlyList<string>> OpenTrainIdsAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Set<ReleaseTrains>().AsNoTracking().Where(t => Open.Contains(t.CurrentStatus) && t.ArchivedAt == null).OrderBy(t => t.TargetReleaseDate).ThenBy(t => t.Id).Select(t => t.Id).ToListAsync(ct);
    }

    public async Task<ServiceResult<ReadinessSummaryFacts>> GetAsync(string trainId, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var t = await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == trainId, ct);
        if (t is null) return ServiceResult<ReadinessSummaryFacts>.NotFound("release");
        var now = time.GetUtcNow().UtcDateTime;
        if (!Open.Contains(t.CurrentStatus) || t.ArchivedAt is not null)
            return ServiceResult<ReadinessSummaryFacts>.Ok(new(t.Id, t.Title, t.CurrentStatus, false, t.ArchivedAt is not null ? "This release is archived, so it is no longer summarised." : $"This release is {t.CurrentStatus}, so it is no longer summarised.",
                "", false, now, "", ReadinessSummaryRules.Label, [], []) { WorkspaceId = t.WorkspaceId });

        var today = display.LocalDate(now);
        var target = HopAfter[Array.IndexOf(Open, t.CurrentStatus)];
        var tp = Uri.EscapeDataString(t.Id);
        var trainLink = $"/trains/{tp}";
        string GateLink(string gateId) => $"{trainLink}/gates/{Uri.EscapeDataString(gateId)}";

        var claims = new List<(string Section, string State, string Text, SummaryRef Ref)>();
        void Add(string section, string state, string text, string type, string id, string link) => claims.Add((section, state, text, new SummaryRef(type, id, link)));

        // Readiness: the same guards as Advance, for the next move.
        var ready = await readiness.GetAsync(t.Id, target, ct);
        if (!ready.IsOk) throw new InvalidOperationException($"Readiness could not be read for release {t.Id}: {string.Join("; ", ready.Failures.Select(f => f.Message))}");   // fail fast, never an empty summary
        if (ready.Value!.Ready) Add(ReadinessSummaryRules.Readiness, ReadinessSummaryRules.Ok, $"Nothing stops the move to {target}.", "Train", t.Id, trainLink);
        foreach (var b in ready.Value.Blockers)
            Add(ReadinessSummaryRules.Readiness, ReadinessSummaryRules.Attention, $"Not met for {(string.IsNullOrEmpty(b.Hop) ? target : b.Hop)}: {One(b.Failure.Message)}", "Train", t.Id, trainLink);

        // Gates.
        var gates = await db.Set<StageGates>().AsNoTracking().Where(g => g.ReleaseTrainId == t.Id).OrderBy(g => g.SequenceOrder).ToListAsync(ct);
        var gateIds = gates.Select(g => g.Id).ToList();
        foreach (var g in gates)
        {
            var name = One(g.GateName);
            var late = g.Status is "Pending" or "InProgress" && g.DueOn < today;
            var (state, text) = g.Status switch
            {
                "Failed" => (ReadinessSummaryRules.Attention, $"Gate {name} ({g.GateClass}) Failed; it was due {Day(g.DueOn)}."),
                "Certified" => (ReadinessSummaryRules.Ok, $"Gate {name} ({g.GateClass}) was certified{(g.CertifiedAt is { } c ? $" at {Utc(c)}" : "")}."),
                "Waived" => (ReadinessSummaryRules.Ok, $"Gate {name} ({g.GateClass}) passed by waiver{(g.CertifiedAt is { } c ? $" at {Utc(c)}" : "")}."),
                _ when late => (ReadinessSummaryRules.Attention, $"Gate {name} ({g.GateClass}) is {g.Status} and was due {Day(g.DueOn)}, which has passed."),
                _ => (ReadinessSummaryRules.Open, $"Gate {name} ({g.GateClass}) is {g.Status}, due {Day(g.DueOn)}."),
            };
            Add(ReadinessSummaryRules.Gates, state, text, "Gate", g.Id, GateLink(g.Id));
        }

        // Open risks: unresolved blockers. Critical and High need attention.
        var blockers = await db.Set<Blockers>().AsNoTracking().Where(b => b.ReleaseTrainId == t.Id && b.ResolvedAt == null).OrderBy(b => b.RaisedAt).ThenBy(b => b.Id).ToListAsync(ct);
        foreach (var b in blockers)
            Add(ReadinessSummaryRules.Risks, b.Severity is "Critical" or "High" ? ReadinessSummaryRules.Attention : ReadinessSummaryRules.Open,
                $"{b.Severity} blocker open since {Utc(b.RaisedAt)}: {One(b.Title)}", "Blocker", b.Id, b.StageGateId is { } sg ? GateLink(sg) : trainLink);

        // Waivers: pending, approved and declined are all listed; a declined one is Attention.
        var gateNames = gates.ToDictionary(g => g.Id, g => One(g.GateName));
        var waivers = await db.Set<GateWaivers>().AsNoTracking().Where(w => gateIds.Contains(w.StageGateId)).OrderBy(w => w.RequestedAt).ThenBy(w => w.Id).ToListAsync(ct);
        foreach (var w in waivers)
        {
            var gn = gateNames[w.StageGateId];
            var (state, text) = w.DeclinedAt is { } d ? (ReadinessSummaryRules.Attention, $"Waiver for gate {gn} was declined at {Utc(d)}: {One(w.DeclineNote ?? "no note")}")
                : w.ApprovedAt is { } a ? (ReadinessSummaryRules.Ok, $"Waiver for gate {gn} was approved at {Utc(a)}: {One(w.Reason)}")
                : (ReadinessSummaryRules.Open, $"Waiver for gate {gn} was requested at {Utc(w.RequestedAt)} and awaits a decision: {One(w.Reason)}");
            Add(ReadinessSummaryRules.Waivers, state, text, "Waiver", w.Id, GateLink(w.StageGateId));
        }

        // Evidence: every attachment on a gate, and a gate that passed without any is Attention.
        var files = await db.Set<Attachments>().AsNoTracking().Where(a => a.ReleaseTrainId == t.Id && a.EntityType == "Gate").OrderBy(a => a.UploadedAt).ThenBy(a => a.Id).ToListAsync(ct);
        foreach (var f in files.Where(f => gateNames.ContainsKey(f.EntityId)))
            Add(ReadinessSummaryRules.Evidence, ReadinessSummaryRules.Ok,
                $"Gate {gateNames[f.EntityId]} has evidence {One(f.FileName)} (sha256 {f.Sha256[..12]}), uploaded {Utc(f.UploadedAt)}, {(f.IsLocked ? "locked" : "not yet locked")}.", "Attachment", f.Id, GateLink(f.EntityId));
        var withFiles = files.Select(f => f.EntityId).ToHashSet(StringComparer.Ordinal);
        foreach (var g in gates.Where(g => !withFiles.Contains(g.Id) && g.Status != "Waived"))
        {
            var compliance = g.GateClass == "Compliance";
            if (!compliance && g.Status != "Certified") continue;   // a standard gate still in progress has nothing to evidence yet
            var state = compliance && g.Status is "Certified" or "Failed" ? ReadinessSummaryRules.Attention : ReadinessSummaryRules.Open;   // a Compliance gate that passed or failed without evidence is a gap
            Add(ReadinessSummaryRules.Evidence, state, $"Gate {gateNames[g.Id]} ({g.GateClass}) is {g.Status} and has no evidence attached.", "Gate", g.Id, GateLink(g.Id));
        }

        // Exceptions: gates that passed by waiver instead of certification, and known issues that are not resolved.
        foreach (var g in gates.Where(g => g.Status == "Waived"))
            Add(ReadinessSummaryRules.Exceptions, ReadinessSummaryRules.Open, $"Gate {gateNames[g.Id]} passed by waiver instead of certification.", "Gate", g.Id, GateLink(g.Id));
        var issues = await db.Set<KnownIssues>().AsNoTracking().Where(k => k.ReleaseTrainId == t.Id && k.Status != "Resolved").OrderBy(k => k.RaisedAt).ThenBy(k => k.Id).ToListAsync(ct);
        foreach (var k in issues)
            Add(ReadinessSummaryRules.Exceptions, k.Severity is "Critical" or "High" && k.Status == "Open" ? ReadinessSummaryRules.Attention : ReadinessSummaryRules.Open,
                $"{k.Severity} known issue ({k.Status}) raised {Utc(k.RaisedAt)}: {One(k.Title)}{(string.IsNullOrWhiteSpace(k.Workaround) ? "; no workaround recorded" : "")}", "KnownIssue", k.Id, trainLink);

        // Order by section, then insertion; number them so a claim has the same id for the same stored inputs.
        var ordered = ReadinessSummaryRules.Sections.SelectMany(s => claims.Where(c => c.Section == s)).Select((c, i) => new SummaryClaim($"C{i + 1}", c.Section, c.State, c.Text, c.Ref)).ToList();
        var counts = ReadinessSummaryRules.Sections.Select(s => new SummaryCount(s, ordered.Count(c => c.Section == s), ordered.Count(c => c.Section == s && c.IsAttention))).ToList();
        var canonical = string.Join('\n', ordered.Select(c => $"{c.Id}|{c.Section}|{c.State}|{c.Text}|{c.Ref.Type}|{c.Ref.Id}"));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{ReadinessSummaryRules.Version}\n{t.Id}|{t.CurrentStatus}|{target}\n{canonical}")));
        return ServiceResult<ReadinessSummaryFacts>.Ok(new(t.Id, t.Title, t.CurrentStatus, true, null, target, ready.Value.Ready, now, hash, ReadinessSummaryRules.Label, counts, ordered) { WorkspaceId = t.WorkspaceId });
    }
}
