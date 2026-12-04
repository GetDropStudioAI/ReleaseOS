using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Sso;

/// <summary>The one seam to the network for sign-in protocols (discovery, keys, token exchange, metadata): tests run against a recorded fake identity provider and never a live one.</summary>
public interface ISsoHttp
{
    /// <summary>Sends the request and returns the status and (bounded) body. Throws <see cref="SsoException"/> for an unreachable or oversized answer; never follows redirects.</summary>
    Task<(int Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken ct);
}

/// <summary>The production seam: the SSRF-guarded connector client (a private address, a redirect or a proxy is refused), bounded in time and size.</summary>
public sealed class ConnectorSsoHttp(IHttpClientFactory http, SyncOptions options) : ISsoHttp
{
    private const int MaxBytes = 1_000_000;

    public async Task<(int Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Timeout);
        try
        {
            using var client = http.CreateClient(ConnectorHttp.ClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int n;
            while ((n = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                buffer.Write(chunk, 0, n);
                if (buffer.Length > MaxBytes) throw new SsoException(SsoFailure.Discovery, "The identity provider's answer is too large");
            }
            return ((int)response.StatusCode, Encoding.UTF8.GetString(buffer.ToArray()));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new SsoException(SsoFailure.Discovery, "The identity provider could not be reached", ex);
        }
    }
}

/// <summary>What a tenant's OIDC connection needs. <see cref="ClientSecret"/> is null for a public client (PKCE alone).</summary>
public sealed record OidcSettings(string Issuer, string ClientId, string? ClientSecret, string RedirectUri, TimeSpan ClockSkew, string GroupClaim)
{
    public override string ToString() => $"OidcSettings {{ Issuer = {Issuer}, ClientId = {ClientId}, ClientSecret = *** }}";
}

/// <summary>What the app remembers between sending the browser to the provider and its return: single-use, ten minutes.</summary>
public sealed record PendingOidc(string TenantId, string Nonce, string CodeVerifier, string BrowserBinding);

public sealed record OidcAuthorization(string Url, string State, PendingOidc Pending);

/// <summary>
/// OpenID Connect authorization code flow, per tenant (REOS-200). SECURITY-CRITICAL. The request carries <c>state</c> (random, single-use, held here and compared on return), <c>nonce</c> (put in the ID token by the provider
/// and compared on return) and PKCE (S256; the verifier goes only to the token endpoint). The ID token is accepted only when its signature verifies against the provider's published keys (algorithms
/// restricted to asymmetric ones: no <c>none</c>, no HMAC with the public key), its <c>iss</c> is exactly the configured issuer, its audience is our client id (and <c>azp</c> is ours when it has several), it has not
/// expired (clock skew from the connection) and its nonce is the one we sent. Discovery must report the same issuer as configured (a mix-up cannot swap providers), and every endpoint it names must be https.
/// Keys are cached for an hour and fetched again once when a token names a key we do not hold (rotation).
/// </summary>
public sealed class OidcTenantFlow(ISsoHttp http, TimeProvider time)
{
    private sealed record Discovery(string Issuer, string AuthorizationEndpoint, string TokenEndpoint, string JwksUri, bool BasicAuth);
    private sealed record Cached<T>(T Value, DateTime At);
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);
    private static readonly string[] AllowedAlgorithms = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"];
    private readonly ConcurrentDictionary<string, Cached<Discovery>> _discovery = new();
    private readonly ConcurrentDictionary<string, Cached<JsonWebKeySet>> _keys = new();

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Random32() => B64Url(RandomNumberGenerator.GetBytes(32));

