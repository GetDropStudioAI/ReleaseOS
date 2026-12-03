using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Settings;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>Guard names of the Data quality screen (REOS-218). Each maps to 422 {guard, message}.</summary>
public static class DataQualityGuards
{
    public const string MuteReason = "DataQualityMuteReason", MuteDays = "DataQualityMuteDays", MuteUnknownFinding = "DataQualityUnknownFinding", MuteAlready = "DataQualityAlreadyMuted", MuteStorage = "DataQualityMuteStorage";
}

/// <summary>The thresholds of the rules, in one place so the screen can print them. Config keys: <c>Sync:StaleAfterMinutes</c> (shared with Sync health), <c>DataQuality:*</c>.</summary>
public sealed record DataQualityOptions(int StaleMinutes = 15, int FailureThreshold = 3, int WebhookQuietDays = 7, int QuietBusinessDays = 5, int DeploymentLookbackDays = 30, int MuteDefaultDays = 14, int MuteMaxDays = 90)
{
    public const int MinReasonLength = 10, MaxReasonLength = 500;
}

public static class DataQualitySeverity
{
    public const string NeedsAction = "NeedsAction", WorthALook = "WorthALook";
    public static string Word(string s) => s == NeedsAction ? "Needs action" : "Worth a look";
}

/// <summary>A rule: a name, the thresholds as the screen prints them, a severity, plain words, and who can fix it.</summary>
public sealed record DataQualityRule(string Key, string Group, string Name, string Threshold, string Severity, string Explanation, string WhoCanFix);

public sealed record DataQualityMuteView(string Id, string Reason, string MutedBy, string MutedAt, string ExpiresAt);

/// <summary>One affected row. <c>Path</c> is the app address of the row (a release, a gate, the Connectors screen, ...).</summary>
public sealed record DataQualityFinding(string Key, string RuleKey, string Group, string Severity, string SeverityWord, string Subject, string Detail, string Path, string WhoCanFix, DataQualityMuteView? Mute);

/// <summary>A rule that could not be checked, and why. It is never counted as passing.</summary>
public sealed record DataQualityNotEvaluated(string RuleKey, string RuleName, string Reason);

public sealed record DataQualityReport(string AsOf, IReadOnlyList<DataQualityRule> Rules, IReadOnlyList<DataQualityFinding> Findings, IReadOnlyList<DataQualityFinding> Muted,
    IReadOnlyList<DataQualityNotEvaluated> NotEvaluated, int NeedsAction, int WorthALook, int MutedCount, string? MuteProblem)
{
    public int Total => NeedsAction + WorthALook;
}

/// <summary>The counts the navigation badge, the Overview panel and the digest footer use.</summary>
public sealed record DataQualitySummary(string AsOf, int NeedsAction, int WorthALook, int Muted, int NotEvaluated);

