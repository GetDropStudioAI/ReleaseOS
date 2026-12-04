using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.GitHub;

public sealed record GitHubInstallationInfo(long AppId, string AccountLogin, bool Suspended, IReadOnlyDictionary<string, string> Permissions);
public sealed record GitHubTagInfo(string Name, string Sha);
public sealed record GitHubReleaseInfo(string TagName, string? Name, bool Draft, bool Prerelease, DateTime? PublishedAt);

/// <summary>
/// What ReleaseOS reads from GitHub (REOS-170): every call is a GET (the one POST asks for an installation token, which grants nothing the installation does not already hold). Every failure is a
/// <see cref="ConnectorException"/> whose message names the class of the failure, never a URL, a header, a body or a token. A seam, so tests run against recorded fakes and never the live API.
/// </summary>
public interface IGitHubApi
{
    /// <summary>With the App's JWT (not an installation token): who installed it, whether it is suspended, and the permissions GitHub says it holds.</summary>
    Task<GitHubInstallationInfo> GetInstallationAsync(long installationId, CancellationToken ct);
    Task<IReadOnlyList<GitHubTagInfo>> ListTagsAsync(long installationId, string repository, CancellationToken ct);
    Task<IReadOnlyList<GitHubReleaseInfo>> ListReleasesAsync(long installationId, string repository, CancellationToken ct);
    Task<DateTime?> GetCommitDateAsync(long installationId, string repository, string sha, CancellationToken ct);
    /// <summary>The shas of the commits after <paramref name="baseSha"/> up to and including <paramref name="headSha"/> (the compare API).</summary>
    Task<IReadOnlyList<string>> CompareAsync(long installationId, string repository, string baseSha, string headSha, CancellationToken ct);
    /// <summary>Merged pull requests, newest activity first, until a whole page is older than <paramref name="updatedSince"/>.</summary>
    Task<IReadOnlyList<GitHubPull>> ListMergedPullsAsync(long installationId, string repository, DateTime updatedSince, CancellationToken ct);
}

/// <summary>
/// The REST implementation. Primary and secondary rate limits (403 or 429) wait as GitHub says (<c>Retry-After</c>, else the reset time of the primary budget, else a minute doubling) up to
/// <see cref="GitHubOptions.MaxRetries"/> times and never longer than <see cref="GitHubOptions.MaxWait"/> per wait; beyond that the call fails as RateLimited (with the wait as RetryAfter) and the caller raises an alert.
/// Installation tokens are cached in memory per workspace and installation until two minutes before they expire; a 401 drops the cached token and asks once more.
/// </summary>
public sealed class GitHubRestApi(IHttpClientFactory http, GitHubOptions options, IGitHubAppCredentials credentials, TimeProvider time, Func<TimeSpan, CancellationToken, Task>? delay = null) : IGitHubApi
{
    public const int PerPage = 100;
    private const int MaxBytes = 8 * 1024 * 1024;
    private readonly ConcurrentDictionary<(string, long), (string Token, DateTimeOffset Expires)> _tokens = new();
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((w, ct) => Task.Delay(w, ct));
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;

    // ---- the calls ------------------------------------------------------------------------------------------------------------------

    public async Task<GitHubInstallationInfo> GetInstallationAsync(long installationId, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"app/installations/{installationId}", async c => "Bearer " + await JwtAsync(c), installationId, ct);
        var r = doc.RootElement;
        var perms = new Dictionary<string, string>();
        if (r.TryGetProperty("permissions", out var p) && p.ValueKind == JsonValueKind.Object)
            foreach (var kv in p.EnumerateObject()) perms[kv.Name] = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString()! : "?";
        var login = r.TryGetProperty("account", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
        if (string.IsNullOrWhiteSpace(login) || !r.TryGetProperty("app_id", out var ai) || !ai.TryGetInt64(out var appId)) throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub's installation answer has no account or app id");
        var suspended = r.TryGetProperty("suspended_at", out var s) && s.ValueKind == JsonValueKind.String;
        return new(appId, login, suspended, perms);
    }

