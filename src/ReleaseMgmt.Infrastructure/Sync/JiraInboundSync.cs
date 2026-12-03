using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Sync;

public sealed record JiraIssueEventResult(int Links, string Outcome);

/// <summary>
/// REOS-168 (D61): applies an issue status Jira pushed (the inbound Jira webhook, verified by the REOS-166 receiver) to the ExternalLinks of that issue, with exactly the rules the poller applies to a fetched
/// status: <see cref="MismatchRules"/> decide InSync or Mismatch, the expected status is recomputed, a change is audited once, Mismatch alerts are raised or resolved. It never touches the connector's cycle
/// bookkeeping, so a push cannot hide a stalled poller; polling stays as the fallback and the heartbeat (Q-168c). Read-only against Jira.
/// </summary>
public sealed class JiraInboundSync(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, SyncCycleWriter writer, SyncAlertWriter alerts, IAlertSink sink, SyncOptions options)
{
    private sealed record LinkRow(string Id, string TrainId, string Key, string TrainStatus, DateOnly Target, DateTime? EndedAt, DateTime? WStart, DateTime? WEnd);

    public async Task<JiraIssueEventResult> ApplyIssueStatusAsync(string issueKey, string status, CancellationToken ct)
    {
        List<LinkRow> links;
        await using (var db = await dbf.CreateDbContextAsync(ct))
        {
            links = await (from l in db.Set<ExternalLinks>().AsNoTracking()
                           join t in db.Set<ReleaseTrains>().AsNoTracking() on l.ReleaseTrainId equals t.Id
                           join w in db.Set<DeploymentWindows>().AsNoTracking() on t.Id equals w.ReleaseTrainId into ws
                           from w in ws.DefaultIfEmpty()
                           where l.SourceSystem == "Jira" && l.ExternalKey == issueKey && t.ArchivedAt == null
                           orderby l.Id
                           select new LinkRow(l.Id, t.Id, l.ExternalKey, t.CurrentStatus, t.TargetReleaseDate, t.ActualEndAt, w == null ? null : w.StartsAt, w == null ? null : w.EndsAt)).ToListAsync(ct);
        }
        if (links.Count == 0) return new(0, $"No release links {issueKey}");

        var t0 = time.GetUtcNow().UtcDateTime;
        var now = new DateTime(t0.Ticks - t0.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var updates = new List<LinkUpdate>();
        var raise = new List<(string Key, string Msg, string Train)>();
        var resolve = new List<(string Source, string Kind, string Key)>();
        var ext = new ExternalStatus(issueKey, status);
        foreach (var l in links)
        {
            var findings = MismatchRules.Evaluate(new MismatchInput("Jira", l.Key, ext, l.TrainStatus, l.Target, l.EndedAt, l.WStart, l.WEnd, now), options.WindowTolerance);
            updates.Add(new LinkUpdate(l.Id, findings.Count > 0 ? "Mismatch" : "InSync", status, MismatchRules.ExpectedStatus("Jira", l.Key, l.TrainStatus), now));
            resolve.Add(("Jira", "NotFound", l.Id)); resolve.Add(("Jira", "ParseError", l.Id));
            foreach (var f in findings) raise.Add(($"{l.Id}:{f.Rule}", f.Message, l.TrainId));
            foreach (var rule in MismatchRules.All.Where(r => findings.All(f => f.Rule != r))) resolve.Add(("Jira", "Mismatch", $"{l.Id}:{rule}"));
        }
        await writer.ApplyLinkUpdatesAsync(updates, ct);
        foreach (var r in raise)
        {
            await sink.RaiseAsync("Jira", "Mismatch", r.Key, r.Msg, ct);
            await alerts.RaiseAsync("Jira", "Mismatch", r.Key, r.Msg, r.Train, ct);
        }
        await alerts.ResolveAsync(resolve, ct);
        return new(links.Count, $"{issueKey}: {links.Count} link{(links.Count == 1 ? "" : "s")} updated to \"{status}\"");
    }
}
