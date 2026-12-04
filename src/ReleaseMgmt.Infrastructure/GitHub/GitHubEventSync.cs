using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Webhooks;

namespace ReleaseMgmt.Infrastructure.GitHub;

public sealed record GitHubEventResult(bool Applied, string Outcome);

/// <summary>
/// REOS-170 (D61): applies a push, pull request or release event GitHub sent (verified, de-duplicated by delivery id and body by the REOS-166 receiver) to the workspace's linked repositories. Idempotent on its own as well:
/// a pull request is keyed by repository and number, a tag by repository and name, so the same event arriving under another delivery id (GitHub's manual redelivery keeps the id, a retried sync does not) changes nothing and
/// writes no second row. An event for a repository nobody linked is ignored, so one webhook cannot fill the database with other people's repositories. Read-only against GitHub (no call is made); a change writes one audit row
/// in the same transaction (rule 3), as the system. The work runs in the receiver's workspace scope.
/// </summary>
public sealed class GitHubEventSync(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time) : ServiceBase(dbf, time)
{
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;

    public Task<ServiceResult<GitHubEventResult>> ApplyAsync(InboundMapping mapped, CancellationToken ct) => mapped switch
    {
        InboundGitHubPull p => Write(p.Repository, (db, repo) => PullAsync(db, repo, p, ct), ct),
        InboundGitHubTag t => Write(t.Repository, (db, repo) => TagAsync(db, repo, t, ct), ct),
        InboundGitHubRelease r => Write(r.Repository, (db, repo) => ReleaseAsync(db, repo, r, ct), ct),
        _ => throw new ArgumentException("Not a GitHub event", nameof(mapped)),
    };

    private Task<ServiceResult<GitHubEventResult>> Write(string repository, Func<ReleaseDbContext, GitHubRepositories, Task<GitHubEventResult>> body, CancellationToken ct) =>
        RunAsync<GitHubEventResult>(async db =>
        {
            var repo = await (from r in db.Set<GitHubRepositories>() join i in db.Set<GitHubInstallations>() on r.InstallationRowId equals i.Id
                              where r.FullName == repository && r.Status == "Active" && i.Status == "Active" select r).SingleOrDefaultAsync(ct);
            if (repo is null) return ServiceResult<GitHubEventResult>.Ok(new(false, $"{GitHubNames.Cut(repository, 80)} is not a linked repository"));
            var outcome = await body(db, repo);
            await db.SaveChangesAsync(ct);
            return ServiceResult<GitHubEventResult>.Ok(outcome);
        }, ct);

    private async Task<GitHubEventResult> PullAsync(ReleaseDbContext db, GitHubRepositories repo, InboundGitHubPull e, CancellationToken ct)
    {
        var now = Now; var p = e.Pull;
        var row = await db.Set<GitHubPullRequests>().SingleOrDefaultAsync(x => x.RepositoryId == repo.Id && x.Number == p.Number, ct);
        if (row is null)
        {
            row = new GitHubPullRequests { WorkspaceId = Ws, RepositoryId = repo.Id, Number = p.Number, Title = p.Title, AuthorLogin = p.Author, BaseRef = p.BaseRef, MergedAt = p.MergedAt, MergeCommitSha = p.MergeCommitSha, Source = "Webhook", FirstSeenAt = now, LastSeenAt = now };
            db.Set<GitHubPullRequests>().Add(row);
            Audit(db, null, null, "GitHubPullRequest", row.Id, "Record", after: new { repository = repo.FullName, p.Number, mergedAt = p.MergedAt });
            return new(true, $"{repo.FullName}#{p.Number}: merged pull request recorded");
        }
        if (row.MergeCommitSha != p.MergeCommitSha) return new(false, $"{repo.FullName}#{p.Number} is already recorded with another merge commit; not changed");
        if (row.Title != p.Title) { Audit(db, null, null, "GitHubPullRequest", row.Id, "Update", new { title = row.Title }, new { title = p.Title }); row.Title = p.Title; }
        row.LastSeenAt = now;
        return new(true, $"{repo.FullName}#{p.Number}: already recorded");
    }

    private async Task<GitHubEventResult> TagAsync(ReleaseDbContext db, GitHubRepositories repo, InboundGitHubTag e, CancellationToken ct)
    {
        var now = Now;
        var row = await db.Set<GitHubTags>().SingleOrDefaultAsync(x => x.RepositoryId == repo.Id && x.Name == e.Tag, ct);
        if (row is null)
        {
            row = new GitHubTags { WorkspaceId = Ws, RepositoryId = repo.Id, Name = e.Tag, CommitSha = e.Sha, CommitAt = e.At, FirstSeenAt = now, LastSeenAt = now };
            db.Set<GitHubTags>().Add(row);
            Audit(db, null, null, "GitHubTag", row.Id, "Record", after: new { repository = repo.FullName, tag = e.Tag });
            return new(true, $"{repo.FullName}: tag {e.Tag} recorded");
        }
        row.LastSeenAt = now;
        if (row.CommitSha == e.Sha) return new(true, $"{repo.FullName}: tag {e.Tag} already recorded");
        Audit(db, null, null, "GitHubTag", row.Id, "Move", new { sha = row.CommitSha }, new { sha = e.Sha });   // a force-pushed tag: manifests already built keep the sha they were built from
        row.CommitSha = e.Sha; row.CommitAt = e.At;
        return new(true, $"{repo.FullName}: tag {e.Tag} moved");
    }

    private async Task<GitHubEventResult> ReleaseAsync(ReleaseDbContext db, GitHubRepositories repo, InboundGitHubRelease e, CancellationToken ct)
    {
        var row = await db.Set<GitHubTags>().SingleOrDefaultAsync(x => x.RepositoryId == repo.Id && x.Name == e.Tag, ct);
        if (row is null) return new(false, $"{repo.FullName}: the tag {e.Tag} has not been seen yet; the next sync records its release");
        var name = e.Name is null ? null : GitHubNames.Cut(GitHubNames.Clean(e.Name), 200);
        row.LastSeenAt = Now;
        if (row.ReleaseName == name && row.ReleasePublishedAt == e.PublishedAt && row.IsPrerelease == e.Prerelease) return new(true, $"{repo.FullName}: release {e.Tag} already recorded");
        Audit(db, null, null, "GitHubTag", row.Id, "Release", after: new { repository = repo.FullName, tag = e.Tag, e.Prerelease });
        row.ReleaseName = name; row.ReleasePublishedAt = e.PublishedAt; row.IsPrerelease = e.Prerelease;
        return new(true, $"{repo.FullName}: release {e.Tag} recorded");
    }
}
