using System.Globalization;
using System.Text.Json;

namespace ReleaseMgmt.Domain.Services;

/// <summary>Guard names for milestone dependencies and slip (REOS-216). Kept out of <see cref="Guards"/> so the shared file is not edited.</summary>
public static class MilestoneSlipGuards
{
    public const string InvalidDependency = "InvalidDependency";
}

/// <summary>The five words a milestone's status takes (REOS-216). A word always accompanies the dot and shape on screen; the rule is shown on the page too.</summary>
public static class MilestoneStatuses
{
    public const string OnTrack = "On track", AtRisk = "At risk", Late = "Late", Done = "Done", DoneLate = "Done late";
    public static readonly string[] All = [OnTrack, AtRisk, Late, Done, DoneLate];

    /// <summary>A milestone that is not done is At risk when it falls due within this many business days (today counts as day 0), or when something it depends on will finish after it is due.</summary>
    public const int AtRiskBusinessDays = 5;

    /// <summary>The rule, in the words the screen, the report and the digest show.</summary>
    public const string Rule =
        "Done: finished on or before its due date. Done late: finished after its due date. Late: not done and past its due date. "
        + "At risk: not done and due within 5 business days, or something it depends on finishes after it is due. On track: everything else.";
}

/// <summary>A milestone as the slip rules see it. <c>DoneOn</c> is the calendar day it was marked done (in the display zone); null while it is not done.</summary>
public sealed record MilestoneNode(string Id, string TrainId, string Name, DateOnly DueOn, bool Done, DateOnly? DoneOn);

/// <summary>"<see cref="MilestoneId"/> needs <see cref="DependsOnId"/>": the second one is the predecessor.</summary>
public sealed record MilestoneEdge(string Id, string MilestoneId, string DependsOnId);

/// <summary>A dependency that now finishes after the milestone that needs it. <c>Days</c> is by how many calendar days (always positive).</summary>
public sealed record LateDependency(string DependencyId, string DependsOnId, DateOnly FinishesOn, int Days, bool FinishedAlready);

/// <summary>The longest chain of dependencies that ends at one of a release's milestones. <c>Ids</c> run from the first milestone to the last.</summary>
public sealed record CriticalPath(IReadOnlyList<string> Ids, int SpanDays);

/// <summary>One move of a milestone's due date, read from an audit row. <c>Kind</c> is "Edited" (a person changed it) or "Moved with the release" (the target moved and the milestone followed).</summary>
public sealed record MilestoneMove(DateTime At, string? ByUserId, DateOnly From, DateOnly To, string? Reason, string Kind)
{
    public int Days => To.DayNumber - From.DayNumber;
}

/// <summary>A milestone's audit rows reduced to what the timeline needs.</summary>
public sealed record MilestoneTimeline(DateOnly Original, bool OriginalFromAdd, IReadOnlyList<MilestoneMove> Moves);

/// <summary>One AuditEvents row of the milestone: Action "Add", "Update" or "MovedWithTarget" with the JSON the service wrote. Other actions are ignored.</summary>
public sealed record MilestoneAuditRow(long Id, DateTime At, string? ByUserId, string Action, string? BeforeJson, string? AfterJson);

/// <summary>
/// Milestone slip and dependency rules (REOS-216), pure and clock-free so the screen, the report, the digest and the tests read one definition.
/// Slip is never stored: it is the current date minus the original date, and the original date is the one the audit trail recorded when the milestone was added (the plan is never
/// overwritten, CLAUDE.md rule 7).
/// </summary>
public static class MilestoneSlipRules
{
    public const int MaxReason = 500;

    /// <summary>Calendar days the milestone has moved from its original date: positive = later (slipped), negative = earlier, 0 = on plan.</summary>
    public static int SlipDays(DateOnly original, DateOnly current) => current.DayNumber - original.DayNumber;

    /// <summary>The day a milestone finishes: when it was marked done, else its due date (what is planned).</summary>
    public static DateOnly FinishDate(MilestoneNode m) => m.Done && m.DoneOn is { } d ? d : m.DueOn;

