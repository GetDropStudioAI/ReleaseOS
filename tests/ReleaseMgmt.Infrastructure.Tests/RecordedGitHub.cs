using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-170: a recorded fake of the GitHub REST API for the test repository <c>acme/shop</c>. It answers with the shapes api.github.com returns for the endpoints the GitHub App reads (an installation with its permissions, an installation
/// token with its permissions and expiry, tags, releases, a commit, a comparison and closed pull requests with the extra fields a real answer carries and ReleaseOS must ignore) and keeps the history a real repository would: eight commits on
/// one line, three tags, seven pull requests of which one was closed without merging. It can answer a request with a rate limit (403 with Retry-After, 403 with an exhausted budget, 429), a revoked token (401), or an installation that holds
/// a write permission. Every request is logged, so a test can prove nothing but GETs (and the token request) was ever sent. No socket is opened; nothing here ever talks to the live API.
/// <para>The shape of the history: commits c1..c8; v0.9.0 = c1, v1.0.0 = c3, v1.1.0 = c7. PR #1 merged as c2, #2 as c4, #3 closed unmerged, #4 as c6, #5 as c7, #6 as c8, #7 merged as a commit that is on no commit line (a pull request to another branch).
/// The manifest between v1.0.0 and v1.1.0 is therefore exactly #2, #4 and #5.</para>
/// </summary>
public sealed class RecordedGitHub : HttpMessageHandler
{
    public sealed record Call(string Method, string PathAndQuery, string? Auth);
    public const long AppId = 55, InstallationId = 1001;
    public const string Repository = "acme/shop";

    public static string Sha(int n) => n.ToString("x").PadLeft(40, '0');

    public List<Call> Calls { get; } = [];
    public IEnumerable<Call> Writes => Calls.Where(c => c.Method != "GET" && !(c.Method == "POST" && c.PathAndQuery.EndsWith("/access_tokens", StringComparison.Ordinal)));
    public Dictionary<string, string> Permissions { get; set; } = new() { ["metadata"] = "read", ["pull_requests"] = "read", ["contents"] = "read" };
    public RSA? AppPublicKey { get; set; }
    public string AccountLogin { get; set; } = "acme";
    public bool Suspended { get; set; }
    public int TokensIssued { get; private set; }
    /// <summary>Answers served in place of the next requests under /repos/ (a rate limit, a 5xx), one each, in order.</summary>
    public Queue<Func<HttpResponseMessage>> Inject { get; } = [];
    /// <summary>While true every installation-token request is answered 401 (the App was uninstalled or its key revoked).</summary>
    public bool RevokeApp { get; set; }
    public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-03T12:00:00Z");

    public sealed record Pr(int Number, string Title, string? Login, string? MergeSha, DateTime? MergedAt, DateTime UpdatedAt, string Base = "main");
    public List<Pr> Pulls { get; } =
    [
        new(1, "Add product list", "ann", Sha(2), D("2026-11-02T09:00:00Z"), D("2026-11-02T09:00:00Z")),
        new(2, "Add cart", "bob", Sha(4), D("2026-11-10T09:00:00Z"), D("2026-11-10T09:00:00Z")),
        new(3, "WIP: pricing rewrite", "cat", null, null, D("2026-11-11T09:00:00Z")),
        new(4, "Fix =SUM(rounding), \"quotes\"", "bob", Sha(6), D("2026-11-12T09:00:00Z"), D("2026-11-12T09:00:00Z")),
        new(5, "Checkout flow", "ann", Sha(7), D("2026-11-14T09:00:00Z"), D("2026-11-14T09:00:00Z")),
        new(6, "Start 1.2 work", "dan", Sha(8), D("2026-11-20T09:00:00Z"), D("2026-11-20T09:00:00Z")),
        new(7, "Backport to release/0.9", "ann", Sha(99), D("2026-11-13T09:00:00Z"), D("2026-11-13T09:00:00Z"), Base: "release/0.9"),
    ];
    public Dictionary<string, int> TagCommit { get; } = new() { ["v0.9.0"] = 1, ["v1.0.0"] = 3, ["v1.1.0"] = 7 };
    public Dictionary<string, (string Name, bool Draft, bool Pre, string? At)> Releases { get; } = new() { ["v1.0.0"] = ("Shop 1.0", false, false, "2026-11-03T10:00:00Z"), ["v1.1.0"] = ("Shop 1.1", false, false, "2026-11-15T10:00:00Z") };
    public static DateTime D(string s) => DateTime.Parse(s, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
    public static DateTime CommitDate(int n) => D("2026-11-01T00:00:00Z").AddDays(n * 2);   // c1 = 11-03 ... c8 = 11-17

    private static HttpResponseMessage Json(int status, object body, Action<HttpResponseMessage>? tweak = null)
    {
        var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body is string s ? s : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        tweak?.Invoke(r);
        return r;
    }

    // ---- ready-made failures --------------------------------------------------------------------------------------------------------
    public static Func<HttpResponseMessage> SecondaryLimit(int retryAfterSeconds) => () => Json(403, new { message = "You have exceeded a secondary rate limit. Please wait a few minutes before you try again.", documentation_url = "https://docs.github.com/rest" },
        r => r.Headers.TryAddWithoutValidation("Retry-After", retryAfterSeconds.ToString()));
    public static Func<HttpResponseMessage> TooManyRequests(int retryAfterSeconds) => () => Json(429, new { message = "Too many requests" }, r => r.Headers.TryAddWithoutValidation("Retry-After", retryAfterSeconds.ToString()));
    public Func<HttpResponseMessage> PrimaryLimit(int resetInSeconds) => () => Json(403, new { message = "API rate limit exceeded for installation ID 1001." }, r =>
    {
        r.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        r.Headers.TryAddWithoutValidation("x-ratelimit-reset", Now.AddSeconds(resetInSeconds).ToUnixTimeSeconds().ToString());
    });
    public static Func<HttpResponseMessage> ServerError() => () => Json(502, new { message = "Server Error" });

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var path = req.RequestUri!.AbsolutePath;
        lock (Calls) Calls.Add(new(req.Method.Method, path + req.RequestUri.Query, req.Headers.Authorization?.ToString()));
        return Task.FromResult(Route(req, path, System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)));
    }

    private HttpResponseMessage Route(HttpRequestMessage req, string path, System.Collections.Specialized.NameValueCollection q)
    {
        var auth = req.Headers.Authorization;
        if (auth is not { Scheme: "Bearer" } || string.IsNullOrEmpty(auth.Parameter)) return Json(401, new { message = "Requires authentication" });
        if (req.Headers.UserAgent.Count == 0) return Json(403, new { message = "Request forbidden by administrative rules. Please make sure your request has a User-Agent header" });

        if (path.StartsWith("/app/", StringComparison.Ordinal))
        {
            if (!ValidJwt(auth.Parameter)) return Json(401, new { message = "A JSON web token could not be decoded" });
            if (path == $"/app/installations/{InstallationId}" && req.Method == HttpMethod.Get)
                return Json(200, new { id = InstallationId, app_id = AppId, account = new { login = AccountLogin, type = "Organization", id = 7 }, permissions = Permissions, events = new[] { "pull_request", "push", "release" },
                    suspended_at = Suspended ? "2026-12-01T00:00:00Z" : null, repository_selection = "selected" });
            if (path == $"/app/installations/{InstallationId}/access_tokens" && req.Method == HttpMethod.Post)
            {
                if (RevokeApp) return Json(401, new { message = "Bad credentials" });
                TokensIssued++;
                return Json(201, new { token = "ghs_installation_token_" + TokensIssued, expires_at = Now.AddHours(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), permissions = Permissions, repository_selection = "selected" });
            }
            return Json(404, new { message = "Not Found" });
        }

        if (!auth.Parameter.StartsWith("ghs_installation_token_", StringComparison.Ordinal) || (RevokeApp && !path.StartsWith("/app/"))) return Json(401, new { message = "Bad credentials" });
        if (!path.StartsWith($"/repos/{Repository}/", StringComparison.Ordinal)) return Json(404, new { message = "Not Found" });
        if (req.Method != HttpMethod.Get) return Json(404, new { message = "Not Found" });
        if (Inject.TryDequeue(out var injected)) return injected();

        var rest = path[$"/repos/{Repository}/".Length..];
        int page = int.TryParse(q["page"], out var pg) ? pg : 1, per = int.TryParse(q["per_page"], out var pp) ? pp : 30;
        IEnumerable<T> Page<T>(IEnumerable<T> all) => all.Skip((page - 1) * per).Take(per);

        if (rest == "tags") return Json(200, Page(TagCommit.OrderBy(t => t.Value).Select(t => new { name = t.Key, commit = new { sha = Sha(t.Value), url = "https://api.github.com/x" }, zipball_url = "https://x", node_id = "n" })));
        if (rest == "releases") return Json(200, Page(Releases.Select(r => new { tag_name = r.Key, name = r.Value.Name, draft = r.Value.Draft, prerelease = r.Value.Pre, published_at = r.Value.At, body = "Release notes ReleaseOS must never read" })));
        if (rest.StartsWith("commits/", StringComparison.Ordinal))
        {
            var sha = rest["commits/".Length..];
            var n = Enumerable.Range(1, 8).FirstOrDefault(i => Sha(i) == sha);
            if (n == 0) return Json(404, new { message = "No commit found for SHA" });
            return Json(200, new { sha, commit = new { author = new { name = "Ann", email = "ann@example.com", date = CommitDate(n).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") }, committer = new { date = CommitDate(n).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") }, message = "a commit message ReleaseOS must never keep" } });
        }
        if (rest.StartsWith("compare/", StringComparison.Ordinal))
        {
            var spec = rest["compare/".Length..].Split("...");
            int Idx(string s) => Enumerable.Range(1, 8).FirstOrDefault(i => Sha(i) == s);
            int a = Idx(spec[0]), b = Idx(spec[1]);
            if (a == 0 || b == 0) return Json(404, new { message = "Not Found" });
            var commits = Enumerable.Range(a + 1, Math.Max(0, b - a)).Select(i => new { sha = Sha(i), commit = new { message = "m" } });
            return Json(200, new { status = b >= a ? "ahead" : "behind", ahead_by = Math.Max(0, b - a), total_commits = Math.Max(0, b - a), commits = Page(commits) });
        }
        if (rest == "pulls")
            return Json(200, Page(Pulls.OrderByDescending(p => p.UpdatedAt).Select(p => new
            {
                number = p.Number, title = p.Title, state = "closed", user = new { login = p.Login }, base_ref = p.Base, @base = new { @ref = p.Base }, merged_at = p.MergedAt?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                merge_commit_sha = p.MergeSha, updated_at = p.UpdatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), body = "A description ReleaseOS must never read", requested_reviewers = new[] { new { login = "rev" } },
            })));
        return Json(404, new { message = "Not Found" });
    }

    private bool ValidJwt(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return false;
        static byte[] Un(string s) { s = s.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=')); }
        try
        {
            if (!Encoding.UTF8.GetString(Un(parts[0])).Contains("RS256")) return false;
            using var payload = JsonDocument.Parse(Un(parts[1]));
            var iss = payload.RootElement.GetProperty("iss").GetString();
            var exp = payload.RootElement.GetProperty("exp").GetInt64();
            var iat = payload.RootElement.GetProperty("iat").GetInt64();
            if (iss != AppId.ToString() || exp - iat > 10 * 60 + 60 || exp < Now.ToUnixTimeSeconds()) return false;   // GitHub: at most ten minutes
            return AppPublicKey is null || AppPublicKey.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Un(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or CryptographicException) { return false; }
    }
}
