using System.Text;
using System.Text.Json;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-168: a recorded fake Jira Cloud for the write-back tests. It answers with the shapes Atlassian's REST v3 and OAuth 3LO endpoints return (a comment list with ADF bodies, a created comment with an id,
/// 204 with no body for an issue edit, 200/201 with no body for an issue property, the 400 "errors" object for an unknown fix version, 401 for a revoked token, 429 with Retry-After) and keeps the state a real
/// site would: the properties, fix versions and comments of each issue. No socket is opened. Every request is logged so a test can prove what was and was not sent.
/// </summary>
public sealed class RecordedJira : HttpMessageHandler
{
    public sealed record Call(string Method, string Host, string Path, string? Auth, string? Body);
    public sealed class Issue { public Dictionary<string, string> Properties { get; } = []; public List<string> FixVersions { get; } = []; public List<(string Id, string Text)> Comments { get; } = []; }

    public List<Call> Calls { get; } = [];
    public Dictionary<string, Issue> Issues { get; } = [];
    public HashSet<string> Versions { get; } = ["4.5.0"];
    public string GoodAccessToken { get; set; } = "access-1";
    /// <summary>Atlassian's answer to a refresh: the next access token (the refresh token rotates too).</summary>
    public string RenewedAccessToken { get; set; } = "access-2";
    public bool GrantRevoked { get; set; }
    /// <summary>The next write answers 429 with this Retry-After (seconds), once.</summary>
    public int? RateLimitNextWrite { get; set; }
    /// <summary>The next comment POST is stored by Jira but its answer is lost (a 500 reaches the caller).</summary>
    public bool LoseNextCommentResponse { get; set; }
    public int Refreshes { get; private set; }
    private int _commentSeq = 10000;

    public IEnumerable<Call> Writes => Calls.Where(c => c.Method is "PUT" or "POST" && !c.Path.Contains("oauth/token"));
    public Issue Get(string key) { if (!Issues.TryGetValue(key, out var i)) Issues[key] = i = new Issue(); return i; }

    private static HttpResponseMessage Json(int status, string body, Action<HttpResponseMessage>? tweak = null)
    {
        var r = new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        tweak?.Invoke(r);
        return r;
    }
    private static HttpResponseMessage Empty(int status) => new((System.Net.HttpStatusCode)status);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var body = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);
        var auth = req.Headers.Authorization?.ToString();
        var path = req.RequestUri!.AbsolutePath;
        lock (Calls) Calls.Add(new(req.Method.Method, req.RequestUri.Host, path + req.RequestUri.Query, auth, body));

        if (path == "/oauth/token")
        {
            using var doc = JsonDocument.Parse(body!);
            var grant = doc.RootElement.GetProperty("grant_type").GetString();
            if (grant == "refresh_token")
            {
                Refreshes++;
                if (GrantRevoked) return Json(403, """{"error":"invalid_grant","error_description":"Unknown or invalid refresh token."}""");
                GoodAccessToken = RenewedAccessToken;
                return Json(200, $$"""{"access_token":"{{RenewedAccessToken}}","expires_in":3600,"scope":"read:jira-work write:jira-work offline_access","token_type":"Bearer","refresh_token":"refresh-{{Refreshes + 1}}"}""");
            }
            return Json(200, $$"""{"access_token":"{{GoodAccessToken}}","expires_in":3600,"scope":"read:jira-work write:jira-work offline_access","token_type":"Bearer","refresh_token":"refresh-1"}""");
        }
        if (path == "/oauth/token/accessible-resources")
            return Json(200, """[{"id":"cloud-1","url":"https://acme.atlassian.net","name":"acme","scopes":["read:jira-work","write:jira-work"],"avatarUrl":"https://site-admin-avatar-cdn.prod.public.atl-paas.net/x"}]""");

        // The site-relative part of the path: /ex/jira/{cloudId}/rest/api/3/... (OAuth 3LO) or /rest/api/3/... (the site's own address)
        var rest = path[(path.IndexOf("/rest/api/3/", StringComparison.Ordinal) + "/rest/api/3/".Length)..];
        var authorised = auth is not null && (auth == "Bearer " + GoodAccessToken || auth.StartsWith("Basic ", StringComparison.Ordinal) && !GrantRevoked);
        if (!authorised) return Json(401, """{"message":"Client must be authenticated to access this resource."}""");
        var writing = req.Method != HttpMethod.Get;
        if (writing && RateLimitNextWrite is int ra) { RateLimitNextWrite = null; return Json(429, """{"message":"Rate limit exceeded"}""", r => r.Headers.RetryAfter = new(TimeSpan.FromSeconds(ra))); }

        var parts = rest.Split('/');
        if (parts[0] != "issue") return Json(404, "{}");
        var key = parts[1];
        if (key.StartsWith("GONE-", StringComparison.Ordinal)) return Json(404, """{"errorMessages":["Issue does not exist or you do not have permission to see it."],"errors":{}}""");
        var issue = Get(key);

        if (parts.Length == 4 && parts[2] == "properties" && req.Method == HttpMethod.Put)
        {
            var existed = issue.Properties.ContainsKey(parts[3]);
            issue.Properties[parts[3]] = body!;
            return Empty(existed ? 200 : 201);
        }
        if (parts.Length == 3 && parts[2] == "comment" && req.Method == HttpMethod.Get)
        {
            var list = string.Join(",", issue.Comments.Select(c => "{\"id\":\"" + c.Id + "\",\"body\":{\"type\":\"doc\",\"version\":1,\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":" + JsonSerializer.Serialize(c.Text) + "}]}]},\"created\":\"2026-12-02T10:00:00.000+0000\"}"));
            return Json(200, $$"""{"startAt":0,"maxResults":100,"total":{{issue.Comments.Count}},"comments":[{{list}}]}""");
        }
        if (parts.Length == 3 && parts[2] == "comment" && req.Method == HttpMethod.Post)
        {
            using var doc = JsonDocument.Parse(body!);
            var text = doc.RootElement.GetProperty("body").GetProperty("content")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
            var id = (++_commentSeq).ToString();
            issue.Comments.Add((id, text));
            if (LoseNextCommentResponse) { LoseNextCommentResponse = false; return Json(500, """{"message":"Internal server error"}"""); }
            return Json(201, $$"""{"id":"{{id}}","body":{"type":"doc","version":1,"content":[]},"created":"2026-12-02T10:00:01.000+0000"}""");
        }
        if (parts.Length == 2 && req.Method == HttpMethod.Put)
        {
            using var doc = JsonDocument.Parse(body!);
            var name = doc.RootElement.GetProperty("update").GetProperty("fixVersions")[0].GetProperty("add").GetProperty("name").GetString()!;
            if (!Versions.Contains(name)) return Json(400, "{\"errorMessages\":[],\"errors\":{\"fixVersions\":\"Version name '" + name + "' is not valid\"}}");
            if (!issue.FixVersions.Contains(name)) issue.FixVersions.Add(name);
            return Empty(204);
        }
        return Json(404, "{}");
    }
}