    /// <summary>
    /// The dependencies of <paramref name="m"/> that finish after <paramref name="m"/> is due. A milestone that is already done has no late dependency (it did not wait). A dependency
    /// that is done counts by the day it was done, one that is not by its due date; a dependency that finishes on the due day is not late.
    /// </summary>
    public static List<LateDependency> LateDependencies(MilestoneNode m, IEnumerable<MilestoneEdge> edges, IReadOnlyDictionary<string, MilestoneNode> nodes)
    {
        var late = new List<LateDependency>();
        if (m.Done) return late;
        foreach (var e in edges.Where(e => e.MilestoneId == m.Id).OrderBy(e => e.Id, StringComparer.Ordinal))
        {
            if (!nodes.TryGetValue(e.DependsOnId, out var dep)) continue;
            var finish = FinishDate(dep);
            if (finish > m.DueOn) late.Add(new(e.Id, dep.Id, finish, finish.DayNumber - m.DueOn.DayNumber, dep.Done));
        }
        return late;
    }

    /// <summary>The status word (see <see cref="MilestoneStatuses.Rule"/>). <paramref name="today"/> is the calendar day in the display zone.</summary>
    public static string Status(MilestoneNode m, DateOnly today, IReadOnlySet<DateOnly> holidays, bool hasLateDependency)
    {
        if (m.Done) return m.DoneOn is { } d && d > m.DueOn ? MilestoneStatuses.DoneLate : MilestoneStatuses.Done;
        if (m.DueOn < today) return MilestoneStatuses.Late;
        if (hasLateDependency || BusinessDays.Between(today, m.DueOn, holidays) <= MilestoneStatuses.AtRiskBusinessDays) return MilestoneStatuses.AtRisk;
        return MilestoneStatuses.OnTrack;
    }

    /// <summary>
    /// The loop the new dependency "<paramref name="milestoneId"/> needs <paramref name="dependsOnId"/>" would close, as ids in loop order (milestone, needed milestone, ..., milestone), or null
    /// when it closes none. A milestone that depends on itself is the shortest loop.
    /// </summary>
    public static List<string>? CycleThrough(string milestoneId, string dependsOnId, IEnumerable<MilestoneEdge> edges)
    {
        if (milestoneId == dependsOnId) return [milestoneId, milestoneId];
        var needs = edges.GroupBy(e => e.MilestoneId).ToDictionary(g => g.Key, g => g.Select(e => e.DependsOnId).OrderBy(x => x, StringComparer.Ordinal).ToList());
        // Walk from the milestone being depended on through what each one needs: reaching the milestone that needs it closes the loop.
        var parent = new Dictionary<string, string?> { [dependsOnId] = null };
        var queue = new Queue<string>([dependsOnId]);
        while (queue.Count > 0)
        {
            var at = queue.Dequeue();
            foreach (var next in needs.GetValueOrDefault(at) ?? [])
            {
                if (parent.ContainsKey(next)) continue;
                parent[next] = at;
                if (next == milestoneId)
                {
                    var walk = new List<string>();   // milestoneId back to dependsOnId
                    for (string? cur = milestoneId; cur is not null; cur = parent[cur]) walk.Add(cur);
                    walk.Reverse();                  // dependsOnId ... milestoneId
                    return [milestoneId, .. walk];
                }
                queue.Enqueue(next);
            }
        }
        return null;
    }