    private static bool IsHttps(string? u) => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment);

    private async Task<Discovery> DiscoverAsync(string issuer, CancellationToken ct, bool refresh = false)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (!refresh && _discovery.TryGetValue(issuer, out var c) && now - c.At < CacheFor) return c.Value;
        if (!IsHttps(issuer)) throw new SsoException(SsoFailure.Discovery, "The issuer must be an https address");
        var (status, body) = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, issuer.TrimEnd('/') + "/.well-known/openid-configuration"), ct);
        if (status != 200) throw new SsoException(SsoFailure.Discovery, $"Discovery answered {status}");
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            string? Str(string n) => r.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (Str("issuer") != issuer) throw new SsoException(SsoFailure.Discovery, "Discovery reports another issuer than the one configured");
            var auth = Str("authorization_endpoint"); var token = Str("token_endpoint"); var jwks = Str("jwks_uri");
            if (!IsHttps(auth) || !IsHttps(token) || !IsHttps(jwks)) throw new SsoException(SsoFailure.Discovery, "Discovery names an endpoint that is not https");
            var methods = r.TryGetProperty("token_endpoint_auth_methods_supported", out var m) && m.ValueKind == JsonValueKind.Array ? m.EnumerateArray().Select(x => x.GetString()).ToList() : [];
            var d = new Discovery(issuer, auth!, token!, jwks!, methods.Contains("client_secret_basic") && !methods.Contains("client_secret_post"));
            _discovery[issuer] = new(d, now);
            return d;
        }
        catch (JsonException ex) { throw new SsoException(SsoFailure.Discovery, "Discovery is not JSON", ex); }
    }

    private async Task<JsonWebKeySet> KeysAsync(Discovery d, CancellationToken ct, bool refresh = false)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (!refresh && _keys.TryGetValue(d.Issuer, out var c) && now - c.At < CacheFor) return c.Value;
        var (status, body) = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, d.JwksUri), ct);
        if (status != 200) throw new SsoException(SsoFailure.NoKeys, $"The key set answered {status}");
        try
        {
            var set = new JsonWebKeySet(body);
            if (set.Keys.Count == 0) throw new SsoException(SsoFailure.NoKeys, "The key set is empty");
            _keys[d.Issuer] = new(set, now);
            return set;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException) { throw new SsoException(SsoFailure.NoKeys, "The key set is unreadable", ex); }
    }

    /// <summary>Checks the connection answers (discovery and keys); used when an administrator turns it on, so a wrong issuer fails there and not at the first sign-in.</summary>
    public async Task CheckAsync(string issuer, CancellationToken ct)
    {
        var d = await DiscoverAsync(issuer, ct, refresh: true);
        await KeysAsync(d, ct, refresh: true);
    }

    public async Task<OidcAuthorization> BeginAsync(OidcSettings s, CancellationToken ct)
    {
        var d = await DiscoverAsync(s.Issuer, ct);
        var state = Random32(); var nonce = Random32(); var verifier = Random32();
        var challenge = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var binding = Random32();
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code", ["client_id"] = s.ClientId, ["redirect_uri"] = s.RedirectUri, ["scope"] = "openid profile email",
            ["state"] = state, ["nonce"] = nonce, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        };
        var url = d.AuthorizationEndpoint + (d.AuthorizationEndpoint.Contains('?') ? "&" : "?") + string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return new(url, state, new PendingOidc("", nonce, verifier, binding));
    }

    public async Task<ExternalIdentity> CompleteAsync(OidcSettings s, PendingOidc pending, string? code, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 4096) throw new SsoException(SsoFailure.Exchange, "No authorization code");
        var d = await DiscoverAsync(s.Issuer, ct);
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = s.RedirectUri, ["code_verifier"] = pending.CodeVerifier, ["client_id"] = s.ClientId };
        using var request = new HttpRequestMessage(HttpMethod.Post, d.TokenEndpoint);
        if (s.ClientSecret is { Length: > 0 })
        {
            if (d.BasicAuth) request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(s.ClientId)}:{Uri.EscapeDataString(s.ClientSecret)}")));
            else form["client_secret"] = s.ClientSecret;
        }
        request.Content = new FormUrlEncodedContent(form);
        var (status, body) = await http.SendAsync(request, ct);
        if (status != 200) throw new SsoException(SsoFailure.Exchange, $"The token endpoint answered {status}");
        string? idToken;
        try { using var doc = JsonDocument.Parse(body); idToken = doc.RootElement.TryGetProperty("id_token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null; }
        catch (JsonException ex) { throw new SsoException(SsoFailure.Exchange, "The token answer is not JSON", ex); }
        if (string.IsNullOrEmpty(idToken)) throw new SsoException(SsoFailure.Exchange, "The token answer has no ID token");
        return await ValidateIdTokenAsync(s, d, pending.Nonce, idToken, ct);
    }

    private async Task<ExternalIdentity> ValidateIdTokenAsync(OidcSettings s, Discovery d, string nonce, string idToken, CancellationToken ct)
    {
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        TokenValidationResult result = await TryAsync(await KeysAsync(d, ct));
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException)   // rotation: one fresh fetch, then decide
            result = await TryAsync(await KeysAsync(d, ct, refresh: true));
        if (!result.IsValid) throw new SsoException(SsoFailure.Token, "The ID token was refused: " + result.Exception?.GetType().Name, result.Exception);

        var jwt = (JsonWebToken)result.SecurityToken;
        var tokenNonce = jwt.TryGetPayloadValue<string>("nonce", out var n) ? n : null;
        if (tokenNonce is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(tokenNonce), Encoding.UTF8.GetBytes(nonce))) throw new SsoException(SsoFailure.Nonce, "The nonce does not match");
        var audiences = jwt.Audiences.ToList();
        if (audiences.Count > 1 && (!jwt.TryGetPayloadValue<string>("azp", out var azp) || azp != s.ClientId)) throw new SsoException(SsoFailure.Token, "The token has several audiences and is not authorized for this client");
        var sub = jwt.Subject;
        if (string.IsNullOrEmpty(sub) || sub.Length > 255) throw new SsoException(SsoFailure.NoSubject, "The token has no usable subject");

        string? Claim(string name) => jwt.TryGetPayloadValue<string>(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        var email = Claim("email");
        var verified = email is not null && jwt.TryGetPayloadValue<object>("email_verified", out var ev) && (ev is true || (ev is string es && es.Equals("true", StringComparison.OrdinalIgnoreCase)) || (ev is JsonElement je && je.ValueKind == JsonValueKind.True));
        email ??= Claim("preferred_username") is { } pu && pu.Contains('@') ? pu : null;
        var groups = new List<string>();
        foreach (var claim in new[] { s.GroupClaim, "roles" }.Distinct()) groups.AddRange(Values(jwt, claim));
        return new ExternalIdentity(s.Issuer, sub, email, verified, Claim("name") ?? email, groups.Where(g => g.Length > 0).Distinct(StringComparer.Ordinal).ToList());

        async Task<TokenValidationResult> TryAsync(JsonWebKeySet keys) => await handler.ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidateIssuer = true, ValidIssuer = s.Issuer,
            ValidateAudience = true, ValidAudience = s.ClientId,
            ValidateLifetime = true, RequireExpirationTime = true, ClockSkew = s.ClockSkew,
            RequireSignedTokens = true, ValidateIssuerSigningKey = true, IssuerSigningKeys = keys.GetSigningKeys(), TryAllIssuerSigningKeys = true,
            ValidAlgorithms = AllowedAlgorithms,
            LifetimeValidator = (nbf, exp, _, _) => { var now = time.GetUtcNow().UtcDateTime; return exp is { } e && now < e + s.ClockSkew && (nbf is not { } b || now >= b - s.ClockSkew); },   // our clock, so the test clock reaches it
        });
    }

    private static IEnumerable<string> Values(JsonWebToken jwt, string claim)
    {
        if (!jwt.TryGetPayloadValue<JsonElement>(claim, out var e)) yield break;
        if (e.ValueKind == JsonValueKind.String) { if (e.GetString() is { } s) yield return s; }
        else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) if (x.ValueKind == JsonValueKind.String && x.GetString() is { } s) yield return s;
    }
}
