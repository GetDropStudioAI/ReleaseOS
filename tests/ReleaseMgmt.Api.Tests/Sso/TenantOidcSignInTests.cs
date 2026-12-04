using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ReleaseMgmt.Infrastructure.Sso;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;
using static ReleaseMgmt.Api.Tests.Sso.SsoWorld;

namespace ReleaseMgmt.Api.Tests.Sso;

/// <summary>
/// REOS-200, OpenID Connect per tenant, end to end through the real host against a recorded fake provider (never a live one): state, nonce, PKCE, issuer and audience, signature and lifetime are each refused when wrong; a role
/// comes only from the tenant's group-to-role table; an identity of one tenant never lands in another; and an administrator can turn the connection on, enforce it (not before signing in themselves) and never see a secret.
/// </summary>
public class TenantOidcSignInTests
{
    private const string AcmeIssuer = "https://login.fake.example/acme/v2.0", GlobexIssuer = "https://login.fake.example/globex/v2.0";

    internal static async Task Connect(HttpClient admin, FakeOidcIdp idp, params (string Group, string Role)[] mappings)
    {
        await Ok(await admin.PutAsJsonAsync("/api/v1/sso/provider", new { protocol = "Oidc", displayName = "Fake Entra", issuer = idp.Issuer, clientId = idp.ClientId }));
        await Ok(await admin.PutAsJsonAsync("/api/v1/sso/oidc-secret", new { secret = idp.ClientSecret }));
        foreach (var (g, r) in mappings) await Ok(await admin.PutAsJsonAsync("/api/v1/sso/mappings", new { group = g, role = r }));
        await Ok(await admin.PostAsync("/api/v1/sso/provider:activate", null));
    }

    internal static async Task<HttpResponseMessage> SignIn(HttpClient browser, string slug, FakeOidcIdp idp, string returnUrl = "")
    {
        var login = await browser.GetAsync($"/sso/{slug}/login{returnUrl}");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var (code, state) = idp.Authorize(Where(login));
        return await browser.GetAsync($"/sso/{slug}/oidc/callback?code={code}&state={state}");
    }

    private static async Task<(SsoWorld W, HttpClient Admin, FakeOidcIdp Idp)> Acme(params (string, string)[] mappings)
    {
        var w = new SsoWorld();
        var idp = w.OidcProvider(AcmeIssuer, "client-acme");
        var admin = await w.TenantAdmin("tn-acme", "acme");
        await Connect(admin, idp, mappings.Length > 0 ? mappings : [("release-managers", "ReleaseManager"), ("release-viewers", "Viewer")]);
        return (w, admin, idp);
    }

