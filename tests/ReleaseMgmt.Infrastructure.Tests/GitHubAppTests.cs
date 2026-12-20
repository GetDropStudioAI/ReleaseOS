using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.Sync;
using ReleaseMgmt.Infrastructure.Webhooks;
using static ReleaseMgmt.Infrastructure.Tests.RecordedGitHub;
using static ReleaseMgmt.Infrastructure.Tests.SyncTestKit;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-170 (D61) against a recorded fake GitHub (<see cref="RecordedGitHub"/>, never the live API): the manifest between two tags lists exactly the merged pull requests; a replayed event creates no duplicate; the App is read-only
/// (the installation is refused when it holds write, and nothing but GETs is ever sent); primary and secondary rate limits wait as GitHub says and, when they do not clear, raise one alert with the live push; the private key is only in a
/// Data Protection file. Time is the fake clock; no test opens a socket. The proof against a real GitHub App installed on a test repository is a human step (docs/GITHUB_APP.md).
/// </summary>
public sealed class GitHubAppTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private static readonly Actor Rte = new("rte");
    private const string T0 = "2026-12-03T12:00:00Z";

    private sealed class MemKey : IGitHubAppCredentials
    {
        public GitHubAppSecret? Item { get; set; }
        public Task<bool> ExistsAsync(CancellationToken ct = default) => Task.FromResult(Item is not null);
        public Task<GitHubAppSecret?> GetAsync(CancellationToken ct = default) => Task.FromResult(Item);
        public Task SetAsync(GitHubAppSecret s, CancellationToken ct = default) { Item = s; return Task.CompletedTask; }
        public Task<bool> ClearAsync(CancellationToken ct = default) { var had = Item is not null; Item = null; return Task.FromResult(had); }
    }

    private sealed class Ctx
    {
        public required Env E { get; init; }
        public required RecordedGitHub Gh { get; init; }
        public required GitHubAppService Svc { get; init; }
        public required GitHubEventSync Events { get; init; }
        public required MemKey Key { get; init; }
        public required List<TimeSpan> Waits { get; init; }
        public string InstallationRow => (string)E.Query("SELECT Id FROM GitHubInstallations")[0][0]!;
        public string RepoRow => (string)E.Query("SELECT Id FROM GitHubRepositories")[0][0]!;
    }

    private Ctx New(Dictionary<string, string?>? extra = null)
    {
        var cfg = new Dictionary<string, string?> { ["GitHub:MaxRetries"] = "3", ["GitHub:MaxWaitSeconds"] = "900" };
        if (extra is not null) foreach (var (k, v) in extra) cfg[k] = v;
        var e = NewEnv(fx, T0, cfg, serviceNow: false);
        var rsa = RSA.Create(2048);
        var gh = new RecordedGitHub { AppPublicKey = RSA.Create() };
        gh.AppPublicKey.ImportRSAPublicKey(rsa.ExportRSAPublicKey(), out _);
        var key = new MemKey { Item = new GitHubAppSecret(AppId, rsa.ExportRSAPrivateKeyPem()) };
        var waits = new List<TimeSpan>();
        var api = new GitHubRestApi(new FakeHttpFactory(gh), GitHubOptions.From(e.Config), key, e.Time, (w, _) => { waits.Add(w); e.Time.Advance(w); gh.Now = e.Time.GetUtcNow(); return Task.CompletedTask; });
        gh.Now = e.Time.GetUtcNow();
        var svc = new GitHubAppService(e.Db, e.Time, api, key, e.Alerts, NullLogger<GitHubAppService>.Instance, e.Realtime);
        return new Ctx { E = e, Gh = gh, Svc = svc, Events = new GitHubEventSync(e.Db, e.Time), Key = key, Waits = waits };
    }

    private static async Task<Ctx> Linked(Ctx c)
    {
        Assert.True((await c.Svc.RegisterInstallationAsync(InstallationId, Rte)).IsOk);
        var r = await c.Svc.LinkRepositoryAsync(c.InstallationRow, "Acme/Shop", Rte);
        Assert.True(r.IsOk, r.Failures.FirstOrDefault()?.Message);
        var s = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.True(s.IsOk, s.Failures.FirstOrDefault()?.Message);
        return c;
    }

    // ---- read-only --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_whole_flow_sends_only_reads_with_a_valid_jwt_and_one_cached_token()
    {
        var c = await Linked(New());
        var m = await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.0.0", "v1.1.0", Rte);
        Assert.True(m.IsOk, m.Failures.FirstOrDefault()?.Message);
        Assert.Empty(c.Gh.Writes);                       // nothing was ever written to GitHub
        Assert.Equal(1, c.Gh.TokensIssued);              // the installation token is reused until two minutes before it expires
        Assert.All(c.Gh.Calls.Where(x => x.PathAndQuery.StartsWith("/repos/")), x => Assert.StartsWith("Bearer ghs_installation_token_", x.Auth));
        Assert.Equal(["GET", "POST"], c.Gh.Calls.Where(x => x.PathAndQuery.StartsWith("/app/")).Select(x => x.Method).Distinct().Order());
    }

    [Fact]
    public async Task An_installation_that_holds_a_write_permission_is_refused_and_nothing_is_stored()
    {
        var c = New();
        c.Gh.Permissions["contents"] = "write";
        var r = await c.Svc.RegisterInstallationAsync(InstallationId, Rte);
        Assert.Equal(GitHubGuards.WriteDenied, r.Failures[0].Guard);
        Assert.Equal(0, c.E.Count("SELECT COUNT(*) FROM GitHubInstallations"));
        Assert.DoesNotContain(c.Gh.Calls, x => x.PathAndQuery.StartsWith("/repos/") || x.PathAndQuery.EndsWith("/access_tokens"));   // no token was even asked for
        Assert.Empty(c.Gh.Writes);
    }

    [Fact]
    public async Task An_installation_that_widens_to_write_later_is_suspended_with_an_alert()
    {
        var c = await Linked(New());
        c.Gh.Permissions["pull_requests"] = "write";
        var r = await c.Svc.RefreshInstallationAsync(c.InstallationRow, Rte);
        Assert.Equal(GitHubGuards.WriteDenied, r.Failures[0].Guard);
        Assert.Equal("Suspended", (string)c.E.Query("SELECT Status FROM GitHubInstallations")[0][0]!);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
        var sync = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.Equal(GitHubGuards.InstallationInactive, sync.Failures[0].Guard);   // a suspended installation is not read
    }

    [Fact]
    public async Task The_database_refuses_a_write_permission_even_if_a_service_were_to_store_one()
    {
        var c = New();
        Assert.True((await c.Svc.RegisterInstallationAsync(InstallationId, Rte)).IsOk);
        var ex = Assert.ThrowsAny<Exception>(() => c.E.Sql("UPDATE GitHubInstallations SET GrantedPermissions='{\"contents\":\"write\"}'"));
        Assert.Contains("read-only", ex.Message);
    }

    [Fact]
    public async Task A_token_that_carries_write_is_discarded()
    {
        var c = await Linked(New());
        c.Gh.Permissions["contents"] = "write";   // GitHub now reports write on the token it issues
        c.E.Time.Advance(TimeSpan.FromHours(2)); c.Gh.Now = c.E.Time.GetUtcNow();   // the cached token has expired, so a new one is asked for
        var s = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.Equal("GitHubAuthFailed", s.Failures[0].Guard);
        Assert.Contains("read-only", s.Failures[0].Message);
    }

    // ---- the manifest -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_manifest_between_two_tags_lists_exactly_the_merged_pull_requests()
    {
        var c = await Linked(New());
        var r = await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.0.0", "v1.1.0", Rte);
        Assert.True(r.IsOk, r.Failures.FirstOrDefault()?.Message);
        var m = r.Value!;
        Assert.Equal([2, 4, 5], m.Items.Select(i => i.Number));   // #1 is before v1.0.0, #3 was never merged, #6 is after v1.1.0, #7 is on another branch
        Assert.Equal(3, m.PullRequestCount);
        Assert.Equal(4, m.CommitCount);
        Assert.Equal(("acme/shop", Sha(3), Sha(7)), (m.Repository, m.FromSha, m.ToSha));
        Assert.Equal(["Add cart", "Fix =SUM(rounding), \"quotes\"", "Checkout flow"], m.Items.Select(i => i.Title));
        Assert.Equal(["bob", "bob", "ann"], m.Items.Select(i => i.Author));
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM GitHubManifests WHERE ReleaseTrainId='t1'"));
        Assert.Equal(3, c.E.Count("SELECT COUNT(*) FROM GitHubManifestItems"));
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubManifest' AND Action='Build' AND ReleaseTrainId='t1' AND ActorUserId='rte'"));
        Assert.Equal(m.Items.Select(i => i.Number), (await c.Svc.ManifestsForReleaseAsync("t1", true))[0].Items.Select(i => i.Number));
        // nothing the PRs carried beyond a number, a title, an author and dates is anywhere in the database
        Assert.Equal(0, c.E.Count("SELECT COUNT(*) FROM GitHubPullRequests WHERE Title LIKE '%ReleaseOS must never%'"));
    }

    [Fact]
    public async Task A_rebuild_is_a_new_snapshot_and_creates_no_duplicate_pull_requests()
    {
        var c = await Linked(New());
        Assert.True((await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.0.0", "v1.1.0", Rte)).IsOk);
        c.Gh.Pulls[1] = c.Gh.Pulls[1] with { Title = "Add shopping cart" };   // retitled on GitHub since
        c.E.At("2026-12-03T13:00:00Z");
        var second = await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.0.0", "v1.1.0", Rte);
        Assert.True(second.IsOk);
        Assert.Equal(3, c.E.Count("SELECT COUNT(*) FROM GitHubPullRequests"));         // keyed by repository and number: still three rows
        Assert.Equal(2, c.E.Count("SELECT COUNT(*) FROM GitHubManifests"));            // the earlier snapshot is kept as it was
        var all = await c.Svc.ManifestsForReleaseAsync("t1", false);
        Assert.Equal(["Add shopping cart", "Add cart"], all.Select(m => m.Items[0].Title));
        Assert.Single(await c.Svc.ManifestsForReleaseAsync("t1", true));
        Assert.Equal(second.Value!.Id, (await c.Svc.ManifestsForReleaseAsync("t1", true))[0].Id);   // the newest is the one the evidence pack uses
    }

    [Fact]
    public async Task A_manifest_and_its_items_cannot_be_changed_or_deleted()
    {
        var c = await Linked(New());
        Assert.True((await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.0.0", "v1.1.0", Rte)).IsOk);
        Assert.Contains("snapshot", Assert.ThrowsAny<Exception>(() => c.E.Sql("UPDATE GitHubManifests SET PullRequestCount=0")).Message);
        Assert.Contains("snapshot", Assert.ThrowsAny<Exception>(() => c.E.Sql("UPDATE GitHubManifestItems SET Title='x'")).Message);
        Assert.Contains("never deleted", Assert.ThrowsAny<Exception>(() => c.E.Sql("DELETE FROM GitHubManifestItems")).Message);
        Assert.Contains("never deleted", Assert.ThrowsAny<Exception>(() => c.E.Sql("DELETE FROM GitHubManifests")).Message);
    }

    [Fact]
    public async Task Bad_tag_choices_are_refused_with_a_readable_reason()
    {
        var c = await Linked(New());
        Assert.Equal(GitHubGuards.ManifestInvalid, (await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.0.0", "v1.0.0", Rte)).Failures[0].Guard);
        Assert.Equal(GitHubGuards.ManifestInvalid, (await c.Svc.BuildManifestAsync("t1", c.RepoRow, "bad tag", "v1.1.0", Rte)).Failures[0].Guard);
        var backwards = await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.1.0", "v1.0.0", Rte);
        Assert.Equal(GitHubGuards.ManifestInvalid, backwards.Failures[0].Guard);
        Assert.Contains("older", backwards.Failures[0].Message);
        var unknown = await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.0.0", "v9.9.9", Rte);
        Assert.Equal(GitHubGuards.TagUnknown, unknown.Failures[0].Guard);
        Assert.Equal(ResultKind.NotFound, (await c.Svc.BuildManifestAsync("nope", c.RepoRow, "v1.0.0", "v1.1.0", Rte)).Kind);
        Assert.Equal(0, c.E.Count("SELECT COUNT(*) FROM GitHubManifests"));
    }

    [Fact]
    public async Task A_tag_created_after_the_last_sync_is_found_by_reading_the_tags_once()
    {
        var c = await Linked(New());
        c.Gh.TagCommit["v1.2.0"] = 8;
        var r = await c.Svc.BuildManifestAsync("t1", c.RepoRow, "v1.1.0", "v1.2.0", Rte);
        Assert.True(r.IsOk, r.Failures.FirstOrDefault()?.Message);
        Assert.Equal([6], r.Value!.Items.Select(i => i.Number));
    }

    [Fact]
    public async Task Sync_records_tags_and_releases_and_a_second_sync_adds_nothing()
    {
        var c = await Linked(New());
        Assert.Equal(3, c.E.Count("SELECT COUNT(*) FROM GitHubTags"));
        Assert.Equal("Shop 1.1", (string)c.E.Query("SELECT ReleaseName FROM GitHubTags WHERE Name='v1.1.0'")[0][0]!);
        Assert.Equal(2, c.E.Count("SELECT COUNT(*) FROM GitHubTags WHERE ReleasePublishedAt IS NOT NULL"));
        var again = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.Equal(0, again.Value!.TagsAdded);
        Assert.Equal(3, c.E.Count("SELECT COUNT(*) FROM GitHubTags"));
    }

    // ---- limits and failures are alerts ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_secondary_rate_limit_waits_for_retry_after_and_then_succeeds_without_an_alert()
    {
        var c = await Linked(New());
        c.Gh.Inject.Enqueue(SecondaryLimit(7));
        var s = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.True(s.IsOk);
        Assert.Equal([TimeSpan.FromSeconds(7)], c.Waits);
        Assert.Equal(0, c.E.OpenAlerts());
    }

    [Fact]
    public async Task A_429_with_retry_after_waits_too()
    {
        var c = await Linked(New());
        c.Gh.Inject.Enqueue(TooManyRequests(3)); c.Gh.Inject.Enqueue(TooManyRequests(5));
        Assert.True((await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte)).IsOk);
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5)], c.Waits);
    }

    [Fact]
    public async Task An_exhausted_primary_budget_waits_for_the_reset()
    {
        var c = await Linked(New());
        c.Gh.Inject.Enqueue(c.Gh.PrimaryLimit(30));
        Assert.True((await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte)).IsOk);
        Assert.Equal([TimeSpan.FromSeconds(31)], c.Waits);
    }

    [Fact]
    public async Task A_limit_that_does_not_clear_stops_after_the_retries_and_raises_one_alert_with_the_live_push()
    {
        var c = await Linked(New());
        for (var i = 0; i < 6; i++) c.Gh.Inject.Enqueue(SecondaryLimit(10));
        var s = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.Equal("GitHubRateLimited", s.Failures[0].Guard);
        Assert.Equal(3, c.Waits.Count);   // GitHub:MaxRetries
        Assert.Equal(1, c.E.OpenAlerts("RateLimited"));
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='RateLimited' AND IsResolved=0"));
        Assert.NotEmpty(c.E.Realtime.Alerts);   // the live push
        c.Gh.Inject.Clear();
        Assert.True((await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte)).IsOk);   // a clean call resolves it
        Assert.Equal(0, c.E.OpenAlerts());
    }

    [Fact]
    public async Task A_wait_longer_than_the_cap_is_not_held_it_fails_at_once_as_rate_limited()
    {
        var c = await Linked(New(new() { ["GitHub:MaxWaitSeconds"] = "60" }));
        c.Gh.Inject.Enqueue(c.Gh.PrimaryLimit(1800));
        var s = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.Equal("GitHubRateLimited", s.Failures[0].Guard);
        Assert.Empty(c.Waits);
        Assert.Equal(1, c.E.OpenAlerts("RateLimited"));
    }

    [Fact]
    public async Task A_refusal_that_is_not_a_rate_limit_is_an_auth_failure_and_not_retried()
    {
        var c = await Linked(New());
        c.Gh.Inject.Enqueue(() => new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"Resource not accessible by integration\"}") });
        var s = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.Equal("GitHubAuthFailed", s.Failures[0].Guard);
        Assert.Empty(c.Waits);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
    }

    [Fact]
    public async Task An_uninstalled_app_raises_an_auth_alert_and_a_server_error_an_unreachable_one()
    {
        var c = await Linked(New());
        c.Gh.Inject.Enqueue(ServerError());
        var s = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.Equal("GitHubUnreachable", s.Failures[0].Guard);
        Assert.Equal(1, c.E.OpenAlerts("Unreachable"));
        c.Gh.RevokeApp = true;
        var t = await c.Svc.SyncRepositoryAsync(c.RepoRow, Rte);
        Assert.Equal("GitHubAuthFailed", t.Failures[0].Guard);
        Assert.Equal(1, c.E.OpenAlerts("AuthFailed"));
        foreach (var a in c.E.Query("SELECT ErrorMessage FROM SyncAlerts")) Assert.DoesNotContain("ghs_", (string)a[0]!);   // no token, no URL in an alert
    }

    [Fact]
    public async Task No_key_means_nothing_is_called()
    {
        var c = New();
        c.Key.Item = null;
        var r = await c.Svc.RegisterInstallationAsync(InstallationId, Rte);
        Assert.Equal(GitHubGuards.NotConfigured, r.Failures[0].Guard);
        Assert.Empty(c.Gh.Calls);
    }

    // ---- the private key ------------------------------------------------------------------------------------------------------------

    [SqliteOnlyFact("reads the SQLite database file's bytes to prove no secret is in it")]
    public async Task The_private_key_is_validated_and_never_in_the_database_an_audit_row_or_an_alert()
    {
        var c = New();
        c.Key.Item = null;
        var rsa = RSA.Create(2048); var pem = rsa.ExportRSAPrivateKeyPem();
        Assert.Equal(GitHubGuards.CredentialsInvalid, (await c.Svc.SaveAppKeyAsync(55, "not a key", Rte)).Failures[0].Guard);
        Assert.Equal(GitHubGuards.CredentialsInvalid, (await c.Svc.SaveAppKeyAsync(0, pem, Rte)).Failures[0].Guard);
        Assert.Equal(GitHubGuards.CredentialsInvalid, (await c.Svc.SaveAppKeyAsync(55, RSA.Create(1024).ExportRSAPrivateKeyPem(), Rte)).Failures[0].Guard);
        Assert.True((await c.Svc.SaveAppKeyAsync(55, pem, Rte)).IsOk);
        Assert.Equal(55, c.Key.Item!.AppId);
        var body = pem.Split('\n')[1];
        Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(c.E.Path, System.Text.Encoding.Latin1));
        Assert.DoesNotContain(body, File.ReadAllText(c.E.Path, System.Text.Encoding.Latin1));
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubAppKey'"));
        Assert.DoesNotContain(body, string.Join(' ', c.E.Query("SELECT COALESCE(AfterJson,'') FROM AuditEvents").Select(r => (string)r[0]!)));
        Assert.DoesNotContain("PRIVATE", c.Key.Item.ToString());
    }

    [Fact]
    public async Task The_key_file_is_protected_with_data_protection_and_bound_to_its_workspace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gh-key-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var kit = SecretsKit.Create(new EphemeralDataProtectionProvider(), cfg: new() { ["Sync:Credentials:Directory"] = dir });
            var store = kit.GitHub;
            var pem = RSA.Create(2048).ExportRSAPrivateKeyPem();
            await store.SetAsync(new GitHubAppSecret(55, pem));
            var file = Directory.GetFiles(dir, "app.key", SearchOption.AllDirectories).Single();
            Assert.Contains(Path.Combine("github-app", "default"), file);
            Assert.DoesNotContain("BEGIN", File.ReadAllText(file));
            Assert.Equal(pem, (await store.GetAsync())!.PrivateKeyPem);
            using (ReleaseMgmt.Domain.Common.TenantScope.Enter("default")) using (ReleaseMgmt.Domain.Common.WorkspaceScope.Enter("w2")) Assert.Null(await store.GetAsync());   // w2 has no row: on Postgres a workspace alone (no tenant to resolve) fails RE002 (REOS-229), so name the tenant too   // another workspace has its own file, and cannot read this one
            File.Copy(file, Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "app.key"), true);
            Assert.True(await store.ClearAsync());
            Assert.False(await store.ExistsAsync());
            // a file written under another key ring cannot be read: the answer says to enter the key again
            await store.SetAsync(new GitHubAppSecret(55, pem));
            using var restored = SecretsKit.Create(new EphemeralDataProtectionProvider(), kit.Dir, new() { ["Sync:Credentials:Directory"] = dir });   // same database and key folder, another key ring
            var other = restored.GitHub;
            Assert.Contains("enter it again", (await Assert.ThrowsAsync<InvalidOperationException>(() => other.GetAsync())).Message);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { /* temp */ } }
    }

    // ---- the webhook events -----------------------------------------------------------------------------------------------------------

    private static string PullEvent(int n, string sha, string title = "Add cart", bool merged = true, string action = "closed") => System.Text.Json.JsonSerializer.Serialize(new
    {
        action, number = n, repository = new { full_name = "Acme/Shop" },
        pull_request = new { number = n, title, merged, merged_at = merged ? "2026-11-10T09:00:00Z" : null, merge_commit_sha = sha, user = new { login = "bob" }, @base = new { @ref = "main" }, body = "never read" },
    });

    [Fact]
    public async Task A_replayed_pull_request_event_creates_no_duplicate_and_no_second_audit_row()
    {
        var c = await Linked(New());
        var mapped = InboundMapper.Map("GitHub", "pull_request", PullEvent(2, Sha(4)));
        var first = await c.Events.ApplyAsync(mapped, default);
        var again = await c.Events.ApplyAsync(mapped, default);
        var third = await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "pull_request", PullEvent(2, Sha(4))), default);
        Assert.True(first.Value!.Applied && again.Value!.Applied && third.Value!.Applied);
        Assert.Contains("recorded", first.Value.Outcome); Assert.Contains("already", again.Value.Outcome);
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM GitHubPullRequests"));
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubPullRequest'"));
    }

    [Fact]
    public async Task A_retitled_pull_request_is_followed_and_audited_but_its_merge_commit_never_changes()
    {
        var c = await Linked(New());
        await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "pull_request", PullEvent(2, Sha(4))), default);
        await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "pull_request", PullEvent(2, Sha(4), "Add shopping cart")), default);
        Assert.Equal("Add shopping cart", (string)c.E.Query("SELECT Title FROM GitHubPullRequests")[0][0]!);
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubPullRequest' AND Action='Update'"));
        var other = await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "pull_request", PullEvent(2, Sha(5))), default);
        Assert.False(other.Value!.Applied);
        Assert.Equal(Sha(4), (string)c.E.Query("SELECT MergeCommitSha FROM GitHubPullRequests")[0][0]!);
    }

    [Fact]
    public async Task An_event_for_a_repository_nobody_linked_is_ignored_and_stores_nothing()
    {
        var c = await Linked(New());
        var body = PullEvent(2, Sha(4)).Replace("Acme/Shop", "evil/other");
        var r = await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "pull_request", body), default);
        Assert.False(r.Value!.Applied);
        Assert.Equal(0, c.E.Count("SELECT COUNT(*) FROM GitHubPullRequests"));
        await c.Svc.UnlinkRepositoryAsync(c.RepoRow, Rte, null);   // unlinking stops what is recorded too
        Assert.False((await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "pull_request", PullEvent(2, Sha(4))), default)).Value!.Applied);
    }

    [Fact]
    public async Task Tag_pushes_and_releases_are_recorded_once_and_a_moved_tag_is_audited()
    {
        var c = await Linked(New());
        string Push(string tag, string sha, string? commit = null) => System.Text.Json.JsonSerializer.Serialize(new { @ref = "refs/tags/" + tag, after = sha, deleted = false, repository = new { full_name = "acme/shop" }, head_commit = commit is null ? null : new { id = commit, timestamp = "2026-11-17T10:00:00Z" } });
        var t1 = await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "push", Push("v1.2.0", Sha(8), Sha(8))), default);
        Assert.Contains("recorded", t1.Value!.Outcome);
        Assert.Contains("already", (await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "push", Push("v1.2.0", Sha(8), Sha(8))), default)).Value!.Outcome);
        Assert.Contains("moved", (await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "push", Push("v1.2.0", Sha(9), Sha(9))), default)).Value!.Outcome);
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM GitHubTags WHERE Name='v1.2.0'"));
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubTag' AND Action='Move'"));
        string Rel(string tag, bool draft = false) => System.Text.Json.JsonSerializer.Serialize(new { action = "published", repository = new { full_name = "acme/shop" }, release = new { tag_name = tag, name = "Shop 1.2", draft, prerelease = true, published_at = "2026-11-18T10:00:00Z", body = "never read" } });
        Assert.Contains("recorded", (await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "release", Rel("v1.2.0")), default)).Value!.Outcome);
        Assert.Contains("already", (await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "release", Rel("v1.2.0")), default)).Value!.Outcome);
        Assert.Equal(1, c.E.Count("SELECT COUNT(*) FROM GitHubTags WHERE Name='v1.2.0' AND IsPrerelease=1 AND ReleaseName='Shop 1.2'"));
        var unseen = await c.Events.ApplyAsync(InboundMapper.Map("GitHub", "release", Rel("v9.9.9")), default);
        Assert.False(unseen.Value!.Applied);
        Assert.Contains("next sync", unseen.Value.Outcome);
    }

    // ---- the mapper -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_mapper_reads_only_what_the_manifest_needs()
    {
        var pull = Assert.IsType<InboundGitHubPull>(InboundMapper.Map("GitHub", "pull_request", PullEvent(2, Sha(4))));
        Assert.Equal(("acme/shop", 2, "Add cart", "bob", "main"), (pull.Repository, pull.Pull.Number, pull.Pull.Title, pull.Pull.Author, pull.Pull.BaseRef));
        Assert.Equal(Sha(4), pull.Pull.MergeCommitSha);
        Assert.IsType<InboundIgnored>(InboundMapper.Map("GitHub", "pull_request", PullEvent(3, Sha(4), merged: false)));
        Assert.IsType<InboundIgnored>(InboundMapper.Map("GitHub", "pull_request", PullEvent(3, Sha(4), action: "opened")));
        Assert.IsType<InboundInvalid>(InboundMapper.Map("GitHub", "pull_request", PullEvent(3, "nothex")));
        Assert.IsType<InboundInvalid>(InboundMapper.Map("GitHub", "pull_request", """{"action":"closed","pull_request":{"merged":true}}"""));
        Assert.IsType<InboundIgnored>(InboundMapper.Map("GitHub", "push", """{"ref":"refs/heads/main","repository":{"full_name":"acme/shop"}}"""));
        Assert.IsType<InboundIgnored>(InboundMapper.Map("GitHub", "push", """{"ref":"refs/tags/v1","deleted":true,"repository":{"full_name":"acme/shop"}}"""));
        var annotated = Assert.IsType<InboundGitHubTag>(InboundMapper.Map("GitHub", "push", "{\"ref\":\"refs/tags/v1.3.0\",\"after\":\"" + Sha(20) + "\",\"head_commit\":{\"id\":\"" + Sha(21) + "\"},\"repository\":{\"full_name\":\"acme/shop\"}}"));
        Assert.Equal(Sha(21), annotated.Sha);   // an annotated tag's "after" is the tag object; the commit is head_commit.id
        Assert.IsType<InboundIgnored>(InboundMapper.Map("GitHub", "release", """{"action":"created","repository":{"full_name":"acme/shop"},"release":{"tag_name":"v1","published_at":"2026-11-18T10:00:00Z"}}"""));
        Assert.IsType<InboundIgnored>(InboundMapper.Map("GitHub", "release", """{"action":"published","repository":{"full_name":"acme/shop"},"release":{"tag_name":"v1","draft":true,"published_at":"2026-11-18T10:00:00Z"}}"""));
        Assert.IsType<InboundInvalid>(InboundMapper.Map("GitHub", "release", """{"action":"published","repository":{"full_name":"acme/shop"},"release":{"tag_name":"v 1"}}"""));
        Assert.IsType<InboundInvalid>(InboundMapper.Map("GitHub", "push", """{"ref":"refs/tags/v1","after":"0000000000000000000000000000000000000000x"}"""));   // no repository
        Assert.IsType<InboundIgnored>(InboundMapper.Map("GitHub", "ping", "{}"));
        Assert.IsType<InboundIgnored>(InboundMapper.Map("GitHub", "issues", "{}"));
    }
}
