using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-169 over HTTP. The write-back settings default to OFF and only a planner changes them; switching it on needs an explicit change type and model; a change request is asked for by a person and waits for approval;
/// nothing returns a credential; a CAB approval is readable by every role and no route turns it into a gate decision. The write path itself is proved against the recorded fake ServiceNow in the Infrastructure tests.
/// </summary>
public class ServiceNowWritebackApiTests
{
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));
    private static readonly string Model = new('a', 32);

    [Fact]
    public async Task The_settings_default_to_off_and_only_a_planner_changes_them()
    {
        using var f = new ApiFactory(settings: new Dictionary<string, string> { ["Sync:Enabled"] = "false" });
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var start = await Json(await viewer.GetAsync("/api/v1/connectors/ServiceNow/writeback"));
        Assert.False(start.GetProperty("settings").GetProperty("writeEnabled").GetBoolean());
        Assert.True(start.GetProperty("settings").GetProperty("requireApproval").GetBoolean());
        Assert.False(start.GetProperty("hasWriteCredentials").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback", new { writeEnabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await gov.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback", new { writeEnabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/v1/connectors/ServiceNow/writeback")).StatusCode);

        // on, but with no change model: refused with the reason, nothing saved as on
        var none = await rte.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback", new { writeEnabled = true });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, none.StatusCode);
        Assert.Equal("ServiceNowModelRequired", (await Json(none)).GetProperty("guard").GetString());
        var bad = await rte.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback", new { changeModel = "nope" });
        Assert.Equal("ServiceNowSettingsInvalid", (await Json(bad)).GetProperty("guard").GetString());
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM ServiceNowWritebackSettings WHERE WriteEnabled=1"));

        var on = await rte.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback", new { writeEnabled = true, changeType = "normal", changeModel = Model, cabGateName = "CAB" });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        var s = await Json(on);
        Assert.True(s.GetProperty("writeEnabled").GetBoolean());
        Assert.True(s.GetProperty("requireApproval").GetBoolean());   // approval stays required unless asked otherwise
        Assert.Equal(Model, s.GetProperty("changeModel").GetString());
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ServiceNowWritebackSettings' AND Action='Create'"));
        var stale = new HttpRequestMessage(HttpMethod.Put, "/api/v1/connectors/ServiceNow/writeback") { Content = JsonContent.Create(new { requireApproval = false }) };
        stale.Headers.TryAddWithoutValidation("If-Match", "99");
        Assert.Equal(HttpStatusCode.Conflict, (await rte.SendAsync(stale)).StatusCode);
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM ServiceNowChanges"));
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/v1/servicenow-changes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/servicenow-changes:approve", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/servicenow-changes:request", new { trainId = "t1" })).StatusCode);
    }

    [Fact]
    public async Task A_change_request_is_asked_for_by_a_person_and_waits_for_approval_and_a_CAB_view_is_open_to_every_role()
    {
        using var f = new ApiFactory(settings: new Dictionary<string, string> { ["Sync:Enabled"] = "false" });
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        SeedTrain(f, UserId(f, "rte@x.com"), UserId(f, "rte@x.com"));

        var off = await rte.PostAsJsonAsync("/api/v1/servicenow-changes:request", new { trainId = "t1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, off.StatusCode);   // write-back is off
        Assert.Equal("ServiceNowWritebackOff", (await Json(off)).GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await rte.PostAsJsonAsync("/api/v1/servicenow-changes:approve", new { })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback", new { writeEnabled = true, changeType = "normal", changeModel = Model })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await rte.PostAsJsonAsync("/api/v1/servicenow-changes:request", new { })).StatusCode);   // no release chosen
        var asked = await rte.PostAsJsonAsync("/api/v1/servicenow-changes:request", new { trainId = "t1" });
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        var row = await Json(asked);
        Assert.Equal("Pending", row.GetProperty("status").GetString());
        Assert.Equal("Create", row.GetProperty("operation").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await rte.PostAsJsonAsync("/api/v1/servicenow-changes:request", new { trainId = "t1" })).StatusCode);   // one per release
        Assert.Equal(HttpStatusCode.NotFound, (await rte.PostAsJsonAsync("/api/v1/servicenow-changes:request", new { trainId = "nope" })).StatusCode);

        var list = await Json(await viewer.GetAsync("/api/v1/servicenow-changes?status=Pending"));
        Assert.Equal(1, list.GetArrayLength());

        var view = await Json(await viewer.GetAsync("/api/v1/trains/t1/servicenow"));
        Assert.Equal("Pending", view.GetProperty("change").GetProperty("status").GetString());
        Assert.Equal(0, view.GetProperty("observations").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync("/api/v1/trains/nope/servicenow")).StatusCode);

        var approved = await Json(await rte.PostAsJsonAsync("/api/v1/servicenow-changes:approve", new { }));
        Assert.Equal(1, approved.GetInt32());
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ServiceNowChange' AND Action='Approved'"));
    }

    [Fact]
    public async Task The_client_secret_is_write_only_and_never_returned_or_stored_in_the_database()
    {
        using var f = new ApiFactory();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await rte.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback/credentials", new { clientId = "", clientSecret = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback/credentials", new { clientId = "c", clientSecret = "s3cret-xyz" })).StatusCode);
        var put = await rte.PutAsJsonAsync("/api/v1/connectors/ServiceNow/writeback/credentials", new { clientId = "client-1", clientSecret = "s3cret-xyz-never-shown" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.DoesNotContain("s3cret", await put.Content.ReadAsStringAsync());
        var get = await rte.GetAsync("/api/v1/connectors/ServiceNow/writeback");
        var text = await get.Content.ReadAsStringAsync();
        Assert.DoesNotContain("s3cret", text); Assert.DoesNotContain("client-1", text);
        Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("hasWriteCredentials").GetBoolean());
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE AfterJson LIKE '%s3cret%' OR BeforeJson LIKE '%s3cret%'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ConnectorCredentials' AND EntityId='ServiceNowWrite' AND Action='Set'"));
        Assert.Equal(HttpStatusCode.OK, (await rte.DeleteAsync("/api/v1/connectors/ServiceNow/writeback/credentials")).StatusCode);
        Assert.False(JsonDocument.Parse(await (await rte.GetAsync("/api/v1/connectors/ServiceNow/writeback")).Content.ReadAsStringAsync()).RootElement.GetProperty("hasWriteCredentials").GetBoolean());
    }

    [Fact]
    public async Task A_run_with_write_back_off_sends_and_queues_nothing()
    {
        using var f = new ApiFactory(settings: new Dictionary<string, string> { ["Sync:Enabled"] = "false" });
        var rte = await As(f, Roles.RTE, "rte@x.com");
        SeedTrain(f, UserId(f, "rte@x.com"), UserId(f, "rte@x.com"));
        var r = await rte.PostAsync("/api/v1/connectors/ServiceNow/writeback:run", null);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = await Json(r);
        Assert.Equal(0, j.GetProperty("reconcile").GetProperty("queued").GetInt32());
        Assert.Equal(0, j.GetProperty("apply").GetProperty("applied").GetInt32());
        Assert.Equal(0, j.GetProperty("cabObserved").GetInt32());
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM ServiceNowChanges"));
    }
}
