using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using ReleaseMgmt.Domain.Sync;

namespace ReleaseMgmt.Infrastructure.Sync;

/// <summary>
/// What ReleaseOS writes to Jira (REOS-168, D61). Every method is safe to repeat: the property and the fix version are set to a value (Jira ignores an add of a version the issue already has),
/// and a comment is looked up by its marker before it is posted, so a retry after a lost response does not write it twice. Failures are <see cref="ConnectorException"/>s whose messages carry the status class only.
/// </summary>
public interface IJiraWriter
{
    Task SetReleasePropertyAsync(string issueKey, string status, string? releaseKey, CancellationToken ct);
    Task AddFixVersionAsync(string issueKey, string versionName, CancellationToken ct);
    /// <summary>Posts the comment unless one carrying <paramref name="marker"/> is already on the issue; returns the id of the comment (the existing one or the new one).</summary>
    Task<string> AddCommentOnceAsync(string issueKey, string marker, string text, CancellationToken ct);
}

public interface IJiraWriterFactory
{
    /// <summary>Throws <see cref="ConnectorException"/> (Auth) when no write credentials are stored, they cannot be read, or they are not of the kind <c>Connectors:Jira:Writeback:Auth</c> asks for; (Network) when the base URL is not allowed.</summary>
    Task<IJiraWriter> CreateAsync(string siteBaseUrl, CancellationToken ct);
}

/// <summary>The OAuth 2.0 (3LO) token set kept in the credential store's JiraWrite slot (Username = the site's cloud id, Secret = this as JSON). Never logged, returned or audited.</summary>
public sealed record JiraOAuthTokens(string Access, string Refresh, DateTime ExpiresAt);

public static class JiraWritebackConfig
{
    public const string AuthKey = "Connectors:Jira:Writeback:Auth", EnabledKey = "Connectors:Jira:Writeback:Enabled", ClientIdKey = "Connectors:Jira:Writeback:ClientId", ClientSecretKey = "Connectors:Jira:Writeback:ClientSecret",
        ApiBaseKey = "Connectors:Jira:Writeback:ApiBase", AuthBaseKey = "Connectors:Jira:Writeback:AuthBase", IntervalKey = "Connectors:Jira:Writeback:IntervalSeconds", MaxAttemptsKey = "Connectors:Jira:Writeback:MaxAttempts";
    public const string OAuth3LO = "OAuth3LO", ApiToken = "ApiToken";
    public const string DefaultApiBase = "https://api.atlassian.com", DefaultAuthBase = "https://auth.atlassian.com";

    /// <summary>OAuth3LO unless the configuration says ApiToken (D66: one codebase for both editions; Q-168a).</summary>
    public static string AuthMode(IConfiguration c) => string.Equals(c[AuthKey], ApiToken, StringComparison.OrdinalIgnoreCase) ? ApiToken : OAuth3LO;
    /// <summary>The host kill switch: false stops every write in every workspace whatever a workspace's setting says.</summary>
    public static bool HostEnabled(IConfiguration c) => !string.Equals(c[EnabledKey], "false", StringComparison.OrdinalIgnoreCase);
    public static int MaxAttempts(IConfiguration c) => int.TryParse(c[MaxAttemptsKey], out var n) ? Math.Clamp(n, 1, 20) : 5;
    public static TimeSpan Interval(IConfiguration c) => TimeSpan.FromSeconds(double.TryParse(c[IntervalKey], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? Math.Clamp(s, 0.05, 3600) : 30);
}

public sealed class JiraCloudWriter(ConnectorHttp http, Func<CancellationToken, Task<string>> authorization, Func<CancellationToken, Task<bool>>? renewAfterRefusal = null) : IJiraWriter
{
    private static readonly JsonSerializerOptions Opt = new(JsonSerializerDefaults.Web);

    private async Task<JsonDocument> SendAsync(HttpMethod method, string relative, object? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var auth = await authorization(ct);
            var renew = false;
            try
            {
                HttpContent? content = body is null ? null : new StringContent(JsonSerializer.Serialize(body, Opt), Encoding.UTF8, "application/json");
                return await http.SendJsonAsync(method, relative, content, auth, ct, allowEmpty: true);
            }
            catch (ConnectorException ex) when (ex.Kind == ConnectorErrorKind.Auth && attempt == 0 && renewAfterRefusal is not null) { renew = true; }
            if (!renew || !await renewAfterRefusal!(ct)) throw new ConnectorException(ConnectorErrorKind.Auth, "Jira refused the credentials (HTTP 401)");   // unreachable unless renewal said no
        }
    }

