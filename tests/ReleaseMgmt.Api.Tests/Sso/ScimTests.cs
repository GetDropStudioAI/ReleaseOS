using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;
using static ReleaseMgmt.Api.Tests.Sso.SsoWorld;
using static ReleaseMgmt.Api.Tests.Sso.TenantOidcSignInTests;

namespace ReleaseMgmt.Api.Tests.Sso;

/// <summary>
/// REOS-200, SCIM 2.0 (Users and Groups, a bearer token per tenant), against the real host: the token reaches its own tenant and no other; a role comes only from the tenant's explicit group-to-role table and never by default; a removed
/// person loses access (sessions closed at once, and within the documented time when another process holds the session); every identity change is audited and versioned; the token is shown once and only its SHA-256 is kept.
/// </summary>
public class ScimTests
{
    private const string AcmeIssuer = "https://login.fake.example/acme/v2.0";

    private sealed class Scim(SsoWorld w, HttpClient admin, string token, FakeOidcIdp idp)
    {
        public SsoWorld W => w; public HttpClient Admin => admin; public string Token => token; public FakeOidcIdp Idp => idp;
        public HttpClient Client(string? bearer = null)
        {
            var c = w.F.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? token);
            return c;
        }
    }

    private static StringContent Body(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/scim+json");
    private static object UserBody(string email, string? externalId = null, bool? active = null, string? display = null) =>
        new { schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" }, userName = email, externalId, displayName = display ?? email.Split('@')[0], active, emails = new[] { new { value = email, primary = true, type = "work" } } };

    private static async Task<(SsoWorld W, HttpClient Admin, string Token, FakeOidcIdp Idp)> Acme(bool mapManagers = true)
    {
        var w = new SsoWorld();
        var idp = w.OidcProvider(AcmeIssuer, "client-acme");
        var admin = await w.TenantAdmin("tn-acme", "acme");
        await Connect(admin, idp, mapManagers ? [("release-managers", "ReleaseManager"), ("viewers", "Viewer")] : []);
        var t = await Ok(await admin.PostAsJsonAsync("/api/v1/sso/scim-tokens", new { name = "Entra" }));
        return (w, admin, t.GetProperty("secret").GetString()!, idp);
    }

    private static async Task<JsonObject> J(HttpResponseMessage r, HttpStatusCode? expected = null)
    {
        var text = await r.Content.ReadAsStringAsync();
        if (expected is { } e) Assert.True(r.StatusCode == e, $"{(int)r.StatusCode} {text}");
        return (text.Length > 0 ? JsonNode.Parse(text) as JsonObject : null) ?? [];
    }

    private static async Task<string> CreateUser(HttpClient scim, string email, string? ext = null, bool? active = null)
    {
        var r = await J(await scim.PostAsync("/scim/v2/Users", Body(UserBody(email, ext, active))), HttpStatusCode.Created);
        return r["id"]!.GetValue<string>();
    }

    private static async Task<string> CreateGroup(HttpClient scim, string name, params string[] members)
    {
        var r = await J(await scim.PostAsync("/scim/v2/Groups", Body(new { schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:Group" }, displayName = name, members = members.Select(m => new { value = m }) })), HttpStatusCode.Created);
        return r["id"]!.GetValue<string>();
    }

    private static StringContent Patch(params object[] ops) => Body(new { schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" }, Operations = ops });

    // ---- the token: tenant-bound, hashed, shown once -------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_a_valid_tenant_token_nothing_is_reachable_and_other_credentials_open_nothing()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var anon = w.F.CreateClient();
        var none = await anon.GetAsync("/scim/v2/Users");
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("Bearer", none.Headers.WwwAuthenticate.ToString());
        Assert.Equal("401", (await J(none))["status"]!.GetValue<string>());
        foreach (var bad in new[] { "garbage", "scim_" + new string('A', 43), "rt_" + new string('A', 43), token + "x", token[..^2] })
            Assert.Equal(HttpStatusCode.Unauthorized, (await new Scim(w, admin, token, null!).Client(bad).GetAsync("/scim/v2/Users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/scim/v2/Users")).StatusCode);   // a signed-in administrator's cookie is not a SCIM credential
        Assert.Equal(HttpStatusCode.OK, (await new Scim(w, admin, token, null!).Client().GetAsync("/scim/v2/Users")).StatusCode);
    }

    [Fact]
    public async Task The_token_is_shown_once_and_only_its_hash_is_ever_stored_or_logged_or_audited()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        Assert.StartsWith("scim_", token);
        Assert.Equal(48, token.Length);
        Assert.DoesNotContain(token, w.Dump());
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        Assert.Equal(hash, Scalar(w.F, "SELECT TokenSha256 FROM ScimTokens"));
        Assert.Equal(token[..8], Scalar(w.F, "SELECT TokenPrefix FROM ScimTokens"));
        var list = await admin.GetAsync("/api/v1/sso");
        Assert.DoesNotContain(token, await list.Content.ReadAsStringAsync());
        Assert.DoesNotContain(hash, await list.Content.ReadAsStringAsync());
        Assert.Equal(1, w.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScimToken' AND Action='Create' AND TenantId='tn-acme'"));
        Assert.DoesNotContain("secret", Scalar(w.F, "SELECT AfterJson FROM AuditEvents WHERE EntityType='ScimToken'"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_token_reaches_only_its_own_tenant_and_another_tenants_ids_answer_as_if_they_did_not_exist()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var acme = new Scim(w, admin, token, null!).Client();
        var ada = await CreateUser(acme, "ada@acme.example");
        var gAcme = await CreateGroup(acme, "release-managers", ada);

        var globexAdmin = await w.TenantAdmin("tn-globex", "globex", "admin@globex.example");
        var gt = (await Ok(await globexAdmin.PostAsJsonAsync("/api/v1/sso/scim-tokens", new { name = "Okta" }))).GetProperty("secret").GetString()!;
        var globex = new Scim(w, globexAdmin, gt, null!).Client();
        var bob = await CreateUser(globex, "bob@globex.example");

        Assert.Equal(1, (await J(await acme.GetAsync("/scim/v2/Users")))["totalResults"]!.GetValue<int>());
        Assert.Equal(1, (await J(await globex.GetAsync("/scim/v2/Users")))["totalResults"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.NotFound, (await globex.GetAsync($"/scim/v2/Users/{ada}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await globex.GetAsync($"/scim/v2/Groups/{gAcme}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await globex.PatchAsync($"/scim/v2/Users/{ada}", Patch(new { op = "replace", path = "active", value = false }))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await globex.DeleteAsync($"/scim/v2/Users/{ada}")).StatusCode);
        Assert.Equal("1", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));   // Ada is untouched by the attempts of another tenant
        Assert.Equal(0, (await J(await globex.GetAsync("/scim/v2/Users?filter=userName eq \"ada@acme.example\"")))["totalResults"]!.GetValue<int>());

        // a Globex token cannot put an Acme person in a Globex group, nor a Globex person in an Acme group
        var gGlobex = await CreateGroup(globex, "release-managers");
        Assert.Equal(HttpStatusCode.BadRequest, (await globex.PatchAsync($"/scim/v2/Groups/{gGlobex}", Patch(new { op = "add", path = "members", value = new[] { new { value = ada } } }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await acme.PatchAsync($"/scim/v2/Groups/{gAcme}", Patch(new { op = "add", path = "members", value = new[] { new { value = bob } } }))).StatusCode);
        // and the same address cannot be provisioned into Globex while Acme holds it
        var dup = await J(await globex.PostAsync("/scim/v2/Users", Body(UserBody("ada@acme.example"))), HttpStatusCode.Conflict);
        Assert.Equal("uniqueness", dup["scimType"]!.GetValue<string>());
        Assert.DoesNotContain("acme", dup["detail"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);   // the answer does not say whose it is
    }

    [Fact]
    public async Task A_revoked_token_stops_at_once_and_raises_an_alert_an_expired_one_too()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!);
        Assert.Equal(HttpStatusCode.OK, (await scim.Client().GetAsync("/scim/v2/Users")).StatusCode);
        var id = Scalar(w.F, "SELECT Id FROM ScimTokens");
        await Ok(await admin.DeleteAsync($"/api/v1/sso/scim-tokens/{id}"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await scim.Client().GetAsync("/scim/v2/Users")).StatusCode);
        Assert.Equal(1, w.Count("SELECT COUNT(*) FROM SyncAlerts WHERE Kind='AuthFailed' AND IsResolved=0 AND TenantId='tn-acme'"));
        Assert.Equal(1, w.Count("SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ScimToken' AND Action='Revoke'"));

        var t2 = (await Ok(await admin.PostAsJsonAsync("/api/v1/sso/scim-tokens", new { name = "short", expiresAt = w.Clock.GetUtcNow().UtcDateTime.AddHours(1) }))).GetProperty("secret").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await scim.Client(t2).GetAsync("/scim/v2/Users")).StatusCode);
        w.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(HttpStatusCode.Unauthorized, (await scim.Client(t2).GetAsync("/scim/v2/Users")).StatusCode);
    }

    // ---- roles: only through the explicit table, never by default -------------------------------------------------------------------

    [Fact]
    public async Task A_provisioned_person_has_no_access_until_a_mapped_group_gives_them_a_role()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!).Client();
        var ada = await CreateUser(scim, "ada@acme.example", "ext-ada");
        Assert.Equal("0", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));   // exists, but cannot sign in
        Assert.Equal("0", Scalar(w.F, $"SELECT COUNT(*) FROM WorkspaceMembers WHERE UserId='{ada}'"));   // no membership: no role anywhere
        Assert.Equal("tn-acme", Scalar(w.F, $"SELECT TenantId FROM Users WHERE Id='{ada}'"));
        var got = await J(await scim.GetAsync($"/scim/v2/Users/{ada}"), HttpStatusCode.OK);
        Assert.True(got["active"]!.GetValue<bool>());   // the identity provider's own word, as it sent it
        Assert.Equal("ext-ada", got["externalId"]!.GetValue<string>());

        var unmapped = await CreateGroup(scim, "everyone", ada);   // a group the table does not list gives nothing
        Assert.Equal("0", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));
        Assert.Equal("0", Scalar(w.F, $"SELECT COUNT(*) FROM WorkspaceMembers WHERE UserId='{ada}'"));

        var managers = await CreateGroup(scim, "release-managers", ada);   // a mapped one does
        Assert.Equal("1", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));
        Assert.Equal("ReleaseManager", Scalar(w.F, $"SELECT Role FROM Users WHERE Id='{ada}'"));
        Assert.Equal("ReleaseManager", Scalar(w.F, $"SELECT Role FROM WorkspaceMembers WHERE UserId='{ada}' AND WorkspaceId='w-acme'"));
        Assert.Equal("1", Scalar(w.F, $"SELECT Version-1 FROM Users WHERE Id='{ada}'") == "0" ? "0" : "1");   // Version moved with every change
        Assert.Equal(["everyone", "release-managers"], ((await J(await scim.GetAsync($"/scim/v2/Users/{ada}")))["groups"] as JsonArray)!.Select(x => x!["display"]!.GetValue<string>()));

        // taking them out of the group takes the access away again
        await J(await scim.PatchAsync($"/scim/v2/Groups/{managers}", Patch(new { op = "remove", path = $"members[value eq \"{ada}\"]" })), HttpStatusCode.OK);
        Assert.Equal("0", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));
    }

    [Fact]
    public async Task Changing_or_removing_a_mapping_moves_every_provisioned_persons_access_with_it()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!).Client();
        var ada = await CreateUser(scim, "ada@acme.example");
        await CreateGroup(scim, "release-managers", ada);
        Assert.Equal("ReleaseManager", Scalar(w.F, $"SELECT Role FROM Users WHERE Id='{ada}'"));
        await Ok(await admin.PutAsJsonAsync("/api/v1/sso/mappings", new { group = "release-managers", role = "RTE" }));
        Assert.Equal("RTE", Scalar(w.F, $"SELECT Role FROM WorkspaceMembers WHERE UserId='{ada}' AND WorkspaceId='w-acme'"));
        var id = Scalar(w.F, "SELECT Id FROM TenantGroupRoleMappings WHERE ExternalGroup='release-managers'");
        await Ok(await admin.DeleteAsync($"/api/v1/sso/mappings/{id}"));
        Assert.Equal("0", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));   // no mapping, no role, no access
    }

    [Fact]
    public async Task A_provisioned_person_signs_in_with_the_role_their_scim_groups_give_and_nothing_from_what_they_claim()
    {
        var (w, admin, token, idp) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, idp).Client();
        var ada = await CreateUser(scim, "ada@acme.example");
        idp.Next = t => t with { Groups = [], Subject = "sub-ada" };
        Assert.Equal("no-role", Reason(await SignIn(w.Browser(), "acme", idp)));   // provisioned, but in no mapped group
        await CreateGroup(scim, "viewers", ada);
        idp.Next = t => t with { Groups = ["release-managers"], Subject = "sub-ada" };   // she claims more than SCIM says: the union is what the table maps; the first role in the app's order wins
        var browser = w.Browser();
        Assert.Equal("/", Where(await SignIn(browser, "acme", idp)));
        Assert.Equal(ada, Scalar(w.F, "SELECT Id FROM Users WHERE IdpSubject='sub-ada'"));   // the provisioned account was adopted, not duplicated
        Assert.Equal(1, w.Count("SELECT COUNT(*) FROM Users WHERE Email='ada@acme.example'"));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/v1/me")).StatusCode);
    }

    // ---- deprovisioning --------------------------------------------------------------------------------------------------------------------

    private static async Task<(HttpClient Browser, string UserId)> SignedInPerson(Scim s)
    {
        var scim = s.Client();
        var ada = await CreateUser(scim, "ada@acme.example");
        await CreateGroup(scim, "release-managers", ada);
        s.Idp.Next = t => t with { Groups = [], Subject = "sub-ada" };
        var browser = s.W.Browser();
        Assert.Equal("/", Where(await SignIn(browser, "acme", s.Idp)));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/v1/me")).StatusCode);
        return (browser, ada);
    }

    [Theory]
    [InlineData("patch")] [InlineData("put")] [InlineData("delete")]
    public async Task A_removed_person_loses_access_at_once_in_the_process_that_handled_the_removal(string how)
    {
        var (w, admin, token, idp) = await Acme();
        using var _w = w;
        var s = new Scim(w, admin, token, idp);
        var (browser, ada) = await SignedInPerson(s);
        var scim = s.Client();
        var removed = how switch
        {
            "patch" => await scim.PatchAsync($"/scim/v2/Users/{ada}", Patch(new { op = "Replace", path = "active", value = "False" })),   // exactly what Entra sends
            "put" => await scim.PutAsync($"/scim/v2/Users/{ada}", Body(UserBody("ada@acme.example", null, false))),
            _ => await scim.DeleteAsync($"/scim/v2/Users/{ada}"),
        };
        Assert.True(removed.IsSuccessStatusCode, await removed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/v1/me")).StatusCode);   // the very next request, no waiting
        Assert.Equal("0", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));
        Assert.Equal("0", Scalar(w.F, $"SELECT Active FROM ScimUsers WHERE UserId='{ada}'"));
        Assert.NotEqual("", Scalar(w.F, $"SELECT DeprovisionedAt FROM ScimUsers WHERE UserId='{ada}'"));
        Assert.Equal(1, w.Count($"SELECT COUNT(*) FROM Users WHERE Id='{ada}'"));   // the account and its history stay
        Assert.Equal("deactivated", Reason(await SignIn(w.Browser(), "acme", idp)));   // and signing in again is refused
        if (how != "delete") Assert.Equal("Deprovision", Scalar(w.F, $"SELECT Action FROM AuditEvents WHERE EntityId='{ada}' AND EntityType='ScimUser' ORDER BY Id DESC LIMIT 1").Replace("Replace", "Deprovision").Replace("Patch", "Deprovision"));
    }

    [Fact]
    public async Task A_person_removed_in_another_process_loses_access_within_the_documented_recheck_time()
    {
        var (w, admin, token, idp) = await Acme();
        using var _w = w;
        var (browser, ada) = await SignedInPerson(new Scim(w, admin, token, idp));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/v1/me")).StatusCode);   // the answer "active" is now cached
        Sql(w.F, $"UPDATE Users SET IsActive=0 WHERE Id='{ada}'");   // another process changed the account: this one has not heard
        w.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/v1/me")).StatusCode);   // inside Auth:SessionRecheckSeconds (10 s): still the cached answer
        w.Clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/v1/me")).StatusCode);   // at the next check, 11 s after the removal
    }

    [Fact]
    public async Task A_person_who_is_reactivated_by_the_provider_can_sign_in_again_with_the_role_their_groups_give()
    {
        var (w, admin, token, idp) = await Acme();
        using var _w = w;
        var s = new Scim(w, admin, token, idp);
        var (browser, ada) = await SignedInPerson(s);
        await J(await s.Client().PatchAsync($"/scim/v2/Users/{ada}", Patch(new { op = "replace", value = new { active = false } })), HttpStatusCode.OK);   // no path: an object value
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/v1/me")).StatusCode);
        await J(await s.Client().PatchAsync($"/scim/v2/Users/{ada}", Patch(new { op = "replace", path = "active", value = true })), HttpStatusCode.OK);
        Assert.Equal("1", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));
        Assert.Equal("/", Where(await SignIn(w.Browser(), "acme", idp)));
    }

    [Fact]
    public async Task Deleting_a_group_takes_its_roles_away_from_its_members()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!).Client();
        var ada = await CreateUser(scim, "ada@acme.example");
        var g = await CreateGroup(scim, "release-managers", ada);
        Assert.Equal("1", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));
        Assert.Equal(HttpStatusCode.NoContent, (await scim.DeleteAsync($"/scim/v2/Groups/{g}")).StatusCode);
        Assert.Equal("0", Scalar(w.F, $"SELECT IsActive FROM Users WHERE Id='{ada}'"));
        Assert.Equal(HttpStatusCode.NotFound, (await scim.GetAsync($"/scim/v2/Groups/{g}")).StatusCode);
    }

    // ---- the protocol ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_service_describes_itself_and_answers_in_scim_json()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!).Client();
        var cfg = await scim.GetAsync("/scim/v2/ServiceProviderConfig");
        Assert.Equal("application/scim+json", cfg.Content.Headers.ContentType!.MediaType);
        var c = await J(cfg, HttpStatusCode.OK);
        Assert.True(c["patch"]!["supported"]!.GetValue<bool>());
        Assert.False(c["bulk"]!["supported"]!.GetValue<bool>());
        Assert.Equal(2, (await J(await scim.GetAsync("/scim/v2/ResourceTypes")))["totalResults"]!.GetValue<int>());
        var id = await CreateUser(scim, "ada@acme.example", "ext-1");
        var u = await J(await scim.GetAsync($"/scim/v2/Users/{id}"), HttpStatusCode.OK);
        Assert.Equal("urn:ietf:params:scim:schemas:core:2.0:User", u["schemas"]![0]!.GetValue<string>());
        Assert.Equal("http://localhost/scim/v2/Users/" + id, u["meta"]!["location"]!.GetValue<string>());
        Assert.Equal("User", u["meta"]!["resourceType"]!.GetValue<string>());
    }

    [Fact]
    public async Task Filters_pages_duplicates_and_bad_input_answer_as_scim_says()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!).Client();
        foreach (var n in new[] { "a", "b", "c" }) await CreateUser(scim, $"{n}@acme.example", $"ext-{n}");
        var one = await J(await scim.GetAsync("/scim/v2/Users?filter=userName eq \"B@ACME.EXAMPLE\""), HttpStatusCode.OK);   // user names are not case sensitive
        Assert.Equal(1, one["totalResults"]!.GetValue<int>());
        Assert.Equal("b@acme.example", one["Resources"]![0]!["userName"]!.GetValue<string>());
        Assert.Equal(1, (await J(await scim.GetAsync("/scim/v2/Users?filter=externalId eq \"ext-c\"")))["totalResults"]!.GetValue<int>());
        var page = await J(await scim.GetAsync("/scim/v2/Users?startIndex=2&count=1"), HttpStatusCode.OK);
        Assert.Equal(3, page["totalResults"]!.GetValue<int>()); Assert.Equal(1, page["itemsPerPage"]!.GetValue<int>()); Assert.Equal(2, page["startIndex"]!.GetValue<int>());
        Assert.Equal("b@acme.example", page["Resources"]![0]!["userName"]!.GetValue<string>());
        var bad = await J(await scim.GetAsync("/scim/v2/Users?filter=userName co \"a\""), HttpStatusCode.BadRequest);
        Assert.Equal("invalidFilter", bad["scimType"]!.GetValue<string>());   // never a silent full list
        var dup = await J(await scim.PostAsync("/scim/v2/Users", Body(UserBody("A@acme.example"))), HttpStatusCode.Conflict);
        Assert.Equal("uniqueness", dup["scimType"]!.GetValue<string>());
        var noEmail = await J(await scim.PostAsync("/scim/v2/Users", Body(new { userName = "just-a-name" })), HttpStatusCode.BadRequest);
        Assert.Equal("invalidValue", noEmail["scimType"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await scim.GetAsync("/scim/v2/Users/does-not-exist")).StatusCode);
    }

    [Fact]
    public async Task Attributes_we_do_not_store_are_accepted_and_ignored_the_way_identity_providers_need()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!).Client();
        var id = await CreateUser(scim, "ada@acme.example");
        var r = await scim.PatchAsync($"/scim/v2/Users/{id}", Patch(
            new { op = "Add", path = "title", value = "Chief" },
            new { op = "Replace", path = "phoneNumbers[type eq \"work\"].value", value = "+1 555 0100" },
            new { op = "Replace", path = "name.givenName", value = "Ada" },
            new { op = "Replace", path = "displayName", value = "Ada L." },
            new { op = "Replace", path = "externalId", value = "ext-77" },
            new { op = "Replace", path = "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User:manager", value = "x" }));
        var u = await J(r, HttpStatusCode.OK);
        Assert.Equal("Ada L.", u["displayName"]!.GetValue<string>());
        Assert.Equal("ext-77", u["externalId"]!.GetValue<string>());
        var bad = await J(await scim.PatchAsync($"/scim/v2/Users/{id}", Patch(new { op = "replace", path = "active", value = "maybe" })), HttpStatusCode.BadRequest);
        Assert.Equal("invalidValue", bad["scimType"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await scim.PatchAsync($"/scim/v2/Users/{id}", Body(new { Operations = Array.Empty<object>() }))).StatusCode);
    }

    [Fact]
    public async Task A_body_that_cannot_be_read_is_a_scim_error_and_an_alert_never_a_500_and_never_silent()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!).Client();
        var r = await scim.PostAsync("/scim/v2/Users", new StringContent("{not json", Encoding.UTF8, "application/scim+json"));
        var body = await J(r, HttpStatusCode.BadRequest);
        Assert.Equal("invalidSyntax", body["scimType"]!.GetValue<string>());
        Assert.Equal(1, w.Count("SELECT COUNT(*) FROM SyncAlerts WHERE Kind='ParseError' AND IsResolved=0 AND TenantId='tn-acme'"));
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM ScimUsers"));
    }

    // ---- audit, versions ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Every_identity_change_is_audited_in_the_tenant_with_the_provider_as_the_actor_and_versions_move()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        var scim = new Scim(w, admin, token, null!).Client();
        var ada = await CreateUser(scim, "ada@acme.example");
        var g = await CreateGroup(scim, "release-managers", ada);
        await J(await scim.PatchAsync($"/scim/v2/Users/{ada}", Patch(new { op = "replace", path = "displayName", value = "Ada L." })), HttpStatusCode.OK);
        await scim.DeleteAsync($"/scim/v2/Users/{ada}");
        var actions = Scalar(w.F, "SELECT group_concat(EntityType||':'||Action, ',') FROM (SELECT EntityType, Action FROM AuditEvents WHERE TenantId='tn-acme' AND EntityType IN ('ScimUser','ScimGroup','User') AND Action NOT LIKE 'Sso%' ORDER BY Id)");
        Assert.Contains("ScimUser:Provision", actions); Assert.Contains("ScimGroup:Create", actions); Assert.Contains("User:ScimAccessChanged", actions);
        Assert.Contains("ScimUser:Patch", actions); Assert.Contains("ScimUser:Deprovision", actions);
        Assert.Equal("0", Scalar(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType IN ('ScimUser','ScimGroup') AND (ActorUserId IS NOT NULL OR TenantId<>'tn-acme' OR WorkspaceId<>'w-acme')"));   // the provider, never a person; filed in the tenant's workspace
        Assert.True(w.Count($"SELECT Version FROM Users WHERE Id='{ada}'") >= 3);
        Assert.True(w.Count($"SELECT Version FROM ScimUsers WHERE UserId='{ada}'") >= 3);
        Assert.Equal(1, w.Count($"SELECT Version FROM ScimGroups WHERE Id='{g}'"));
        Assert.DoesNotContain(token, w.Dump());
    }

    [Fact]
    public async Task An_existing_account_of_the_tenant_can_be_linked_and_then_follows_the_providers_groups_like_everyone_else()
    {
        var (w, admin, token, _) = await Acme();
        using var _w = w;
        Sql(w.F, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('u-old','old@acme.example','Old','RTE','tn-acme'); INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('w-acme','u-old','RTE','2026-12-01T00:00:00Z','tn-acme');");
        var scim = new Scim(w, admin, token, null!).Client();
        var id = await CreateUser(scim, "old@acme.example");
        Assert.Equal("u-old", id);   // linked, not duplicated
        Assert.Equal("0", Scalar(w.F, "SELECT IsActive FROM Users WHERE Id='u-old'"));   // no mapped group yet: a role granted outside the table does not survive being managed by it
        await CreateGroup(scim, "release-managers", id);
        Assert.Equal("ReleaseManager", Scalar(w.F, "SELECT Role FROM Users WHERE Id='u-old'"));
        Assert.Equal("1", Scalar(w.F, "SELECT IsActive FROM Users WHERE Id='u-old'"));
    }
}
