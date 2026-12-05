using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.GitHub.Protection;

public sealed record ProtectionAppView(string Id, long AppId, string Status, int CredentialVersion, DateTime? CredentialsSetAt, DateTime? LastReceivedAt, DateTime? LastDecidedAt, bool CredentialsStored, int Version);
public sealed record ProtectionRuleView(string Id, string RepositoryId, string Repository, string EnvironmentName, string GateName, string Status, DateTime CreatedAt, int Version);
public sealed record ProtectionDecisionView(string Id, string Repository, string EnvironmentName, string? Ref, string? Sha, string? ReleaseTrainId, string? ReleaseTitle, string? GateName, string? GateStatusSeen, string State, string Reason,
    string? Comment, string CallbackStatus, int CallbackAttempts, string? LastError, int DuplicateCount, DateTime ReceivedAt, DateTime? LastCheckedAt, DateTime? DecidedAt, DateTime? CallbackAt, int Version);
public sealed record ProtectionRepositoryOption(string Id, string FullName);
public sealed record ProtectionStateView(ProtectionAppView? App, IReadOnlyList<ProtectionRuleView> Rules, IReadOnlyList<ProtectionDecisionView> Decisions, IReadOnlyList<ProtectionRepositoryOption> Repositories,
    IReadOnlyDictionary<string, string> Permissions, string Event, IReadOnlyList<string> Limits, int MaxRulesPerEnvironment, bool LinkConfigured);

