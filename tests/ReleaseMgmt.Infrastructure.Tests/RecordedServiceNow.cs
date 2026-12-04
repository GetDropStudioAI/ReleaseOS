using System.Text;
using System.Text.Json;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-169: a recorded fake ServiceNow Change Management API (<c>sn_chg_rest</c>) for the write-back tests. It answers with the shapes the REST API returns (every field as <c>{"display_value", "value"}</c>, a
/// <c>result</c> list for a query and an object for a create, 400 with an error body for a refused value, 401 for a bad OAuth client or token, 429 with Retry-After) and keeps the state a real instance would: the change
/// requests with their correlation id, model, fields and approval. No socket is opened. Every request is logged so a test can prove what was and was not sent.
/// </summary>
public sealed class RecordedServiceNow : HttpMessageHandler
{
    public sealed record Call(string Method, string Path, string? Auth, string? Body);
    public sealed class Change
    {
        public required string SysId { get; init; }
        public required string Number { get; init; }
        public required string Type { get; init; }
        public string? Template { get; init; }
        public Dictionary<string, string> Fields { get; } = [];
        public string Approval { get; set; } = "not requested";
        public string State { get; set; } = "-5";
    }

    public List<Call> Calls { get; } = [];
    public Dictionary<string, Change> Changes { get; } = [];
    public string GoodToken { get; set; } = "token-1";
    public string ClientId { get; set; } = "client-1";
    /// <summary>The OAuth client was deleted or its secret rotated: the token endpoint answers 401.</summary>
    public bool ClientRevoked { get; set; }
    /// <summary>The next write answers 429 with this Retry-After (seconds), once.</summary>
    public int? RateLimitNextWrite { get; set; }
    /// <summary>The next create is stored by ServiceNow but its answer is lost (a 500 reaches the caller).</summary>
    public bool LoseNextCreateResponse { get; set; }
    /// <summary>PATCHes that set this field value are refused with 400 (a close ServiceNow's workflow does not allow).</summary>
    public string? RefuseFieldValue { get; set; }
    /// <summary>The next token is already stale when used (one 401 on an API call), as when a token expires early.</summary>
    public bool ExpireTokenOnce { get; set; }
    public int Tokens { get; private set; }
    private int _seq = 30000;

    public IEnumerable<Call> Writes => Calls.Where(c => c.Method is "POST" or "PATCH" && !c.Path.Contains("oauth_token"));
    public IEnumerable<Call> Creates => Writes.Where(c => c.Method == "POST");
    public IEnumerable<Call> Reads => Calls.Where(c => c.Method == "GET");

    private static HttpResponseMessage Json(int status, string body, Action<HttpResponseMessage>? tweak = null)
    {
        var r = new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        tweak?.Invoke(r);
        return r;
    }

    private static string F(string v) => "{\"display_value\":" + JsonSerializer.Serialize(v) + ",\"value\":" + JsonSerializer.Serialize(v) + "}";

    private static string Render(Change c) =>
        "{\"sys_id\":" + F(c.SysId) + ",\"number\":" + F(c.Number) + ",\"state\":" + F(c.State) + ",\"approval\":" + F(c.Approval) + ",\"type\":" + F(c.Type) +
        ",\"short_description\":" + F(c.Fields.GetValueOrDefault("short_description") ?? "") + ",\"assigned_to\":" + F("Jane Doe") + "}";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var body = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);
        var auth = req.Headers.Authorization?.ToString();
        var path = req.RequestUri!.AbsolutePath;
        lock (Calls) Calls.Add(new(req.Method.Method, path + req.RequestUri.Query, auth, body));

        if (path == "/oauth_token.do")
        {
            var form = (body ?? "").Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));
            if (ClientRevoked || form.GetValueOrDefault("grant_type") != "client_credentials" || form.GetValueOrDefault("client_id") != ClientId)
                return Json(401, """{"error":"server_error","error_description":"access_denied"}""");
            Tokens++;
            GoodToken = "token-" + Tokens;
            return Json(200, $$"""{"access_token":"{{GoodToken}}","refresh_token":"unused","scope":"useraccount","token_type":"Bearer","expires_in":1800}""");
        }

        var token = auth is not null && auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : null;
        if (token is null || token != GoodToken || ExpireTokenOnce)
        {
            if (ExpireTokenOnce && token == GoodToken) ExpireTokenOnce = false;
            return Json(401, """{"error":{"message":"User Not Authenticated","detail":"Required to provide Auth information"},"status":"failure"}""");
        }
        const string root = "/api/sn_chg_rest/change";
        if (!path.StartsWith(root, StringComparison.Ordinal)) return Json(404, "{}");
        var rest = path[root.Length..].Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (req.Method != HttpMethod.Get && RateLimitNextWrite is int ra)
        {
            RateLimitNextWrite = null;
            return Json(429, """{"error":{"message":"Rate limit exceeded"},"status":"failure"}""", r => r.Headers.RetryAfter = new(TimeSpan.FromSeconds(ra)));
        }

        if (req.Method == HttpMethod.Get && rest.Length == 0)
        {
            var q = Uri.UnescapeDataString(req.RequestUri.Query);
            var corr = q.Contains("correlation_id=", StringComparison.Ordinal) ? q[(q.IndexOf("correlation_id=", StringComparison.Ordinal) + "correlation_id=".Length)..].Split('&')[0] : "";
            var hits = Changes.Values.Where(c => c.Fields.GetValueOrDefault("correlation_id") == corr).Select(Render);
            return Json(200, "{\"result\":[" + string.Join(",", hits) + "]}");
        }
        if (req.Method == HttpMethod.Post && rest.Length is 1 or 2)
        {
            var type = rest[0];
            if (type is not ("normal" or "emergency" or "standard")) return Json(404, "{}");
            using var doc = JsonDocument.Parse(body!);
            var fields = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
            if (!fields.ContainsKey("chg_model")) return Json(400, """{"error":{"message":"Invalid change model","detail":"chg_model is required"},"status":"failure"}""");
            var n = ++_seq;
            var ch = new Change { SysId = n.ToString("x32"), Number = "CHG00" + n, Type = type, Template = rest.Length == 2 ? rest[1] : null };
            foreach (var (k, v) in fields) ch.Fields[k] = v;
            Changes[ch.SysId] = ch;
            if (LoseNextCreateResponse) { LoseNextCreateResponse = false; return Json(500, """{"error":{"message":"Internal server error"},"status":"failure"}"""); }
            return Json(200, "{\"result\":" + Render(ch) + "}");
        }
        if (rest.Length == 1 && Changes.TryGetValue(rest[0], out var found))
        {
            if (req.Method == HttpMethod.Get) return Json(200, "{\"result\":" + Render(found) + "}");
            if (req.Method == HttpMethod.Patch)
            {
                using var doc = JsonDocument.Parse(body!);
                var fields = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
                if (RefuseFieldValue is not null && fields.Values.Contains(RefuseFieldValue))
                    return Json(400, """{"error":{"message":"Operation failed","detail":"Change request cannot be closed from its current state"},"status":"failure"}""");
                foreach (var (k, v) in fields) found.Fields[k] = v;
                if (fields.GetValueOrDefault("state") is { } st) found.State = st;
                return Json(200, "{\"result\":" + Render(found) + "}");
            }
        }
        return Json(404, """{"error":{"message":"No Record found"},"status":"failure"}""");
    }
}