    /// <summary>
    /// The critical path of one release: of all the chains of dependencies that end at one of its milestones (a chain may start in another release), the longest by number of milestones; a tie goes to
    /// the chain that spans more calendar days (first milestone's due date to the last one's), then to the smaller ids in order, so the answer is the same every time.
    /// Null when no milestone of the release is part of a chain (a single milestone is not a path).
    /// </summary>
    public static CriticalPath? CriticalPathOf(string trainId, IReadOnlyDictionary<string, MilestoneNode> nodes, IEnumerable<MilestoneEdge> edges)
    {
        var preds = edges.Where(e => nodes.ContainsKey(e.MilestoneId) && nodes.ContainsKey(e.DependsOnId))
            .GroupBy(e => e.MilestoneId).ToDictionary(g => g.Key, g => g.Select(e => e.DependsOnId).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList());
        var best = new Dictionary<string, List<string>>();
        var visiting = new HashSet<string>();

        List<string> BestEndingAt(string id)
        {
            if (best.TryGetValue(id, out var done)) return done;
            if (!visiting.Add(id)) return [id];   // a loop cannot be stored (trigger), but a hand-edited database must not hang the screen
            var chain = new List<string> { id };
            foreach (var p in preds.GetValueOrDefault(id) ?? [])
            {
                var candidate = new List<string>(BestEndingAt(p)) { id };
                if (Better(candidate, chain, nodes)) chain = candidate;
            }
            visiting.Remove(id);
            return best[id] = chain;
        }

        List<string>? winner = null;
        foreach (var m in nodes.Values.Where(n => n.TrainId == trainId).OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            var chain = BestEndingAt(m.Id);
            if (chain.Count >= 2 && (winner is null || Better(chain, winner, nodes))) winner = chain;
        }
        return winner is null ? null : new(winner, Span(winner, nodes));
    }

    private static int Span(List<string> chain, IReadOnlyDictionary<string, MilestoneNode> nodes) => nodes[chain[^1]].DueOn.DayNumber - nodes[chain[0]].DueOn.DayNumber;

    private static bool Better(List<string> a, List<string> b, IReadOnlyDictionary<string, MilestoneNode> nodes)
    {
        if (a.Count != b.Count) return a.Count > b.Count;
        var (sa, sb) = (Span(a, nodes), Span(b, nodes));
        if (sa != sb) return sa > sb;
        return string.CompareOrdinal(string.Join('\n', a), string.Join('\n', b)) < 0;
    }

    /// <summary>
    /// Reads the original date and every move from the audit rows (any order). The original is the date the "Add" row recorded; if the milestone predates its Add row, it is the date before the
    /// first recorded move, and if nothing moved, the current date. An edit that did not change the date (a rename) is not a move.
    /// </summary>
    public static MilestoneTimeline TimelineOf(IEnumerable<MilestoneAuditRow> rows, DateOnly current)
    {
        var all = rows.OrderBy(r => r.At).ThenBy(r => r.Id).ToList();
        DateOnly? original = null;
        var fromAdd = false;
        var moves = new List<MilestoneMove>();
        foreach (var r in all)
        {
            var before = JsonDate(r.BeforeJson, "dueOn"); var after = JsonDate(r.AfterJson, "dueOn");
            if (r.Action == "Add" && after is { } a) { if (original is null) { original = a; fromAdd = true; } }
            else if (r.Action is "Update" or "MovedWithTarget" && before is { } f && after is { } t && f != t)
            {
                original ??= f;
                moves.Add(new(r.At, r.ByUserId, f, t, JsonText(r.AfterJson, "reason"), r.Action == "MovedWithTarget" ? "Moved with the release" : "Edited"));
            }
        }
        return new(original ?? current, fromAdd, moves);
    }

    private static DateOnly? JsonDate(string? json, string name) =>
        JsonText(json, name) is { } s && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static string? JsonText(string? json, string name)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        catch (JsonException) { return null; }   // a row that is not our JSON says nothing about a date
    }

    /// <summary>Null when the reason is acceptable, otherwise the readable failure (422 InvalidMilestone).</summary>
    public static GuardFailure? ValidateReason(string? reason) =>
        reason is not null && reason.Trim().Length > MaxReason ? new(MilestoneGuards.InvalidMilestone, $"The reason is at most {MaxReason} characters (this one has {reason.Trim().Length})") : null;

    /// <summary>Blank reasons are stored as no reason.</summary>
    public static string? NormaliseReason(string? reason) => string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
}