    private static string Issue(string key)
    {
        if (!ExternalKeys.IsJiraIssue(key)) throw new ConnectorException(ConnectorErrorKind.NotFound, $"'{key}' is not a Jira issue key");
        return Uri.EscapeDataString(key);
    }

    public async Task SetReleasePropertyAsync(string issueKey, string status, string? releaseKey, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Put, $"rest/api/3/issue/{Issue(issueKey)}/properties/{JiraWritebackRules.PropertyKey}", new { source = "ReleaseOS", releaseKey, status }, ct);
    }

    public async Task AddFixVersionAsync(string issueKey, string versionName, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Put, $"rest/api/3/issue/{Issue(issueKey)}", new { update = new { fixVersions = new[] { new { add = new { name = versionName } } } } }, ct);
    }

    public async Task<string> AddCommentOnceAsync(string issueKey, string marker, string text, CancellationToken ct)
    {
        var issue = Issue(issueKey);
        using (var existing = await SendAsync(HttpMethod.Get, $"rest/api/3/issue/{issue}/comment?maxResults=100&orderBy=-created", null, ct))
        {
            if (existing.RootElement.ValueKind == JsonValueKind.Object && existing.RootElement.TryGetProperty("comments", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var c in list.EnumerateArray())
                    if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("body", out var b) && b.GetRawText().Contains(marker, StringComparison.Ordinal) && c.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                        return id.GetString()!;   // already there: the earlier response was lost, or this is a replay
        }
        object adf = new { type = "doc", version = 1, content = new object[] { new { type = "paragraph", content = new object[] { new { type = "text", text = $"{text}\n{marker}" } } } } };
        using var created = await SendAsync(HttpMethod.Post, $"rest/api/3/issue/{issue}/comment", new { body = adf }, ct);
        return created.RootElement.ValueKind == JsonValueKind.Object && created.RootElement.TryGetProperty("id", out var cid) && cid.ValueKind == JsonValueKind.String
            ? cid.GetString()![..Math.Min(100, cid.GetString()!.Length)] : throw new ConnectorException(ConnectorErrorKind.Parse, "Jira's answer to the comment has no id");
    }
}

/// <summary>
/// OAuth 2.0 (3LO) against Atlassian's authorization server (D61 decision, Q-168a): the authorization URL, the code exchange (which also finds the site's cloud id) and the refresh.
/// Atlassian rotates the refresh token on every use, so a refresh is serialised and the new set is stored before it is used. The client secret comes from configuration/environment, never from committed files.
/// </summary>
public sealed class JiraOAuth(IHttpClientFactory httpFactory, ICredentialStore credentials, SyncOptions options, TimeProvider time, IConfiguration config, IHostEnvironment env)
{
    public const string Scopes = "read:jira-work write:jira-work offline_access";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public string ApiBase => (config[JiraWritebackConfig.ApiBaseKey] ?? JiraWritebackConfig.DefaultApiBase).TrimEnd('/');
    public string AuthBase => (config[JiraWritebackConfig.AuthBaseKey] ?? JiraWritebackConfig.DefaultAuthBase).TrimEnd('/');
    private string? ClientId => config[JiraWritebackConfig.ClientIdKey];
    private string? ClientSecret => config[JiraWritebackConfig.ClientSecretKey];
    public bool Configured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrEmpty(ClientSecret);

    /// <summary>The two Atlassian hosts are fixed; a configured override (a test double, a proxy) is held to the connector URL rules.</summary>
    private ConnectorHttp Http(string baseUrl, string fixedDefault)
    {
        if (!string.Equals(baseUrl, fixedDefault, StringComparison.OrdinalIgnoreCase))
        {
            var problem = ConnectorUrlPolicy.Validate(baseUrl, env.IsDevelopment(), options);
            if (problem is not null) throw new ConnectorException(ConnectorErrorKind.Network, "The Jira OAuth address is not allowed: " + problem);
        }
        return new ConnectorHttp(httpFactory, options, time, "Jira", ConnectorUrlPolicy.Normalize(baseUrl));
    }

