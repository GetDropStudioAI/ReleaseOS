using System.Net;
using System.Text;
using System.Text.Json;
using ReleaseMgmt.Infrastructure.Microsoft365;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// A recorded fake of Microsoft Entra's token endpoint and the Microsoft Graph calls ReleaseOS makes (REOS-172): the OAuth code exchange and refresh (with a rotating refresh token and the granted scopes), calendar events (find by the ICS UID extended
/// property, create with a transactionId, update, delete) and Teams channel messages. The shapes are the ones Graph v1.0 documents (an event has <c>id</c>, <c>subject</c>, <c>start</c>/<c>end</c> as dateTimeTimeZone, <c>singleValueExtendedProperties</c>;
/// a list is <c>{"value":[...]}</c>; a refused request is <c>{"error":{"code":...}}</c>; a throttled one is 429 with Retry-After; a revoked grant is 400 <c>invalid_grant</c>). No socket is opened. Every request is logged so a test can prove what was and was not sent.
/// </summary>
public sealed class RecordedMicrosoftGraph : HttpMessageHandler
{
    public sealed record Call(string Method, string Path, string? Auth, string? Body);
    public sealed class Event
    {
        public required string Id { get; init; }
        public required string Uid { get; init; }
        public string? TransactionId { get; init; }
        public JsonElement Body { get; set; }
        public string Subject => Body.GetProperty("subject").GetString()!;
    }
    public sealed record Message(string TeamId, string ChannelId, string Subject, string Html, string Id);

    public const string TenantId = "11111111-2222-4333-8444-555555555555", ClientId = "66666666-7777-4888-8999-000000000000";
    public const string ClientSecret = "Cl13nt-S3cr3t~canary-9f1c", GoodCode = "good-code";
    public List<Call> Calls { get; } = [];
    public Dictionary<string, Event> Events { get; } = [];
    public List<Message> Messages { get; } = [];
    public string RefreshToken { get; private set; } = "";
    public string AccessToken { get; private set; } = "";
    public int Tokens { get; private set; }
    public int Refreshes { get; private set; }
    /// <summary>Microsoft refuses the refresh token (consent withdrawn, account disabled, secret expired): the token endpoint answers 400 invalid_grant.</summary>
    public bool ConsentRevoked { get; set; }
    /// <summary>The scopes the token answer lists (what the administrator consented to).</summary>
    public string GrantedScopes { get; set; } = "Calendars.ReadWrite ChannelMessage.Send offline_access profile openid email";
    /// <summary>The next write answers 429 with this Retry-After (seconds), once.</summary>
    public int? RateLimitNextWrite { get; set; }
    /// <summary>The next create is stored by Microsoft but its answer is lost (a 500 reaches the caller).</summary>
    public bool LoseNextCreateResponse { get; set; }
    /// <summary>The next Teams post is made but its answer is a 500.</summary>
    public bool TeamsAnswers500 { get; set; }
    /// <summary>Teams posts are refused with 400 (the channel does not take them).</summary>
    public bool TeamsRefuses { get; set; }
    /// <summary>The access token is stale on its first use (one 401), as when it expires early.</summary>
    public bool ExpireTokenOnce { get; set; }
    private int _seq;

    public IEnumerable<Call> GraphCalls => Calls.Where(c => c.Path.StartsWith("/v1.0/", StringComparison.Ordinal));
    public IEnumerable<Call> Writes => GraphCalls.Where(c => c.Method is "POST" or "PATCH" or "DELETE");
    public IEnumerable<Call> Creates => Writes.Where(c => c.Method == "POST" && c.Path.EndsWith("/events", StringComparison.Ordinal));
    public IEnumerable<Call> TokenCalls => Calls.Where(c => c.Path.Contains("/oauth2/v2.0/token", StringComparison.Ordinal));

    private static HttpResponseMessage Json(int status, string body, Action<HttpResponseMessage>? tweak = null)
    {
        var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        tweak?.Invoke(r);
        return r;
    }

