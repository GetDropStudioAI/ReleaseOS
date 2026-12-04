using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ReleaseMgmt.Infrastructure.Sso;

namespace ReleaseMgmt.Api.Tests.Sso;

/// <summary>
/// A recorded fake OpenID Connect provider (REOS-200), never a live one: discovery, the key set and the token endpoint, served through <see cref="ISsoHttp"/>. It checks what a real provider checks (the code,
/// the client, the redirect address and PKCE: the code verifier must hash to the challenge sent at authorization) and mints ID tokens, correct or broken as a test says.
/// </summary>
public sealed class FakeOidcIdp : ISsoHttp, IDisposable
{
    public string Issuer { get; init; } = "https://login.fake.example/acme/v2.0";
    public string ClientId { get; init; } = "client-acme";
    public string ClientSecret { get; init; } = "s3cr3t-value";
    public RSA Key { get; private set; } = RSA.Create(2048);
    public string Kid { get; private set; } = "k1";
    public List<string> Requests { get; } = [];
    public bool Down { get; set; }

    /// <summary>What the next ID token carries; a test overrides one thing.</summary>
    public sealed record Token
    {
        public string? Issuer { get; init; }
        public string? Audience { get; init; }
        public string Subject { get; init; } = "sub-ada";
        public string? Email { get; init; } = "ada@acme.example";
        public object? EmailVerified { get; init; } = true;
        public string? Name { get; init; } = "Ada Lovelace";
        public string[] Groups { get; init; } = [];
        public string[] Roles { get; init; } = [];
        public string? Nonce { get; init; }   // null = the nonce the request carried
        public TimeSpan ExpiresIn { get; init; } = TimeSpan.FromMinutes(5);
        public TimeSpan IssuedAgo { get; init; } = TimeSpan.Zero;
        public RSA? SigningKey { get; init; }
        public string Alg { get; init; } = "RS256";
        public string[]? ExtraAudiences { get; init; }
        public string? Azp { get; init; }
    }

    /// <summary>Every address of this provider starts with the issuer (without a trailing slash), so several fake providers can share one router.</summary>
    public string Base => Issuer.TrimEnd('/');
    public Func<Token, Token> Next { get; set; } = t => t;
    private readonly Dictionary<string, (string Challenge, string Nonce, string RedirectUri)> _codes = [];
    private int _n;
    private readonly Func<DateTime> _now;

