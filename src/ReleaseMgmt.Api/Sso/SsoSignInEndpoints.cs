using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Sso;

namespace ReleaseMgmt.Api.Sso;

/// <summary>Where this deployment is reached from outside (the addresses a tenant registers at its identity provider). <c>Sso:PublicBaseUrl</c> when set (behind a proxy that rewrites the host), else the request's own.</summary>
public static class SsoAddresses
{
    public static string BaseUrl(HttpRequest r, IConfiguration config) =>
        config["Sso:PublicBaseUrl"] is { Length: > 0 } b && Uri.TryCreate(b, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? b.TrimEnd('/') : $"{r.Scheme}://{r.Host}{r.PathBase}";

    public static string Login(string baseUrl, string slug) => $"{baseUrl}/sso/{slug}/login";
    public static string Acs(string baseUrl, string slug) => $"{baseUrl}/sso/{slug}/saml/acs";
    public static string Metadata(string baseUrl, string slug) => $"{baseUrl}/sso/{slug}/saml/metadata";
    public static string OidcCallback(string baseUrl, string slug) => $"{baseUrl}/sso/{slug}/oidc/callback";
    /// <summary>Our entityID and OIDC redirect identity: the metadata address, which is also where the identity provider can read it.</summary>
    public static string EntityId(string baseUrl, string slug) => Metadata(baseUrl, slug);
}

/// <summary>What the app remembers between sending a browser to a tenant's identity provider and its return: in memory, single-use, ten minutes (one instance, D3). A restart only means the person tries again.</summary>
public sealed class SsoPendingStore(TimeProvider time)
{
    public sealed record Entry(string Kind, string TenantId, string ProviderId, string? SamlRequestId, PendingOidc? Oidc, string ReturnPath, DateTime At, string? SamlBinding = null);
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private const int Max = 20_000;
    private readonly ConcurrentDictionary<string, Entry> _pending = new();

    public void Put(string key, Entry e)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (_pending.Count >= Max) foreach (var (k, v) in _pending) if (now - v.At > Ttl) _pending.TryRemove(k, out _);
        if (_pending.Count >= Max) throw new SsoException(SsoFailure.State, "Too many sign-ins are waiting");
        _pending[key] = e;
    }

    /// <summary>Takes the entry out (single use). Null when unknown, used before, or older than ten minutes.</summary>
    public Entry? Take(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 200 || !_pending.TryRemove(key, out var e)) return null;
        return time.GetUtcNow().UtcDateTime - e.At > Ttl ? null : e;
    }
}

/// <summary>
/// The sign-in entry points of a tenant's own identity provider (REOS-200): <c>GET /sso/{tenant}/login</c>, <c>GET /sso/{tenant}/oidc/callback</c>, <c>POST /sso/{tenant}/saml/acs</c> and <c>GET /sso/{tenant}/saml/metadata</c>.
/// The tenant is the address's, so an identity can only ever be offered to the tenant whose connection it came through: its assertion is checked against that tenant's certificates and issuer, and the account it lands on is that
/// tenant's (<see cref="SsoIdentityResolver"/>). A refused or failed sign-in never ends on a 500: it redirects to the sign-in page with a fixed reason code (<c>/?signin=&lt;reason&gt;</c>), logs the detail at Warning, and the failures that
/// mean a connection is broken or attacked raise a SyncAlerts row with its live push (never silent). Replays, an unsolicited (IdP-initiated) response and a response to another browser's request are refused.
/// </summary>
public static class SsoSignInEndpoints
{
    public const string BindingCookie = "reos.sso", SamlBindingCookie = "reos.sso.saml";
    private static readonly SsoFailure[] AlertSignature = [SsoFailure.BadSignature, SsoFailure.UntrustedSigner, SsoFailure.WeakAlgorithm, SsoFailure.Wrapping, SsoFailure.Encrypted, SsoFailure.Unsigned, SsoFailure.MultipleAssertions, SsoFailure.Issuer, SsoFailure.Audience, SsoFailure.Recipient, SsoFailure.Destination];

    public static void MapSsoSignIn(this WebApplication app)
    {
        var g = app.MapGroup("/sso/{tenant}").AllowAnonymous();
        g.MapGet("/login", Login);
        g.MapGet("/oidc/callback", OidcCallback);
        g.MapPost("/saml/acs", SamlAcs);
        g.MapGet("/saml/metadata", Metadata);
    }

