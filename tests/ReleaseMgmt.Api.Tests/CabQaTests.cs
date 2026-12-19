using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-182 (D56, D63): the QA of the CAB module as a whole. Two things the per-story tests do not give: (1) the role matrix of EVERY CAB endpoint driven from the routes the host maps
/// (a new CAB route fails <see cref="Every_mapped_CAB_route_has_a_row_in_the_role_matrix"/> until it is classified here), each row run for the four roles with real state, 200 for the roles
/// the policy admits and 403 for the others, 401 signed out; (2) the module off, proved from the same route table: nothing under /cab answers anything but an empty 404, and the live
/// channel stays silent for a real CAB write. Compare with <see cref="EndpointRoleMatrixTests"/>, which holds the policy class of each route.
/// </summary>
public class CabQaTests
{
    private const string W = "2026-12-01T02:00:00Z", W2 = "2026-12-01T04:00:00Z";
    private static readonly string[] AllRoles = [Roles.Viewer, Roles.RTE, Roles.ReleaseManager, Roles.GovernanceOfficer];
    private static readonly string[] Planners = [Roles.RTE, Roles.ReleaseManager];
    private static readonly string[] Deciders = [Roles.RTE, Roles.ReleaseManager, Roles.GovernanceOfficer];   // the CabDecide class of EndpointRoleMatrixTests

    private static readonly HttpMethod Patch = new("PATCH");

