using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Xml;
using Microsoft.Extensions.Time.Testing;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;
using static ReleaseMgmt.Api.Tests.Sso.SsoWorld;

namespace ReleaseMgmt.Api.Tests.Sso;

/// <summary>
/// REOS-200, SAML 2.0 per tenant, end to end through the real host against a recorded fake identity provider (never a live one): metadata exchange both ways, certificate rotation, sign-in, and the refusals that matter at the
/// edge (a forged, replayed, unsolicited or cross-tenant response). The protocol checks themselves are in <see cref="SamlResponseValidatorTests"/>.
/// </summary>
public class TenantSamlSignInTests
{
    private const string Acs = "http://localhost/sso/acme/saml/acs", Sp = "http://localhost/sso/acme/saml/metadata";

    private sealed record Login(string RequestId, string RelayState, string Destination);

    private static Login ReadRedirect(HttpResponseMessage login, string slug = "acme")
    {
        var uri = new Uri(login.Headers.Location!.ToString().StartsWith('/') ? "http://localhost" + login.Headers.Location : login.Headers.Location.ToString());
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        using var ms = new MemoryStream(Convert.FromBase64String(q["SAMLRequest"]!));
        using var inflate = new DeflateStream(ms, CompressionMode.Decompress);
        var xml = new StreamReader(inflate).ReadToEnd();
        var doc = new XmlDocument(); doc.LoadXml(xml);
        var req = doc.DocumentElement!;
        Assert.Equal("AuthnRequest", req.LocalName);
        Assert.Equal($"http://localhost/sso/{slug}/saml/acs", req.GetAttribute("AssertionConsumerServiceURL"));
        Assert.Equal($"http://localhost/sso/{slug}/saml/metadata", req.GetElementsByTagName("Issuer", FakeSamlIdp.Ns)[0]!.InnerText);
        return new(req.GetAttribute("ID"), q["RelayState"]!, uri.GetLeftPart(UriPartial.Path));
    }

    private static async Task<(SsoWorld W, HttpClient Admin, FakeSamlIdp Idp)> Acme(params (string, string)[] mappings)
    {
        var w = new SsoWorld();
        var idp = new FakeSamlIdp();
        var admin = await w.TenantAdmin("tn-acme", "acme");
        await Ok(await admin.PostAsJsonAsync("/api/v1/sso/provider:import-metadata", new { xml = idp.MetadataXml() }));
        foreach (var (g, r) in mappings.Length > 0 ? mappings : [("release-managers", "ReleaseManager")]) await Ok(await admin.PutAsJsonAsync("/api/v1/sso/mappings", new { group = g, role = r }));
        await Ok(await admin.PostAsync("/api/v1/sso/provider:activate", null));
        return (w, admin, idp);
    }

    private static FakeSamlIdp.Options Opts(SsoWorld w, string requestId, Func<FakeSamlIdp.Options, FakeSamlIdp.Options>? f = null) =>
        (f ?? (o => o))(new FakeSamlIdp.Options { SpEntityId = Sp, AcsUrl = Acs, InResponseTo = requestId, Now = w.Clock.GetUtcNow().UtcDateTime, Groups = ["release-managers"] });