    public ConnectorHttp ApiHttp(string cloudId) => Http($"{ApiBase}/ex/jira/{Uri.EscapeDataString(cloudId)}", $"{JiraWritebackConfig.DefaultApiBase}/ex/jira/{Uri.EscapeDataString(cloudId)}");

    /// <summary>Where an administrator is sent to consent. <paramref name="state"/> is returned unchanged by Atlassian and must be checked by the caller.</summary>
    public string AuthorizeUrl(string redirectUri, string state)
    {
        if (!Configured) throw new InvalidOperationException("Jira OAuth is not configured: set Connectors:Jira:Writeback:ClientId and ClientSecret");
        return $"{AuthBase}/authorize?audience=api.atlassian.com&client_id={Uri.EscapeDataString(ClientId!)}&scope={Uri.EscapeDataString(Scopes)}&redirect_uri={Uri.EscapeDataString(redirectUri)}&state={Uri.EscapeDataString(state)}&response_type=code&prompt=consent";
    }

    private sealed record TokenAnswer(string Access, string? Refresh, int ExpiresIn);

    private async Task<TokenAnswer> TokenAsync(object body, CancellationToken ct)
    {
        var http = Http(AuthBase, JiraWritebackConfig.DefaultAuthBase);
        using var doc = await http.SendJsonAsync(HttpMethod.Post, "oauth/token", new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), null, ct);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("access_token", out var a) || a.ValueKind != JsonValueKind.String)
            throw new ConnectorException(ConnectorErrorKind.Parse, "Atlassian's token answer has no access token");
        var refresh = r.TryGetProperty("refresh_token", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() : null;
        var exp = r.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var sec) ? sec : 3600;
        return new(a.GetString()!, refresh, exp);
    }

    /// <summary>Trades the authorization code for tokens, finds the site (the first one the consent granted, or the one whose URL is <paramref name="siteUrl"/>) and stores them in the JiraWrite slot.</summary>
    public async Task<string> ExchangeAsync(string code, string redirectUri, string? siteUrl, CancellationToken ct)
    {
        if (!Configured) throw new ConnectorException(ConnectorErrorKind.Auth, "Jira OAuth is not configured: set Connectors:Jira:Writeback:ClientId and ClientSecret");
        TokenAnswer t;
        try { t = await TokenAsync(new { grant_type = "authorization_code", client_id = ClientId, client_secret = ClientSecret, code, redirect_uri = redirectUri }, ct); }
        catch (ConnectorException ex) when (ex.Kind is not (ConnectorErrorKind.Auth or ConnectorErrorKind.RateLimited)) { throw new ConnectorException(ConnectorErrorKind.Auth, $"Atlassian did not accept the authorization code (HTTP {ex.HttpStatus})", ex.HttpStatus); }
        if (t.Refresh is null) throw new ConnectorException(ConnectorErrorKind.Auth, "Atlassian sent no refresh token: the consent must include offline access");

        var api = Http(ApiBase, JiraWritebackConfig.DefaultApiBase);
        using var sites = await api.GetJsonAsync("oauth/token/accessible-resources", "Bearer " + t.Access, ct);
        string? cloudId = null;
        if (sites.RootElement.ValueKind == JsonValueKind.Array)
            foreach (var s in sites.RootElement.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) continue;
                var url = s.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (siteUrl is null || string.Equals(url?.TrimEnd('/'), siteUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) { cloudId = id.GetString(); break; }
            }
        if (cloudId is null) throw new ConnectorException(ConnectorErrorKind.NotFound, "The consent did not grant access to the Jira site");
        await Store(cloudId, new JiraOAuthTokens(t.Access, t.Refresh, time.GetUtcNow().UtcDateTime.AddSeconds(t.ExpiresIn)), ct);
        return cloudId;
    }

    private Task Store(string cloudId, JiraOAuthTokens tokens, CancellationToken ct) =>
        credentials.SetAsync(ExternalKeys.JiraWriteSlot, new ConnectorCredentials(ConnectorCredentials.OAuth, cloudId, JsonSerializer.Serialize(tokens)), ct);

    public static JiraOAuthTokens? Read(ConnectorCredentials c)
    {
        try { return JsonSerializer.Deserialize<JiraOAuthTokens>(c.Secret); }
        catch (JsonException) { return null; }
    }

    /// <summary>A token that is good for at least a minute, renewed first when it is not. Refusal by Atlassian (a revoked grant) is an Auth <see cref="ConnectorException"/>: the executor raises AuthFailed.</summary>
    public async Task<string> AccessTokenAsync(CancellationToken ct, bool force = false)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var creds = await credentials.GetAsync(ExternalKeys.JiraWriteSlot, ct) ?? throw new ConnectorException(ConnectorErrorKind.Auth, "No Jira write credentials are stored; connect Jira on the Connectors screen");
            var tokens = Read(creds) ?? throw new ConnectorException(ConnectorErrorKind.Auth, "The stored Jira write credentials are not an OAuth token set; connect Jira again");
            if (!force && tokens.ExpiresAt > time.GetUtcNow().UtcDateTime.AddMinutes(1)) return tokens.Access;
            if (!Configured) throw new ConnectorException(ConnectorErrorKind.Auth, "The Jira token expired and Jira OAuth is not configured (Connectors:Jira:Writeback:ClientId and ClientSecret)");
            TokenAnswer t;
            try { t = await TokenAsync(new { grant_type = "refresh_token", client_id = ClientId, client_secret = ClientSecret, refresh_token = tokens.Refresh }, ct); }
            catch (ConnectorException ex) when (ex.Kind is not (ConnectorErrorKind.RateLimited or ConnectorErrorKind.Timeout or ConnectorErrorKind.Network))
            { throw new ConnectorException(ConnectorErrorKind.Auth, $"Atlassian refused to renew the Jira token (HTTP {ex.HttpStatus}); the grant may have been revoked, connect Jira again", ex.HttpStatus); }
            var renewed = new JiraOAuthTokens(t.Access, t.Refresh ?? tokens.Refresh, time.GetUtcNow().UtcDateTime.AddSeconds(t.ExpiresIn));
            await Store(creds.Username, renewed, ct);   // before it is used: the old refresh token is dead once Atlassian has rotated it
            return renewed.Access;
        }
        finally { Gate.Release(); }
    }
}