/// <summary>
/// REOS-171: the connection of the protection App and the rules of a workspace. An administrator stores the App's id, private key and webhook secret (write-only: the audit rows name the App and the credential version, never a
/// value; the values live in the per-tenant secret store), ReleaseOS asks GitHub (<c>GET /app</c>) who the key belongs to, refuses an App that holds more than Deployments write and Metadata read, and the App stays <b>Disabled</b>
/// until an administrator enables it: a Disabled or Revoked App decides nothing and answers nothing. Every change writes one AuditEvents row in the transaction that makes it, stamps Version (If-Match gives 409 with the current row),
/// and takes time from the injected clock. Nothing here changes a gate or any status of a release.
/// </summary>
public sealed class GitHubProtectionService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IGitHubProtectionApi api, IGitHubProtectionCredentials credentials, PublicLinks links, ILogger<GitHubProtectionService> log, IRealtimePublisher? realtime = null)
    : ServiceBase(dbf, time, realtime)
{
    public const string AppEntity = "GitHubProtectionApp", RuleEntity = "GitHubProtectionRule", DecisionEntity = "GitHubProtectionDecision";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;
    private static GuardFailure Bad(string guard, string message) => new(guard, message);

    // ---- views ----------------------------------------------------------------------------------------------------------------------

    private async Task<ProtectionAppView> ViewAsync(GitHubProtectionApps a, CancellationToken ct) =>
        new(a.Id, a.AppId, a.Status, a.CredentialVersion, a.CredentialsSetAt, a.LastReceivedAt, a.LastDecidedAt, a.Status != GitHubProtectionStates.AppRevoked && await credentials.ExistsAsync(a.Id, ct), a.Version);

    public static Task<GitHubProtectionApps?> LiveAsync(ReleaseDbContext db, CancellationToken ct) =>
        db.Set<GitHubProtectionApps>().Where(a => a.Status != GitHubProtectionStates.AppRevoked).SingleOrDefaultAsync(ct);

    public static ProtectionDecisionView DecisionView(GitHubProtectionDecisions d, string? title) =>
        new(d.Id, d.Repository, d.EnvironmentName, d.Ref, d.Sha, d.ReleaseTrainId, title, d.GateName, d.GateStatusSeen, d.State, d.Reason, d.Comment, d.CallbackStatus, d.CallbackAttempts, d.LastError, d.DuplicateCount, d.ReceivedAt, d.LastCheckedAt, d.DecidedAt, d.CallbackAt, d.Version);

    public async Task<ProtectionStateView> GetStateAsync(CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var a = await db.Set<GitHubProtectionApps>().AsNoTracking().Where(x => x.Status != GitHubProtectionStates.AppRevoked).SingleOrDefaultAsync(ct);
        var repos = await db.Set<GitHubRepositories>().AsNoTracking().Where(r => r.Status == "Active").OrderBy(r => r.FullName).ToListAsync(ct);
        var repoNames = repos.ToDictionary(r => r.Id, r => r.FullName);
        var limits = GitHubProtectionLimits.Known;
        if (a is null) return new(null, [], [], [.. repos.Select(r => new ProtectionRepositoryOption(r.Id, r.FullName))], GitHubProtectionDefinition.Permissions, GitHubProtectionDefinition.Event, limits, GitHubProtectionLimits.MaxRulesPerEnvironment, links.BaseUrl is not null);
        var rules = await db.Set<GitHubProtectionRules>().AsNoTracking().Where(r => r.AppRowId == a.Id && r.Status == "Active").OrderBy(r => r.EnvironmentName).ToListAsync(ct);
        var allRepos = await db.Set<GitHubRepositories>().AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.FullName, ct);
        var decisions = await db.Set<GitHubProtectionDecisions>().AsNoTracking().Where(d => d.AppRowId == a.Id).OrderByDescending(d => d.ReceivedAt).ThenByDescending(d => d.Id).Take(50).ToListAsync(ct);
        var trainIds = decisions.Select(d => d.ReleaseTrainId).Where(x => x != null).Cast<string>().Distinct().ToList();
        var titles = await db.Set<ReleaseTrains>().AsNoTracking().Where(t => trainIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Title, ct);
        return new(await ViewAsync(a, ct),
            [.. rules.Select(r => new ProtectionRuleView(r.Id, r.RepositoryId, allRepos.GetValueOrDefault(r.RepositoryId, "(unlinked)"), r.EnvironmentName, r.GateName, r.Status, r.CreatedAt, r.Version))],
            [.. decisions.Select(d => DecisionView(d, d.ReleaseTrainId is { } t ? titles.GetValueOrDefault(t) : null))],
            [.. repos.Select(r => new ProtectionRepositoryOption(r.Id, r.FullName))], GitHubProtectionDefinition.Permissions, GitHubProtectionDefinition.Event, limits, GitHubProtectionLimits.MaxRulesPerEnvironment, links.BaseUrl is not null);
    }

    // ---- connecting (write-only credentials) ------------------------------------------------------------------------------------------

    public async Task<ServiceResult<ProtectionAppView>> ConnectAsync(long appId, string? privateKeyPem, string? webhookSecret, Actor actor, CancellationToken ct = default)
    {
        webhookSecret = webhookSecret?.Trim();
        if (appId <= 0) return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, "Enter the App id GitHub shows on the App's settings page"));
        if (string.IsNullOrWhiteSpace(privateKeyPem) || privateKeyPem.Length > 16_384) return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, "Paste the App's private key (the .pem file GitHub gave when the key was generated)"));
        if (GitHubJwt.ValidatePem(privateKeyPem) is { } problem) return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, problem));
        if (string.IsNullOrEmpty(webhookSecret) || webhookSecret.Length is < 16 or > 256 || webhookSecret.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, "Enter the webhook secret you gave the App (16 to 256 characters, no spaces)"));
        GitHubProtectionAppInfo info;
        try { info = await api.GetAppAsync(appId, privateKeyPem.Trim(), ct); }
        catch (ConnectorException ex) { return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, "GitHub did not accept the App id and key: " + ex.Message)); }
        if (info.AppId != appId) return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, "That key belongs to another GitHub App than the id you entered"));
        var extra = info.Permissions.Where(p => !(GitHubProtectionDefinition.Permissions.TryGetValue(p.Key, out var allowed) && (p.Value == allowed || (allowed == "read" && p.Value == "none")))).Select(p => $"{p.Key}: {p.Value}").Order().ToList();
        if (extra.Count > 0 || !info.Permissions.TryGetValue("deployments", out var dep) || dep != "write")
            return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, extra.Count > 0
                ? $"This App holds more than a deployment protection rule needs ({string.Join(", ", extra)}). Use an App with only Deployments (write) and Metadata (read); a protection App never needs more."
                : "This App does not hold the Deployments (write) permission, so it cannot answer a deployment. Add it on the App's permissions page."));
        if (!info.Events.Contains(GitHubProtectionDefinition.Event)) return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, "This App is not subscribed to the deployment protection rule event, so GitHub would never ask it. Subscribe it on the App's permissions page."));

        // The secret store writes its own rows (the tenant's key, the access log), so the credentials are stored BEFORE the transaction below, never inside it (SQLite has one writer).
        GitHubProtectionApps? live;
        await using (var db = await _dbf.CreateDbContextAsync(ct)) live = await LiveAsync(db, ct);
        if (live is not null && live.AppId != appId)
            return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, $"This workspace is connected to GitHub App {live.AppId}; revoke that connection first to connect another"));
        var id = live?.Id ?? Ids.New();
        await credentials.SetAsync(id, new GitHubProtectionSecret(privateKeyPem.Trim(), webhookSecret), ct);
        var result = await RunAsync<ProtectionAppView>(async db =>
        {
            var now = Now;
            var a = await LiveAsync(db, ct);
            string action; object? before = null;
            if (a is null)
            {
                a = new GitHubProtectionApps { Id = id, WorkspaceId = Ws, AppId = appId, CredentialsSetAt = now, CreatedByUserId = actor.UserId, CreatedAt = now };
                db.Set<GitHubProtectionApps>().Add(a); action = "Connect";
            }
            else
            {
                before = new { a.Status, a.CredentialVersion };
                a.CredentialsSetAt = now; a.CredentialVersion++; a.LastChangedByUserId = actor.UserId; a.LastChangedAt = now; a.Version++; action = "Reconnect";
            }
            Audit(db, actor, null, AppEntity, a.Id, action, before, new { appId = a.AppId, slug = info.Slug, a.Status, a.CredentialVersion });   // never the key or the secret
            await db.SaveChangesAsync(ct);
            return ServiceResult<ProtectionAppView>.Ok(await ViewAsync(a, ct));
        }, ct);
        if (!result.IsOk && live is null) await credentials.ClearAsync(id, ct);   // a connection that was not made keeps no credentials
        return result;
    }

    // ---- enable, disable, revoke ------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<ProtectionAppView>> EnableAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        await using (var db = await _dbf.CreateDbContextAsync(ct))
            if (await db.Set<GitHubProtectionApps>().AsNoTracking().Where(x => x.Id == id).Select(x => x.Status).SingleOrDefaultAsync(ct) == GitHubProtectionStates.AppRevoked)
                return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.Disabled, "This App was revoked; connect again"));
        GitHubProtectionSecret? secret;
        try { secret = await credentials.GetAsync(id, ct); }
        catch (InvalidOperationException ex) { return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.CredentialsInvalid, ex.Message)); }
        if (secret is null) return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.NotConfigured, "Store the App's id, private key and webhook secret first"));
        return await MoveAsync(id, GitHubProtectionStates.AppActive, "Enable", actor, expectedVersion, ct);
    }

    public Task<ServiceResult<ProtectionAppView>> DisableAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) => MoveAsync(id, GitHubProtectionStates.AppDisabled, "Disable", actor, expectedVersion, ct);

    private Task<ServiceResult<ProtectionAppView>> MoveAsync(string id, string to, string action, Actor actor, int? expectedVersion, CancellationToken ct) =>
        RunAsync<ProtectionAppView>(async db =>
        {
            var a = await db.Set<GitHubProtectionApps>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (a is null) return ServiceResult<ProtectionAppView>.NotFound("GitHub protection App");
            if (VersionMismatch(expectedVersion, a.Version)) return ServiceResult<ProtectionAppView>.Conflict(await ViewAsync(a, ct));
            if (a.Status == GitHubProtectionStates.AppRevoked) return ServiceResult<ProtectionAppView>.Fail(Bad(GitHubProtectionGuards.Disabled, "This App was revoked; connect again"));
            if (a.Status == to) return ServiceResult<ProtectionAppView>.Ok(await ViewAsync(a, ct));
            var before = new { a.Status };
            a.Status = to; a.LastChangedByUserId = actor.UserId; a.LastChangedAt = Now; a.Version++;
            Audit(db, actor, null, AppEntity, a.Id, action, before, new { a.Status });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ProtectionAppView>.Ok(await ViewAsync(a, ct));
        }, ct);

    /// <summary>Final: the credentials are removed and the rules are removed with them. Decisions are kept (they are the audit trail). A deployment that was held stays waiting on GitHub until GitHub gives up (30 days) or someone answers it there.</summary>
    public async Task<ServiceResult<ProtectionAppView>> RevokeAsync(string id, Actor? actor, int? expectedVersion, string reason, CancellationToken ct = default)
    {
        var r = await RunAsync<ProtectionAppView>(async db =>
        {
            var a = await db.Set<GitHubProtectionApps>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (a is null) return ServiceResult<ProtectionAppView>.NotFound("GitHub protection App");
            if (VersionMismatch(expectedVersion, a.Version)) return ServiceResult<ProtectionAppView>.Conflict(await ViewAsync(a, ct));
            if (a.Status == GitHubProtectionStates.AppRevoked) return ServiceResult<ProtectionAppView>.Ok(await ViewAsync(a, ct));
            var now = Now; var before = new { a.Status };
            a.Status = GitHubProtectionStates.AppRevoked; a.LastChangedByUserId = actor?.UserId; a.LastChangedAt = now; a.Version++;
            await db.SaveChangesAsync(ct);
            var rules = await db.Set<GitHubProtectionRules>().Where(x => x.AppRowId == a.Id && x.Status == "Active").ToListAsync(ct);
            foreach (var x in rules) { x.Status = "Removed"; x.LastChangedByUserId = actor?.UserId; x.LastChangedAt = now; x.Version++; }
            var held = await db.Set<GitHubProtectionDecisions>().CountAsync(d => d.AppRowId == a.Id && d.State == GitHubProtectionStates.Held, ct);
            Audit(db, actor, null, AppEntity, a.Id, "Revoke", before, new { a.Status, reason = reason.Length > 200 ? reason[..200] : reason, rulesRemoved = rules.Count, heldDeploymentsLeftOnGitHub = held });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ProtectionAppView>.Ok(await ViewAsync(a, ct));
        }, ct);
        if (r.IsOk) await credentials.ClearAsync(id, ct);
        return r;
    }

    // ---- rules ------------------------------------------------------------------------------------------------------------------------

    public Task<ServiceResult<ProtectionRuleView>> AddRuleAsync(string? repositoryId, string? environmentName, string? gateName, Actor actor, CancellationToken ct = default) =>
        RunAsync<ProtectionRuleView>(async db =>
        {
            var a = await LiveAsync(db, ct);
            if (a is null) return ServiceResult<ProtectionRuleView>.Fail(Bad(GitHubProtectionGuards.NotConfigured, "Connect the protection App first"));
            var env = environmentName?.Trim(); var gate = gateName?.Trim();
            var f = new List<GuardFailure>();
            if (string.IsNullOrEmpty(env) || env.Length > 255 || env.Any(char.IsControl)) f.Add(Bad(GitHubProtectionGuards.RuleInvalid, "Enter the name of the GitHub environment exactly as GitHub shows it (at most 255 characters)"));
            if (string.IsNullOrEmpty(gate) || gate.Length > 100 || gate.Any(char.IsControl)) f.Add(Bad(GitHubProtectionGuards.RuleInvalid, "Enter the name of the gate a release must have Certified (at most 100 characters), for example the CERT gate of your template"));
            if (f.Count > 0) return ServiceResult<ProtectionRuleView>.Fail(f);
            var repo = string.IsNullOrWhiteSpace(repositoryId) ? null : await db.Set<GitHubRepositories>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == repositoryId && r.Status == "Active", ct);
            if (repo is null) return ServiceResult<ProtectionRuleView>.Fail(Bad(GitHubProtectionGuards.RepositoryNotLinked, "Choose a repository linked under Integrations, GitHub: a deployment finds its release through that repository's tags and manifests"));
            if (await db.Set<GitHubProtectionRules>().AnyAsync(r => r.RepositoryId == repo.Id && r.EnvironmentName == env && r.Status == "Active", ct))
                return ServiceResult<ProtectionRuleView>.Fail(Bad(GitHubProtectionGuards.RuleExists, $"Environment \"{env}\" of {repo.FullName} already has a rule; remove it first to change its gate"));
            var now = Now;
            var rule = new GitHubProtectionRules { WorkspaceId = Ws, AppRowId = a.Id, RepositoryId = repo.Id, EnvironmentName = env!, GateName = gate!, CreatedByUserId = actor.UserId, CreatedAt = now };
            db.Set<GitHubProtectionRules>().Add(rule);
            Audit(db, actor, null, RuleEntity, rule.Id, "Add", null, new { repository = repo.FullName, environment = env, gate });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ProtectionRuleView>.Ok(new(rule.Id, repo.Id, repo.FullName, rule.EnvironmentName, rule.GateName, rule.Status, rule.CreatedAt, rule.Version));
        }, ct);

    public Task<ServiceResult<ProtectionRuleView>> RemoveRuleAsync(string ruleId, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync<ProtectionRuleView>(async db =>
        {
            var r = await db.Set<GitHubProtectionRules>().SingleOrDefaultAsync(x => x.Id == ruleId, ct);
            if (r is null) return ServiceResult<ProtectionRuleView>.NotFound("Protection rule");
            var repo = await db.Set<GitHubRepositories>().AsNoTracking().Where(x => x.Id == r.RepositoryId).Select(x => x.FullName).SingleOrDefaultAsync(ct) ?? "(unlinked)";
            ProtectionRuleView V() => new(r.Id, r.RepositoryId, repo, r.EnvironmentName, r.GateName, r.Status, r.CreatedAt, r.Version);
            if (VersionMismatch(expectedVersion, r.Version)) return ServiceResult<ProtectionRuleView>.Conflict(V());
            if (r.Status == "Removed") return ServiceResult<ProtectionRuleView>.Ok(V());
            r.Status = "Removed"; r.LastChangedByUserId = actor.UserId; r.LastChangedAt = Now; r.Version++;
            Audit(db, actor, null, RuleEntity, r.Id, "Remove", new { status = "Active" }, new { status = "Removed", repository = repo, environment = r.EnvironmentName, gate = r.GateName });
            await db.SaveChangesAsync(ct);
            return ServiceResult<ProtectionRuleView>.Ok(V());
        }, ct);

    /// <summary>Stamps the App as having received a delivery or made a decision. A heartbeat, not a change: no Version bump and no audit row (the decision row is the record).</summary>
    public async Task TouchAsync(string appRowId, bool decided, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            var now = Now;
            if (decided) await db.Set<GitHubProtectionApps>().Where(a => a.Id == appRowId).ExecuteUpdateAsync(s => s.SetProperty(a => a.LastDecidedAt, now), ct);
            else await db.Set<GitHubProtectionApps>().Where(a => a.Id == appRowId && (a.LastReceivedAt == null || a.LastReceivedAt < now.AddMinutes(-1))).ExecuteUpdateAsync(s => s.SetProperty(a => a.LastReceivedAt, now), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "The GitHub protection heartbeat for {AppId} could not be written", appRowId); }
    }
}
