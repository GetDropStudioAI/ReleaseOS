using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-172 over HTTP. The settings default to OFF and only a planner changes them; switching it on needs consent and named targets; the Entra app's permissions are listed (delegated, no mail); nothing returns a credential;
/// the consent state is protected and names its person. The write path itself is proved against the recorded fake Microsoft Graph in the Infrastructure tests.
/// </summary>
public class Microsoft365ApiTests
{
    private const string Tenant = "11111111-2222-4333-8444-555555555555", Client = "66666666-7777-4888-8999-000000000000";
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));
    private static readonly Dictionary<string, string> NoSync = new() { ["Sync:Enabled"] = "false" };

    [Fact]
    public async Task The_settings_default_to_off_the_permissions_are_listed_and_only_a_planner_changes_anything()
    {
        using var f = new ApiFactory(settings: NoSync);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var start = await Json(await viewer.GetAsync("/api/v1/connectors/Microsoft365/writeback"));
        var s = start.GetProperty("settings");
        Assert.False(s.GetProperty("writeEnabled").GetBoolean());
        Assert.True(s.GetProperty("requireApproval").GetBoolean());
        Assert.False(s.GetProperty("outlookEnabled").GetBoolean()); Assert.False(s.GetProperty("teamsEnabled").GetBoolean());
        Assert.Equal("NotConnected", s.GetProperty("consentStatus").GetString());
        Assert.False(start.GetProperty("hasClientSecret").GetBoolean()); Assert.False(start.GetProperty("hasSignIn").GetBoolean());
        var app = start.GetProperty("app");
        Assert.Equal("delegated", app.GetProperty("permissionType").GetString());
        Assert.Equal(["offline_access", "Calendars.ReadWrite", "ChannelMessage.Send"], app.GetProperty("delegatedScopes").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, app.GetProperty("applicationPermissions").GetArrayLength());
        Assert.False(app.GetProperty("readsMail").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback", new { writeEnabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await gov.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback", new { writeEnabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/v1/connectors/Microsoft365/writeback")).StatusCode);

        var notConnected = await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback", new { writeEnabled = true });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, notConnected.StatusCode);
        Assert.Equal("Microsoft365NotConnected", (await Json(notConnected)).GetProperty("guard").GetString());
        var bad = await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback", new { entraTenantId = "nope" });
        Assert.Equal("Microsoft365SettingsInvalid", (await Json(bad)).GetProperty("guard").GetString());
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM Microsoft365Settings WHERE WriteEnabled=1"));

        var saved = await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback", new { entraTenantId = Tenant, clientId = Client, outlookEnabled = true, calendarLabel = "Release calendar" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Microsoft365Settings' AND Action='Create'"));
        var stale = new HttpRequestMessage(HttpMethod.Put, "/api/v1/connectors/Microsoft365/writeback") { Content = JsonContent.Create(new { requireApproval = false }) };
        stale.Headers.TryAddWithoutValidation("If-Match", "99");
        Assert.Equal(HttpStatusCode.Conflict, (await rte.SendAsync(stale)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/v1/microsoft365-items")).StatusCode);
        Assert.Equal(0, (await Json(await viewer.GetAsync("/api/v1/microsoft365-items"))).GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/microsoft365-items:approve", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/microsoft365-items:announce", new { title = "x", text = "y" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/v1/connectors/Microsoft365/writeback:run", null)).StatusCode);
    }

    [Fact]
    public async Task Nothing_can_be_announced_approved_or_run_while_it_is_off()
    {
        using var f = new ApiFactory(settings: NoSync);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var announce = await rte.PostAsJsonAsync("/api/v1/microsoft365-items:announce", new { title = "Freeze", text = "Code freeze starts Friday" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, announce.StatusCode);
        Assert.Equal("Microsoft365WritebackOff", (await Json(announce)).GetProperty("guard").GetString());
        var approve = await rte.PostAsJsonAsync("/api/v1/microsoft365-items:approve", new { });
        Assert.Equal("Microsoft365WritebackOff", (await Json(approve)).GetProperty("guard").GetString());
        var run = await rte.PostAsync("/api/v1/connectors/Microsoft365/writeback:run", null);
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        var r = await Json(run);
        Assert.Equal(0, r.GetProperty("reconcile").GetProperty("queued").GetInt32());
        Assert.Equal(0, r.GetProperty("apply").GetProperty("applied").GetInt32());
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM Microsoft365Items"));
        Assert.Equal(HttpStatusCode.NotFound, (await rte.PostAsync("/api/v1/microsoft365-items/nope:retry", null)).StatusCode);
    }

    [Fact]
    public async Task The_client_secret_is_write_only_and_never_returned_or_stored_in_the_database()
    {
        using var f = new ApiFactory(settings: NoSync);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback/credentials", new { clientSecret = "x" })).StatusCode);   // no client id saved yet
        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback", new { entraTenantId = Tenant, clientId = Client })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback/credentials", new { clientSecret = "s3cret-xyz" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback/credentials", new { clientSecret = "" })).StatusCode);
        var put = await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback/credentials", new { clientSecret = "s3cret-xyz-never-shown" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.DoesNotContain("s3cret", await put.Content.ReadAsStringAsync());
        var text = await (await rte.GetAsync("/api/v1/connectors/Microsoft365/writeback")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("s3cret", text);
        Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("hasClientSecret").GetBoolean());
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE AfterJson LIKE '%s3cret%' OR BeforeJson LIKE '%s3cret%'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ConnectorCredentials' AND EntityId='Microsoft365Client' AND Action='SecretSet'"));
        Assert.Equal(HttpStatusCode.OK, (await rte.DeleteAsync("/api/v1/connectors/Microsoft365/writeback/credentials")).StatusCode);
        Assert.False(JsonDocument.Parse(await (await rte.GetAsync("/api/v1/connectors/Microsoft365/writeback")).Content.ReadAsStringAsync()).RootElement.GetProperty("hasClientSecret").GetBoolean());
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Microsoft365Settings' AND Action='Disconnected'"));
    }

    [Fact]
    public async Task Consent_asks_for_the_three_delegated_scopes_and_its_state_names_the_person_who_started_it()
    {
        using var f = new ApiFactory(settings: NoSync);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/connectors/Microsoft365/oauth/authorize?redirectUri=https://x/y")).StatusCode);
        var early = await rte.GetAsync("/api/v1/connectors/Microsoft365/oauth/authorize?redirectUri=https://releaseos.example.com/integrations");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);   // no directory, client or secret yet
        Assert.Equal("Microsoft365OAuthNotConfigured", (await Json(early)).GetProperty("guard").GetString());
        await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback", new { entraTenantId = Tenant, clientId = Client });
        await rte.PutAsJsonAsync("/api/v1/connectors/Microsoft365/writeback/credentials", new { clientSecret = "s3cret-xyz" });
        var ok = await Json(await rte.GetAsync("/api/v1/connectors/Microsoft365/oauth/authorize?redirectUri=https%3A%2F%2Freleaseos.example.com%2Fintegrations"));
        var url = ok.GetProperty("url").GetString()!;
        Assert.StartsWith($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize?", url);
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        Assert.Equal("offline_access Calendars.ReadWrite ChannelMessage.Send", q["scope"]);   // exactly the list the app registration needs
        Assert.Equal(Client, q["client_id"]); Assert.Equal("code", q["response_type"]);
        Assert.DoesNotContain("s3cret", url);
        Assert.Contains("/v2.0/adminconsent?", ok.GetProperty("adminConsentUrl").GetString());
        var state = ok.GetProperty("state").GetString()!;
        // a different person cannot finish the consent someone else started; nothing is stored
        var wrong = await rm.PostAsJsonAsync("/api/v1/connectors/Microsoft365/oauth:exchange", new { code = "c", redirectUri = "https://releaseos.example.com/integrations", state });
        Assert.Equal("Microsoft365OAuthFailed", (await Json(wrong)).GetProperty("guard").GetString());
        var garbage = await rte.PostAsJsonAsync("/api/v1/connectors/Microsoft365/oauth:exchange", new { code = "c", redirectUri = "https://releaseos.example.com/integrations", state = "garbage" });
        Assert.Equal("Microsoft365OAuthFailed", (await Json(garbage)).GetProperty("guard").GetString());
        var missing = await rte.PostAsJsonAsync("/api/v1/connectors/Microsoft365/oauth:exchange", new { code = "", redirectUri = "", state = "" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        Assert.False(JsonDocument.Parse(await (await rte.GetAsync("/api/v1/connectors/Microsoft365/writeback")).Content.ReadAsStringAsync()).RootElement.GetProperty("hasSignIn").GetBoolean());
        Assert.Equal("NotConnected", (await Json(await rte.GetAsync("/api/v1/connectors/Microsoft365/writeback"))).GetProperty("settings").GetProperty("consentStatus").GetString());
    }
}