    private static IResult Back(HttpContext http, string reason) => Results.Redirect($"{http.Request.PathBase}/?{OidcSignIn.QueryKey}={Uri.EscapeDataString(reason)}");

    private static string SafeReturn(string? path) =>
        path is { Length: > 0 and <= 500 } p && p[0] == '/' && !p.StartsWith("//", StringComparison.Ordinal) && !p.Contains('\\') && !p.Any(char.IsControl) ? p : "/";

    private sealed record Ctx(string TenantId, string Slug, TenantIdentityProviders Provider, string? Secret);
    private static ILogger Log(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("ReleaseMgmt.Sso");

    private static async Task<Ctx?> Resolve(HttpContext http, string slug)
    {
        var t = await SsoTenants.BySlugAsync(http.RequestServices.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<ReleaseMgmt.Infrastructure.Persistence.ReleaseDbContext>>(), slug, http.RequestAborted);
        if (t is null || t.Value.Status != "Active") return null;   // an unknown and a suspended tenant look alike
        var active = await http.RequestServices.GetRequiredService<TenantSsoService>().ActiveProviderAsync(t.Value.TenantId, http.RequestAborted);
        return active is null ? null : new(t.Value.TenantId, t.Value.Slug, active.Value.Provider, active.Value.Secret);
    }

    private static async Task<IResult> Login(string tenant, string? returnUrl, HttpContext http)
    {
        var log = Log(http);
        var c = await Resolve(http, tenant);
        if (c is null) { log.LogWarning("SSO sign-in asked for tenant {Tenant}, which is unknown, suspended or has no active connection", tenant); return Back(http, SsoReasons.Unavailable); }
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        var pending = http.RequestServices.GetRequiredService<SsoPendingStore>();
        var time = http.RequestServices.GetRequiredService<TimeProvider>();
        var baseUrl = SsoAddresses.BaseUrl(http.Request, config);
        try
        {
            if (c.Provider.Protocol == "Oidc")
            {
                var flow = http.RequestServices.GetRequiredService<OidcTenantFlow>();
                var a = await flow.BeginAsync(OidcSettings(c, baseUrl), http.RequestAborted);
                pending.Put(a.State, new("Oidc", c.TenantId, c.Provider.Id, null, a.Pending with { TenantId = c.TenantId }, SafeReturn(returnUrl), time.GetUtcNow().UtcDateTime));
                http.Response.Cookies.Append(BindingCookie, a.Pending.BrowserBinding, new CookieOptions
                {
                    HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = http.Request.IsHttps || config.GetValue("Auth:Cookie:RequireHttps", false), MaxAge = TimeSpan.FromMinutes(10), Path = $"/sso/{c.Slug}",
                });
                return Results.Redirect(a.Url);
            }
            var requestId = SamlProtocol.NewRequestId();
            var relay = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            var samlBinding = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            pending.Put(relay, new("Saml", c.TenantId, c.Provider.Id, requestId, null, SafeReturn(returnUrl), time.GetUtcNow().UtcDateTime, samlBinding));
            // The identity provider's POST back is cross-site, so a Lax cookie is not sent with it. Over https the binding cookie is SameSite=None; Secure and is then required at the consumer (it ties the response to the browser that
            // started the sign-in: login CSRF); over plain http (development, tests) the browser would drop it, so it is checked only when it arrives.
            http.Response.Cookies.Append(SamlBindingCookie, samlBinding, new CookieOptions { HttpOnly = true, SameSite = http.Request.IsHttps ? SameSiteMode.None : SameSiteMode.Lax, Secure = http.Request.IsHttps, MaxAge = TimeSpan.FromMinutes(10), Path = $"/sso/{c.Slug}" });
            var req = SamlProtocol.AuthnRequest(requestId, SsoAddresses.EntityId(baseUrl, c.Slug), SsoAddresses.Acs(baseUrl, c.Slug), c.Provider.SsoUrl!, time.GetUtcNow().UtcDateTime);
            var sep = c.Provider.SsoUrl!.Contains('?') ? "&" : "?";
            return Results.Redirect($"{c.Provider.SsoUrl}{sep}SAMLRequest={Uri.EscapeDataString(req)}&RelayState={relay}");
        }
        catch (SsoException ex) { return await Failed(http, c.TenantId, ex); }
    }

    private static OidcSettings OidcSettings(Ctx c, string baseUrl) =>
        new(c.Provider.Issuer!, c.Provider.ClientId!, c.Secret, SsoAddresses.OidcCallback(baseUrl, c.Slug), TimeSpan.FromSeconds(c.Provider.ClockSkewSeconds), c.Provider.GroupClaim);

    private static async Task<IResult> OidcCallback(string tenant, string? code, string? state, string? error, HttpContext http)
    {
        var c = await Resolve(http, tenant);
        var entry = http.RequestServices.GetRequiredService<SsoPendingStore>().Take(state);
        var binding = http.Request.Cookies[BindingCookie];
        http.Response.Cookies.Delete(BindingCookie, new CookieOptions { Path = $"/sso/{tenant}" });
        if (c is null) return Back(http, SsoReasons.Unavailable);
        try
        {
            // state: ours, unused, for this tenant and this connection, and started by THIS browser (the binding cookie)
            if (entry is null || entry.Kind != "Oidc" || entry.TenantId != c.TenantId || entry.ProviderId != c.Provider.Id || entry.Oidc is null) throw new SsoException(SsoFailure.State, "The state is unknown, used before or expired");
            if (binding is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(binding), Encoding.UTF8.GetBytes(entry.Oidc.BrowserBinding))) throw new SsoException(SsoFailure.State, "The sign-in was not started by this browser");
            if (!string.IsNullOrEmpty(error)) return Back(http, error == "access_denied" ? OidcSignIn.Reasons.Denied : SsoReasons.Failed);
            var config = http.RequestServices.GetRequiredService<IConfiguration>();
            var id = await http.RequestServices.GetRequiredService<OidcTenantFlow>().CompleteAsync(OidcSettings(c, SsoAddresses.BaseUrl(http.Request, config)), entry.Oidc, code, http.RequestAborted);
            return await Complete(http, c, id, entry.ReturnPath);
        }
        catch (SsoException ex) { return await Failed(http, c.TenantId, ex); }
    }