    [Fact]
    public async Task A_person_signs_in_through_their_tenants_provider_and_is_provisioned_into_that_tenant_with_the_mapped_role()
    {
        var (w, admin, idp) = await Acme();
        using var _ = w;
        idp.Next = t => t with { Groups = ["release-managers"], Subject = "sub-ada" };
        var browser = w.Browser();
        var done = await SignIn(browser, "acme", idp);
        Assert.Equal("/", Where(done));
        Assert.Null(Reason(done));
        var me = await Ok(await browser.GetAsync("/api/v1/me"));
        Assert.Equal("ada@acme.example", me.GetProperty("email").GetString());
        Assert.Equal("tn-acme", me.GetProperty("tenantId").GetString());
        Assert.Equal("w-acme", me.GetProperty("workspaceId").GetString());
        Assert.Equal(["ReleaseManager"], me.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("tn-acme", Scalar(w.F, "SELECT TenantId FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal($"{AcmeIssuer}|sub-ada", Scalar(w.F, "SELECT IdpIssuer||'|'||IdpSubject FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal("ReleaseManager", Scalar(w.F, "SELECT m.Role FROM WorkspaceMembers m JOIN Users u ON u.Id=m.UserId WHERE u.Email='ada@acme.example' AND m.WorkspaceId='w-acme'"));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM WorkspaceMembers m JOIN Users u ON u.Id=m.UserId WHERE u.Email='ada@acme.example' AND m.WorkspaceId='default'"));   // never a member of another tenant's workspace
        Assert.Equal("1", Scalar(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='User' AND Action='SsoProvision' AND TenantId='tn-acme' AND WorkspaceId='w-acme'"));

        // a second sign-in changes nothing and writes no second provisioning row
        var again = await SignIn(w.Browser(), "acme", idp);
        Assert.Equal("/", Where(again));
        Assert.Equal("1", Scalar(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE Action='SsoProvision'"));
        Assert.Equal("1", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));
    }

    [Fact]
    public async Task A_person_in_no_mapped_group_gets_no_role_and_no_account()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        foreach (var groups in new[] { Array.Empty<string>(), ["some-unmapped-group"], ["Release-Managers"] })   // case matters: an unmapped spelling is unmapped
        {
            idp.Next = t => t with { Groups = groups, Subject = "sub-nobody" };
            var r = await SignIn(w.Browser(), "acme", idp);
            Assert.Equal("no-role", Reason(r));
        }
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));
    }

    [Fact]
    public async Task A_role_spelled_like_an_app_role_is_just_a_value_to_look_up_never_a_grant()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = [], Roles = ["GovernanceOfficer", "RTE", "ReleaseManager"], Subject = "sub-sneaky" };
        Assert.Equal("no-role", Reason(await SignIn(w.Browser(), "acme", idp)));
    }

    [Fact]
    public async Task Several_mapped_groups_give_the_first_role_in_the_apps_order_the_same_rule_as_the_hosts_role_map()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = ["release-managers", "release-viewers"] };
        var browser = w.Browser();
        Assert.Equal("/", Where(await SignIn(browser, "acme", idp)));
        Assert.Equal("Viewer", Scalar(w.F, "SELECT Role FROM Users WHERE Email='ada@acme.example'"));
    }

    [Fact]
    public async Task Changing_a_persons_groups_changes_their_role_at_the_next_sign_in_and_dropping_them_all_ends_access()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = ["release-viewers"] };
        Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", idp)));
        idp.Next = t => t with { Groups = ["release-managers"] };
        Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", idp)));
        Assert.Equal("ReleaseManager", Scalar(w.F, "SELECT m.Role FROM WorkspaceMembers m JOIN Users u ON u.Id=m.UserId WHERE u.Email='ada@acme.example' AND m.WorkspaceId='w-acme'"));
        idp.Next = t => t with { Groups = [] };
        Assert.Equal("no-role", Reason(await SignIn(w.Browser(), "acme", idp)));
    }

    // ---- the protocol checks ---------------------------------------------------------------------------------------------------------------

    private static async Task Refused(Func<FakeOidcIdp.Token, FakeOidcIdp.Token> bad, Action<FakeOidcIdp>? arrange = null)
    {
        var (w, _, idp) = await Acme();
        using var _ = w;
        arrange?.Invoke(idp);
        idp.Next = t => bad(t with { Groups = ["release-managers"] });
        var r = await SignIn(w.Browser(), "acme", idp);
        Assert.Equal("failed", Reason(r));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal(1L, w.Count("SELECT COUNT(*) FROM SyncAlerts WHERE Kind='AuthFailed' AND IsResolved=0 AND TenantId='tn-acme'"));   // never silent: an alert row, with its live push
    }

    [Fact] public Task A_wrong_nonce_is_refused() => Refused(t => t with { Nonce = "not-the-nonce-we-sent" });
    [Fact] public Task A_wrong_audience_is_refused() => Refused(t => t with { Audience = "another-client" });
    [Fact] public Task A_wrong_issuer_is_refused() => Refused(t => t with { Issuer = "https://login.fake.example/globex/v2.0" });
    [Fact] public Task An_expired_token_is_refused() => Refused(t => t with { IssuedAgo = TimeSpan.FromHours(1), ExpiresIn = TimeSpan.FromMinutes(5) });
    [Fact] public Task A_token_signed_by_another_key_is_refused() => Refused(t => t with { SigningKey = System.Security.Cryptography.RSA.Create(2048) });
    [Fact] public Task An_unsigned_alg_none_token_is_refused() => Refused(t => t with { Alg = "none" });
    [Fact] public Task An_hmac_token_keyed_with_the_public_key_is_refused() => Refused(t => t with { Alg = "HS256" });
    [Fact] public Task Several_audiences_without_our_azp_are_refused() => Refused(t => t with { ExtraAudiences = ["someone-else"] });
    [Fact] public Task A_token_with_no_subject_is_refused() => Refused(t => t with { Subject = "" });

    [Fact]
    public async Task A_token_that_is_slightly_expired_is_accepted_inside_the_clock_skew_and_refused_beyond_it()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = ["release-managers"], IssuedAgo = TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(60)), ExpiresIn = TimeSpan.FromMinutes(5) };   // expired 60 s ago, skew is 120 s
        Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", idp)));
        idp.Next = t => t with { Groups = ["release-managers"], Subject = "sub-other", IssuedAgo = TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(200)), ExpiresIn = TimeSpan.FromMinutes(5) };   // 200 s ago
        Assert.Equal("failed", Reason(await SignIn(w.Browser(), "acme", idp)));
    }

    [Fact]
    public async Task A_wrong_PKCE_verifier_is_refused_by_the_provider_and_the_sign_in_fails()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = ["release-managers"] };
        var browser = w.Browser();
        var login = await browser.GetAsync("/sso/acme/login");
        var (code, state) = idp.Authorize(Where(login).Replace("code_challenge=", "code_challenge=x"));   // the provider was given a challenge no verifier of ours can answer
        Assert.Equal("failed", Reason(await browser.GetAsync($"/sso/acme/oidc/callback?code={code}&state={state}")));
    }

    [Fact]
    public async Task The_request_carries_state_nonce_and_a_PKCE_S256_challenge_and_the_secret_goes_only_to_the_token_endpoint()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        var login = await w.Browser().GetAsync("/sso/acme/login");
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(Where(login)).Query);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.True(q["state"]!.Length >= 40 && q["nonce"]!.Length >= 40 && q["code_challenge"]!.Length >= 40);
        Assert.DoesNotContain("secret", Where(login), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith($"{AcmeIssuer}/authorize", Where(login));
        Assert.Equal("http://localhost/sso/acme/oidc/callback", q["redirect_uri"]);
    }

    [Fact]
    public async Task State_is_single_use_tied_to_the_browser_and_to_the_tenant()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = ["release-managers"] };
        var browser = w.Browser();
        var login = await browser.GetAsync("/sso/acme/login");
        var (code, state) = idp.Authorize(Where(login));
        Assert.Equal("/", Where(await browser.GetAsync($"/sso/acme/oidc/callback?code={code}&state={state}")));
        var (code2, _) = idp.Authorize(Where(login));
        Assert.Equal("expired", Reason(await browser.GetAsync($"/sso/acme/oidc/callback?code={code2}&state={state}")));   // replayed state

        var login2 = await browser.GetAsync("/sso/acme/login");
        var (code3, state3) = idp.Authorize(Where(login2));
        Assert.Equal("expired", Reason(await w.Browser().GetAsync($"/sso/acme/oidc/callback?code={code3}&state={state3}")));   // another browser: no binding cookie
        Assert.Equal("expired", Reason(await browser.GetAsync($"/sso/acme/oidc/callback?code=x&state=never-issued")));
    }

    [Fact]
    public async Task A_provider_error_such_as_access_denied_ends_on_the_sign_in_page_not_a_500()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        var browser = w.Browser();
        var login = await browser.GetAsync("/sso/acme/login");
        var (_, state) = idp.Authorize(Where(login));
        Assert.Equal("denied", Reason(await browser.GetAsync($"/sso/acme/oidc/callback?error=access_denied&state={state}")));
    }

    [Fact]
    public async Task The_return_address_is_only_ever_a_path_of_this_app()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = ["release-managers"] };
        Assert.Equal("/releases?x=1", Where(await SignIn(w.Browser(), "acme", idp, "?returnUrl=" + Uri.EscapeDataString("/releases?x=1"))));
        var n = 0;
        foreach (var evil in new[] { "https://evil.example/", "//evil.example/", "/\\evil.example", "javascript:alert(1)" })
        {
            var who = ++n;
            idp.Next = t => t with { Groups = ["release-managers"], Subject = "sub-" + who, Email = $"u{who}@acme.example" };
            Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", idp, "?returnUrl=" + Uri.EscapeDataString(evil))));
        }
    }

    // ---- tenants never cross -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_identity_from_tenant_A_can_never_sign_in_to_tenant_B()
    {
        var (w, acmeAdmin, acmeIdp) = await Acme();
        using var _w = w;
        var globexIdp = w.OidcProvider(GlobexIssuer, "client-globex");
        var globexAdmin = await w.TenantAdmin("tn-globex", "globex", "admin@globex.example");
        await Connect(globexAdmin, globexIdp, ("release-managers", "ReleaseManager"));

        // 1. Acme's provider issues a token (for Acme's client); presented through Globex's flow it is refused: wrong issuer, wrong audience, wrong keys
        acmeIdp.Next = t => t with { Groups = ["release-managers"] };
        globexIdp.Next = t => acmeIdp.Mint(t with { Groups = ["release-managers"] }, "x") is { } _ ? t with { Issuer = AcmeIssuer, Audience = "client-acme", SigningKey = acmeIdp.Key } : t;
        var viaGlobex = await SignIn(w.Browser(), "globex", globexIdp);
        Assert.Equal("failed", Reason(viaGlobex));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));

        // 2. the same person, signed in to Acme, is Acme's; their email can then never be provisioned or bound into Globex
        Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", acmeIdp)));
        globexIdp.Next = t => t with { Groups = ["release-managers"], Subject = "sub-ada-at-globex" };   // Globex's own provider vouches for the same address
        var again = await SignIn(w.Browser(), "globex", globexIdp);
        Assert.Equal("identity-conflict", Reason(again));
        Assert.Equal("tn-acme", Scalar(w.F, "SELECT TenantId FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM Users WHERE TenantId='tn-globex' AND Email='ada@acme.example'"));

        // 3. the database says the same on its own: Acme's identity cannot be bound to a Globex account
        var ex = Assert.ThrowsAny<Exception>(() => Sql(w.F, $"UPDATE Users SET IdpIssuer='{AcmeIssuer}', IdpSubject='x' WHERE Id='u-globex-RTE'"));
        Assert.Contains("cannot be bound to an account of another tenant", ex.Message);
    }

    [Fact]
    public async Task An_email_that_belongs_to_the_default_tenant_cannot_be_taken_over_through_a_tenants_provider()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        using var dflt = await As(w.F, "RTE", "ada@acme.example");   // the same address already holds an account of the default tenant
        idp.Next = t => t with { Groups = ["release-managers"] };
        var r = await SignIn(w.Browser(), "acme", idp);
        Assert.Equal("identity-conflict", Reason(r));
        Assert.Equal("default", Scalar(w.F, "SELECT TenantId FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal("", Scalar(w.F, "SELECT IdpIssuer FROM Users WHERE Email='ada@acme.example'"));
    }

    [Fact]
    public async Task An_existing_account_of_the_tenant_is_adopted_only_when_the_provider_vouches_for_the_email()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        Sql(w.F, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('u-grace','grace@acme.example','Grace','Viewer','tn-acme'); INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('w-acme','u-grace','Viewer','2026-12-01T00:00:00Z','tn-acme');");
        idp.Next = t => t with { Email = "grace@acme.example", EmailVerified = false, Subject = "sub-grace", Groups = ["release-managers"] };
        Assert.Equal("email-unverified", Reason(await SignIn(w.Browser(), "acme", idp)));
        Assert.Equal("", Scalar(w.F, "SELECT IdpSubject FROM Users WHERE Id='u-grace'"));
        idp.Next = t => t with { Email = "grace@acme.example", EmailVerified = true, Subject = "sub-grace", Groups = ["release-managers"] };
        Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", idp)));
        Assert.Equal("sub-grace|ReleaseManager", Scalar(w.F, "SELECT IdpSubject||'|'||Role FROM Users WHERE Id='u-grace'"));
        // a different identity cannot take the same account afterwards
        idp.Next = t => t with { Email = "grace@acme.example", EmailVerified = true, Subject = "sub-impostor", Groups = ["release-managers"] };
        Assert.Equal("identity-conflict", Reason(await SignIn(w.Browser(), "acme", idp)));
    }

    [Fact]
    public async Task A_deactivated_account_is_refused_and_never_reactivated_by_signing_in()
    {
        var (w, _, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = ["release-managers"] };
        Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", idp)));
        Sql(w.F, "UPDATE Users SET IsActive=0 WHERE Email='ada@acme.example'");
        Assert.Equal("deactivated", Reason(await SignIn(w.Browser(), "acme", idp)));
        Assert.Equal("0", Scalar(w.F, "SELECT IsActive FROM Users WHERE Email='ada@acme.example'"));
    }

    [Fact]
    public async Task A_connection_that_is_not_active_a_suspended_tenant_and_an_unknown_tenant_all_answer_the_same_way()
    {
        var (w, admin, idp) = await Acme();
        using var _w = w;
        idp.Next = t => t with { Groups = ["release-managers"] };
        var v = (await Json(await admin.GetAsync("/api/v1/sso"))).GetProperty("provider").GetProperty("version").GetInt32();
        var off = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sso/provider:disable"); off.Headers.TryAddWithoutValidation("If-Match", $"\"{v}\"");
        await Ok(await admin.SendAsync(off));
        Assert.Equal("sso-unavailable", Reason(await w.Browser().GetAsync("/sso/acme/login")));
        Assert.Equal("sso-unavailable", Reason(await w.Browser().GetAsync("/sso/nobody/login")));
        Sql(w.F, "UPDATE Tenants SET Status='Suspended' WHERE Id='tn-acme'");
        Assert.Equal("sso-unavailable", Reason(await w.Browser().GetAsync("/sso/acme/login")));
        Assert.Equal(HttpStatusCode.NotFound, (await w.Browser().GetAsync("/sso/nobody/saml/metadata")).StatusCode);
    }

    // ---- administration: on, enforced, secret -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Turning_a_connection_on_checks_that_the_issuer_answers_and_a_wrong_one_fails_there_with_a_readable_message()
    {
        using var w = new SsoWorld();
        var admin = await w.TenantAdmin("tn-acme", "acme");
        await Ok(await admin.PutAsJsonAsync("/api/v1/sso/provider", new { protocol = "Oidc", displayName = "Nobody", issuer = "https://login.nowhere.example/x", clientId = "c" }));
        var r = await admin.PostAsync("/api/v1/sso/provider:activate", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        var body = await Json(r);
        Assert.Equal("SsoDiscoveryFailed", body.GetProperty("guard").GetString());
        Assert.Contains("did not answer as an OpenID Connect provider", body.GetProperty("message").GetString());
        Assert.Equal("Draft", Scalar(w.F, "SELECT Status FROM TenantIdentityProviders"));
    }

    [Fact]
    public async Task Enforcing_single_sign_on_is_refused_until_the_administrator_has_signed_in_through_it_and_then_closes_every_other_door()
    {
        var (w, admin, idp) = await Acme();
        using var _w = w;
        var state = await Json(await admin.GetAsync("/api/v1/sso"));
        var v = state.GetProperty("provider").GetProperty("version").GetInt32();
        HttpRequestMessage Req(string path, int version) { var m = new HttpRequestMessage(HttpMethod.Post, path); m.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\""); return m; }

        var locked = await admin.SendAsync(Req("/api/v1/sso/provider:enforce", v));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, locked.StatusCode);
        Assert.Equal("SsoLockoutRisk", (await Json(locked)).GetProperty("guard").GetString());

        // the administrator signs in once through the connection (their existing account is adopted: verified email, mapped group)
        idp.Next = t => t with { Email = "admin@acme.example", Subject = "sub-admin", Groups = ["release-managers"] };
        Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", idp)));
        var ok = await Ok(await admin.SendAsync(Req("/api/v1/sso/provider:enforce", v)));
        Assert.True(ok.GetProperty("enforceSso").GetBoolean());
        Assert.Equal(1, w.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantIdp' AND Action='Enforce' AND TenantId='tn-acme'"));

        // the development sign-in is closed for the tenant's people; a stale version is a conflict
        var dev = await w.F.CreateClient().PostAsJsonAsync("/auth/dev-login", new { email = "admin@acme.example", name = "x", role = "RTE" });
        Assert.Equal(HttpStatusCode.Forbidden, dev.StatusCode);
        Assert.Equal("SsoRequired", (await Json(dev)).GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(Req("/api/v1/sso/provider:unenforce", v))).StatusCode);

        // turning the connection off turns enforcement off with it, so nobody is locked out
        var v2 = (await Json(await admin.GetAsync("/api/v1/sso"))).GetProperty("provider").GetProperty("version").GetInt32();
        var off = await Ok(await admin.SendAsync(Req("/api/v1/sso/provider:disable", v2)));
        Assert.False(off.GetProperty("enforceSso").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await w.F.CreateClient().PostAsJsonAsync("/auth/dev-login", new { email = "admin@acme.example", name = "x", role = "RTE" })).StatusCode);
    }

    [Fact]
    public async Task The_client_secret_is_a_protected_file_never_a_row_an_audit_entry_or_an_answer()
    {
        var (w, admin, idp) = await Acme();
        using var _w = w;
        var secret = idp.ClientSecret;
        Assert.DoesNotContain(secret, w.Dump());   // nothing in SQLite, audit rows included
        var state = await admin.GetAsync("/api/v1/sso");
        Assert.DoesNotContain(secret, await state.Content.ReadAsStringAsync());
        Assert.True((await Json(state)).GetProperty("provider").GetProperty("secretSet").GetBoolean());
        var files = Directory.GetFiles(w.Secrets, "oidc.secret", SearchOption.AllDirectories);
        Assert.Single(files);
        Assert.Contains("tn-acme", files[0]);
        Assert.DoesNotContain(secret, await File.ReadAllTextAsync(files[0]));   // protected, not plain
        Assert.Equal(1, w.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantIdpSecret' AND Action='Set'"));
    }

    [Fact]
    public async Task Only_an_administrator_of_the_tenant_reaches_the_settings_and_another_tenants_admin_sees_only_their_own()
    {
        var (w, admin, idp) = await Acme();
        using var _w = w;
        var viewer = await As(w.F, "Viewer", "v@x.com");   // the default tenant's viewer
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/sso")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await w.F.CreateClient().GetAsync("/api/v1/sso")).StatusCode);
        var otherAdmin = await w.TenantAdmin("tn-globex", "globex", "admin@globex.example");
        var theirs = await Json(await otherAdmin.GetAsync("/api/v1/sso"));
        Assert.Equal(JsonValueKind.Null, theirs.GetProperty("provider").ValueKind);   // Globex has no connection: Acme's is not visible
        Assert.Equal("globex", theirs.GetProperty("tenantSlug").GetString());
        Assert.Equal(0, theirs.GetProperty("mappings").GetArrayLength());
    }
}