/// <summary>
/// REOS-218: the Data quality panel. Findings are computed from existing data on every call (nothing is stored, so fixing the data clears a finding at once, with no restart) by named rules with a threshold
/// and a severity; a rule that cannot be checked says why in <see cref="DataQualityReport.NotEvaluated"/> instead of passing. The only writes are mutes and unmutes: a muted finding leaves the active list,
/// is still counted and listed under Muted with its reason and end date, and comes back by itself when the mute ends. Each mute and unmute is one AuditEvents row in the same transaction as the mute
/// file's write (undone if the audit cannot be saved). The clock is the injected TimeProvider; everything is UTC. Connector and webhook rules are included only when the caller may administer connectors.
/// </summary>
public sealed class DataQualityService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, DisplayClock clock, DataQualityOptions options, DataQualityMuteStore mutes, ICredentialStore credentials,
    ILogger<DataQualityService> log) : ServiceBase(dbf, time)
{
    private static readonly string[] Open = ["Planning", "Gated", "Executing"];
    private static readonly string[] Closed = ["Certified", "Waived"];
    private const string Admins = "A Release Manager or RTE", Owners = "The release's owner, a Release Manager or RTE";

    public static string ItemName => "DataQualityFinding";

    public IReadOnlyList<DataQualityRule> Rules(bool includeConnectors)
    {
        var o = options;
        var r = new List<DataQualityRule>();
        if (includeConnectors)
        {
            r.Add(new("connector-stale", "Connectors", "Connector not synced recently", $"Last successful sync older than {o.StaleMinutes} minutes", DataQualitySeverity.NeedsAction,
                "An enabled connector has not synced successfully within three of its sync intervals, so linked issue statuses may be out of date.", Admins));
            r.Add(new("connector-failing", "Connectors", "Connector failing repeatedly", $"{o.FailureThreshold} or more failed cycles in a row", DataQualitySeverity.NeedsAction,
                "An enabled connector has failed every cycle for a while. Check its address and credentials on the Connectors screen and in Sync health.", Admins));
            r.Add(new("connector-no-credential", "Connectors", "Connector without a credential", "An enabled connector with no stored credential", DataQualitySeverity.NeedsAction,
                "The connector is switched on but has nothing to sign in with, so it cannot sync.", Admins));
            r.Add(new("webhook-quiet", "Connectors", "Inbound webhook gone quiet", $"An active endpoint that has received nothing for {o.WebhookQuietDays} days", DataQualitySeverity.WorthALook,
                "The sender may have stopped, or the address or secret may have changed. Events from this tool are not arriving.", Admins));
        }
        r.Add(new("release-no-owner", "Releases", "Release without an owner", "Open release with neither a person nor a team as owner", DataQualitySeverity.WorthALook,
            "Nobody is named to answer for the release, so reminders and escalations have no one to go to.", Admins));
        r.Add(new("release-no-gates", "Releases", "Release without gates", "Open release with no gates", DataQualitySeverity.NeedsAction,
            "Without gates nothing is checked before the release moves on. Add gates or apply a template.", Owners));
        r.Add(new("release-no-runbook", "Releases", "Release without runbook steps", "Open release with no runbook steps", DataQualitySeverity.WorthALook,
            "The runbook is empty, so there is nothing to rehearse or run on the day.", Owners));
        r.Add(new("release-no-window", "Releases", "Release without a deployment window", "Open release with no deployment window", DataQualitySeverity.WorthALook,
            "Without a window the sync poller cannot speed up for the release and freeze checks have nothing to compare.", Owners));
        r.Add(new("release-no-external-link", "Releases", "Release without a linked external issue", "Open release with no Jira or ServiceNow link, while a connector is enabled", DataQualitySeverity.WorthALook,
            "A connector is switched on, but this release is not linked to a ticket in it, so its status is never compared.", Owners));
        r.Add(new("release-past-target", "Releases", "Release past its target date and not closed", "Target date before today (UTC) and status not Complete or Aborted", DataQualitySeverity.NeedsAction,
            "The date has passed and the release is still open. Close it out or move its date.", Owners));
        r.Add(new("gate-no-owner", "Gates and milestones", "Gate nobody can act on", "Open gate owned by a team with no members, or by a deactivated person", DataQualitySeverity.NeedsAction,
            "The gate has an owner on paper, but nobody who can sign it off.", Owners));
        r.Add(new("gate-overdue-quiet", "Gates and milestones", "Overdue gate with no activity", $"Past its due day with no change for {o.QuietBusinessDays} business days", DataQualitySeverity.NeedsAction,
            "The gate is late and nobody has touched it. Business days skip weekends and the workspace's holidays.", Owners));
        r.Add(new("gate-compliance-no-evidence", "Gates and milestones", "Compliance gate with nothing asking for evidence", "Open Compliance gate with no checklist task and no attachment", DataQualitySeverity.NeedsAction,
            "A Compliance gate is certified on evidence. This one has no checklist and nothing attached, so a reviewer would have nothing to check.", Owners));
        r.Add(new("milestone-no-owner", "Gates and milestones", "Milestone without an owner", "Open milestone with no owner", DataQualitySeverity.WorthALook,
            "Nobody is named to deliver the milestone.", Owners));
        r.Add(new("milestone-overdue-quiet", "Gates and milestones", "Overdue milestone with no activity", $"Past its date with no change for {o.QuietBusinessDays} business days", DataQualitySeverity.WorthALook,
            "The milestone is late and nobody has touched it.", Owners));
        r.Add(new("deployment-no-release", "Deployments", "Deployment with no release", $"Started in the last {o.DeploymentLookbackDays} days with no release link", DataQualitySeverity.WorthALook,
            "The deployment tool reported a deployment that is not tied to a release, so it appears in no release's history or metrics.", Admins));
        r.Add(new("deployment-out-of-order", "Deployments", "Deployment events out of order", $"In the last {o.DeploymentLookbackDays} days, an event received after one that happened later", DataQualitySeverity.WorthALook,
            "Events arrived in a different order from the one they happened in, so the timeline may mislead. Check the tool's clock and retries.", Admins));
        r.Add(new("service-no-owner", "Deployments", "Catalogue service without an owner", "Active catalogue service with no owner team", DataQualitySeverity.WorthALook,
            "Nobody is named as owning this service, so its deployments have no one to answer for them.", Admins));
        return r;
    }

    // ---- reading ------------------------------------------------------------------------------------------------------------------------

    public async Task<DataQualityReport> GetAsync(bool includeConnectors, CancellationToken ct = default)
    {
        var now = Now;
        var rules = Rules(includeConnectors);
        var byKey = rules.ToDictionary(r => r.Key);
        var found = new List<(string Rule, string EntityId, string Subject, string Detail, string Path)>();
        var notEvaluated = new List<DataQualityNotEvaluated>();

        await using var db = await OpenAsync(ct);
        var names = new Dictionary<string, string>();
        async Task Run(string[] ruleKeys, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Data quality rules {Rules} could not be checked", string.Join(", ", ruleKeys));
                foreach (var k in ruleKeys.Where(byKey.ContainsKey)) notEvaluated.Add(new(k, byKey[k].Name, $"The check failed ({ex.GetType().Name}); nothing is claimed about it. See the host log."));
            }
        }

        var today = clock.LocalDate(now);
        var holidays = (await db.Set<Holidays>().AsNoTracking().Select(h => h.Day).ToListAsync(ct)).ToHashSet();
        var trains = await db.Set<ReleaseTrains>().AsNoTracking().Where(t => t.ArchivedAt == null).Select(t => new { t.Id, t.Title, t.ReleaseKey, t.CurrentStatus, t.TargetReleaseDate, t.OwnerUserId, t.OwnerTeamId }).ToListAsync(ct);
        var open = trains.Where(t => Open.Contains(t.CurrentStatus)).ToList();
        var openIds = open.Select(t => t.Id).ToHashSet();
        string Name(string id, string title, string? key) => key is null ? title : $"{key} · {title}";
        var trainName = trains.ToDictionary(t => t.Id, t => Name(t.Id, t.Title, t.ReleaseKey));

        // ---- connectors and inbound webhooks (administrators only)
        var enabledConnectors = new List<string>();
        if (includeConnectors)
        {
            var states = await db.Set<ConnectorState>().AsNoTracking().ToListAsync(ct);
            enabledConnectors = [.. states.Where(s => s.IsEnabled).Select(s => s.SourceSystem)];
            await Run(["connector-stale", "connector-failing"], async () =>
            {
                await Task.CompletedTask;
                foreach (var s in states.Where(s => s.IsEnabled))
                {
                    if (s.LastSuccessAt is null)
                        found.Add(("connector-stale", s.SourceSystem, s.SourceSystem, "It has never synced successfully.", "/connectors"));
                    else if (now - s.LastSuccessAt.Value > TimeSpan.FromMinutes(options.StaleMinutes))
                        found.Add(("connector-stale", s.SourceSystem, s.SourceSystem, $"Last successful sync {Utc(s.LastSuccessAt)}, {Age(now - s.LastSuccessAt.Value)} ago.", "/connectors"));
                    if (s.ConsecutiveFailures >= options.FailureThreshold)
                        found.Add(("connector-failing", s.SourceSystem, s.SourceSystem, $"{s.ConsecutiveFailures} failed cycles in a row.", "/sync"));
                }
            });
            await Run(["connector-no-credential"], async () =>
            {
                var unreadable = new List<string>();
                foreach (var s in states.Where(s => s.IsEnabled))
                {
                    try { if (await credentials.GetAsync(s.SourceSystem, ct) is null)   // GetAsync, not KindAsync: Kind reads an unreadable file as "none", which would call a lost key ring "no credential"; the value is dropped at once, never kept or shown
                         found.Add(("connector-no-credential", s.SourceSystem, s.SourceSystem, "No credential is stored for it.", "/connectors")); }
                    catch (ConnectorException ex) { unreadable.Add($"{s.SourceSystem}: {ex.Message}"); }
                }
                if (unreadable.Count > 0) notEvaluated.Add(new("connector-no-credential", byKey["connector-no-credential"].Name, "The stored credential could not be read, so whether one exists is not known: " + string.Join("; ", unreadable)));
            });
            await Run(["webhook-quiet"], async () =>
            {
                var cutoff = now.AddDays(-options.WebhookQuietDays);
                var eps = await db.Set<InboundWebhookEndpoints>().AsNoTracking().Where(e => e.Status == "Active").ToListAsync(ct);
                foreach (var e in eps)
                {
                    var last = e.LastReceivedAt ?? e.CreatedAt;
                    if (last < cutoff)
                        found.Add(("webhook-quiet", e.Id, $"{e.Name} ({e.Source})", e.LastReceivedAt is null ? $"Nothing received since it was created on {Utc(e.CreatedAt)}." : $"Last event received {Utc(e.LastReceivedAt)}, {Age(now - e.LastReceivedAt.Value)} ago.", "/integrations"));
                }
            });
        }

        // ---- releases
        await Run(["release-no-owner", "release-past-target"], async () =>
        {
            await Task.CompletedTask;
            foreach (var t in open)
            {
                if (t.OwnerUserId is null && t.OwnerTeamId is null) found.Add(("release-no-owner", t.Id, trainName[t.Id], "No owner is set.", TrainPath(t.Id)));
                if (t.TargetReleaseDate < today) found.Add(("release-past-target", t.Id, trainName[t.Id], $"Target {t.TargetReleaseDate:yyyy-MM-dd}, {today.DayNumber - t.TargetReleaseDate.DayNumber} days ago; status {ReportCellsWords(t.CurrentStatus)}.", TrainPath(t.Id)));
            }
        });
        await Run(["release-no-gates"], async () =>
        {
            var with = (await db.Set<StageGates>().AsNoTracking().Select(g => g.ReleaseTrainId).Distinct().ToListAsync(ct)).ToHashSet();
            foreach (var t in open.Where(t => !with.Contains(t.Id))) found.Add(("release-no-gates", t.Id, trainName[t.Id], "It has no gates.", TrainPath(t.Id)));
        });
        await Run(["release-no-runbook"], async () =>
        {
            var with = (await db.Set<RunbookSteps>().AsNoTracking().Select(s => s.ReleaseTrainId).Distinct().ToListAsync(ct)).ToHashSet();
            foreach (var t in open.Where(t => !with.Contains(t.Id))) found.Add(("release-no-runbook", t.Id, trainName[t.Id], "Its runbook has no steps.", TrainPath(t.Id)));
        });
        await Run(["release-no-window"], async () =>
        {
            var with = (await db.Set<DeploymentWindows>().AsNoTracking().Select(w => w.ReleaseTrainId).ToListAsync(ct)).ToHashSet();
            foreach (var t in open.Where(t => !with.Contains(t.Id))) found.Add(("release-no-window", t.Id, trainName[t.Id], "No deployment window is set.", TrainPath(t.Id)));
        });
        if (includeConnectors && enabledConnectors.Count > 0)
            await Run(["release-no-external-link"], async () =>
            {
                var with = (await db.Set<ExternalLinks>().AsNoTracking().Where(l => l.EntityType == "Train").Select(l => l.ReleaseTrainId).Distinct().ToListAsync(ct)).ToHashSet();
                foreach (var t in open.Where(t => !with.Contains(t.Id)))
                    found.Add(("release-no-external-link", t.Id, trainName[t.Id], $"No issue is linked, while {string.Join(" and ", enabledConnectors)} {(enabledConnectors.Count == 1 ? "is" : "are")} enabled.", TrainPath(t.Id)));
            });
        else if (!includeConnectors)
            rules = [.. rules.Where(r => r.Key != "release-no-external-link")];   // the rule needs the connectors, which this person may not read: it is left out, not run

        // ---- gates and milestones
        var gates = await db.Set<StageGates>().AsNoTracking().Where(g => openIds.Contains(g.ReleaseTrainId) && !Closed.Contains(g.Status))
            .Select(g => new { g.Id, g.GateName, g.GateClass, g.ReleaseTrainId, g.DueOn, g.OwnerUserId, g.OwnerTeamId, g.LastChangedAt }).ToListAsync(ct);
        await Run(["gate-no-owner"], async () =>
        {
            var inactive = (await db.Set<Users>().AsNoTracking().Where(u => !u.IsActive).Select(u => u.Id).ToListAsync(ct)).ToHashSet();
            var staffed = (await db.Set<TeamMembers>().AsNoTracking().Join(db.Set<Users>().AsNoTracking().Where(u => u.IsActive), m => m.UserId, u => u.Id, (m, u) => m.TeamId).Distinct().ToListAsync(ct)).ToHashSet();
            var teamNames = await db.Set<Teams>().AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct);
            foreach (var g in gates)
            {
                if (g.OwnerUserId is { } u && inactive.Contains(u)) found.Add(("gate-no-owner", g.Id, $"{g.GateName} · {trainName[g.ReleaseTrainId]}", "Its owner's account is deactivated.", GatePath(g.ReleaseTrainId, g.Id)));
                else if (g.OwnerTeamId is { } tm && !staffed.Contains(tm)) found.Add(("gate-no-owner", g.Id, $"{g.GateName} · {trainName[g.ReleaseTrainId]}", $"Owned by team {teamNames.GetValueOrDefault(tm, tm)}, which has no active members.", GatePath(g.ReleaseTrainId, g.Id)));
            }
        });
        await Run(["gate-overdue-quiet"], async () =>
        {
            var late = gates.Where(g => g.DueOn < today).ToList();
            if (late.Count == 0) return;
            var ids = late.Select(g => g.Id).ToList();
            var transitions = (await db.Set<GateTransitions>().AsNoTracking().Where(x => ids.Contains(x.StageGateId)).GroupBy(x => x.StageGateId).Select(x => new { Id = x.Key, At = x.Max(y => y.OccurredAt) }).ToListAsync(ct)).ToDictionary(x => x.Id, x => x.At);
            var taskChanges = (await db.Set<ChecklistTasks>().AsNoTracking().Where(x => ids.Contains(x.StageGateId) && x.LastChangedAt != null).GroupBy(x => x.StageGateId).Select(x => new { Id = x.Key, At = x.Max(y => y.LastChangedAt) }).ToListAsync(ct)).ToDictionary(x => x.Id, x => x.At);
            var files = (await db.Set<Attachments>().AsNoTracking().Where(x => x.EntityType == "Gate" && ids.Contains(x.EntityId)).GroupBy(x => x.EntityId).Select(x => new { Id = x.Key, At = x.Max(y => y.UploadedAt) }).ToListAsync(ct)).ToDictionary(x => x.Id, x => (DateTime?)x.At);
            foreach (var g in late)
            {
                var last = new[] { g.LastChangedAt, transitions.GetValueOrDefault(g.Id), taskChanges.GetValueOrDefault(g.Id), files.GetValueOrDefault(g.Id) }.Where(d => d is not null).Select(d => d!.Value).DefaultIfEmpty(DateTime.MinValue).Max();
                var from = last == DateTime.MinValue ? g.DueOn : Max(g.DueOn, DateOnly.FromDateTime(last));
                var quiet = BusinessDays.Between(from, today, holidays);
                if (quiet >= options.QuietBusinessDays)
                    found.Add(("gate-overdue-quiet", g.Id, $"{g.GateName} · {trainName[g.ReleaseTrainId]}", $"Due {g.DueOn:yyyy-MM-dd}; no change for {quiet} business days.", GatePath(g.ReleaseTrainId, g.Id)));
            }
        });
        await Run(["gate-compliance-no-evidence"], async () =>
        {
            var comp = gates.Where(g => g.GateClass == "Compliance").ToList();
            if (comp.Count == 0) return;
            var ids = comp.Select(g => g.Id).ToList();
            var withTasks = (await db.Set<ChecklistTasks>().AsNoTracking().Where(x => ids.Contains(x.StageGateId)).Select(x => x.StageGateId).Distinct().ToListAsync(ct)).ToHashSet();
            var withFiles = (await db.Set<Attachments>().AsNoTracking().Where(x => x.EntityType == "Gate" && ids.Contains(x.EntityId)).Select(x => x.EntityId).Distinct().ToListAsync(ct)).ToHashSet();
            foreach (var g in comp.Where(g => !withTasks.Contains(g.Id) && !withFiles.Contains(g.Id)))
                found.Add(("gate-compliance-no-evidence", g.Id, $"{g.GateName} · {trainName[g.ReleaseTrainId]}", "No checklist task and no attachment.", GatePath(g.ReleaseTrainId, g.Id)));
        });
        var milestones = await db.Set<TrainMilestones>().AsNoTracking().Where(m => openIds.Contains(m.ReleaseTrainId) && !m.IsDone)
            .Select(m => new { m.Id, m.Name, m.ReleaseTrainId, m.DueOn, m.OwnerUserId, m.OwnerTeamId, m.LastChangedAt }).ToListAsync(ct);
        await Run(["milestone-no-owner", "milestone-overdue-quiet"], async () =>
        {
            await Task.CompletedTask;
            foreach (var m in milestones)
            {
                var subject = $"{m.Name} · {trainName[m.ReleaseTrainId]}";
                if (m.OwnerUserId is null && m.OwnerTeamId is null) found.Add(("milestone-no-owner", m.Id, subject, "No owner is set.", TrainPath(m.ReleaseTrainId)));
                if (m.DueOn < today)
                {
                    var from = m.LastChangedAt is { } c ? Max(m.DueOn, DateOnly.FromDateTime(c)) : m.DueOn;
                    var quiet = BusinessDays.Between(from, today, holidays);
                    if (quiet >= options.QuietBusinessDays) found.Add(("milestone-overdue-quiet", m.Id, subject, $"Due {m.DueOn:yyyy-MM-dd}; no change for {quiet} business days.", TrainPath(m.ReleaseTrainId)));
                }
            }
        });

        // ---- deployments and the catalogue
        var since = now.AddDays(-options.DeploymentLookbackDays);
        var deps = await db.Set<Deployments>().AsNoTracking().Where(d => (d.StartedAt ?? d.CreatedAt) >= since)
            .Select(d => new { d.Id, d.ExternalId, d.ReleaseTrainId, d.ReleaseVersion, d.CatalogServiceId }).ToListAsync(ct);
        var serviceNames = await db.Set<CatalogServices>().AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        await Run(["deployment-no-release"], async () =>
        {
            await Task.CompletedTask;
            foreach (var d in deps.Where(d => d.ReleaseTrainId is null))
                found.Add(("deployment-no-release", d.Id, $"{serviceNames.GetValueOrDefault(d.CatalogServiceId, "Unknown service")} {d.ReleaseVersion}", $"Deployment {d.ExternalId} is not linked to a release.", "/deployments"));
        });
        await Run(["deployment-out-of-order"], async () =>
        {
            var ids = deps.Select(d => d.Id).ToList();
            if (ids.Count == 0) return;
            var events = await db.Set<DeploymentEvents>().AsNoTracking().Where(e => ids.Contains(e.DeploymentId)).OrderBy(e => e.Id).Select(e => new { e.DeploymentId, e.OccurredAt }).ToListAsync(ct);
            foreach (var d in deps)
            {
                DateTime? max = null; var swapped = 0;
                foreach (var e in events.Where(e => e.DeploymentId == d.Id)) { if (max is { } m && e.OccurredAt < m) swapped++; if (max is null || e.OccurredAt > max) max = e.OccurredAt; }
                if (swapped > 0)
                    found.Add(("deployment-out-of-order", d.Id, $"{serviceNames.GetValueOrDefault(d.CatalogServiceId, "Unknown service")} {d.ReleaseVersion}", $"{swapped} {(swapped == 1 ? "event arrived" : "events arrived")} after a later one.", "/deployments"));
            }
        });
        await Run(["service-no-owner"], async () =>
        {
            var svc = await db.Set<CatalogServices>().AsNoTracking().Where(s => s.ArchivedAt == null && s.OwnerTeamId == null).ToListAsync(ct);
            foreach (var s in svc) found.Add(("service-no-owner", s.Id, $"{s.Name} ({s.ServiceKey})", "No owner team is set in the catalogue.", "/services"));
        });

        // ---- mutes
        var problem = mutes.Problem;
        var ws = WorkspaceScope.Current ?? WorkspaceIds.Default;
        var active = problem is not null ? [] : mutes.All.Where(m => m.WorkspaceId == ws && ParseUtc(m.ExpiresAt) > now).ToDictionary(m => m.FindingKey);
        var users = await db.Set<Users>().AsNoTracking().Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var all = found.Select(f =>
        {
            var rule = byKey[f.Rule];
            var key = f.Rule + ":" + f.EntityId;
            var mute = active.GetValueOrDefault(key);
            var view = mute is null ? null : new DataQualityMuteView(mute.Id, mute.Reason, users.GetValueOrDefault(mute.MutedByUserId, mute.MutedByUserId), mute.MutedAt, mute.ExpiresAt);
            return new DataQualityFinding(key, f.Rule, rule.Group, rule.Severity, DataQualitySeverity.Word(rule.Severity), f.Subject, f.Detail, f.Path, rule.WhoCanFix, view);
        })
        .OrderBy(f => f.Severity == DataQualitySeverity.NeedsAction ? 0 : 1).ThenBy(f => f.Group, StringComparer.Ordinal).ThenBy(f => f.RuleKey, StringComparer.Ordinal).ThenBy(f => f.Subject, StringComparer.Ordinal).ThenBy(f => f.Key, StringComparer.Ordinal).ToList();
        var live = all.Where(f => f.Mute is null).ToList();
        var muted = all.Where(f => f.Mute is not null).ToList();
        return new DataQualityReport(Utc(now), rules, live, muted, notEvaluated, live.Count(f => f.Severity == DataQualitySeverity.NeedsAction), live.Count(f => f.Severity == DataQualitySeverity.WorthALook), muted.Count, problem);
    }

    public async Task<DataQualitySummary> SummaryAsync(bool includeConnectors, CancellationToken ct = default)
    {
        var r = await GetAsync(includeConnectors, ct);
        return new(r.AsOf, r.NeedsAction, r.WorthALook, r.MutedCount, r.NotEvaluated.Count);
    }

    // ---- mutes --------------------------------------------------------------------------------------------------------------------------

    /// <summary>Mutes one current finding for <paramref name="days"/> days (default <see cref="DataQualityOptions.MuteDefaultDays"/>, at most <see cref="DataQualityOptions.MuteMaxDays"/>), with a written reason.</summary>
    public async Task<ServiceResult<DataQualityFinding>> MuteAsync(string findingKey, string? reason, int? days, bool includeConnectors, Actor actor, CancellationToken ct = default)
    {
        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length < DataQualityOptions.MinReasonLength)
            return ServiceResult<DataQualityFinding>.Fail(new GuardFailure(DataQualityGuards.MuteReason, $"Say why in at least {DataQualityOptions.MinReasonLength} characters, so the next person knows what was decided"));
        if (reason.Length > DataQualityOptions.MaxReasonLength)
            return ServiceResult<DataQualityFinding>.Fail(new GuardFailure(DataQualityGuards.MuteReason, $"The reason may be at most {DataQualityOptions.MaxReasonLength} characters"));
        var d = days ?? options.MuteDefaultDays;
        if (d < 1 || d > options.MuteMaxDays)
            return ServiceResult<DataQualityFinding>.Fail(new GuardFailure(DataQualityGuards.MuteDays, $"A mute lasts between 1 and {options.MuteMaxDays} days; it ends by itself and the finding comes back"));
        var report = await GetAsync(includeConnectors, ct);
        if (report.Muted.Any(f => f.Key == findingKey))
            return ServiceResult<DataQualityFinding>.Fail(new GuardFailure(DataQualityGuards.MuteAlready, "That finding is already muted"));
        var finding = report.Findings.FirstOrDefault(f => f.Key == findingKey);
        if (finding is null) return ServiceResult<DataQualityFinding>.Fail(new GuardFailure(DataQualityGuards.MuteUnknownFinding, "That finding is not on the list any more (the data may have been fixed)"));

        var ws = WorkspaceScope.Current ?? WorkspaceIds.Default;
        var now = Now;
        var mute = new DataQualityMute { Id = Guid.CreateVersion7().ToString(), WorkspaceId = ws, FindingKey = findingKey, RuleKey = finding.RuleKey, Reason = reason, MutedByUserId = actor.UserId, MutedAt = Utc(now), ExpiresAt = Utc(now.AddDays(d)) };
        var result = await WriteAsync(actor, mute.Id, "DataQualityMuted", null, new { mute.FindingKey, mute.RuleKey, finding.Subject, mute.Reason, mute.MutedAt, mute.ExpiresAt },
            list => { list.RemoveAll(m => m.WorkspaceId == ws && ParseUtc(m.ExpiresAt) <= now); list.Add(mute); }, ct);
        if (!result.IsOk) return result.Failed<DataQualityFinding>();
        return ServiceResult<DataQualityFinding>.Ok(finding with { Mute = new DataQualityMuteView(mute.Id, mute.Reason, "", mute.MutedAt, mute.ExpiresAt) });
    }

    /// <summary>Ends a mute early; the finding is back on the list at once.</summary>
    public async Task<ServiceResult<bool>> UnmuteAsync(string findingKey, Actor actor, CancellationToken ct = default)
    {
        var ws = WorkspaceScope.Current ?? WorkspaceIds.Default;
        var now = Now;
        var mute = mutes.Problem is null ? mutes.All.FirstOrDefault(m => m.WorkspaceId == ws && m.FindingKey == findingKey && ParseUtc(m.ExpiresAt) > now) : null;
        if (mute is null) return ServiceResult<bool>.NotFound("Mute");
        return await WriteAsync(actor, mute.Id, "DataQualityUnmuted", new { mute.FindingKey, mute.RuleKey, mute.Reason, mute.MutedAt, mute.ExpiresAt }, new { endedAt = Utc(now) }, list => list.RemoveAll(m => m.Id == mute.Id), ct);
    }

    /// <summary>The mute file's write and the audit row together; if the audit row cannot be committed the file is put back.</summary>
    private async Task<ServiceResult<bool>> WriteAsync(Actor actor, string entityId, string action, object? before, object? after, Action<List<DataQualityMute>> change, CancellationToken ct)
    {
        List<DataQualityMute>? undo = null;
        try
        {
            var result = await RunAsync(async db =>
            {
                try { undo = mutes.Update(change); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.LogError(ex, "A data-quality mute could not be written ({Action})", action);
                    return ServiceResult<bool>.Fail(new GuardFailure(DataQualityGuards.MuteStorage, $"The mute could not be saved: {ex.Message}. Nothing was changed."));
                }
                Audit(db, actor, null, ItemName, entityId, action, before, after);
                await db.SaveChangesAsync(ct);
                return ServiceResult<bool>.Ok(true);
            }, ct);
            if (result.IsOk) undo = null;
            return result;
        }
        catch
        {
            try { if (undo is not null) mutes.Restore(undo); }
            catch (Exception ex) { log.LogError(ex, "A data-quality mute could not be put back after its audit row failed ({Action}); check {Path}", action, mutes.Path); }
            throw;
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------------------

    private static string TrainPath(string trainId) => $"/trains/{Uri.EscapeDataString(trainId)}";
    private static string GatePath(string trainId, string gateId) => $"/trains/{Uri.EscapeDataString(trainId)}/gates/{Uri.EscapeDataString(gateId)}";
    private static DateOnly Max(DateOnly a, DateOnly b) => a > b ? a : b;
    private static string Utc(DateTime? t) => t is null ? "" : DateTime.SpecifyKind(t.Value, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static DateTime ParseUtc(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    private static string ReportCellsWords(string s) => Exports.Reports.ReportCells.Words(s).ToLowerInvariant();
    private static string Age(TimeSpan t) => t.TotalDays >= 2 ? $"{(int)t.TotalDays} days" : t.TotalHours >= 2 ? $"{(int)t.TotalHours} hours" : $"{Math.Max(1, (int)t.TotalMinutes)} minutes";
}
