using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.GitHub;

public sealed record GitHubInstallationView(string Id, long InstallationId, long AppId, string AccountLogin, string Status, IReadOnlyDictionary<string, string> Permissions, bool ReadOnly, DateTime? LastSyncedAt, int Version);
public sealed record GitHubRepositoryView(string Id, string InstallationRowId, string FullName, string Status, DateTime? LastSyncedAt, int Tags, int PullRequests, int Version);
public sealed record GitHubTagView(string Name, string Sha, DateTime? CommitAt, string? ReleaseName, DateTime? ReleasePublishedAt, bool Prerelease);
public sealed record GitHubManifestItemView(int Number, string Title, string? Author, DateTime MergedAt, string MergeCommitSha);
public sealed record GitHubManifestView(string Id, string TrainId, string Repository, string FromTag, string ToTag, string FromSha, string ToSha, int CommitCount, int PullRequestCount, string BuiltBy, DateTime BuiltAt, IReadOnlyList<GitHubManifestItemView> Items);
public sealed record GitHubStateView(bool KeyStored, IReadOnlyList<GitHubInstallationView> Installations, IReadOnlyList<GitHubRepositoryView> Repositories);
public sealed record GitHubSyncResult(string Repository, int Tags, int TagsAdded, int Releases);

/// <summary>
/// REOS-170 (D61): the GitHub App, read-only. Registers installations per workspace (the App's private key is a Data Protection file, never a row), links repositories, reads tags and releases, and builds the release manifest:
/// the merged pull requests between two tags, linked to a release and kept as a snapshot the evidence pack lists. Nothing here writes to GitHub: every call is a GET (see <see cref="IGitHubApi"/>) and an installation that holds
/// a write or admin permission is refused (here, in the REST client, and by a database trigger).
/// <para><b>Audited</b> (rule 3): every change writes one AuditEvents row in the transaction that makes it; a manifest's row carries the release's id. <b>Never silent</b> (rule 8): a GitHub failure is mapped to its class and becomes
/// a SyncAlerts row (source SyncEngine, one per installation and class) with the live push of <see cref="SyncAlertWriter"/>; one clean call resolves them. Time comes from the injected TimeProvider.</para>
/// </summary>
public sealed class GitHubAppService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IGitHubApi api, IGitHubAppCredentials credentials, SyncAlertWriter alerts, ILogger<GitHubAppService> log, IRealtimePublisher? realtime = null)
    : ServiceBase(dbf, time, realtime)
{
    public const string InstallationEntity = "GitHubInstallation", RepositoryEntity = "GitHubRepository", ManifestEntity = "GitHubManifest", KeyEntity = "GitHubAppKey";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;
    private static readonly string[] AlertKinds = ["AuthFailed", "NotFound", "RateLimited", "ParseError", "Unreachable"];

    // ---- views ----------------------------------------------------------------------------------------------------------------------

    private static Dictionary<string, string> PermissionsOf(string json)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static GitHubInstallationView View(GitHubInstallations i) =>
        new(i.Id, i.InstallationId, i.AppId, i.AccountLogin, i.Status, PermissionsOf(i.GrantedPermissions), GitHubAppDefinition.IsReadOnlyJson(i.GrantedPermissions), i.LastSyncedAt, i.Version);

    public async Task<GitHubStateView> GetStateAsync(CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var inst = await db.Set<GitHubInstallations>().AsNoTracking().Where(i => i.Status != "Removed").OrderBy(i => i.AccountLogin).ToListAsync(ct);
        var repos = await db.Set<GitHubRepositories>().AsNoTracking().OrderBy(r => r.FullName).ToListAsync(ct);
        var tagCounts = await db.Set<GitHubTags>().AsNoTracking().GroupBy(t => t.RepositoryId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var prCounts = await db.Set<GitHubPullRequests>().AsNoTracking().GroupBy(t => t.RepositoryId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var live = inst.Select(i => i.Id).ToHashSet();
        return new(await credentials.ExistsAsync(ct), [.. inst.Select(View)],
            [.. repos.Where(r => live.Contains(r.InstallationRowId)).Select(r => new GitHubRepositoryView(r.Id, r.InstallationRowId, r.FullName, r.Status, r.LastSyncedAt, tagCounts.GetValueOrDefault(r.Id), prCounts.GetValueOrDefault(r.Id), r.Version))]);
    }

    // ---- the App's key (write-only: the audit row names the App id, never the key) --------------------------------------------------------

    public async Task<ServiceResult<bool>> SaveAppKeyAsync(long appId, string? privateKeyPem, Actor actor, CancellationToken ct = default)
    {
        if (appId <= 0) return Bad<bool>(GitHubGuards.CredentialsInvalid, "Enter the App id GitHub shows on the App's settings page");
        if (string.IsNullOrWhiteSpace(privateKeyPem) || privateKeyPem.Length > 16_384) return Bad<bool>(GitHubGuards.CredentialsInvalid, "Paste the App's private key (the .pem file GitHub gave when the key was generated)");
        if (GitHubJwt.ValidatePem(privateKeyPem) is { } problem) return Bad<bool>(GitHubGuards.CredentialsInvalid, problem);
        await credentials.SetAsync(new GitHubAppSecret(appId, privateKeyPem.Trim()), ct);
        return await RunAsync<bool>(async db =>
        {
            Audit(db, actor, null, KeyEntity, Ws, "Set", after: new { appId });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
    }

    public async Task<ServiceResult<bool>> ClearAppKeyAsync(Actor actor, CancellationToken ct = default)
    {
        var had = await credentials.ClearAsync(ct);
        return await RunAsync<bool>(async db =>
        {
            Audit(db, actor, null, KeyEntity, Ws, "Cleared", after: new { had });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
    }

    // ---- installations --------------------------------------------------------------------------------------------------------------

    private static ServiceResult<T> Bad<T>(string guard, string message) => ServiceResult<T>.Fail(new GuardFailure(guard, message));

    /// <summary>Asks GitHub who the installation belongs to and what it may do, and records it. Refused (nothing stored) when it holds any permission above read.</summary>
    public async Task<ServiceResult<GitHubInstallationView>> RegisterInstallationAsync(long installationId, Actor actor, CancellationToken ct = default)
    {
        if (installationId <= 0) return Bad<GitHubInstallationView>(GitHubGuards.NotWorkspaceInstallation, "Enter the installation id (the number at the end of the installation's settings address)");
        if (!await credentials.ExistsAsync(ct)) return Bad<GitHubInstallationView>(GitHubGuards.NotConfigured, "Store the GitHub App's id and private key first");
        GitHubInstallationInfo info;
        try { info = await api.GetInstallationAsync(installationId, ct); }
        catch (ConnectorException ex) { await FailAsync(ex, $"installation:{installationId}", "installation " + installationId, ct); return Bad<GitHubInstallationView>("GitHub" + ConnectorErrorClassifier.AlertKind(ex.Kind), ex.Message); }
        if (!GitHubAppDefinition.IsReadOnly(info.Permissions))
            return Bad<GitHubInstallationView>(GitHubGuards.WriteDenied, "This installation holds a write or admin permission. ReleaseOS only uses a read-only GitHub App: change the App's permissions to read-only on GitHub and install it again.");
        await ResolveAsync($"installation:{installationId}", ct);
        var perms = JsonSerializer.Serialize(info.Permissions);
        return await RunAsync<GitHubInstallationView>(async db =>
        {
            var now = Now;
            var i = await db.Set<GitHubInstallations>().SingleOrDefaultAsync(x => x.InstallationId == installationId, ct);
            object? before = null; string action;
            if (i is null)
            {
                i = new GitHubInstallations { WorkspaceId = Ws, InstallationId = installationId, AppId = info.AppId, AccountLogin = info.AccountLogin, GrantedPermissions = perms, Status = info.Suspended ? "Suspended" : "Active", CreatedByUserId = actor.UserId, CreatedAt = now };
                db.Set<GitHubInstallations>().Add(i); action = "Register";
            }
            else
            {
                before = View(i);
                i.AppId = info.AppId; i.AccountLogin = info.AccountLogin; i.GrantedPermissions = perms; i.Status = info.Suspended ? "Suspended" : "Active"; i.LastChangedByUserId = actor.UserId; i.LastChangedAt = now; i.Version++; action = "Refresh";
            }
            Audit(db, actor, null, InstallationEntity, i.Id, action, before, View(i));
            await db.SaveChangesAsync(ct);
            return ServiceResult<GitHubInstallationView>.Ok(View(i));
        }, ct);
    }

    public async Task<ServiceResult<GitHubInstallationView>> RefreshInstallationAsync(string id, Actor actor, CancellationToken ct = default)
    {
        long installationId;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            var i = await db.Set<GitHubInstallations>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.Status != "Removed", ct);
            if (i is null) return ServiceResult<GitHubInstallationView>.NotFound("GitHub installation");
            installationId = i.InstallationId;
        }
        var r = await RegisterInstallationAsync(installationId, actor, ct);
        if (r.Failures.Any(f => f.Guard == GitHubGuards.WriteDenied))
        {
            // It widened to write after it was registered: stop using it (the stored permissions stay as they were, because the database refuses a write permission) and say so.
            await RunAsync<bool>(async db =>
            {
                var i = await db.Set<GitHubInstallations>().SingleAsync(x => x.Id == id, ct);
                if (i.Status == "Active") { i.Status = "Suspended"; i.LastChangedByUserId = actor.UserId; i.LastChangedAt = Now; i.Version++; Audit(db, actor, null, InstallationEntity, i.Id, "Suspend", after: new { reason = "write permission" }); await db.SaveChangesAsync(ct); }
                return ServiceResult<bool>.Ok(true);
            }, ct);
            await alerts.RaiseAsync("SyncEngine", "AuthFailed", $"github:installation:{installationId}:write", "A GitHub installation now holds a write or admin permission. ReleaseOS suspended it: it only uses a read-only App.", null, ct);
        }
        return r;
    }

    public Task<ServiceResult<bool>> RemoveInstallationAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync<bool>(async db =>
        {
            var i = await db.Set<GitHubInstallations>().SingleOrDefaultAsync(x => x.Id == id && x.Status != "Removed", ct);
            if (i is null) return ServiceResult<bool>.NotFound("GitHub installation");
            if (VersionMismatch(expectedVersion, i.Version)) return ServiceResult<bool>.Conflict(View(i));
            var before = View(i);
            i.Status = "Removed"; i.LastChangedByUserId = actor.UserId; i.LastChangedAt = Now; i.Version++;
            foreach (var r in await db.Set<GitHubRepositories>().Where(r => r.InstallationRowId == id && r.Status == "Active").ToListAsync(ct))
            { r.Status = "Unlinked"; r.LastChangedByUserId = actor.UserId; r.LastChangedAt = Now; r.Version++; Audit(db, actor, null, RepositoryEntity, r.Id, "Unlink", after: new { reason = "installation removed", r.FullName }); }
            Audit(db, actor, null, InstallationEntity, i.Id, "Remove", before, View(i));
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    // ---- repositories ---------------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<GitHubRepositoryView>> LinkRepositoryAsync(string installationRowId, string? fullName, Actor actor, CancellationToken ct = default)
    {
        var name = GitHubNames.Repository(fullName);
        if (name is null) return Bad<GitHubRepositoryView>(GitHubGuards.RepositoryInvalid, "Enter the repository as owner/name, for example acme/shop");
        var r = await RunAsync<GitHubRepositoryView>(async db =>
        {
            var i = await db.Set<GitHubInstallations>().SingleOrDefaultAsync(x => x.Id == installationRowId, ct);
            if (i is null) return ServiceResult<GitHubRepositoryView>.NotFound("GitHub installation");
            if (i.Status != "Active") return Bad<GitHubRepositoryView>(GitHubGuards.InstallationInactive, $"The installation is {i.Status}; refresh it or register it again");
            if (!name.StartsWith(i.AccountLogin.ToLowerInvariant() + "/", StringComparison.Ordinal)) return Bad<GitHubRepositoryView>(GitHubGuards.RepositoryInvalid, $"The installation belongs to {i.AccountLogin}; its repositories start with {i.AccountLogin.ToLowerInvariant()}/");
            var now = Now;
            var repo = await db.Set<GitHubRepositories>().SingleOrDefaultAsync(x => x.FullName == name, ct);
            string action;
            if (repo is null) { repo = new GitHubRepositories { WorkspaceId = Ws, InstallationRowId = i.Id, FullName = name, CreatedByUserId = actor.UserId, CreatedAt = now }; db.Set<GitHubRepositories>().Add(repo); action = "Link"; }
            else if (repo.Status == "Active" && repo.InstallationRowId == i.Id) return Bad<GitHubRepositoryView>(GitHubGuards.RepositoryInvalid, "That repository is already linked");
            else { repo.Status = "Active"; repo.InstallationRowId = i.Id; repo.LastChangedByUserId = actor.UserId; repo.LastChangedAt = now; repo.Version++; action = "Relink"; }
            Audit(db, actor, null, RepositoryEntity, repo.Id, action, after: new { repo.FullName, installation = i.AccountLogin });
            await db.SaveChangesAsync(ct);
            return ServiceResult<GitHubRepositoryView>.Ok(new(repo.Id, repo.InstallationRowId, repo.FullName, repo.Status, repo.LastSyncedAt, 0, 0, repo.Version));
        }, ct);
        return r;
    }

    public Task<ServiceResult<bool>> UnlinkRepositoryAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync<bool>(async db =>
        {
            var r = await db.Set<GitHubRepositories>().SingleOrDefaultAsync(x => x.Id == id && x.Status == "Active", ct);
            if (r is null) return ServiceResult<bool>.NotFound("GitHub repository");
            if (VersionMismatch(expectedVersion, r.Version)) return ServiceResult<bool>.Conflict(r);
            r.Status = "Unlinked"; r.LastChangedByUserId = actor.UserId; r.LastChangedAt = Now; r.Version++;
            Audit(db, actor, null, RepositoryEntity, r.Id, "Unlink", after: new { r.FullName });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    private sealed record RepoCtx(string Id, string FullName, long InstallationId, string InstallationRowId, string Account);

    private async Task<(RepoCtx? Ctx, ServiceResult<T>? Failure)> LoadRepoAsync<T>(string repositoryId, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var row = await (from r in db.Set<GitHubRepositories>().AsNoTracking() join i in db.Set<GitHubInstallations>().AsNoTracking() on r.InstallationRowId equals i.Id where r.Id == repositoryId
                         select new { r.Id, r.FullName, r.Status, i.InstallationId, InstallationRowId = i.Id, i.AccountLogin, InstStatus = i.Status }).SingleOrDefaultAsync(ct);
        if (row is null) return (null, ServiceResult<T>.NotFound("GitHub repository"));
        if (row.Status != "Active") return (null, Bad<T>(GitHubGuards.RepositoryNotLinked, "That repository is not linked any more; link it again"));
        if (row.InstStatus != "Active") return (null, Bad<T>(GitHubGuards.InstallationInactive, $"The installation is {row.InstStatus}; refresh it or register it again"));
        return (new RepoCtx(row.Id, row.FullName, row.InstallationId, row.InstallationRowId, row.AccountLogin), null);
    }

    // ---- reading tags and releases --------------------------------------------------------------------------------------------------

    /// <summary>Reads the repository's tags and releases from GitHub and records them. Idempotent: a tag already known is only touched.</summary>
    public async Task<ServiceResult<GitHubSyncResult>> SyncRepositoryAsync(string repositoryId, Actor? actor, CancellationToken ct = default)
    {
        var (c, fail) = await LoadRepoAsync<GitHubSyncResult>(repositoryId, ct);
        if (c is null) return fail!;
        IReadOnlyList<GitHubTagInfo> tags; IReadOnlyList<GitHubReleaseInfo> releases;
        try { tags = await api.ListTagsAsync(c.InstallationId, c.FullName, ct); releases = await api.ListReleasesAsync(c.InstallationId, c.FullName, ct); }
        catch (ConnectorException ex) { await FailAsync(ex, $"installation:{c.InstallationId}", $"{c.Account}/{c.FullName}", ct); return Bad<GitHubSyncResult>("GitHub" + ConnectorErrorClassifier.AlertKind(ex.Kind), ex.Message); }
        await ResolveAsync($"installation:{c.InstallationId}", ct);
        return await RunAsync<GitHubSyncResult>(async db =>
        {
            var now = Now;
            var known = await db.Set<GitHubTags>().Where(t => t.RepositoryId == c.Id).ToDictionaryAsync(t => t.Name, ct);
            var added = 0; var withRelease = 0;
            foreach (var t in tags)
            {
                if (!known.TryGetValue(t.Name, out var row)) { row = new GitHubTags { WorkspaceId = Ws, RepositoryId = c.Id, Name = t.Name, CommitSha = t.Sha, FirstSeenAt = now, LastSeenAt = now }; db.Set<GitHubTags>().Add(row); known[t.Name] = row; added++; }
                else { if (row.CommitSha != t.Sha) { row.CommitSha = t.Sha; row.CommitAt = null; } row.LastSeenAt = now; }
            }
            foreach (var r in releases.Where(r => !r.Draft && r.PublishedAt is not null))
                if (known.TryGetValue(r.TagName, out var row)) { row.ReleaseName = r.Name is null ? null : GitHubNames.Cut(GitHubNames.Clean(r.Name), 200); row.ReleasePublishedAt = r.PublishedAt; row.IsPrerelease = r.Prerelease; withRelease++; }
            var repo = await db.Set<GitHubRepositories>().SingleAsync(x => x.Id == c.Id, ct);
            repo.LastSyncedAt = now;
            var inst = await db.Set<GitHubInstallations>().SingleAsync(x => x.Id == c.InstallationRowId, ct);
            inst.LastSyncedAt = now;
            var result = new GitHubSyncResult(c.FullName, tags.Count, added, withRelease);
            Audit(db, actor, null, RepositoryEntity, c.Id, "Sync", after: result);
            await db.SaveChangesAsync(ct);
            return ServiceResult<GitHubSyncResult>.Ok(result);
        }, ct);
    }

    /// <summary>False for a repository that is not in this workspace (the filter hides another's): the endpoint answers 404 for it, as it does for every row of another workspace.</summary>
    public async Task<bool> RepositoryExistsAsync(string repositoryId, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await db.Set<GitHubRepositories>().AsNoTracking().AnyAsync(r => r.Id == repositoryId, ct);
    }

    public async Task<bool> ReleaseExistsAsync(string trainId, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await db.Set<ReleaseTrains>().AsNoTracking().AnyAsync(t => t.Id == trainId, ct);
    }

    public async Task<IReadOnlyList<GitHubTagView>> ListTagsAsync(string repositoryId, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var rows = await db.Set<GitHubTags>().AsNoTracking().Where(t => t.RepositoryId == repositoryId).ToListAsync(ct);
        return [.. rows.OrderByDescending(t => t.CommitAt ?? t.ReleasePublishedAt ?? t.FirstSeenAt).ThenByDescending(t => t.Name, StringComparer.Ordinal).Select(t => new GitHubTagView(t.Name, t.CommitSha, t.CommitAt, t.ReleaseName, t.ReleasePublishedAt, t.IsPrerelease))];
    }

    // ---- the manifest ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The merged pull requests between two tags, linked to a release. GitHub is asked for the commits from <paramref name="fromTag"/> (exclusive) to <paramref name="toTag"/> (inclusive) and for the repository's merged
    /// pull requests; a pull request is in the manifest when its merge commit is among those commits (<see cref="GitHubManifestRules.Select"/>). The result is stored as a snapshot; a rebuild is a new one.
    /// </summary>
    public async Task<ServiceResult<GitHubManifestView>> BuildManifestAsync(string trainId, string repositoryId, string? fromTag, string? toTag, Actor actor, CancellationToken ct = default)
    {
        var from = GitHubNames.Tag(fromTag); var to = GitHubNames.Tag(toTag);
        if (from is null || to is null) return Bad<GitHubManifestView>(GitHubGuards.ManifestInvalid, "Pick the two tags the release is between");
        if (from == to) return Bad<GitHubManifestView>(GitHubGuards.ManifestInvalid, "The two tags are the same tag; pick an earlier tag to start from");
        var (c, fail) = await LoadRepoAsync<GitHubManifestView>(repositoryId, ct);
        if (c is null) return fail!;
        string trainTitle;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            var t = await db.Set<ReleaseTrains>().AsNoTracking().Where(x => x.Id == trainId).Select(x => new { x.Title, x.ArchivedAt }).SingleOrDefaultAsync(ct);
            if (t is null) return ServiceResult<GitHubManifestView>.NotFound("Release");
            if (t.ArchivedAt is not null) return Bad<GitHubManifestView>(GitHubGuards.ReleaseUnknown, "The release is archived; a manifest cannot be built for it");
            trainTitle = t.Title;
        }

        var tags = await TagShasAsync(c.Id, [from, to], ct);
        if (tags.Count < 2)
        {
            var synced = await SyncRepositoryAsync(c.Id, actor, ct);   // a tag GitHub has but ReleaseOS has not seen yet (a push event can be late): read the tags once, then decide
            if (!synced.IsOk) return ServiceResult<GitHubManifestView>.Fail(synced.Failures);
            tags = await TagShasAsync(c.Id, [from, to], ct);
        }
        foreach (var n in new[] { from, to })
            if (!tags.ContainsKey(n)) return Bad<GitHubManifestView>(GitHubGuards.TagUnknown, $"GitHub has no tag \"{n}\" in {c.FullName}");

        IReadOnlyList<string> shas; IReadOnlyList<GitHubPull> pulls; DateTime? fromDate, toDate;
        try
        {
            fromDate = await api.GetCommitDateAsync(c.InstallationId, c.FullName, tags[from], ct);
            toDate = await api.GetCommitDateAsync(c.InstallationId, c.FullName, tags[to], ct);
            if (fromDate is { } f && toDate is { } t && t < f) return Bad<GitHubManifestView>(GitHubGuards.ManifestInvalid, $"\"{to}\" is older than \"{from}\": pick the older tag first");
            shas = await api.CompareAsync(c.InstallationId, c.FullName, tags[from], tags[to], ct);
            pulls = await api.ListMergedPullsAsync(c.InstallationId, c.FullName, fromDate ?? DateTime.UnixEpoch, ct);
        }
        catch (ConnectorException ex) { await FailAsync(ex, $"installation:{c.InstallationId}", $"{c.Account}/{c.FullName}", ct); return Bad<GitHubManifestView>("GitHub" + ConnectorErrorClassifier.AlertKind(ex.Kind), ex.Message); }
        await ResolveAsync($"installation:{c.InstallationId}", ct);

        var chosen = GitHubManifestRules.Select(pulls, shas.ToHashSet());
        return await RunAsync<GitHubManifestView>(async db =>
        {
            var now = Now;
            var me = await db.Set<Users>().AsNoTracking().Where(u => u.Id == actor.UserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? actor.UserId;
            // The pull requests are recorded (first seen by a sync) so the weekly view and the webhook's own rows agree; a known one is only touched.
            var known = await db.Set<GitHubPullRequests>().Where(p => p.RepositoryId == c.Id).ToDictionaryAsync(p => p.Number, ct);
            foreach (var p in chosen)
            {
                if (known.TryGetValue(p.Number, out var row)) { row.Title = p.Title; row.AuthorLogin = p.Author; row.LastSeenAt = now; continue; }
                db.Set<GitHubPullRequests>().Add(new GitHubPullRequests { WorkspaceId = Ws, RepositoryId = c.Id, Number = p.Number, Title = p.Title, AuthorLogin = p.Author, BaseRef = p.BaseRef, MergedAt = p.MergedAt, MergeCommitSha = p.MergeCommitSha, Source = "Sync", FirstSeenAt = now, LastSeenAt = now });
            }
            var m = new GitHubManifests { WorkspaceId = Ws, ReleaseTrainId = trainId, RepositoryId = c.Id, FromTag = from, ToTag = to, FromSha = tags[from], ToSha = tags[to], CommitCount = shas.Count, PullRequestCount = chosen.Count, BuiltByUserId = actor.UserId, BuiltAt = now };
            db.Set<GitHubManifests>().Add(m);
            foreach (var p in chosen)
                db.Set<GitHubManifestItems>().Add(new GitHubManifestItems { WorkspaceId = Ws, ManifestId = m.Id, Number = p.Number, Title = p.Title, AuthorLogin = p.Author, MergedAt = p.MergedAt, MergeCommitSha = p.MergeCommitSha });
            Audit(db, actor, trainId, ManifestEntity, m.Id, "Build", after: new { repository = c.FullName, from, to, commits = shas.Count, pullRequests = chosen.Count });
            await db.SaveChangesAsync(ct);
            return ServiceResult<GitHubManifestView>.Ok(new(m.Id, trainId, c.FullName, from, to, m.FromSha, m.ToSha, m.CommitCount, m.PullRequestCount, me, now,
                [.. chosen.Select(p => new GitHubManifestItemView(p.Number, p.Title, p.Author, p.MergedAt, p.MergeCommitSha))]));
        }, ct);
    }

    private async Task<Dictionary<string, string>> TagShasAsync(string repositoryId, string[] names, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await db.Set<GitHubTags>().AsNoTracking().Where(t => t.RepositoryId == repositoryId && names.Contains(t.Name)).ToDictionaryAsync(t => t.Name, t => t.CommitSha, ct);
    }

    /// <summary>The manifests of a release, newest first (all of them: a rebuild never hides an earlier one), with their pull requests.</summary>
    public async Task<IReadOnlyList<GitHubManifestView>> ManifestsForReleaseAsync(string trainId, bool latestPerRepository, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await LoadManifestsAsync(db, trainId, latestPerRepository, ct);
    }

    /// <summary>Shared with the evidence pack loader, which has its own context.</summary>
    public static async Task<IReadOnlyList<GitHubManifestView>> LoadManifestsAsync(ReleaseDbContext db, string trainId, bool latestPerRepository, CancellationToken ct)
    {
        var ms = await (from m in db.Set<GitHubManifests>().AsNoTracking() join r in db.Set<GitHubRepositories>().AsNoTracking() on m.RepositoryId equals r.Id join u in db.Set<Users>().AsNoTracking() on m.BuiltByUserId equals u.Id
                        where m.ReleaseTrainId == trainId select new { M = m, r.FullName, u.DisplayName }).ToListAsync(ct);
        var ordered = ms.OrderByDescending(x => x.M.BuiltAt).ThenByDescending(x => x.M.Id, StringComparer.Ordinal).ToList();
        if (latestPerRepository) ordered = [.. ordered.GroupBy(x => x.M.RepositoryId).Select(g => g.First()).OrderBy(x => x.FullName, StringComparer.Ordinal)];
        var ids = ordered.Select(x => x.M.Id).ToList();
        var items = (await db.Set<GitHubManifestItems>().AsNoTracking().Where(i => ids.Contains(i.ManifestId)).ToListAsync(ct)).ToLookup(i => i.ManifestId);
        return [.. ordered.Select(x => new GitHubManifestView(x.M.Id, x.M.ReleaseTrainId, x.FullName, x.M.FromTag, x.M.ToTag, x.M.FromSha, x.M.ToSha, x.M.CommitCount, x.M.PullRequestCount, x.DisplayName, x.M.BuiltAt,
            [.. items[x.M.Id].OrderBy(i => i.MergedAt).ThenBy(i => i.Number).Select(i => new GitHubManifestItemView(i.Number, i.Title, i.AuthorLogin, i.MergedAt, i.MergeCommitSha))]))];
    }

    // ---- failures are alerts ----------------------------------------------------------------------------------------------------------

    private async Task FailAsync(ConnectorException ex, string key, string what, CancellationToken ct)
    {
        var kind = ConnectorErrorClassifier.AlertKind(ex.Kind);
        log.LogWarning("GitHub call failed for {What}: {Kind}", what, kind);
        try { await alerts.RaiseAsync("SyncEngine", kind, "github:" + key + ":" + kind, $"GitHub ({what}): {ex.Message}", null, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "The GitHub alert for {What} could not be recorded", what); }
    }

    private async Task ResolveAsync(string key, CancellationToken ct)
    {
        try { await alerts.ResolveAsync([.. AlertKinds.Select(k => ("SyncEngine", k, "github:" + key + ":" + k))], ct); }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "The GitHub alerts of {Key} could not be resolved", key); }
    }
}