    public async Task<IReadOnlyList<GitHubTagInfo>> ListTagsAsync(long installationId, string repository, CancellationToken ct)
    {
        var all = new List<GitHubTagInfo>();
        for (var page = 1; ; page++)
        {
            using var doc = await InstallationGetAsync(installationId, $"repos/{repository}/tags?per_page={PerPage}&page={page}", ct);
            var n = 0;
            foreach (var t in Array(doc))
            {
                n++;
                var name = Str(t, "name"); var sha = Str(t, "commit", "sha");
                if (GitHubNames.Tag(name) is { } tag && GitHubNames.IsSha(sha)) all.Add(new(tag, sha!));
            }
            if (n < PerPage) return all;
            if (page >= options.MaxPages) throw TooMany("tags");
        }
    }

    public async Task<IReadOnlyList<GitHubReleaseInfo>> ListReleasesAsync(long installationId, string repository, CancellationToken ct)
    {
        var all = new List<GitHubReleaseInfo>();
        for (var page = 1; ; page++)
        {
            using var doc = await InstallationGetAsync(installationId, $"repos/{repository}/releases?per_page={PerPage}&page={page}", ct);
            var n = 0;
            foreach (var r in Array(doc))
            {
                n++;
                if (Str(r, "tag_name") is not { } tag) continue;
                all.Add(new(tag, Str(r, "name"), Bool(r, "draft"), Bool(r, "prerelease"), Time(r, "published_at")));
            }
            if (n < PerPage) return all;
            if (page >= options.MaxPages) throw TooMany("releases");
        }
    }

    public async Task<DateTime?> GetCommitDateAsync(long installationId, string repository, string sha, CancellationToken ct)
    {
        using var doc = await InstallationGetAsync(installationId, $"repos/{repository}/commits/{sha}", ct);
        return Time(doc.RootElement, "commit", "committer", "date") ?? Time(doc.RootElement, "commit", "author", "date");
    }

    public async Task<IReadOnlyList<string>> CompareAsync(long installationId, string repository, string baseSha, string headSha, CancellationToken ct)
    {
        var shas = new List<string>();
        for (var page = 1; ; page++)
        {
            using var doc = await InstallationGetAsync(installationId, $"repos/{repository}/compare/{baseSha}...{headSha}?per_page={PerPage}&page={page}", ct);
            var commits = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("commits", out var c) && c.ValueKind == JsonValueKind.Array ? c : throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub's comparison has no commit list");
            var n = 0;
            foreach (var x in commits.EnumerateArray()) { n++; if (Str(x, "sha") is { } sha && GitHubNames.IsSha(sha)) shas.Add(sha); }
            if (shas.Count > options.MaxCommits) throw new ConnectorException(ConnectorErrorKind.Parse, $"The range holds more than {options.MaxCommits} commits; pick tags closer together");
            if (n < PerPage) return shas;
        }
    }

    public async Task<IReadOnlyList<GitHubPull>> ListMergedPullsAsync(long installationId, string repository, DateTime updatedSince, CancellationToken ct)
    {
        var all = new List<GitHubPull>();
        for (var page = 1; ; page++)
        {
            using var doc = await InstallationGetAsync(installationId, $"repos/{repository}/pulls?state=closed&sort=updated&direction=desc&per_page={PerPage}&page={page}", ct);
            var n = 0; var anyRecent = false;
            foreach (var p in Array(doc))
            {
                n++;
                if (Time(p, "updated_at") is { } up && up >= updatedSince) anyRecent = true;
                if (Time(p, "merged_at") is not { } merged || Str(p, "merge_commit_sha") is not { } sha || !GitHubNames.IsSha(sha) || !p.TryGetProperty("number", out var num) || !num.TryGetInt32(out var number) || number <= 0) continue;   // closed without merging
                all.Add(new(number, GitHubNames.Cut(GitHubNames.Clean(Str(p, "title") ?? "(no title)").Trim() is { Length: > 0 } t ? t : "(no title)", 300), Str(p, "user", "login") is { } u ? GitHubNames.Cut(GitHubNames.Clean(u), 100) : null, Str(p, "base", "ref") is { } b ? GitHubNames.Cut(GitHubNames.Clean(b), 255) : null, merged, sha));
            }
            if (n < PerPage || !anyRecent) return all;   // sorted by last activity, newest first: a page with nothing newer than the range is the end of what can matter
            if (page >= options.MaxPages) throw TooMany("pull requests");
        }
    }

