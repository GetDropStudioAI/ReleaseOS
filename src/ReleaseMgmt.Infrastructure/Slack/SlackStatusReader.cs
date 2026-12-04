using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Slack;

/// <summary>
/// What a status post or the <c>/releaseos status</c> command says about a release: key, title, status, risk, target date and how many gates are certified or waived. Read-only (rule 2: nothing here writes a status) and bounded:
/// titles and names are made safe for Slack's control sequences, and nothing but these facts is included (no ticket text, no customer text, D12). Times are dates or UTC and say so.
/// </summary>
public static class SlackStatusReader
{
    private static readonly string[] Closed = ["Complete", "Aborted"];

    private static string Line(ReleaseTrains t, List<StageGates> gates)
    {
        var done = gates.Count(g => g.Status is "Certified" or "Waived");
        var open = gates.Where(g => g.Status is not ("Certified" or "Waived")).OrderBy(g => g.SequenceOrder).Select(g => g.GateName).Take(3).ToList();
        var key = string.IsNullOrWhiteSpace(t.ReleaseKey) ? "" : $"*{SlackNames.Safe(t.ReleaseKey!)}* ";
        var tail = open.Count == 0 ? "" : $" Waiting on: {SlackNames.Safe(string.Join(", ", open))}{(gates.Count - done > open.Count ? ", …" : "")}.";
        return $"{key}{SlackNames.Safe(t.Title)}: {t.CurrentStatus}, {t.RiskTier} risk, target {t.TargetReleaseDate:yyyy-MM-dd}. Gates: {done} of {gates.Count} certified or waived.{tail}";
    }

    public static async Task<string?> ReleaseAsync(ReleaseDbContext db, string trainId, CancellationToken ct)
    {
        var t = await db.Set<ReleaseTrains>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == trainId, ct);
        if (t is null) return null;
        var gates = await db.Set<StageGates>().AsNoTracking().Where(g => g.ReleaseTrainId == t.Id).ToListAsync(ct);
        return $"Release status: {Line(t, gates)}";
    }

    /// <summary>Open releases of the workspace (newest target first, at most ten), or the ones whose key equals or title contains <paramref name="match"/>.</summary>
    public static async Task<string> OpenAsync(ReleaseDbContext db, string? match, CancellationToken ct)
    {
        match = match?.Trim();
        var q = db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.ArchivedAt == null && !Closed.Contains(t.CurrentStatus));
        if (!string.IsNullOrEmpty(match)) q = q.Where(t => t.ReleaseKey == match || t.Title.Contains(match));
        var trains = await q.OrderBy(t => t.TargetReleaseDate).ThenBy(t => t.Id).Take(11).ToListAsync(ct);
        if (trains.Count == 0) return string.IsNullOrEmpty(match) ? "There are no open releases in this workspace." : $"No open release matches \"{SlackNames.Safe(SlackNames.Cut(match, 60))}\".";
        var ids = trains.Select(t => t.Id).ToList();
        var gates = (await db.Set<StageGates>().AsNoTracking().Where(g => ids.Contains(g.ReleaseTrainId)).ToListAsync(ct)).ToLookup(g => g.ReleaseTrainId);
        var shown = trains.Take(10).Select(t => "• " + Line(t, [.. gates[t.Id]]));
        return "Open releases (dates are UTC):\n" + string.Join("\n", shown) + (trains.Count > 10 ? "\nMore are open than fit here; open ReleaseOS to see them all." : "");
    }
}