    private static async Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(m, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await c.SendAsync(req);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;

    private sealed record World(ApiFactory F, Dictionary<string, HttpClient> By, Dictionary<string, string> Ids, HttpClient Rm) : IDisposable
    {
        public void Dispose() => F.Dispose();
    }

    private static async Task<World> Make(bool enabled)
    {
        var f = new ApiFactory();
        var by = new Dictionary<string, HttpClient>
        {
            [Roles.Viewer] = await As(f, Roles.Viewer, "v@x.com"), [Roles.RTE] = await As(f, Roles.RTE, "rte@x.com"),
            [Roles.ReleaseManager] = await As(f, Roles.ReleaseManager, "rm@x.com"), [Roles.GovernanceOfficer] = await As(f, Roles.GovernanceOfficer, "gov@x.com"),
        };
        var ids = new Dictionary<string, string>
        {
            [Roles.Viewer] = UserId(f, "v@x.com"), [Roles.RTE] = UserId(f, "rte@x.com"), [Roles.ReleaseManager] = UserId(f, "rm@x.com"), [Roles.GovernanceOfficer] = UserId(f, "gov@x.com"),
        };
        if (enabled) (await Send(by[Roles.RTE], HttpMethod.Post, "/api/v1/modules/cab:enable", new { })).EnsureSuccessStatusCode();
        return new World(f, by, ids, by[Roles.ReleaseManager]);
    }

    /// <summary>Fresh rows for one call: a Draft change, a Submitted change requested by the Viewer (so everybody else may decide it), and a Planned meeting chaired by the RM with all four people on the roll and the submitted change on its agenda.</summary>
    private sealed record Scene(JsonElement Draft, JsonElement Submitted, JsonElement Meeting, string AgendaItemId)
    {
        public string C => Id(Draft);
        public string S => Id(Submitted);
        public string M => Id(Meeting);
    }

    private static async Task<JsonElement> NewChange(World w, string title, string? requester = null, HttpClient? by = null) =>
        await Ok(await Send(by ?? w.Rm, HttpMethod.Post, "/api/v1/cab/changes", new { title, changeType = "Normal", rollbackNote = "Redeploy the previous build", plannedStartAt = W, plannedEndAt = W2, requestedByUserId = requester }));

    private static async Task<Scene> Seed(World w)
    {
        var draft = await NewChange(w, "Draft change");
        var sub = await NewChange(w, "Submitted change", w.Ids[Roles.Viewer], w.By[Roles.RTE]);   // raised by the RTE for the Viewer: the RM chairs the meeting, and a chair who raised a change cannot be its only approver (REOS-177)
        sub = await Ok(await Send(w.By[Roles.RTE], HttpMethod.Post, $"/api/v1/cab/changes/{Id(sub)}:submit"));
        var m = await Ok(await Send(w.Rm, HttpMethod.Post, "/api/v1/cab/meetings", new
        {
            title = "Weekly CAB", startsAt = W, endsAt = W2, chairUserId = w.Ids[Roles.ReleaseManager],
            attendeeUserIds = new[] { w.Ids[Roles.Viewer], w.Ids[Roles.RTE], w.Ids[Roles.ReleaseManager], w.Ids[Roles.GovernanceOfficer] },
        }));
        m = await Ok(await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}/agenda", new { changeRequestId = Id(sub) }));
        return new Scene(draft, sub, m, Id(m.GetProperty("agenda")[0]));
    }

    private static async Task<JsonElement> Refresh(World w, string url) => await Ok(await w.Rm.GetAsync(url));

    /// <summary>One row of the matrix: the route as the host maps it, who the policy admits, and a call that exercises it with real rows. A row for a route that needs a state first moves the scene there.</summary>
    private sealed record Row(string Route, string[] Allowed, Func<World, Scene, HttpClient, Task<HttpResponseMessage>> Call, params int[] AcceptedOk);

    private static readonly Row[] Rows =
    [
        new("GET /api/v1/cab/risk-rules", AllRoles, (w, s, c) => c.GetAsync("/api/v1/cab/risk-rules")),
        new("GET /api/v1/cab/conflict-rules", AllRoles, (w, s, c) => c.GetAsync("/api/v1/cab/conflict-rules")),
        new("GET /api/v1/cab/changes", AllRoles, (w, s, c) => c.GetAsync("/api/v1/cab/changes")),
        new("GET /api/v1/cab/changes/{id}", AllRoles, (w, s, c) => c.GetAsync($"/api/v1/cab/changes/{s.C}")),
        new("GET /api/v1/cab/changes/{id}/conflicts", AllRoles, (w, s, c) => c.GetAsync($"/api/v1/cab/changes/{s.C}/conflicts")),
        new("GET /api/v1/cab/calendar", AllRoles, (w, s, c) => c.GetAsync("/api/v1/cab/calendar?from=2026-12-01&to=2026-12-31")),
        new("POST /api/v1/cab/changes", Planners, (w, s, c) => Send(c, HttpMethod.Post, "/api/v1/cab/changes", new { title = "Raised by role", changeType = "Normal", rollbackNote = "Redeploy", plannedStartAt = W, plannedEndAt = W2 })),
        new("PATCH /api/v1/cab/changes/{id}", Planners, (w, s, c) => Send(c, Patch, $"/api/v1/cab/changes/{s.C}", new { title = "Renamed" })),
        new("POST /api/v1/cab/changes/{id}:submit", Planners, (w, s, c) => Send(c, HttpMethod.Post, $"/api/v1/cab/changes/{s.C}:submit")),
        new("POST /api/v1/cab/changes/{id}:cancel", Planners, (w, s, c) => Send(c, HttpMethod.Post, $"/api/v1/cab/changes/{s.C}:cancel")),
        new("POST /api/v1/cab/changes/{id}:implement", Planners, async (w, s, c) =>
        {
            Assert.Equal(HttpStatusCode.OK, (await Send(w.By[Roles.GovernanceOfficer], HttpMethod.Post, $"/api/v1/cab/changes/{s.S}/decisions", new { decision = "Approved", rationale = "Reviewed" })).StatusCode);
            return await Send(c, HttpMethod.Post, $"/api/v1/cab/changes/{s.S}:implement");
        }),
        new("POST /api/v1/cab/changes/{id}:close", Planners, async (w, s, c) =>
        {
            Assert.Equal(HttpStatusCode.OK, (await Send(w.By[Roles.GovernanceOfficer], HttpMethod.Post, $"/api/v1/cab/changes/{s.S}/decisions", new { decision = "Approved", rationale = "Reviewed" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/changes/{s.S}:implement")).StatusCode);
            return await Send(c, HttpMethod.Post, $"/api/v1/cab/changes/{s.S}:close");
        }),
        new("POST /api/v1/cab/changes/{id}/decisions", Deciders, (w, s, c) => Send(c, HttpMethod.Post, $"/api/v1/cab/changes/{s.S}/decisions", new { decision = "Approved", rationale = "Reviewed against the rules" })),
        new("GET /api/v1/cab/meetings", AllRoles, (w, s, c) => c.GetAsync("/api/v1/cab/meetings")),
        new("GET /api/v1/cab/meetings/{id}", AllRoles, (w, s, c) => c.GetAsync($"/api/v1/cab/meetings/{s.M}")),
        new("GET /api/v1/cab/meetings/proposals", AllRoles, (w, s, c) => c.GetAsync($"/api/v1/cab/meetings/proposals?startsAt={W}&endsAt={W2}&repeat=Weekly&occurrences=4")),
        new("GET /api/v1/cab/meetings/{id}/conflicts", AllRoles, (w, s, c) => c.GetAsync($"/api/v1/cab/meetings/{s.M}/conflicts")),
        new("GET /api/v1/cab/meetings/{id}/presence", AllRoles, (w, s, c) => c.GetAsync($"/api/v1/cab/meetings/{s.M}/presence")),
        new("GET /api/v1/cab/meetings/{id}/minutes.pdf", AllRoles, (w, s, c) => c.GetAsync($"/api/v1/cab/meetings/{s.M}/minutes.pdf"), 422),   // 422 ExportLicence where the PDF licence is not set: a readable refusal, not an authorisation one
        new("POST /api/v1/cab/meetings", Planners, (w, s, c) => Send(c, HttpMethod.Post, "/api/v1/cab/meetings", new { title = "Scheduled by role", startsAt = "2026-12-08T02:00:00Z", endsAt = "2026-12-08T03:00:00Z" })),
        new("PATCH /api/v1/cab/meetings/{id}", Planners, (w, s, c) => Send(c, Patch, $"/api/v1/cab/meetings/{s.M}", new { title = "Renamed CAB" })),
        new("POST /api/v1/cab/meetings/{id}:respond", AllRoles, (w, s, c) => Send(c, HttpMethod.Post, $"/api/v1/cab/meetings/{s.M}:respond", new { response = "Accepted" })),
        new("POST /api/v1/cab/meetings/{id}:start", Planners, (w, s, c) => Send(c, HttpMethod.Post, $"/api/v1/cab/meetings/{s.M}:start")),
        new("POST /api/v1/cab/meetings/{id}:complete", Planners, async (w, s, c) =>
        {
            (await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/meetings/{s.M}:start")).EnsureSuccessStatusCode();
            return await Send(c, HttpMethod.Post, $"/api/v1/cab/meetings/{s.M}:complete");
        }),
        new("POST /api/v1/cab/meetings/{id}:cancel", Planners, (w, s, c) => Send(c, HttpMethod.Post, $"/api/v1/cab/meetings/{s.M}:cancel")),
        new("POST /api/v1/cab/meetings/{id}/agenda", Planners, async (w, s, c) =>
        {
            var extra = await Ok(await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/changes/{s.C}:submit"));
            return await Send(c, HttpMethod.Post, $"/api/v1/cab/meetings/{s.M}/agenda", new { changeRequestId = Id(extra) });
        }),
        new("PATCH /api/v1/cab/meetings/{id}/agenda/{itemId}", Planners, (w, s, c) => Send(c, Patch, $"/api/v1/cab/meetings/{s.M}/agenda/{s.AgendaItemId}", new { notes = "Discuss the rollback" })),
        new("POST /api/v1/cab/meetings/{id}/agenda/{itemId}:move", Planners, (w, s, c) => Send(c, HttpMethod.Post, $"/api/v1/cab/meetings/{s.M}/agenda/{s.AgendaItemId}:move", new { position = 1 })),
        new("DELETE /api/v1/cab/meetings/{id}/agenda/{itemId}", Planners, (w, s, c) => Send(c, HttpMethod.Delete, $"/api/v1/cab/meetings/{s.M}/agenda/{s.AgendaItemId}")),
        new("POST /api/v1/cab/meetings/{id}/attendees", Planners, async (w, s, c) =>
        {
            Assert.Equal(HttpStatusCode.OK, (await Send(w.Rm, HttpMethod.Delete, $"/api/v1/cab/meetings/{s.M}/attendees/{w.Ids[Roles.GovernanceOfficer]}")).StatusCode);   // take someone off the roll first
            return await Send(c, HttpMethod.Post, $"/api/v1/cab/meetings/{s.M}/attendees", new { userId = w.Ids[Roles.GovernanceOfficer], role = "Member" });
        }),
        new("PATCH /api/v1/cab/meetings/{id}/attendees/{userId}", Planners, (w, s, c) => Send(c, Patch, $"/api/v1/cab/meetings/{s.M}/attendees/{w.Ids[Roles.GovernanceOfficer]}", new { attendance = "Attended" })),
        new("DELETE /api/v1/cab/meetings/{id}/attendees/{userId}", Planners, (w, s, c) => Send(c, HttpMethod.Delete, $"/api/v1/cab/meetings/{s.M}/attendees/{w.Ids[Roles.GovernanceOfficer]}")),
    ];

    public static IEnumerable<object[]> RowCases() => Rows.Select((r, i) => new object[] { i, r.Route });

    [Theory]
    [MemberData(nameof(RowCases))]
    public async Task Each_CAB_endpoint_admits_exactly_the_roles_its_policy_names_and_signed_out_callers_get_401(int index, string route)
    {
        var row = Rows[index];
        Assert.Equal(route, row.Route);
        using var w = await Make(enabled: true);
        foreach (var role in AllRoles)
        {
            var scene = await Seed(w);
            var r = await row.Call(w, scene, w.By[role]);
            var text = await r.Content.ReadAsStringAsync();
            if (row.Allowed.Contains(role))
                Assert.True(r.IsSuccessStatusCode || row.AcceptedOk.Contains((int)r.StatusCode), $"{route} as {role}: expected 200, got {(int)r.StatusCode} {(text.Length > 200 ? text[..200] : text)}");
            else
                Assert.True(r.StatusCode == HttpStatusCode.Forbidden, $"{route} as {role}: expected 403, got {(int)r.StatusCode} {(text.Length > 200 ? text[..200] : text)}");
        }
        var anon = w.F.CreateClient();
        var s0 = await Seed(w);
        var a = await row.Call(w, s0, anon);
        Assert.True(a.StatusCode == HttpStatusCode.Unauthorized, $"{route} signed out: expected 401, got {(int)a.StatusCode}");
    }

    [SqliteOnlyFact("analytics by design: the CAB metrics come from db/analytics.sql, SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task The_four_analytics_metrics_of_the_module_are_readable_by_every_role_and_a_signed_out_call_gets_401()
    {
        using var w = await Make(enabled: true);
        const string q = "?from=2026-11-01&to=2026-12-31&now=2026-12-01T12:00:00Z";
        foreach (var m in new[] { "M25", "M26", "M27", "M28" })
            foreach (var role in AllRoles)
                Assert.Equal(HttpStatusCode.OK, (await w.By[role].GetAsync($"/api/v1/analytics/{m}{q}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await w.F.CreateClient().GetAsync($"/api/v1/analytics/M25{q}")).StatusCode);
    }

    [Fact]
    public async Task Enabling_and_disabling_the_module_is_for_planners_only_and_a_viewer_or_governance_officer_gets_403()
    {
        using var w = await Make(enabled: false);
        foreach (var role in new[] { Roles.Viewer, Roles.GovernanceOfficer })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(w.By[role], HttpMethod.Post, "/api/v1/modules/cab:enable", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(w.By[role], HttpMethod.Post, "/api/v1/modules/cab:disable", new { })).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await Send(w.By[Roles.ReleaseManager], HttpMethod.Post, "/api/v1/modules/cab:enable", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(w.By[Roles.RTE], HttpMethod.Post, "/api/v1/modules/cab:disable", new { })).StatusCode);
    }

    private static readonly Regex Placeholder = new(@"\{(\w+)(:[^}]*)?\}");

    private static IEnumerable<string> MappedCabRoutes(ApiFactory f) =>
        f.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/api/v1/cab", StringComparison.Ordinal))
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"]).Select(m => $"{m} {e.RoutePattern.RawText}"))
            .Order(StringComparer.Ordinal);

    [Fact]
    public async Task Every_mapped_CAB_route_has_a_row_in_the_role_matrix()
    {
        using var f = new ApiFactory();
        await As(f, Roles.RTE, "rte@x.com");
        var mapped = MappedCabRoutes(f).ToList();
        Assert.True(mapped.Count >= 30, $"expected the CAB routes to be mapped, found {mapped.Count}");
        var listed = Rows.Select(r => r.Route).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(mapped.Where(m => !listed.Contains(m)), []);   // a new CAB route fails here until someone decides who may call it
        Assert.Equal(listed.Where(l => !mapped.Contains(l)), []);   // and a row for a route that is gone is stale
    }

    [Fact]
    public async Task With_the_module_off_no_mapped_CAB_route_answers_anything_but_an_empty_404_for_a_signed_in_planner_and_a_viewer_still_gets_403_where_the_policy_refuses_first()
    {
        using var w = await Make(enabled: false);
        var routes = MappedCabRoutes(w.F).ToList();
        Assert.True(routes.Count >= 30);
        foreach (var route in routes)
        {
            var (method, pattern) = (route.Split(' ')[0], route.Split(' ')[1]);
            var url = Placeholder.Replace(pattern, "x");
            var body = method is "GET" or "DELETE" ? null : new { };
            var r = await Send(w.By[Roles.RTE], new HttpMethod(method), url, body);
            Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{route}: {(int)r.StatusCode} with the module off");
            Assert.Equal("", await r.Content.ReadAsStringAsync());   // the body of a route that does not exist
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(w.F.CreateClient(), new HttpMethod(method), url, body)).StatusCode);   // authorisation is first, so a signed-out probe learns nothing about the module
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(w.By[Roles.Viewer], HttpMethod.Post, "/api/v1/cab/changes", new { })).StatusCode);
        foreach (var url in new[] { "/api/v1/trains", "/api/v1/calendar?from=2026-12-01&to=2026-12-31", "/api/v1/analytics/M1?from=2026-11-01&to=2026-12-31&now=2026-12-01T12:00:00Z", "/api/v1/modules" })
            Assert.Equal(TestProvider.IsPostgres && url.StartsWith("/api/v1/analytics/", StringComparison.Ordinal) ? HttpStatusCode.NotImplemented : HttpStatusCode.OK, (await w.Rm.GetAsync(url)).StatusCode);   // the core is untouched (analytics answers 501 on Postgres by design, REOS-198 step 3)
        Assert.Equal("0", Scalar(w.F, "SELECT (SELECT COUNT(*) FROM ChangeRequests) + (SELECT COUNT(*) FROM CabMeetings)"));
    }

    [Fact]
    public async Task A_real_CAB_write_is_pushed_on_the_live_channel_only_while_the_module_is_on()
    {
        using var w = await Make(enabled: true);
        var events = Channel.CreateUnbounded<string>();
        var login = await w.F.CreateClient().PostAsJsonAsync("/auth/dev-login", new { email = "v@x.com", name = "v", role = "Viewer" });
        login.EnsureSuccessStatusCode();
        var cookie = login.Headers.GetValues("Set-Cookie").First().Split(';')[0];
        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(w.F.Server.BaseAddress, "/hub/trains"), o =>
        {
            o.HttpMessageHandlerFactory = _ => w.F.Server.CreateHandler(); o.Transports = HttpTransportType.LongPolling; o.Headers["Cookie"] = cookie;
        }).Build();
        hub.On<string, int>("CabChanged", (_, _) => events.Writer.TryWrite("CabChanged"));
        await hub.StartAsync();

        async Task<bool> Heard(TimeSpan wait)
        {
            using var cts = new CancellationTokenSource(wait);
            try { await events.Reader.ReadAsync(cts.Token); return true; } catch (OperationCanceledException) { return false; }
        }

        await NewChange(w, "While on");
        Assert.True(await Heard(TimeSpan.FromSeconds(30)), "CabChanged was not pushed with the module on");
        while (events.Reader.TryRead(out _)) { }

        (await Send(w.By[Roles.RTE], HttpMethod.Post, "/api/v1/modules/cab:disable", new { })).EnsureSuccessStatusCode();
        // A CAB service write while the module is off (the routes are 404, so the write goes through the service, as a background or retried path would).
        using (var scope = w.F.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<ReleaseMgmt.Infrastructure.Services.ChangeRequestService>();
            var created = await svc.CreateAsync(new("While off", "Normal", PlannedStartAt: DateTime.Parse(W).ToUniversalTime(), PlannedEndAt: DateTime.Parse(W2).ToUniversalTime(), RollbackNote: "Redeploy"), new ReleaseMgmt.Domain.Services.Actor(w.Ids[Roles.ReleaseManager]));
            Assert.True(created.IsOk, created.ToString());
        }
        Assert.False(await Heard(TimeSpan.FromSeconds(4)), "CabChanged was pushed while the module was off");
    }
}