    // ---- plumbing -------------------------------------------------------------------------------------------------------------------

    private static ConnectorException TooMany(string what) => new(ConnectorErrorKind.Parse, $"GitHub listed more {what} than ReleaseOS reads in one go; pick tags closer together");

    private static IEnumerable<JsonElement> Array(JsonDocument d) => d.RootElement.ValueKind == JsonValueKind.Array ? d.RootElement.EnumerateArray() : throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub's answer is not a list");

    private static string? Str(JsonElement e, params string[] path)
    {
        foreach (var p in path) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null; }
        return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    }

    private static bool Bool(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTime? Time(JsonElement e, params string[] path) =>
        Str(e, path) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;

    private async Task<string> JwtAsync(CancellationToken ct)
    {
        var s = await GetSecretAsync(ct);
        return GitHubJwt.Create(s.AppId, s.PrivateKeyPem, time.GetUtcNow());
    }

    private async Task<GitHubAppSecret> GetSecretAsync(CancellationToken ct)
    {
        try { return await credentials.GetAsync(ct) ?? throw new ConnectorException(ConnectorErrorKind.Auth, "No GitHub App private key is stored for this workspace"); }
        catch (InvalidOperationException ex) { throw new ConnectorException(ConnectorErrorKind.Auth, ex.Message); }
    }

    private Task<JsonDocument> InstallationGetAsync(long installationId, string relative, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, relative, async c => "Bearer " + await TokenAsync(installationId, c), installationId, ct);

    private async Task<string> TokenAsync(long installationId, CancellationToken ct)
    {
        var key = (Ws, installationId);
        if (_tokens.TryGetValue(key, out var t) && t.Expires - time.GetUtcNow() > TimeSpan.FromMinutes(2)) return t.Token;
        using var doc = await SendAsync(HttpMethod.Post, $"app/installations/{installationId}/access_tokens", async c => "Bearer " + await JwtAsync(c), installationId, ct, tokenRequest: true);
        var token = Str(doc.RootElement, "token");
        var expires = Time(doc.RootElement, "expires_at");
        if (string.IsNullOrEmpty(token) || expires is null) throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub's token answer has no token or expiry");
        if (doc.RootElement.TryGetProperty("permissions", out var p) && p.ValueKind == JsonValueKind.Object
            && !GitHubAppDefinition.IsReadOnly(p.EnumerateObject().Select(x => KeyValuePair.Create(x.Name, x.Value.ValueKind == JsonValueKind.String ? x.Value.GetString()! : "?"))))
            throw new ConnectorException(ConnectorErrorKind.Auth, "The installation holds a write or admin permission; ReleaseOS only uses a read-only App, so the token was discarded");
        _tokens[key] = (token, new DateTimeOffset(expires.Value));
        return token;
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string relative, Func<CancellationToken, Task<string>> authorize, long installationId, CancellationToken ct, bool tokenRequest = false)
    {
        var uri = new Uri(options.ApiBase, relative);
        if (uri.Scheme != options.ApiBase.Scheme || !string.Equals(uri.Host, options.ApiBase.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != options.ApiBase.Port)
            throw new ConnectorException(ConnectorErrorKind.Network, "The request would leave the configured GitHub host");
        var waits = 0; var refreshed = false;
        while (true)
        {
            var auth = await authorize(ct);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(options.Timeout);
            try
            {
                using var req = new HttpRequestMessage(method, uri);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                req.Headers.TryAddWithoutValidation("Authorization", auth);
                req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("ReleaseOS", "1"));
                using var res = await http.CreateClient(ConnectorHttp.ClientName).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timer.Token);
                var status = (int)res.StatusCode;
                if (status is >= 200 and < 300) return await ReadAsync(res, timer.Token);

                var body = await ReadTextAsync(res, timer.Token);
                int? remaining = res.Headers.TryGetValues("x-ratelimit-remaining", out var rem) && int.TryParse(rem.FirstOrDefault(), out var rm) ? rm : null;
                if (GitHubRateLimit.IsRateLimit(status, remaining, res.Headers.RetryAfter is not null, Message(body)))
                {
                    TimeSpan? ra = res.Headers.RetryAfter is { } r ? (r.Delta ?? (r.Date is { } d ? d - time.GetUtcNow() : null)) : null;
                    DateTimeOffset? reset = res.Headers.TryGetValues("x-ratelimit-reset", out var rs) && long.TryParse(rs.FirstOrDefault(), out var secs) ? DateTimeOffset.FromUnixTimeSeconds(secs) : null;
                    var wait = GitHubRateLimit.Wait(waits + 1, ra, remaining == 0 || ra is not null ? reset : null, time.GetUtcNow());
                    if (waits >= options.MaxRetries || wait > options.MaxWait)
                        throw new ConnectorException(ConnectorErrorKind.RateLimited, $"GitHub is rate limiting requests (HTTP {status}); the next try is allowed in {Math.Ceiling(wait.TotalSeconds):0} s", status, wait);
                    waits++;
                    await _delay(wait, ct);
                    continue;
                }
                if (status == 401 && !tokenRequest && !refreshed && installationId > 0) { _tokens.TryRemove((Ws, installationId), out _); refreshed = true; continue; }   // a revoked or expired installation token: ask once more
                var kind = ConnectorErrorClassifier.FromHttpStatus(status) ?? ConnectorErrorKind.Server;
                throw new ConnectorException(kind, kind switch
                {
                    ConnectorErrorKind.Auth => $"GitHub refused the App's credentials or the installation lacks the permission (HTTP {status})",
                    ConnectorErrorKind.NotFound => "GitHub does not know that repository, tag or installation, or the installation cannot see it (HTTP 404)",
                    _ => $"GitHub answered with HTTP {status}",
                }, status);
            }
            catch (ConnectorException) { throw; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ConnectorException(ConnectorErrorKind.Timeout, $"GitHub did not answer within {options.Timeout.TotalSeconds:0.##} s"); }
            catch (JsonException) { throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub answered with something that is not JSON"); }
            catch (HttpRequestException ex) { throw new ConnectorException(ConnectorErrorKind.Network, $"Could not reach GitHub ({ex.GetType().Name}{(ex.StatusCode is { } sc ? $" {(int)sc}" : "")})"); }
        }
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.Content.Headers.ContentLength is long len && len > MaxBytes) throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub answered with more than 8 MB");
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        var buf = new MemoryStream(); var chunk = new byte[16 * 1024]; int n;
        while ((n = await s.ReadAsync(chunk, ct)) > 0) { buf.Write(chunk, 0, n); if (buf.Length > MaxBytes) throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub answered with more than 8 MB"); }
        buf.Position = 0;
        return await JsonDocument.ParseAsync(buf, cancellationToken: ct);
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage res, CancellationToken ct)
    {
        try
        {
            await using var s = await res.Content.ReadAsStreamAsync(ct);
            var buf = new byte[4096]; var n = await s.ReadAsync(buf, ct);
            return System.Text.Encoding.UTF8.GetString(buf, 0, n);
        }
        catch (HttpRequestException) { return ""; }
    }

    private static string? Message(string body)
    {
        try { using var d = JsonDocument.Parse(body); return Str(d.RootElement, "message"); }
        catch (JsonException) { return null; }
    }
}