    public FakeOidcIdp(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    public void RotateKey() { Key.Dispose(); Key = RSA.Create(2048); Kid = "k2"; }

    /// <summary>The browser's visit to the authorization endpoint: remembers the challenge and nonce, returns the code and the state the provider would redirect back with.</summary>
    public (string Code, string State) Authorize(string authorizationUrl)
    {
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(authorizationUrl).Query);
        Assert.Equal("code", q["response_type"]);
        Assert.Equal(ClientId, q["client_id"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(q["state"])); Assert.False(string.IsNullOrEmpty(q["nonce"])); Assert.False(string.IsNullOrEmpty(q["code_challenge"]));
        Assert.Contains("openid", q["scope"]!.Split(' '));
        var code = "code-" + ++_n;
        _codes[code] = (q["code_challenge"]!, q["nonce"]!, q["redirect_uri"]!);
        return (code, q["state"]!);
    }

    public Task<(int Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add($"{request.Method} {request.RequestUri}");
        if (Down) throw new SsoException(SsoFailure.Discovery, "down");
        var url = request.RequestUri!;
        if (url.ToString() == Base + "/.well-known/openid-configuration")
            return Json(new { issuer = Issuer, authorization_endpoint = Base + "/authorize", token_endpoint = Base + "/token", jwks_uri = Base + "/keys", token_endpoint_auth_methods_supported = new[] { "client_secret_post" } });
        if (url.ToString() == Base + "/keys")
        {
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(Key.ExportParameters(false)) { KeyId = Kid });
            return Json(new { keys = new[] { new { kty = "RSA", use = "sig", kid = Kid, alg = "RS256", n = jwk.N, e = jwk.E } } });
        }
        if (url.ToString() == Base + "/token" && request.Method == HttpMethod.Post)
        {
            var form = System.Web.HttpUtility.ParseQueryString(request.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult());
            if (form["client_secret"] != ClientSecret || form["client_id"] != ClientId) return Task.FromResult((401, "{\"error\":\"invalid_client\"}"));
            if (form["code"] is not { } code || !_codes.Remove(code, out var c)) return Task.FromResult((400, "{\"error\":\"invalid_grant\"}"));
            var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? ""))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (challenge != c.Challenge) return Task.FromResult((400, "{\"error\":\"invalid_grant\",\"error_description\":\"PKCE verification failed\"}"));
            if (form["redirect_uri"] != c.RedirectUri) return Task.FromResult((400, "{\"error\":\"invalid_grant\"}"));
            return Json(new { access_token = "at", token_type = "Bearer", id_token = Mint(Next(new Token()), c.Nonce) });
        }
        return Task.FromResult((404, "{}"));
    }

    private static Task<(int, string)> Json(object o) => Task.FromResult((200, JsonSerializer.Serialize(o)));

    public string Mint(Token t, string requestNonce)
    {
        var now = _now() - t.IssuedAgo;
        var claims = new Dictionary<string, object>
        {
            ["iss"] = t.Issuer ?? Issuer, ["aud"] = t.ExtraAudiences is { } extra ? new[] { t.Audience ?? ClientId }.Concat(extra).ToArray() : t.Audience ?? ClientId, ["sub"] = t.Subject, ["nonce"] = t.Nonce ?? requestNonce,
            ["iat"] = new DateTimeOffset(now).ToUnixTimeSeconds(), ["nbf"] = new DateTimeOffset(now).ToUnixTimeSeconds(), ["exp"] = new DateTimeOffset(now + t.ExpiresIn).ToUnixTimeSeconds(),
        };
        if (t.Email is not null) claims["email"] = t.Email;
        if (t.EmailVerified is not null) claims["email_verified"] = t.EmailVerified;
        if (t.Name is not null) claims["name"] = t.Name;
        if (t.Groups.Length > 0) claims["groups"] = t.Groups;
        if (t.Roles.Length > 0) claims["roles"] = t.Roles;
        if (t.Azp is not null) claims["azp"] = t.Azp;
        var handler = new JsonWebTokenHandler();
        if (t.Alg == "none") return Base64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + Base64Url(JsonSerializer.Serialize(claims)) + ".";
        if (t.Alg == "HS256")   // the classic confusion: HMAC with the public key as the secret
        {
            var secret = Encoding.UTF8.GetBytes(Convert.ToBase64String(Key.ExportRSAPublicKey()));
            return handler.CreateToken(JsonSerializer.Serialize(claims), new SigningCredentials(new SymmetricSecurityKey(secret) { KeyId = Kid }, SecurityAlgorithms.HmacSha256));
        }
        var key = t.SigningKey ?? Key;
        return handler.CreateToken(JsonSerializer.Serialize(claims), new SigningCredentials(new RsaSecurityKey(key) { KeyId = Kid }, SecurityAlgorithms.RsaSha256));
    }

    private static string Base64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public void Dispose() => Key.Dispose();
}

/// <summary>Routes a request to the fake provider whose address it starts with: two tenants, two providers, one seam.</summary>
public sealed class RoutingSsoHttp : ISsoHttp
{
    public List<FakeOidcIdp> Providers { get; } = [];
    public Task<(int Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        var p = Providers.FirstOrDefault(x => url.StartsWith(x.Base, StringComparison.Ordinal));
        return p is null ? throw new SsoException(SsoFailure.Discovery, "No such host: " + url) : p.SendAsync(request, ct);
    }
}
