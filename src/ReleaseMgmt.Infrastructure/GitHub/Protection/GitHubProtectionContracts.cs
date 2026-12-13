using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Secrets;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.GitHub.Protection;

/// <summary>
/// The <c>GitHubProtection:*</c> configuration (REOS-171). The module (<c>deployment-gate</c>, per workspace) and the App's own Disabled start are the opt-ins; these are limits only.
/// <c>MaxBodyBytes</c> bounds a delivery (GitHub's own limit is 25 MB, this event is a few KB), <c>IntervalSeconds</c> is how often held deployments are looked at again (30) and <c>MaxCallbackAttempts</c> how many times
/// an answer GitHub did not take is retried before it is left Failed with the reason (5). The API address is the read-only App's (<c>GitHub:ApiBaseUrl</c>), under the same host allow-list.
/// </summary>
public sealed record GitHubProtectionOptions(int MaxBodyBytes, TimeSpan Interval, int MaxCallbackAttempts)
{
    public static GitHubProtectionOptions From(IConfiguration c)
    {
        static int I(IConfiguration c, string key, int def, int min, int max) => Math.Clamp(int.TryParse(c[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def, min, max);
        return new(I(c, "GitHubProtection:MaxBodyBytes", 262_144, 4_096, 1_048_576), TimeSpan.FromSeconds(I(c, "GitHubProtection:IntervalSeconds", 30, 1, 3_600)), I(c, "GitHubProtection:MaxCallbackAttempts", 5, 1, 20));
    }
}

/// <summary>The private key and the webhook secret of the protection App, in memory only. <c>ToString</c> never prints either.</summary>
public sealed record GitHubProtectionSecret(string PrivateKeyPem, string WebhookSecret)
{
    public override string ToString() => "GitHubProtectionSecret { PrivateKeyPem = ***, WebhookSecret = *** }";
}

/// <summary>
/// The protection App's credentials (CLAUDE.md rule 11, REOS-202): one envelope per App under <c>{Sync:Credentials:Directory}/github-protection/{workspace}/{app row id}.cred</c>, sealed with the tenant's data key; the name
/// (<c>github-protection:{id}</c>) is part of the AAD, so a file copied to another App or tenant cannot be read there. Never in SQLite, configuration, an audit row, a log or an answer.
/// </summary>
public interface IGitHubProtectionCredentials
{
    Task<bool> ExistsAsync(string appRowId, CancellationToken ct = default);
    /// <summary>Null when none is set. Throws <see cref="InvalidOperationException"/> (readable, no secret) when the stored value cannot be read: enter the credentials again.</summary>
    Task<GitHubProtectionSecret?> GetAsync(string appRowId, CancellationToken ct = default);
    Task SetAsync(string appRowId, GitHubProtectionSecret secret, CancellationToken ct = default);
    Task<bool> ClearAsync(string appRowId, CancellationToken ct = default);
}

public sealed class SecretStoreGitHubProtectionCredentials(SyncOptions options, SecretFileStore files, ISecretTenantResolver tenants) : IGitHubProtectionCredentials
{
    private static string Workspace => WorkspaceScope.Current ?? WorkspaceIds.Default;
    public static string SecretName(string appRowId) => "github-protection:" + appRowId;
    public static string PathFor(string credentialsDirectory, string workspace, string appRowId) => Path.Combine(credentialsDirectory, "github-protection", SecretFileStore.Safe(workspace), SecretFileStore.Safe(appRowId) + ".cred");

    private string Path_(string appRowId)
    {
        if (appRowId.Length is 0 or > 64 || !appRowId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new ArgumentException("Not an App id", nameof(appRowId));
        if (!Workspace.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new InvalidOperationException("The workspace id cannot name a folder");
        return PathFor(options.CredentialsDirectory, Workspace, appRowId);
    }

    public Task<bool> ExistsAsync(string appRowId, CancellationToken ct = default) => Task.FromResult(files.Exists(Path_(appRowId)));

    public async Task<GitHubProtectionSecret?> GetAsync(string appRowId, CancellationToken ct = default)
    {
        var path = Path_(appRowId);
        var tenant = await tenants.ResolveAsync(ct);
        try
        {
            var text = await files.ReadAsync(path, tenant, SecretName(appRowId), _ => throw new CryptographicException("There is no legacy form of this secret"), logRead: true, ct);
            if (text is null) return null;
            var o = JsonSerializer.Deserialize<GitHubProtectionSecret>(text);
            return o is not null && !string.IsNullOrWhiteSpace(o.PrivateKeyPem) && !string.IsNullOrWhiteSpace(o.WebhookSecret) ? o : throw new InvalidOperationException("The stored GitHub protection credentials are unreadable; enter them again");
        }
        catch (SecretUnreadableException ex) { throw new InvalidOperationException($"The GitHub protection credentials cannot be read: {ex.Message}; enter them again"); }
        catch (SecretTenantMismatchException) { throw new InvalidOperationException("The stored GitHub protection credentials do not belong to this tenant; enter them again"); }
        catch (TenantKeyDestroyedException) { throw new InvalidOperationException("The GitHub protection credentials were destroyed with the tenant's keys; enter them again"); }
        catch (JsonException) { throw new InvalidOperationException("The stored GitHub protection credentials are unreadable; enter them again"); }
    }

    public async Task SetAsync(string appRowId, GitHubProtectionSecret secret, CancellationToken ct = default)
    {
        var tenant = await tenants.ResolveAsync(ct);
        await files.WriteAsync(Path_(appRowId), tenant, SecretName(appRowId), JsonSerializer.Serialize(secret), ct);
    }

    public async Task<bool> ClearAsync(string appRowId, CancellationToken ct = default)
    {
        var tenant = await tenants.ResolveAsync(ct);
        return await files.DeleteAsync(Path_(appRowId), tenant, SecretName(appRowId), ct);
    }
}

/// <summary>What GitHub says about the App itself (<c>GET /app</c>, with the App's JWT).</summary>
public sealed record GitHubProtectionAppInfo(long AppId, string Slug, IReadOnlyDictionary<string, string> Permissions, IReadOnlyList<string> Events);

/// <summary>
/// What ReleaseOS asks of GitHub for the protection rule. A seam, so tests run against a recorded fake and never the live API. The ONLY write is <see cref="ReviewAsync"/>: it answers one deployment request
/// (<c>POST /repos/{repo}/actions/runs/{run}/deployment_protection_rule</c>) and nothing else about GitHub ever changes. Every failure is a <see cref="ConnectorException"/> whose message names the class of the
/// failure, never a URL, a header, a body or a token; <c>HttpStatus</c> 404 or 422 on a review means GitHub no longer waits for the deployment (answered by someone else, timed out, or the run is gone).
/// </summary>
public interface IGitHubProtectionApi
{
    Task<GitHubProtectionAppInfo> GetAppAsync(long appId, string privateKeyPem, CancellationToken ct);
    Task ReviewAsync(long appId, string privateKeyPem, long installationId, string repository, long runId, string environmentName, bool approved, string comment, CancellationToken ct);
}

/// <summary>The REST implementation. Installation tokens are cached in memory until two minutes before they expire; a 401 on the answer drops the token and asks once more. Rate limits fail the call as RateLimited with GitHub's wait (the worker tries again later).</summary>
public sealed class GitHubProtectionRestApi(IHttpClientFactory http, GitHubOptions options, TimeProvider time) : IGitHubProtectionApi
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(long, long), (string Token, DateTimeOffset Expires)> _tokens = new();

    public async Task<GitHubProtectionAppInfo> GetAppAsync(long appId, string privateKeyPem, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, "app", "Bearer " + GitHubJwt.Create(appId, privateKeyPem, time.GetUtcNow()), null, ct);
        var r = doc.RootElement;
        var id = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("id", out var i) && i.TryGetInt64(out var n) ? n : 0;
        var slug = Str(r, "slug");
        if (id <= 0 || string.IsNullOrWhiteSpace(slug)) throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub's App answer has no id or slug");
        var perms = new Dictionary<string, string>();
        if (r.TryGetProperty("permissions", out var p) && p.ValueKind == JsonValueKind.Object)
            foreach (var kv in p.EnumerateObject()) perms[kv.Name] = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString()! : "?";
        var events = r.TryGetProperty("events", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];
        return new(id, slug!, perms, events);
    }

    public async Task ReviewAsync(long appId, string privateKeyPem, long installationId, string repository, long runId, string environmentName, bool approved, string comment, CancellationToken ct)
    {
        if (GitHubNames.Repository(repository) is not { } repo || runId <= 0) throw new ConnectorException(ConnectorErrorKind.Parse, "The repository or run of the deployment is not valid");
        var body = JsonSerializer.Serialize(new { environment_name = environmentName, state = approved ? "approved" : "rejected", comment });
        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(appId, privateKeyPem, installationId, ct);
            try
            {
                (await SendAsync(HttpMethod.Post, $"repos/{repo}/actions/runs/{runId}/deployment_protection_rule", "Bearer " + token, body, ct)).Dispose();
                return;
            }
            catch (ConnectorException ex) when (ex.HttpStatus == 401 && attempt == 0) { _tokens.TryRemove((appId, installationId), out _); }
        }
    }

    private async Task<string> TokenAsync(long appId, string pem, long installationId, CancellationToken ct)
    {
        if (_tokens.TryGetValue((appId, installationId), out var t) && t.Expires - time.GetUtcNow() > TimeSpan.FromMinutes(2)) return t.Token;
        using var doc = await SendAsync(HttpMethod.Post, $"app/installations/{installationId}/access_tokens", "Bearer " + GitHubJwt.Create(appId, pem, time.GetUtcNow()), "{}", ct);
        var token = Str(doc.RootElement, "token");
        var expires = Str(doc.RootElement, "expires_at") is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var x) ? x : (DateTimeOffset?)null;
        if (string.IsNullOrEmpty(token) || expires is null) throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub's token answer has no token or expiry");
        _tokens[(appId, installationId)] = (token, expires.Value);
        return token;
    }

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private async Task<JsonDocument> SendAsync(HttpMethod method, string relative, string auth, string? json, CancellationToken ct)
    {
        var uri = new Uri(options.ApiBase, relative);
        if (uri.Scheme != options.ApiBase.Scheme || !string.Equals(uri.Host, options.ApiBase.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != options.ApiBase.Port)
            throw new ConnectorException(ConnectorErrorKind.Network, "The request would leave the configured GitHub host");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(options.Timeout);
        try
        {
            using var req = new HttpRequestMessage(method, uri);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            req.Headers.TryAddWithoutValidation("Authorization", auth);
            req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("ReleaseOS", "1"));
            if (json is not null) req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var res = await http.CreateClient(ConnectorHttp.ClientName).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timer.Token);
            var status = (int)res.StatusCode;
            if (status is >= 200 and < 300)
            {
                await using var s = await res.Content.ReadAsStreamAsync(timer.Token);
                var buf = new MemoryStream(); var chunk = new byte[16 * 1024]; int n;
                while ((n = await s.ReadAsync(chunk, timer.Token)) > 0) { buf.Write(chunk, 0, n); if (buf.Length > 1_048_576) throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub answered with more than 1 MB"); }
                if (buf.Length == 0) return JsonDocument.Parse("{}");
                buf.Position = 0;
                return await JsonDocument.ParseAsync(buf, cancellationToken: timer.Token);
            }
            TimeSpan? ra = res.Headers.RetryAfter is { } r ? (r.Delta ?? (r.Date is { } d ? d - time.GetUtcNow() : null)) : null;
            if (status == 429 || (status == 403 && (ra is not null || (res.Headers.TryGetValues("x-ratelimit-remaining", out var rem) && rem.FirstOrDefault() == "0"))))
                throw new ConnectorException(ConnectorErrorKind.RateLimited, $"GitHub is rate limiting requests (HTTP {status})", status, ra ?? TimeSpan.FromSeconds(60));
            var kind = ConnectorErrorClassifier.FromHttpStatus(status) ?? ConnectorErrorKind.Server;
            throw new ConnectorException(kind, kind switch
            {
                ConnectorErrorKind.Auth => $"GitHub refused the App's credentials or the installation lacks the Deployments permission (HTTP {status})",
                ConnectorErrorKind.NotFound => "GitHub does not know that App, installation, repository or run (HTTP 404)",
                _ when status == 422 => "GitHub is no longer waiting for an answer to this deployment (HTTP 422)",
                _ => $"GitHub answered with HTTP {status}",
            }, status);
        }
        catch (ConnectorException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ConnectorException(ConnectorErrorKind.Timeout, $"GitHub did not answer within {options.Timeout.TotalSeconds:0.##} s"); }
        catch (JsonException) { throw new ConnectorException(ConnectorErrorKind.Parse, "GitHub answered with something that is not JSON"); }
        catch (HttpRequestException ex) { throw new ConnectorException(ConnectorErrorKind.Network, $"Could not reach GitHub ({ex.GetType().Name}{(ex.StatusCode is { } sc ? $" {(int)sc}" : "")})"); }
    }
}