    private static Dictionary<string, string> Form(string? body) => (body ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
        .ToDictionary(p => Uri.UnescapeDataString(p[0].Replace('+', ' ')), p => Uri.UnescapeDataString((p.Length > 1 ? p[1] : "").Replace('+', ' ')));

    private HttpResponseMessage IssueTokens(bool refresh)
    {
        Tokens++; if (refresh) Refreshes++;
        AccessToken = $"access-{Tokens}"; RefreshToken = $"refresh-{Tokens}";
        return Json(200, JsonSerializer.Serialize(new { token_type = "Bearer", scope = GrantedScopes, expires_in = 3599, access_token = AccessToken, refresh_token = RefreshToken }));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var body = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);
        var auth = req.Headers.Authorization?.ToString();
        var path = req.RequestUri!.AbsolutePath;
        lock (Calls) Calls.Add(new(req.Method.Method, path + req.RequestUri.Query, auth, body));

        if (path == $"/{TenantId}/oauth2/v2.0/token")
        {
            var f = Form(body);
            if (f.GetValueOrDefault("client_id") != ClientId || f.GetValueOrDefault("client_secret") != ClientSecret) return Json(401, """{"error":"invalid_client","error_description":"AADSTS7000215"}""");
            if (f.GetValueOrDefault("grant_type") == "authorization_code") return f.GetValueOrDefault("code") == GoodCode ? IssueTokens(false) : Json(400, """{"error":"invalid_grant"}""");
            if (f.GetValueOrDefault("grant_type") == "refresh_token")
                return ConsentRevoked || f.GetValueOrDefault("refresh_token") != RefreshToken ? Json(400, """{"error":"invalid_grant","error_description":"AADSTS50173: the grant is expired or revoked"}""") : IssueTokens(true);
            return Json(400, """{"error":"unsupported_grant_type"}""");
        }
        if (!path.StartsWith("/v1.0/", StringComparison.Ordinal)) return Json(404, "{}");
        if (ExpireTokenOnce) { ExpireTokenOnce = false; AccessToken = "stale"; }
        if (auth != "Bearer " + AccessToken) return Json(401, """{"error":{"code":"InvalidAuthenticationToken","message":"Access token has expired."}}""");

        var write = req.Method != HttpMethod.Get;
        if (write && RateLimitNextWrite is { } s) { RateLimitNextWrite = null; return Json(429, """{"error":{"code":"TooManyRequests"}}""", r => r.Headers.RetryAfter = new(TimeSpan.FromSeconds(s))); }

        var rel = path["/v1.0/".Length..];
        // GET events?$filter=... ep/value eq 'UID'
        if (req.Method == HttpMethod.Get && (rel == "me/calendar/events" || rel.EndsWith("/events", StringComparison.Ordinal) && rel.StartsWith("me/calendars/", StringComparison.Ordinal)))
        {
            var q = Uri.UnescapeDataString(req.RequestUri.Query);
            var at = q.IndexOf("ep/value eq '", StringComparison.Ordinal);
            var uid = at < 0 ? "" : q[(at + 13)..q.IndexOf('\'', at + 13)];
            var hits = Events.Values.Where(e => e.Uid == uid).Select(e => new { id = e.Id }).ToArray();
            return Json(200, JsonSerializer.Serialize(new { value = hits }));
        }
        if (req.Method == HttpMethod.Post && (rel == "me/calendar/events" || rel.StartsWith("me/calendars/", StringComparison.Ordinal) && rel.EndsWith("/events", StringComparison.Ordinal)))
        {
            using var d = JsonDocument.Parse(body!);
            var tx = d.RootElement.TryGetProperty("transactionId", out var t) ? t.GetString() : null;
            var uid = d.RootElement.GetProperty("singleValueExtendedProperties")[0].GetProperty("value").GetString()!;
            var existing = Events.Values.FirstOrDefault(e => tx is not null && e.TransactionId == tx);
            if (existing is null)
            {
                existing = new Event { Id = $"AAMk-event-{++_seq}=", Uid = uid, TransactionId = tx, Body = d.RootElement.Clone() };
                Events[existing.Id] = existing;
            }
            if (LoseNextCreateResponse) { LoseNextCreateResponse = false; return Json(500, """{"error":{"code":"generalException"}}"""); }
            return Json(201, JsonSerializer.Serialize(new { id = existing.Id, subject = existing.Subject }));
        }
        if (rel.StartsWith("me/events/", StringComparison.Ordinal))
        {
            var id = Uri.UnescapeDataString(rel["me/events/".Length..]);
            if (!Events.TryGetValue(id, out var ev)) return Json(404, """{"error":{"code":"ErrorItemNotFound"}}""");
            if (req.Method == HttpMethod.Delete) { Events.Remove(id); return new HttpResponseMessage(HttpStatusCode.NoContent); }
            if (req.Method.Method == "PATCH") { ev.Body = JsonDocument.Parse(body!).RootElement.Clone(); return Json(200, JsonSerializer.Serialize(new { id, subject = ev.Subject })); }
        }
        if (req.Method == HttpMethod.Post && rel.StartsWith("teams/", StringComparison.Ordinal) && rel.EndsWith("/messages", StringComparison.Ordinal))
        {
            if (TeamsRefuses) return Json(400, """{"error":{"code":"BadRequest"}}""");
            var parts = rel.Split('/');
            using var d = JsonDocument.Parse(body!);
            var m = new Message(Uri.UnescapeDataString(parts[1]), Uri.UnescapeDataString(parts[3]), d.RootElement.GetProperty("subject").GetString()!, d.RootElement.GetProperty("body").GetProperty("content").GetString()!, $"{1700000000000 + ++_seq}");
            Messages.Add(m);
            if (TeamsAnswers500) { TeamsAnswers500 = false; return Json(500, """{"error":{"code":"generalException"}}"""); }
            return Json(201, JsonSerializer.Serialize(new { id = m.Id, webUrl = "https://teams.microsoft.com/l/message/x" }));
        }
        return Json(404, """{"error":{"code":"ResourceNotFound"}}""");
    }
}
