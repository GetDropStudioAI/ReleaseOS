using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ReleaseMgmt.Domain.Billing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Billing;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-203 (D57): plans, entitlements and billing over HTTP with the sandbox provider (no real provider is ever called). The price list is public; everything else is Admin and about the caller's own tenant; a refused change is
/// a 422 with a message and the way forward; the provider's webhook is anonymous with a signature as its credential. The rules are in tests/ReleaseMgmt.Infrastructure.Tests/BillingTests.cs.
/// </summary>
public class BillingApiTests
{
    private static ApiFactory Host(bool billing = true) => new(settings: new Dictionary<string, string> { ["Billing:Enabled"] = billing ? "true" : "false", ["Billing:MaintenanceMinutes"] = "1440" });
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string url, object? body = null, int? ifMatch = null)
    {
        using var req = new HttpRequestMessage(m, url) { Content = body is null && m == HttpMethod.Get ? null : JsonContent.Create(body ?? new { }) };
        if (ifMatch is int v) req.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{v}\""));
        return await c.SendAsync(req);
    }

    [Fact]
    public async Task The_price_list_is_public_is_the_configuration_and_names_every_limit_price_and_pack()
    {
        using var f = Host();
        var anonymous = f.CreateClient();
        var r = await anonymous.GetAsync("/api/v1/billing/prices");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var list = await Json(r);
        Assert.Equal(["team", "business", "enterprise"], list.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("key").GetString()!).ToArray());
        var team = list.GetProperty("plans")[0];
        Assert.Equal(1, team.GetProperty("maxWorkspaces").GetInt32()); Assert.Equal(5, team.GetProperty("includedBuilderSeats").GetInt32()); Assert.Equal(600_000, team.GetProperty("annualPriceCents").GetInt64());
        Assert.False(list.GetProperty("plans")[2].GetProperty("selfService").GetBoolean());   // Enterprise is quoted
        Assert.Equal(["cab", "ai"], list.GetProperty("addOns").EnumerateArray().Select(a => a.GetProperty("moduleKey").GetString()!).ToArray());
        Assert.Equal(3, list.GetProperty("creditPacks").GetArrayLength());
        Assert.Equal("USD", list.GetProperty("currency").GetString());
        Assert.Contains("Approvers and viewers are always free", list.GetProperty("notes")[0].GetString());
        Assert.Equal(JsonSerializer.Serialize(f.Services.GetRequiredService<SubscriptionService>().PriceList().Plans.Select(p => p.AnnualPriceCents)), JsonSerializer.Serialize(list.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("annualPriceCents").GetInt64())));
    }

    [Fact]
    public async Task Only_an_administrator_reads_or_changes_billing_and_a_tenant_is_never_named_by_the_request()
    {
        using var f = Host();
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/billing")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(viewer, HttpMethod.Post, "/api/v1/billing/trial", new { planKey = "team" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/v1/billing")).StatusCode);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/billing?tenant=other"); req.Headers.Add("X-Tenant", "other");
        var s = await Json(await rte.SendAsync(req));
        Assert.Equal("default", s.GetProperty("tenantId").GetString());   // the signed-in session decides
    }

    [Fact]
    public async Task A_trial_a_subscription_and_a_limit_with_its_upgrade_path_over_HTTP()
    {
        using var f = Host();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var none = await Json(await rte.GetAsync("/api/v1/billing"));
        Assert.Equal("None", none.GetProperty("phase").GetString()); Assert.True(none.GetProperty("canStartTrial").GetBoolean());

        var trial = await Send(rte, HttpMethod.Post, "/api/v1/billing/trial", new { planKey = "team" });
        Assert.Equal(HttpStatusCode.OK, trial.StatusCode);
        var t = await Json(trial);
        Assert.Equal("Trial", t.GetProperty("phase").GetString());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", t.GetProperty("subscription").GetProperty("trialEndsAt").GetString()!);
        var version = t.GetProperty("subscription").GetProperty("version").GetInt32();

        var stale = await Send(rte, HttpMethod.Post, "/api/v1/billing/subscription", new { planKey = "team", interval = "Annual" }, ifMatch: version + 5);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(version, (await Json(stale)).GetProperty("current").GetProperty("version").GetInt32());
        var paid = await Send(rte, HttpMethod.Post, "/api/v1/billing/subscription", new { planKey = "team", interval = "Annual" }, ifMatch: version);
        Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        var p = await Json(paid);
        Assert.Equal("Active", p.GetProperty("phase").GetString());
        Assert.Equal(600_000, p.GetProperty("invoices")[0].GetProperty("amountCents").GetInt64());

        // the plan includes 1 workspace: a second is a 422 with the limit, the use and the way up (never a 500, never silent)
        var second = await Send(rte, HttpMethod.Post, "/api/v1/workspaces", new { name = "Second", slug = "second" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        var body = await Json(second);
        Assert.Equal("PlanWorkspaceLimit", body.GetProperty("guard").GetString());
        Assert.Contains("includes 1 workspace and 1 is in use", body.GetProperty("message").GetString());
        Assert.Contains("Upgrade to Business", body.GetProperty("message").GetString());
        Assert.Equal("upgrade:business", body.GetProperty("items")[0].GetString());

        var up = await Send(rte, HttpMethod.Post, "/api/v1/billing/subscription:change-plan", new { planKey = "business" }, ifMatch: p.GetProperty("subscription").GetProperty("version").GetInt32());
        Assert.Equal(HttpStatusCode.OK, up.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/workspaces", new { name = "Second", slug = "second" })).StatusCode);
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Subscription' AND Action='Upgrade' AND ActorUserId IS NOT NULL"));
    }

    [Fact]
    public async Task A_builder_seat_limit_is_a_422_viewers_stay_free_and_the_module_endpoint_follows_the_plan()
    {
        using var f = Host();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/billing/subscription", new { planKey = "team", interval = "Monthly", extraBuilderSeats = 0 }, ifMatch: 0)).StatusCode);
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/users", new { email = $"rm{i}@x.com", displayName = $"RM {i}", role = Roles.ReleaseManager })).StatusCode);   // 5 builders with the signed-in RTE
        Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/users", new { email = "viewer@x.com", displayName = "A viewer", role = Roles.Viewer })).StatusCode);
        var full = await Send(rte, HttpMethod.Post, "/api/v1/users", new { email = "rm9@x.com", displayName = "RM 9", role = Roles.RTE });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, full.StatusCode);
        var body = await Json(full);
        Assert.Equal("PlanBuilderSeatLimit", body.GetProperty("guard").GetString());
        Assert.Contains("5 are in use", body.GetProperty("message").GetString()); Assert.Contains("approvers and viewers are free", body.GetProperty("message").GetString());

        var denied = await Send(rte, HttpMethod.Post, "/api/v1/modules/ai:enable", null, ifMatch: 0);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, denied.StatusCode);
        Assert.Equal("ModuleNotEntitled", (await Json(denied)).GetProperty("guard").GetString());
        var add = await Send(rte, HttpMethod.Post, "/api/v1/billing/add-ons/ai:add");
        Assert.Equal(HttpStatusCode.OK, add.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/modules/ai:enable", null, ifMatch: 0)).StatusCode);
    }

    [Fact]
    public async Task With_billing_off_the_screen_still_reads_nothing_can_be_bought_and_modules_stay_allowed()
    {
        using var f = Host(billing: false);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var s = await Json(await rte.GetAsync("/api/v1/billing"));
        Assert.False(s.GetProperty("billingEnabled").GetBoolean());
        var trial = await Send(rte, HttpMethod.Post, "/api/v1/billing/trial", new { planKey = "team" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, trial.StatusCode);
        Assert.Equal("BillingOff", (await Json(trial)).GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/modules/cab:enable", null, ifMatch: 0)).StatusCode);
    }

    [Fact]
    public async Task The_webhook_is_anonymous_checks_the_signature_applies_an_event_once_and_raises_an_alert_for_what_it_refuses()
    {
        using var f = Host();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/billing/subscription", new { planKey = "team", interval = "Annual" }, ifMatch: 0)).StatusCode);
        var provider = f.Services.GetRequiredService<SandboxBillingProvider>();
        var anonymous = f.CreateClient();

        async Task<HttpResponseMessage> Post((IReadOnlyDictionary<string, string> Headers, byte[] Body) e)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/billing/v1/events") { Content = new ByteArrayContent(e.Body) };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            foreach (var (k, v) in e.Headers) req.Headers.Add(k, v);
            return await anonymous.SendAsync(req);
        }

        var queued = provider.TakeEvents();
        Assert.NotEmpty(queued);
        var first = await Post(queued[0]);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("Applied", (await Json(first)).GetProperty("status").GetString());
        var repeat = await Json(await Post(queued[0]));
        Assert.Equal("Ignored", repeat.GetProperty("status").GetString());   // a retry from the provider is a no-op

        var forged = await Post(provider.Sign("evt_forged", BillingEventTypes.SubscriptionCanceled, "sub_sbx_0002", null, key: [9, 9, 9]));
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        Assert.Equal("BillingSignatureInvalid", (await Json(forged)).GetProperty("guard").GetString());
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='AuthFailed' AND IsResolved=0"));

        var stranger = await Post(provider.Sign("evt_stranger", BillingEventTypes.InvoicePaid, "sub_sbx_9999", null));
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='Mismatch' AND IsResolved=0"));

        var cancel = await Post(provider.Sign("evt_cancel", BillingEventTypes.SubscriptionCanceled, Scalar(f, "SELECT ProviderSubscriptionRef FROM TenantSubscriptions"), null));
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Equal("Canceled", (await Json(await rte.GetAsync("/api/v1/billing"))).GetProperty("phase").GetString());
        Assert.Equal(2L, Count(f, "SELECT COUNT(*) FROM BillingEvents"));   // the plan's paid event and the cancellation: nothing is recorded for the repeat, the forged or the unknown

        var big = new HttpRequestMessage(HttpMethod.Post, "/api/billing/v1/events") { Content = new ByteArrayContent(new byte[ReleaseMgmt.Api.Endpoints.BillingEndpoints.MaxEventBytes + 10]) };
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await anonymous.SendAsync(big)).StatusCode);
    }
}