public sealed class JiraWriterFactory(IHttpClientFactory httpFactory, ICredentialStore credentials, SyncOptions options, TimeProvider time, IHostEnvironment env, IConfiguration config, JiraOAuth oauth,
    Func<System.Net.IPAddress, bool>? isBlockedAddress = null) : IJiraWriterFactory
{
    public async Task<IJiraWriter> CreateAsync(string siteBaseUrl, CancellationToken ct)
    {
        var mode = JiraWritebackConfig.AuthMode(config);
        var creds = await credentials.GetAsync(ExternalKeys.JiraWriteSlot, ct)
            ?? throw new ConnectorException(ConnectorErrorKind.Auth, "No Jira write credentials are stored; connect Jira for write-back on the Connectors screen");
        if (mode == JiraWritebackConfig.OAuth3LO)
        {
            if (creds.Kind != ConnectorCredentials.OAuth) throw new ConnectorException(ConnectorErrorKind.Auth, $"The stored Jira write credentials are of kind {creds.Kind}, but {JiraWritebackConfig.AuthKey} is {mode}");
            var http = oauth.ApiHttp(creds.Username);
            return new JiraCloudWriter(http, async ct2 => "Bearer " + await oauth.AccessTokenAsync(ct2), async ct2 => { await oauth.AccessTokenAsync(ct2, force: true); return true; });
        }
        if (creds.Kind != ConnectorCredentials.ApiToken) throw new ConnectorException(ConnectorErrorKind.Auth, $"The stored Jira write credentials are of kind {creds.Kind}, but {JiraWritebackConfig.AuthKey} is {mode}");
        var problem = ConnectorUrlPolicy.Validate(siteBaseUrl, env.IsDevelopment(), options, isBlockedAddress);
        if (problem is not null) throw new ConnectorException(ConnectorErrorKind.Network, $"The Jira base URL is not allowed: {problem}");
        var h = new ConnectorHttp(httpFactory, options, time, "Jira", ConnectorUrlPolicy.Normalize(siteBaseUrl));
        var basic = ConnectorHttp.Basic(creds.Username, creds.Secret);
        return new JiraCloudWriter(h, _ => Task.FromResult(basic));
    }
}