    private static async Task<IResult> SamlAcs(string tenant, HttpContext http)
    {
        var c = await Resolve(http, tenant);
        if (c is null) return Back(http, SsoReasons.Unavailable);
        try
        {
            if (!http.Request.HasFormContentType) throw new SsoException(SsoFailure.Malformed, "Not a form post");
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            var entry = http.RequestServices.GetRequiredService<SsoPendingStore>().Take(form["RelayState"].ToString());
            // Only a response to a request THIS app started (RelayState is single-use): an IdP-initiated or replayed post has none.
            if (entry is null || entry.Kind != "Saml" || entry.TenantId != c.TenantId || entry.ProviderId != c.Provider.Id || entry.SamlRequestId is null) throw new SsoException(SsoFailure.State, "The response answers no request this app started, or its relay state was used before or has expired");
            var bound = http.Request.Cookies[SamlBindingCookie];
            http.Response.Cookies.Delete(SamlBindingCookie, new CookieOptions { Path = $"/sso/{tenant}" });
            if ((bound is null && http.Request.IsHttps) || (bound is not null && (entry.SamlBinding is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(bound), Encoding.UTF8.GetBytes(entry.SamlBinding)))))
                throw new SsoException(SsoFailure.State, "The response did not come back to the browser that started the sign-in");
            var svc = http.RequestServices.GetRequiredService<TenantSsoService>();
            var certs = await svc.TrustedCertificatesAsync(c.Provider.Id, c.TenantId, http.RequestAborted);
            var baseUrl = SsoAddresses.BaseUrl(http.Request, http.RequestServices.GetRequiredService<IConfiguration>());
            var settings = new SamlSettings(c.Provider.Issuer!, SsoAddresses.EntityId(baseUrl, c.Slug), SsoAddresses.Acs(baseUrl, c.Slug), certs, TimeSpan.FromSeconds(c.Provider.ClockSkewSeconds), c.Provider.GroupClaim);
            var id = await http.RequestServices.GetRequiredService<SamlResponseValidator>().ValidateAsync(c.TenantId, form["SAMLResponse"].ToString(), entry.SamlRequestId, settings, http.RequestServices.GetRequiredService<IAssertionReplayStore>(), http.RequestAborted);
            return await Complete(http, c, id, entry.ReturnPath);
        }
        catch (SsoException ex) { return await Failed(http, c.TenantId, ex); }
    }

    private static async Task<IResult> Metadata(string tenant, HttpContext http)
    {
        var t = await SsoTenants.BySlugAsync(http.RequestServices.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<ReleaseMgmt.Infrastructure.Persistence.ReleaseDbContext>>(), tenant, http.RequestAborted);
        if (t is null) return Results.NotFound();
        var baseUrl = SsoAddresses.BaseUrl(http.Request, http.RequestServices.GetRequiredService<IConfiguration>());
        return Results.Content(SamlProtocol.ServiceProviderMetadata(SsoAddresses.EntityId(baseUrl, t.Value.Slug), SsoAddresses.Acs(baseUrl, t.Value.Slug)), "application/samlmetadata+xml");
    }

    private static async Task<IResult> Complete(HttpContext http, Ctx c, ExternalIdentity id, string returnPath)
    {
        var log = Log(http);
        using var scope = TenantScope.Enter(c.TenantId);
        var r = await http.RequestServices.GetRequiredService<SsoIdentityResolver>().ResolveAsync(c.TenantId, c.Provider.DefaultWorkspaceId, id, http.RequestAborted);
        if (!r.IsOk)
        {
            var reason = r.Failures.Count > 0 ? r.Failures[0].Guard : SsoReasons.Failed;
            log.LogWarning("SSO sign-in refused in tenant {Tenant} ({Reason}): {Message}", c.TenantId, reason, r.Failures.FirstOrDefault()?.Message);
            if (reason == SsoReasons.Unavailable) await http.RequestServices.GetRequiredService<SsoAlerts>().RaiseAsync(c.TenantId, "Mismatch", "sso:signin-unavailable", "A person could not sign in: " + r.Failures.FirstOrDefault()?.Message, http.RequestAborted);
            return Back(http, reason);
        }
        var u = r.Value!;
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Email, u.Email), new Claim(ClaimTypes.Name, u.DisplayName), new Claim(ClaimTypes.Role, u.Role), new Claim("uid", u.UserId)],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        log.LogInformation("SSO sign-in of {UserId} in tenant {Tenant} through {Protocol}{Created}", u.UserId, c.TenantId, c.Provider.Protocol, u.Created ? " (provisioned)" : "");
        return Results.Redirect($"{http.Request.PathBase}{returnPath}");
    }

    private static async Task<IResult> Failed(HttpContext http, string tenantId, SsoException ex)
    {
        var log = Log(http);
        log.LogWarning(ex, "SSO sign-in refused in tenant {Tenant}: {Failure}", tenantId, ex.Failure);   // the detail stays here; the browser gets a code
        var alerts = http.RequestServices.GetRequiredService<SsoAlerts>();
        if (AlertSignature.Contains(ex.Failure)) await alerts.RaiseAsync(tenantId, "AuthFailed", "sso:response", $"Sign-in responses are being refused ({ex.Failure}). If the identity provider rotated its signing certificate, add the new one under Admin > Single sign-on.", http.RequestAborted);
        else if (ex.Failure is SsoFailure.Token or SsoFailure.Nonce or SsoFailure.Exchange or SsoFailure.NoSubject) await alerts.RaiseAsync(tenantId, "AuthFailed", "sso:token", $"Sign-in tokens are being refused ({ex.Failure}). Check the client id, client secret and issuer.", http.RequestAborted);
        else if (ex.Failure is SsoFailure.Discovery or SsoFailure.NoKeys) await alerts.RaiseAsync(tenantId, "Unreachable", "sso:discovery", $"The identity provider could not be reached or answered wrongly ({ex.Failure}).", http.RequestAborted);
        return Back(http, ex.Code);
    }
}

/// <summary>Deprovisioning at once: the cached "this person is active" answer is dropped and their live connections close; their next request is refused because their account is no longer active.</summary>
public sealed class SessionEvictor(SessionValidator validator, ReleaseMgmt.Api.Realtime.HubConnections hubs, ILogger<SessionEvictor> log) : ISessionEvictor
{
    public void Evict(string userId, string reason)
    {
        validator.Forget(userId);
        var closed = hubs.AbortUser(userId, reason);
        log.LogInformation("Access ended for {UserId}: {Reason} ({Closed} live connection(s) closed)", userId, reason, closed);
    }
}
