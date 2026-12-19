using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.Tests;
using UglyToad.PdfPig;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-170 (D61) end to end against a recorded fake GitHub (<see cref="RecordedGitHub"/>, never the live API), through the real host: an administrator stores the App's key and registers an installation; the manifest between two tags
/// lists exactly the merged pull requests; the evidence pack carries it (a CSV in the ZIP, a row in manifest.csv, a section in the PDF) and carries nothing about GitHub when no manifest was built; a replayed webhook creates no duplicate;
/// the App is read-only (a manifest says so, nothing but GETs is sent); the key is only a Data Protection file; failures raise alerts; and the roles hold.
/// </summary>
public class GitHubApiTests
{
    private sealed class Fake(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, disposeHandler: false); }

    private sealed record World(PdfExportTests.Env E, RecordedGitHub Gh, string Pem) : IDisposable
    {
        public void Dispose() => E.F.Dispose();
        public string Secrets => Path.Combine(Path.GetDirectoryName(E.F.DbPath)!, "secrets");
    }

    private static async Task<World> Make()
    {
        var rsa = RSA.Create(2048);
        var gh = new RecordedGitHub { Now = DateTimeOffset.UtcNow };
        gh.AppPublicKey = RSA.Create(); gh.AppPublicKey.ImportRSAPublicKey(rsa.ExportRSAPublicKey(), out _);
        var e = await PdfExportTests.Setup("Community", services =>
        {
            services.RemoveAll<IGitHubApi>();
            services.AddSingleton<IGitHubApi>(sp => new GitHubRestApi(new Fake(gh), GitHubOptions.From(sp.GetRequiredService<IConfiguration>()), sp.GetRequiredService<IGitHubAppCredentials>(), TimeProvider.System, (_, _) => Task.CompletedTask));
        });
        return new World(e, gh, rsa.ExportRSAPrivateKeyPem());
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    private static async Task<JsonElement> Ok(HttpResponseMessage r) { Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync()); return await Json(r); }

    private static async Task<(string Installation, string Repo)> Connect(World w)
    {
        await Ok(await w.E.Rte.PutAsJsonAsync("/api/v1/github/app-key", new { appId = RecordedGitHub.AppId, privateKey = w.Pem }));
        var inst = await Ok(await w.E.Rte.PostAsJsonAsync("/api/v1/github/installations", new { installationId = RecordedGitHub.InstallationId }));
        var iid = inst.GetProperty("id").GetString()!;
        var repo = await Ok(await w.E.Rte.PostAsJsonAsync("/api/v1/github/repositories", new { installationId = iid, fullName = "Acme/Shop" }));
        var rid = repo.GetProperty("id").GetString()!;
        await Ok(await w.E.Rte.PostAsync($"/api/v1/github/repositories/{rid}:sync", null));
        return (iid, rid);
    }

    private static async Task<JsonElement> Build(World w, string repo, string train = "t1", string from = "v1.0.0", string to = "v1.1.0", HttpClient? who = null) =>
        await Ok(await (who ?? w.E.Rte).PostAsJsonAsync($"/api/v1/releases/{train}/github-manifests", new { repositoryId = repo, fromTag = from, toTag = to }));

    // ---- the acceptance ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task For_a_test_repository_the_manifest_between_two_tags_lists_exactly_the_merged_pull_requests()
    {
        using var w = await Make();
        var (_, repo) = await Connect(w);
        var m = await Build(w, repo);
        Assert.Equal([2, 4, 5], m.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("number").GetInt32()));
        Assert.Equal(3, m.GetProperty("pullRequestCount").GetInt32());
        Assert.Equal("acme/shop", m.GetProperty("repository").GetString());
        var listed = await Ok(await w.E.Viewer.GetAsync("/api/v1/releases/t1/github-manifests"));   // every role may read it
        Assert.Equal(1, listed.GetArrayLength());
        Assert.Equal([2, 4, 5], listed[0].GetProperty("items").EnumerateArray().Select(i => i.GetProperty("number").GetInt32()));
        var tags = await Ok(await w.E.Viewer.GetAsync($"/api/v1/github/repositories/{repo}/tags"));
        Assert.Equal(["v1.1.0", "v1.0.0", "v0.9.0"], tags.EnumerateArray().Select(t => t.GetProperty("name").GetString()).OrderByDescending(x => x, StringComparer.Ordinal));
        Assert.Equal(1, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubManifest' AND ReleaseTrainId='t1'")));
        Assert.Empty(w.Gh.Writes);
    }

    [Fact]
    public async Task The_app_manifest_requests_no_write_permission_and_the_app_is_read_only_end_to_end()
    {
        using var w = await Make();
        var m = await Ok(await w.E.Rte.GetAsync("/api/v1/github/app-manifest?endpointId=abc-123"));
        Assert.True(m.GetProperty("readOnly").GetBoolean());
        using var doc = JsonDocument.Parse(m.GetProperty("manifestJson").GetString()!);
        var perms = doc.RootElement.GetProperty("default_permissions").EnumerateObject().ToList();
        Assert.NotEmpty(perms);
        Assert.All(perms, p => Assert.Equal("read", p.Value.GetString()));
        Assert.Equal(["pull_request", "push", "release"], doc.RootElement.GetProperty("default_events").EnumerateArray().Select(e => e.GetString()).Order());
        Assert.EndsWith("/api/inbound/v1/abc-123", doc.RootElement.GetProperty("hook_attributes").GetProperty("url").GetString());

        // an installation that holds a write permission is refused, with the reason, and nothing is stored
        w.Gh.Permissions["issues"] = "write";
        await Ok(await w.E.Rte.PutAsJsonAsync("/api/v1/github/app-key", new { appId = RecordedGitHub.AppId, privateKey = w.Pem }));
        var refused = await w.E.Rte.PostAsJsonAsync("/api/v1/github/installations", new { installationId = RecordedGitHub.InstallationId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal("GitHubWritePermission", (await Json(refused)).GetProperty("guard").GetString());
        Assert.Equal(0, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM GitHubInstallations")));
        Assert.Empty(w.Gh.Writes);
    }

    [Fact]
    public async Task A_replayed_webhook_creates_no_duplicates()
    {
        using var w = await Make();
        var (_, repo) = await Connect(w);
        var ep = await Ok(await w.E.Rte.PostAsJsonAsync("/api/v1/inbound-webhooks", new { name = "GitHub App", source = "GitHub" }));
        var secret = ep.GetProperty("secret").GetString()!; var path = ep.GetProperty("endpoint").GetProperty("path").GetString()!;
        var anon = w.E.F.CreateClient();
        string Body(string title) => JsonSerializer.Serialize(new { action = "closed", number = 21, repository = new { full_name = "acme/shop" },
            pull_request = new { number = 21, title, merged = true, merged_at = "2026-11-16T09:00:00Z", merge_commit_sha = RecordedGitHub.Sha(8), user = new { login = "eve" }, @base = new { @ref = "main" } } });
        HttpRequestMessage Req(string body, string delivery, string ev)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            r.Headers.Add(InboundSignature.GitHubDeliveryHeader, delivery); r.Headers.Add(InboundSignature.GitHubEventHeader, ev);
            r.Headers.Add(InboundSignature.GitHubSignatureHeader, InboundSignature.SignGitHub(secret, Encoding.UTF8.GetBytes(body)));
            return r;
        }
        var first = await anon.SendAsync(Req(Body("Add reviews"), "d-1", "pull_request"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("processed", (await Json(first)).GetProperty("status").GetString());
        var replay = await anon.SendAsync(Req(Body("Add reviews"), "d-1", "pull_request"));   // GitHub's redelivery: the same delivery id
        Assert.Equal("duplicate", (await Json(replay)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await anon.SendAsync(Req(Body("Add reviews"), "d-2", "pull_request"))).StatusCode);   // the same signed body under another id is refused too
        var edited = await anon.SendAsync(Req(Body("Add product reviews"), "d-3", "pull_request"));   // a genuinely new event for the same pull request
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal(1, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM GitHubPullRequests WHERE Number=21")));
        Assert.Equal("Add product reviews", Scalar(w.E.F, "SELECT Title FROM GitHubPullRequests WHERE Number=21"));
        Assert.Equal(1, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubPullRequest' AND Action='Record'")));
        Assert.Equal(2, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM InboundWebhookDeliveries WHERE Status='Processed' AND EventType='pull_request'")));
        // a tag pushed, a release published, a branch push and a ping: recorded once, recorded once, ignored, ignored
        var tagBody = JsonSerializer.Serialize(new { @ref = "refs/tags/v1.2.0", after = RecordedGitHub.Sha(8), repository = new { full_name = "acme/shop" }, head_commit = new { id = RecordedGitHub.Sha(8), timestamp = "2026-11-17T10:00:00Z" } });
        Assert.Equal("processed", (await Json(await anon.SendAsync(Req(tagBody, "d-4", "push")))).GetProperty("status").GetString());
        Assert.Equal("duplicate", (await Json(await anon.SendAsync(Req(tagBody, "d-4", "push")))).GetProperty("status").GetString());
        var rel = JsonSerializer.Serialize(new { action = "published", repository = new { full_name = "acme/shop" }, release = new { tag_name = "v1.2.0", name = "Shop 1.2", draft = false, prerelease = false, published_at = "2026-11-18T10:00:00Z" } });
        Assert.Equal("processed", (await Json(await anon.SendAsync(Req(rel, "d-5", "release")))).GetProperty("status").GetString());
        Assert.Equal("ignored", (await Json(await anon.SendAsync(Req("{\"ref\":\"refs/heads/main\",\"repository\":{\"full_name\":\"acme/shop\"}}", "d-6", "push")))).GetProperty("status").GetString());
        Assert.Equal("ignored", (await Json(await anon.SendAsync(Req("{\"zen\":\"hi\"}", "d-7", "ping")))).GetProperty("status").GetString());
        Assert.Equal(1, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM GitHubTags WHERE Name='v1.2.0' AND ReleaseName='Shop 1.2'")));
        // and the new tag can be the end of a manifest straight away
        var m = await Build(w, repo, from: "v1.1.0", to: "v1.2.0");
        Assert.Equal([6], m.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("number").GetInt32()));   // v1.1.0 (c7) to v1.2.0 (c8): only #6 merged as c8; #21 claims c8 too but is a webhook row and the manifest follows GitHub's own list
        Assert.Empty(w.Gh.Writes);
    }

    // ---- the evidence pack ------------------------------------------------------------------------------------------------------------

    private static async Task<(ZipArchive Zip, string Manifest)> Pack(PdfExportTests.Env e)
    {
        var id = (await PdfExportTests.Enqueue(e.Rte, "EvidencePack", "zip")).GetProperty("id").GetString()!;
        await e.Run();
        var res = await e.Rte.GetAsync($"/api/v1/export-jobs/{id}/file");
        res.EnsureSuccessStatusCode();
        var zip = new ZipArchive(new MemoryStream(await res.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        return (zip, new StreamReader(zip.GetEntry("manifest.csv")!.Open(), Encoding.UTF8).ReadToEnd());
    }

    private static string Text(ZipArchiveEntry e) { using var s = new StreamReader(e.Open(), new UTF8Encoding(false)); return s.ReadToEnd(); }

    [SqliteOnlyFact("analytics by design: the evidence pack embeds the metric snapshot computed by db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task The_evidence_pack_carries_the_manifest_and_carries_nothing_about_github_without_one()
    {
        using var w = await Make();
        var before = await Pack(w.E);
        Assert.DoesNotContain(before.Zip.Entries, x => x.FullName.StartsWith("github/"));
        Assert.DoesNotContain("GitHub", before.Manifest);
        using (var pdf = PdfDocument.Open(ToBytes(before.Zip.Entries.Single(x => x.FullName.EndsWith(".pdf")).Open())))
            Assert.DoesNotContain("GitHub release manifest", string.Join(' ', pdf.GetPages().Select(p => p.Text)));

        var (_, repo) = await Connect(w);
        await Build(w, repo);
        var pack = await Pack(w.E);
        var csv = pack.Zip.GetEntry("github/acme-shop.csv");
        Assert.NotNull(csv);
        var lines = Text(csv!).TrimEnd().Split("\r\n");
        Assert.Equal("repository,from_tag,to_tag,number,title,author,merged_at,merge_commit", lines[0]);
        Assert.Equal(["2", "4", "5"], lines.Skip(1).Select(l => l.Split(',')[3]));
        Assert.Contains("\"Fix =SUM(rounding), \"\"quotes\"\"\"", lines[2]);   // RFC 4180 quoting; the cell starts with F, so nothing to defuse
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text(csv!))));
        var row = pack.Manifest.Split("\r\n").Single(l => l.Contains("GitHubManifest: acme/shop"));
        Assert.Contains(sha, row);                                  // manifest.csv carries the hash of exactly the bytes in the ZIP
        Assert.Contains("github/acme-shop.csv", row);
        var pdfBytes = ToBytes(pack.Zip.Entries.Single(x => x.FullName.EndsWith(".pdf")).Open());
        using var doc = PdfDocument.Open(pdfBytes);
        var text = string.Join(' ', doc.GetPages().Select(p => p.Text));
        Assert.Contains("GitHub release manifest", text);
        Assert.Contains("v1.0.0", text); Assert.Contains("v1.1.0", text); Assert.Contains("acme/shop", text);
        Assert.Contains(sha[..16], text.Replace(" ", ""));          // the pack prints the same hash
    }

    private static byte[] ToBytes(Stream s) { using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray(); }

    [SqliteOnlyFact("analytics by design: the evidence pack embeds the metric snapshot computed by db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task A_rebuild_replaces_the_manifest_in_the_next_pack_and_keeps_the_earlier_snapshot()
    {
        using var w = await Make();
        var (_, repo) = await Connect(w);
        await Build(w, repo);
        w.Gh.Pulls[1] = w.Gh.Pulls[1] with { Title = "Add shopping cart" };
        await Build(w, repo);
        var pack = await Pack(w.E);
        Assert.Contains("Add shopping cart", Text(pack.Zip.GetEntry("github/acme-shop.csv")!));
        Assert.Equal(2, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM GitHubManifests")));
        var all = await Ok(await w.E.Rte.GetAsync("/api/v1/releases/t1/github-manifests?all=true"));
        Assert.Equal(2, all.GetArrayLength());
    }

    // ---- failures, secrets, roles -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_private_key_is_only_a_protected_file_and_never_in_an_answer_the_database_or_an_audit_row()
    {
        using var w = await Make();
        var put = await w.E.Rte.PutAsJsonAsync("/api/v1/github/app-key", new { appId = RecordedGitHub.AppId, privateKey = w.Pem });
        var putText = await put.Content.ReadAsStringAsync();
        Assert.True(put.IsSuccessStatusCode, putText);
        var state = await (await w.E.Rte.GetAsync("/api/v1/github")).Content.ReadAsStringAsync();
        Assert.True(JsonDocument.Parse(state).RootElement.GetProperty("keyStored").GetBoolean());
        var body = w.Pem.Split('\n')[1];
        foreach (var t in new[] { putText, state }) { Assert.DoesNotContain("PRIVATE KEY", t); Assert.DoesNotContain(body, t); }
        var file = Directory.GetFiles(w.Secrets, "app.key", SearchOption.AllDirectories).Single();
        Assert.Contains(Path.Combine("github-app", "default"), file);
        Assert.DoesNotContain("BEGIN", File.ReadAllText(file)); Assert.DoesNotContain(body, File.ReadAllText(file));
        Assert.DoesNotContain(body, string.Join(' ', Enumerable.Range(0, 1).Select(_ => Scalar(w.E.F, "SELECT group_concat(COALESCE(AfterJson,''),' ') FROM AuditEvents"))));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await w.E.Rte.PutAsJsonAsync("/api/v1/github/app-key", new { appId = 5, privateKey = "not a key" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await w.E.Rte.DeleteAsync("/api/v1/github/app-key")).StatusCode);
        Assert.Empty(Directory.GetFiles(w.Secrets, "app.key", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_revoked_app_raises_one_alert_and_a_readable_answer_without_a_token_or_an_address()
    {
        using var w = await Make();
        var (_, repo) = await Connect(w);
        w.Gh.RevokeApp = true;
        var r = await w.E.Rte.PostAsync($"/api/v1/github/repositories/{repo}:sync", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync();
        Assert.Equal("GitHubAuthFailed", JsonDocument.Parse(text).RootElement.GetProperty("guard").GetString());
        Assert.DoesNotContain("ghs_", text); Assert.DoesNotContain("api.github.com", text);
        Assert.DoesNotContain("acme/acme", Scalar(w.E.F, "SELECT ErrorMessage FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='AuthFailed'"));   // review REOS-170: the owner was named twice
        await w.E.Rte.PostAsync($"/api/v1/github/repositories/{repo}:sync", null);   // again: the same alert counts up, it is not a second row
        Assert.Equal(1, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='AuthFailed' AND IsResolved=0")));
        Assert.True(long.Parse(Scalar(w.E.F, "SELECT OccurrenceCount FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND Kind='AuthFailed'")) >= 2);
        Assert.True(long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM Notifications WHERE Kind='SyncAlert'")) >= 1);   // the in-app bell, which is also the live push
        w.Gh.RevokeApp = false;
        Assert.Equal(HttpStatusCode.OK, (await w.E.Rte.PostAsync($"/api/v1/github/repositories/{repo}:sync", null)).StatusCode);
        Assert.Equal(0, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='SyncEngine' AND IsResolved=0")));
    }

    [Fact]
    public async Task Everyone_may_read_planners_build_and_administrators_manage()
    {
        using var w = await Make();
        var (iid, repo) = await Connect(w);
        foreach (var c in new[] { w.E.Viewer, w.E.Gov, w.E.Rm, w.E.Rte }) Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/github")).StatusCode);
        foreach (var c in new[] { w.E.Viewer, w.E.Gov })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("/api/v1/github/app-key", new { appId = 1, privateKey = w.Pem })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/v1/github/installations", new { installationId = 1 })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsync($"/api/v1/github/repositories/{repo}:sync", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/v1/github/app-manifest")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/v1/releases/t1/github-manifests", new { repositoryId = repo, fromTag = "v1.0.0", toTag = "v1.1.0" })).StatusCode);
        }
        var byRm = await Build(w, repo, who: w.E.Rm);   // a Release Manager is a planner
        Assert.Equal(3, byRm.GetProperty("pullRequestCount").GetInt32());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await w.E.Rte.PostAsJsonAsync("/api/v1/github/repositories", new { installationId = iid, fullName = "someone-else/repo" })).StatusCode);   // another account's repository
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await w.E.Rte.PostAsJsonAsync("/api/v1/github/repositories", new { installationId = iid, fullName = "not a name" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await w.E.Rte.PostAsJsonAsync("/api/v1/releases/t1/github-manifests", new { repositoryId = repo, fromTag = "v1.0.0", toTag = "v1.0.0" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.E.Rte.PostAsJsonAsync("/api/v1/releases/nope/github-manifests", new { repositoryId = repo, fromTag = "v1.0.0", toTag = "v1.1.0" })).StatusCode);
    }

    [SqliteOnlyFact("analytics by design: the evidence pack embeds the metric snapshot computed by db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task Removing_the_installation_unlinks_its_repositories_and_keeps_the_manifests()
    {
        using var w = await Make();
        var (iid, repo) = await Connect(w);
        await Build(w, repo);
        var del = await w.E.Rte.DeleteAsync($"/api/v1/github/installations/{iid}");
        Assert.True(del.IsSuccessStatusCode, await del.Content.ReadAsStringAsync());
        Assert.Equal("Unlinked", Scalar(w.E.F, "SELECT Status FROM GitHubRepositories"));
        Assert.Equal("Removed", Scalar(w.E.F, "SELECT Status FROM GitHubInstallations"));
        Assert.Equal(1, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM GitHubManifests")));   // evidence is kept
        var pack = await Pack(w.E);
        Assert.NotNull(pack.Zip.GetEntry("github/acme-shop.csv"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await w.E.Rte.PostAsync($"/api/v1/github/repositories/{repo}:sync", null)).StatusCode);
    }

    // ---- review additions (REOS-170) ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_forged_or_unsigned_app_event_is_refused_and_stores_nothing()
    {
        using var w = await Make();
        await Connect(w);
        var ep = await Ok(await w.E.Rte.PostAsJsonAsync("/api/v1/inbound-webhooks", new { name = "GitHub App", source = "GitHub" }));
        var secret = ep.GetProperty("secret").GetString()!; var path = ep.GetProperty("endpoint").GetProperty("path").GetString()!;
        var body = JsonSerializer.Serialize(new { action = "closed", number = 31, repository = new { full_name = "acme/shop" },
            pull_request = new { number = 31, title = "Forged", merged = true, merged_at = "2026-11-16T09:00:00Z", merge_commit_sha = RecordedGitHub.Sha(8) } });
        var anon = w.E.F.CreateClient();
        foreach (var sig in new string?[] { InboundSignature.SignGitHub("not-the-secret", Encoding.UTF8.GetBytes(body)), null })
        {
            var r = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            r.Headers.Add(InboundSignature.GitHubDeliveryHeader, "forged-" + (sig is null ? "n" : "w")); r.Headers.Add(InboundSignature.GitHubEventHeader, "pull_request");
            if (sig is not null) r.Headers.Add(InboundSignature.GitHubSignatureHeader, sig);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.SendAsync(r)).StatusCode);
        }
        Assert.Equal(0, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM GitHubPullRequests")));
        Assert.NotEmpty(secret);
    }

    [Fact]
    public async Task A_stale_if_match_on_removing_an_installation_or_unlinking_a_repository_is_409_and_changes_nothing()
    {
        using var w = await Make();
        var (iid, repo) = await Connect(w);
        async Task<HttpResponseMessage> Delete(string url, string version)
        {
            var req = new HttpRequestMessage(HttpMethod.Delete, url);
            req.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
            return await w.E.Rte.SendAsync(req);
        }
        Assert.Equal(HttpStatusCode.Conflict, (await Delete($"/api/v1/github/repositories/{repo}", "99")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Delete($"/api/v1/github/installations/{iid}", "99")).StatusCode);
        Assert.Equal("Active", Scalar(w.E.F, "SELECT Status FROM GitHubRepositories"));
        Assert.Equal("Active", Scalar(w.E.F, "SELECT Status FROM GitHubInstallations"));
        var current = Scalar(w.E.F, "SELECT Version FROM GitHubRepositories");
        Assert.True((await Delete($"/api/v1/github/repositories/{repo}", current)).IsSuccessStatusCode);
        Assert.Equal(1, long.Parse(Scalar(w.E.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubRepository' AND Action='Unlink'")));
    }
}