    private static Task<HttpResponseMessage> Post(HttpClient c, string slug, string response, string relay) =>
        c.PostAsync($"/sso/{slug}/saml/acs", new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response, ["RelayState"] = relay }));

    private static async Task<(HttpClient Browser, Login L)> Start(SsoWorld w, string slug = "acme")
    {
        var browser = w.Browser();
        var login = await browser.GetAsync($"/sso/{slug}/login");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        return (browser, ReadRedirect(login, slug));
    }

    [Fact]
    public async Task Metadata_is_imported_from_the_identity_provider_and_our_own_is_published_for_it()
    {
        var (w, admin, idp) = await Acme();
        using var _w = w; using var _i = idp;
        var state = await Json(await admin.GetAsync("/api/v1/sso"));
        var p = state.GetProperty("provider");
        Assert.Equal("Saml", p.GetProperty("protocol").GetString());
        Assert.Equal(idp.EntityId, p.GetProperty("issuer").GetString());
        Assert.Equal(idp.SsoUrl, p.GetProperty("ssoUrl").GetString());
        Assert.Equal("Active", p.GetProperty("status").GetString());
        var cert = state.GetProperty("certificates")[0];
        Assert.Equal("Active", cert.GetProperty("status").GetString());
        Assert.False(cert.GetProperty("expired").GetBoolean());
        Assert.Equal(Sp, state.GetProperty("urls").GetProperty("entityId").GetString());
        Assert.Equal(Acs, state.GetProperty("urls").GetProperty("acs").GetString());

        var md = await w.Browser().GetAsync("/sso/acme/saml/metadata");   // anonymous: the identity provider fetches it
        Assert.Equal(HttpStatusCode.OK, md.StatusCode);
        var doc = new XmlDocument(); doc.LoadXml(await md.Content.ReadAsStringAsync());
        Assert.Equal(Sp, doc.DocumentElement!.GetAttribute("entityID"));
        Assert.Contains(Acs, doc.OuterXml);
        Assert.Contains("WantAssertionsSigned=\"true\"", doc.OuterXml);
    }

    [Fact]
    public async Task A_person_signs_in_through_SAML_and_is_provisioned_into_the_tenant_with_the_mapped_role()
    {
        var (w, _, idp) = await Acme();
        using var _w = w; using var _i = idp;
        var (browser, l) = await Start(w);
        Assert.Equal(idp.SsoUrl, l.Destination);
        var done = await Post(browser, "acme", idp.Response(Opts(w, l.RequestId)), l.RelayState);
        Assert.Equal("/", Where(done));
        var me = await Ok(await browser.GetAsync("/api/v1/me"));
        Assert.Equal("ada@acme.example", me.GetProperty("email").GetString());
        Assert.Equal("tn-acme", me.GetProperty("tenantId").GetString());
        Assert.Equal(["ReleaseManager"], me.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal($"{idp.EntityId}|user-1", Scalar(w.F, "SELECT IdpIssuer||'|'||IdpSubject FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM SsoAssertionReplays WHERE TenantId<>'tn-acme'"));
        Assert.Equal("1", Scalar(w.F, "SELECT COUNT(*) FROM SsoAssertionReplays WHERE TenantId='tn-acme'"));
    }

    [Fact]
    public async Task A_replayed_response_is_refused_even_with_a_fresh_request()
    {
        var (w, _, idp) = await Acme();
        using var _w = w; using var _i = idp;
        var (b1, l1) = await Start(w);
        var response = idp.Response(Opts(w, l1.RequestId, o => o with { AssertionId = "_replay-me" }));
        Assert.Equal("/", Where(await Post(b1, "acme", response, l1.RelayState)));
        Assert.Equal("expired", Reason(await Post(b1, "acme", response, l1.RelayState)));   // the relay state is single-use
        var (b2, l2) = await Start(w);
        var again = idp.Response(Opts(w, l2.RequestId, o => o with { AssertionId = "_replay-me" }));   // a new request, the same assertion id
        Assert.Equal("expired", Reason(await Post(b2, "acme", again, l2.RelayState)));
    }

    [Fact]
    public async Task An_unsolicited_response_with_no_request_of_ours_is_refused()
    {
        var (w, _, idp) = await Acme();
        using var _w = w; using var _i = idp;
        var browser = w.Browser();
        var r = await Post(browser, "acme", idp.Response(Opts(w, "_made-up")), "");
        Assert.Equal("expired", Reason(r));   // IdP-initiated sign-in is not accepted: there is no RelayState and no request id to match
        var r2 = await Post(browser, "acme", idp.Response(Opts(w, "_made-up")), "0123456789abcdef");
        Assert.Equal("expired", Reason(r2));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));
    }

    [Fact]
    public async Task A_response_that_comes_back_to_another_browser_than_the_one_that_started_the_sign_in_is_refused()
    {
        var (w, _, idp) = await Acme();
        using var _w = w; using var _i = idp;
        var (victim, l1) = await Start(w);
        var (attacker, _) = await Start(w);   // the attacker has a binding cookie of their own
        var response = idp.Response(Opts(w, l1.RequestId));
        Assert.Equal("expired", Reason(await Post(attacker, "acme", response, l1.RelayState)));   // the victim's relay state, posted from the attacker's browser (login CSRF)
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal("expired", Reason(await Post(victim, "acme", response, l1.RelayState)));   // and the relay state is spent either way
    }

    [Fact]
    public async Task A_forged_response_is_refused_leaves_no_account_and_raises_an_alert()
    {
        var (w, _, idp) = await Acme();
        using var _w = w; using var _i = idp;
        using var attacker = new FakeSamlIdp("Attacker");
        var (browser, l) = await Start(w);
        var forged = attacker.Response(Opts(w, l.RequestId, o => o with { SigningKey = attacker.Key, Subject = "admin" }));
        Assert.Equal("failed", Reason(await Post(browser, "acme", forged, l.RelayState)));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal(1L, w.Count("SELECT COUNT(*) FROM SyncAlerts WHERE Kind='AuthFailed' AND IsResolved=0 AND TenantId='tn-acme'"));
        var (b2, l2) = await Start(w);
        Assert.Equal("failed", Reason(await Post(b2, "acme", idp.Response(Opts(w, l2.RequestId, o => o with { SignAssertion = false })), l2.RelayState)));
    }

    [Fact]
    public async Task An_acme_response_posted_to_another_tenants_connection_is_refused()
    {
        var (w, _, acmeIdp) = await Acme();
        using var _w = w; using var _i = acmeIdp;
        using var globexIdp = new FakeSamlIdp("Globex IdP") { EntityId = "https://idp.globex.example/entity", SsoUrl = "https://idp.globex.example/sso" };
        var globexAdmin = await w.TenantAdmin("tn-globex", "globex", "admin@globex.example");
        await Ok(await globexAdmin.PostAsJsonAsync("/api/v1/sso/provider:import-metadata", new { xml = globexIdp.MetadataXml() }));
        await Ok(await globexAdmin.PutAsJsonAsync("/api/v1/sso/mappings", new { group = "release-managers", role = "ReleaseManager" }));
        await Ok(await globexAdmin.PostAsync("/api/v1/sso/provider:activate", null));

        // a person starts at Globex and the response comes from Acme's provider, signed with Acme's key, for Acme's address
        var (browser, l) = await Start(w, "globex");
        var fromAcme = acmeIdp.Response(Opts(w, l.RequestId, o => o with { SpEntityId = "http://localhost/sso/globex/saml/metadata", AcsUrl = "http://localhost/sso/globex/saml/acs" }));
        Assert.Equal("failed", Reason(await Post(browser, "globex", fromAcme, l.RelayState)));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));

        // a relay state started for Acme cannot be used at Globex's address either
        var (b2, l2) = await Start(w, "acme");
        Assert.Equal("expired", Reason(await Post(b2, "globex", acmeIdp.Response(Opts(w, l2.RequestId)), l2.RelayState)));
    }

    [Fact]
    public async Task Certificate_rotation_add_the_new_one_sign_in_with_either_then_retire_the_old_one()
    {
        var (w, admin, idp) = await Acme();
        using var _w = w; using var _i = idp;
        using var next = new FakeSamlIdp("Rotated IdP") { EntityId = idp.EntityId, SsoUrl = idp.SsoUrl };
        var oldCert = (await Json(await admin.GetAsync("/api/v1/sso"))).GetProperty("certificates")[0];

        // the new key signs before its certificate is trusted: refused
        var (b0, l0) = await Start(w);
        Assert.Equal("failed", Reason(await Post(b0, "acme", next.Response(Opts(w, l0.RequestId, o => o with { SigningKey = next.Key })), l0.RelayState)));

        // the last trusted certificate cannot be retired from an active connection
        var retireLast = await admin.PostAsync($"/api/v1/sso/certificates/{oldCert.GetProperty("id").GetString()}:retire", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, retireLast.StatusCode);
        Assert.Equal("SsoNoCertificate", (await Json(retireLast)).GetProperty("guard").GetString());

        var added = await Ok(await admin.PostAsJsonAsync("/api/v1/sso/certificates", new { pem = next.CertificatePem }));
        Assert.Equal("Active", added.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PostAsJsonAsync("/api/v1/sso/certificates", new { pem = next.CertificatePem })).StatusCode);   // already on the list

        var (b1, l1) = await Start(w);
        Assert.Equal("/", Where(await Post(b1, "acme", next.Response(Opts(w, l1.RequestId, o => o with { SigningKey = next.Key, Subject = "user-2", Email = "bob@acme.example" })), l1.RelayState)));   // the overlap
        var (b2, l2) = await Start(w);
        Assert.Equal("/", Where(await Post(b2, "acme", idp.Response(Opts(w, l2.RequestId, o => o with { Subject = "user-3", Email = "cy@acme.example" })), l2.RelayState)));

        await Ok(await admin.PostAsync($"/api/v1/sso/certificates/{oldCert.GetProperty("id").GetString()}:retire", null));
        var (b3, l3) = await Start(w);
        Assert.Equal("failed", Reason(await Post(b3, "acme", idp.Response(Opts(w, l3.RequestId, o => o with { Subject = "user-4", Email = "di@acme.example" })), l3.RelayState)));   // the retired one no longer verifies
        Assert.Equal(2, w.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantIdpCertificate' AND TenantId='tn-acme'") - 0);   // Add and Retire, each audited
    }

    [Fact]
    public async Task A_private_key_pasted_as_a_certificate_is_refused_and_never_stored()
    {
        var (w, admin, idp) = await Acme();
        using var _w = w; using var _i = idp;
        var pem = idp.Key.ExportPkcs8PrivateKeyPem();
        var r = await admin.PostAsJsonAsync("/api/v1/sso/certificates", new { pem });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.DoesNotContain("PRIVATE KEY", w.Dump());
        Assert.DoesNotContain(Convert.ToBase64String(idp.Key.ExportPkcs8PrivateKey())[..40], w.Dump());
    }

    [Fact]
    public async Task A_connection_cannot_be_turned_on_without_a_trusted_certificate()
    {
        using var w = new SsoWorld();
        var admin = await w.TenantAdmin("tn-acme", "acme");
        await Ok(await admin.PutAsJsonAsync("/api/v1/sso/provider", new { protocol = "Saml", displayName = "By hand", issuer = "https://idp.example/e", ssoUrl = "https://idp.example/sso" }));
        var r = await admin.PostAsync("/api/v1/sso/provider:activate", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("SsoNoCertificate", (await Json(r)).GetProperty("guard").GetString());
        var plain = await admin.PutAsJsonAsync("/api/v1/sso/provider", new { protocol = "Saml", displayName = "By hand", issuer = "https://idp.example/e", ssoUrl = "http://idp.example/sso" });   // http: refused
        Assert.Equal(HttpStatusCode.UnprocessableEntity, plain.StatusCode);
    }

    [Fact]
    public async Task The_clock_that_checks_validity_is_the_hosts_so_a_response_that_waits_too_long_is_refused()
    {
        var (w, _, idp) = await Acme();
        using var _w = w; using var _i = idp;
        var (browser, l) = await Start(w);
        var response = idp.Response(Opts(w, l.RequestId, o => o with { NotOnOrAfter = TimeSpan.FromMinutes(2) }));
        w.Clock.Advance(TimeSpan.FromMinutes(9));   // the relay state (ten minutes) is still valid; the assertion (two minutes, plus 120 s skew) is not
        Assert.Equal("expired", Reason(await Post(browser, "acme", response, l.RelayState)));
        var (b2, l2) = await Start(w);
        w.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal("expired", Reason(await Post(b2, "acme", idp.Response(Opts(w, l2.RequestId)), l2.RelayState)));   // the relay state itself has expired
    }
}
