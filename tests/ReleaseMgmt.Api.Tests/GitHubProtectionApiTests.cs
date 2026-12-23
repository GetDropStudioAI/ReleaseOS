using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.GitHub.Protection;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>A recorded GitHub (never the live one): remembers every answer ReleaseOS sends and fails on demand with the class of failure the real client maps GitHub's errors to.</summary>
public sealed class FakeGitHubProtectionApi : IGitHubProtectionApi
{
    public ConcurrentQueue<(long AppId, long InstallationId, string Repository, long RunId, string Environment, bool Approved, string Comment)> Reviews { get; } = new();
    public GitHubProtectionAppInfo App { get; set; } = new(777, "releaseos-gate", new Dictionary<string, string> { ["metadata"] = "read", ["deployments"] = "write" }, ["deployment_protection_rule"]);
    public ConnectorException? FailAuth { get; set; }
    /// <summary>When set, the next answers throw it (<see cref="FailCount"/> times).</summary>
    public ConnectorException? FailReview { get; set; }
    public int FailCount { get; set; }
    public Task<GitHubProtectionAppInfo> GetAppAsync(long appId, string privateKeyPem, CancellationToken ct) => FailAuth is { } e ? throw e : Task.FromResult(App);
    public Task ReviewAsync(long appId, string privateKeyPem, long installationId, string repository, long runId, string environmentName, bool approved, string comment, CancellationToken ct)
    {
        if (FailReview is { } e && FailCount-- > 0) throw e;
        Reviews.Enqueue((appId, installationId, repository, runId, environmentName, approved, comment));
        return Task.CompletedTask;
    }
}

/// <summary>
/// REOS-171 end to end through the real host against a recorded fake GitHub (no network): with the module off everything answers 404; the credentials are only ever in the secret store; a request is verified (signature) and
/// de-duplicated; a deployment is HELD until the linked gate is Certified (and approved by the pass, with a comment that links back), REJECTED with a readable reason when the gate Failed, when no release is linked or when no rule matches;
/// every decision is audited; and the whole flow never writes a gate.
/// </summary>
public class GitHubProtectionApiTests
{
    private const string Secret = "CANARYwebhooksecret0123456789", Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Base = "https://reos.example.test";
    private static readonly string Pem = RSA.Create(2048).ExportRSAPrivateKeyPem();
    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));

    private static async Task<JsonElement> Ok(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    private static async Task<string> Guard(HttpResponseMessage r, HttpStatusCode status = HttpStatusCode.UnprocessableEntity)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"{(int)r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("guard").GetString()!;
    }

    private sealed record World(ApiFactory F, FakeGitHubProtectionApi Gh, HttpClient Rte, HttpClient Viewer, HttpClient Gov, string AppId, string RepoId, FakeTimeProvider Clock) : IDisposable
    {
        public void Dispose() => F.Dispose();
        public string RteId => UserId(F, "rte@x.com");
        public string SecretsDir => Path.Combine(Path.GetDirectoryName(F.DbPath)!, "secrets");
        public string HookUrl => $"/api/github-protection/v1/{AppId}";
    }

    /// <summary>Train t1 (R26.10, gate "Code Freeze" Pending), a linked repository acme/shop with a manifest ending at v4.5.0, the module on, the App connected and (unless told otherwise) enabled and with a rule for the production environment.</summary>
    private static async Task<World> Make(bool module = true, bool enable = true, bool rule = true)
    {
        var fake = new FakeGitHubProtectionApi();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-22T12:00:00Z"));
        var f = new ApiFactory(settings: new Dictionary<string, string> { ["App:PublicBaseUrl"] = Base })
        { Clock = clock, ConfigureServices = s => { s.RemoveAll<IGitHubProtectionApi>(); s.AddSingleton<IGitHubProtectionApi>(fake); } };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        SeedTrain(f, UserId(f, "rte@x.com"), UserId(f, "gov@x.com"));
        Sql(f, $@"
            INSERT INTO GitHubInstallations(Id,InstallationId,AppId,AccountLogin,GrantedPermissions,CreatedByUserId,CreatedAt) VALUES('gi1',1001,55,'acme','{{""metadata"":""read""}}','{UserId(f, "rte@x.com")}','2026-10-01T00:00:00Z');
            INSERT INTO GitHubRepositories(Id,InstallationRowId,FullName,CreatedByUserId,CreatedAt) VALUES('gr1','gi1','acme/shop','{UserId(f, "rte@x.com")}','2026-10-01T00:00:00Z');
            INSERT INTO GitHubManifests(Id,ReleaseTrainId,RepositoryId,FromTag,ToTag,FromSha,ToSha,CommitCount,PullRequestCount,BuiltByUserId,BuiltAt) VALUES('gm1','t1','gr1','v4.4.0','v4.5.0','{new string('b', 40)}','{Sha}',3,2,'{UserId(f, "rte@x.com")}','2026-10-02T00:00:00Z');");
        if (module) await Ok(await rte.PostAsync("/api/v1/modules/deployment-gate:enable", null));
        var appId = "";
        if (module)
        {
            var c = await Ok(await rte.PutAsJsonAsync("/api/v1/github-protection/credentials", new { appId = 777, privateKey = Pem, webhookSecret = Secret }));
            appId = Id(c);
            if (enable) await Ok(await rte.PostAsync($"/api/v1/github-protection/apps/{appId}:enable", null));
            if (rule) await Ok(await rte.PostAsJsonAsync("/api/v1/github-protection/rules", new { repositoryId = "gr1", environmentName = "production", gateName = "Code Freeze" }));
        }
        return new World(f, fake, rte, viewer, gov, appId, "gr1", clock);
    }

    private static string Body(string repo = "acme/shop", string env = "production", string? @ref = "v4.5.0", string sha = Sha, long deployment = 501, long run = 9_000_000_001, string action = "requested") => JsonSerializer.Serialize(new
    {
        action, environment = env, @event = "push", deployment_callback_url = $"https://api.github.com/repos/{repo}/actions/runs/{run}/deployment_protection_rule",
        deployment = new { id = deployment, @ref, sha, environment = env }, repository = new { full_name = repo }, installation = new { id = 1001 },
    });

    private static async Task<HttpResponseMessage> Deliver(World w, string body, string delivery = "d-0001", string evt = "deployment_protection_rule", string? secret = Secret, bool sign = true, string? url = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url ?? w.HookUrl) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("X-GitHub-Event", evt);
        req.Headers.TryAddWithoutValidation("X-GitHub-Delivery", delivery);
        if (sign) req.Headers.TryAddWithoutValidation("X-Hub-Signature-256", GitHubWebhookSignature.Compute(secret ?? Secret, Encoding.UTF8.GetBytes(body)));
        return await Anonymous(w).SendAsync(req);   // the receiver is anonymous: no cookie, no token
    }

    private static HttpClient Anonymous(World w) => w.F.CreateClient();

    private static void StartGate(World w) => Sql(w.F, $"UPDATE StageGates SET Status='InProgress' WHERE Id='g1'");
    private static void CertifyGate(World w)
    {
        Sql(w.F, $"UPDATE ChecklistTasks SET IsCompleted=1,CompletedAt='2026-10-22T10:00:00Z',CompletedByUserId='{w.RteId}',LastChangedByUserId='{w.RteId}' WHERE Id='k1'");
        StartGate(w);
        Sql(w.F, $"UPDATE StageGates SET Status='Certified',CertifiedByUserId='{w.RteId}',CertifiedAt='2026-10-22T17:05:00Z',LastChangedByUserId='{w.RteId}',LastChangedAt='2026-10-22T17:05:00Z' WHERE Id='g1'");
    }
    private static string GateRow(World w) => Scalar(w.F, "SELECT Status || '/' || Version || '/' || coalesce(LastChangedAt,'') FROM StageGates WHERE Id='g1'");
    private static string StateOf(World w, string delivery) => Scalar(w.F, $"SELECT State FROM GitHubProtectionDecisions WHERE DeliveryId='{delivery}'");

    // ---- the module ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_the_module_off_every_route_and_the_receiver_answer_404_as_if_they_did_not_exist()
    {
        using var w = await Make(module: false);
        foreach (var (m, u) in new[] { (HttpMethod.Get, "/api/v1/github-protection"), (HttpMethod.Get, "/api/v1/github-protection/decisions"), (HttpMethod.Put, "/api/v1/github-protection/credentials"), (HttpMethod.Post, "/api/v1/github-protection/rules"), (HttpMethod.Post, "/api/v1/github-protection:check") })
        {
            var r = await w.Rte.SendAsync(new HttpRequestMessage(m, u) { Content = JsonContent.Create(new { }) });
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.Equal("", await r.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Deliver(w, Body(), url: "/api/github-protection/v1/anything")).StatusCode);
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionApps"));
    }

    [Fact]
    public async Task Turning_the_module_off_again_makes_the_receiver_404_and_keeps_every_decision()
    {
        using var w = await Make();
        Assert.Equal(HttpStatusCode.OK, (await Deliver(w, Body())).StatusCode);
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
        await Ok(await w.Rte.PostAsync("/api/v1/modules/deployment-gate:disable", null));
        Assert.Equal(HttpStatusCode.NotFound, (await Deliver(w, Body(), delivery: "d-0002")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Rte.GetAsync("/api/v1/github-protection")).StatusCode);
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
    }

    // ---- connecting ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_administrators_connect_and_everyone_signed_in_reads_the_decisions_and_no_answer_carries_the_key_or_the_secret()
    {
        using var w = await Make(rule: false);
        foreach (var c in new[] { w.Viewer, w.Gov })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("/api/v1/github-protection/credentials", new { appId = 777, privateKey = Pem, webhookSecret = Secret })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/v1/github-protection")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/v1/github-protection/rules", new { repositoryId = "gr1", environmentName = "x", gateName = "y" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/github-protection/decisions")).StatusCode);   // the audit trail is open to every role
        }
        var state = await (await w.Rte.GetAsync("/api/v1/github-protection")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("CANARY", state); Assert.DoesNotContain("BEGIN", state);
        Assert.True(JsonDocument.Parse(state).RootElement.GetProperty("app").GetProperty("credentialsStored").GetBoolean());
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE AfterJson LIKE '%CANARY%' OR AfterJson LIKE '%BEGIN%' OR BeforeJson LIKE '%CANARY%'"));
        Assert.True(Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionApp' AND Action='Connect'") == 1);
        var files = Directory.GetFiles(w.SecretsDir, "*", SearchOption.AllDirectories).Where(p => p.Contains("github-protection")).ToList();
        Assert.Single(files);
        Assert.DoesNotContain("CANARY", File.ReadAllText(files[0]));   // sealed with the tenant's key, never plain
        // the database is open (SQLite holds it on Windows), so read it shared; the WAL file is where a recent write would be
        Assert.False(w.F.DatabaseHolds("CANARYwebhooksecret"), "the secret is in the database");
    }

    [Fact]
    public async Task An_App_with_more_permission_than_Deployments_write_or_without_the_event_or_with_another_id_is_refused_and_nothing_is_stored()
    {
        using var w = await Make(module: false);
        await Ok(await w.Rte.PostAsync("/api/v1/modules/deployment-gate:enable", null));
        async Task<(string Guard, string Message)> Try(GitHubProtectionAppInfo info, long id = 777)
        {
            w.Gh.App = info;
            var r = await w.Rte.PutAsJsonAsync("/api/v1/github-protection/credentials", new { appId = id, privateKey = Pem, webhookSecret = Secret });
            var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            return (doc.GetProperty("guard").GetString()!, doc.GetProperty("message").GetString()!);
        }
        var (g, m) = await Try(new(777, "x", new Dictionary<string, string> { ["metadata"] = "read", ["deployments"] = "write", ["contents"] = "write" }, ["deployment_protection_rule"]));
        Assert.Equal("GitHubProtectionCredentialsInvalid", g); Assert.Contains("contents: write", m);
        (_, m) = await Try(new(777, "x", new Dictionary<string, string> { ["metadata"] = "read", ["administration"] = "read", ["deployments"] = "write" }, ["deployment_protection_rule"]));
        Assert.Contains("administration: read", m);
        (_, m) = await Try(new(777, "x", new Dictionary<string, string> { ["metadata"] = "read", ["deployments"] = "read" }, ["deployment_protection_rule"]));
        Assert.Contains("deployments: read", m);
        (_, m) = await Try(new(777, "x", new Dictionary<string, string> { ["metadata"] = "read" }, ["deployment_protection_rule"]));
        Assert.Contains("Deployments (write)", m);
        (_, m) = await Try(new(777, "x", new Dictionary<string, string> { ["metadata"] = "read", ["deployments"] = "write" }, ["push"]));
        Assert.Contains("deployment protection rule event", m);
        (_, m) = await Try(new(888, "x", new Dictionary<string, string> { ["deployments"] = "write" }, ["deployment_protection_rule"]));
        Assert.Contains("another GitHub App", m);
        w.Gh.App = new(777, "x", new Dictionary<string, string> { ["deployments"] = "write" }, ["deployment_protection_rule"]);
        w.Gh.FailAuth = new ConnectorException(ConnectorErrorKind.Auth, "GitHub refused the App's credentials");
        (_, m) = await Try(w.Gh.App);
        Assert.Contains("refused", m);
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionApps"));
        Assert.False(Directory.Exists(w.SecretsDir) && Directory.GetFiles(w.SecretsDir, "*", SearchOption.AllDirectories).Any(p => p.Contains("github-protection")), "no credentials were kept");
        foreach (var bad in new object[] { new { appId = 0, privateKey = Pem, webhookSecret = Secret }, new { appId = 777, privateKey = "not a key", webhookSecret = Secret }, new { appId = 777, privateKey = Pem, webhookSecret = "short" } })
            Assert.Equal("GitHubProtectionCredentialsInvalid", await Guard(await w.Rte.PutAsJsonAsync("/api/v1/github-protection/credentials", bad)));
    }

    [Fact]
    public async Task A_new_App_starts_Disabled_and_a_Disabled_App_decides_nothing_and_records_nothing_but_answers_a_signed_ping()
    {
        using var w = await Make(enable: false, rule: false);
        Assert.Equal("Disabled", Scalar(w.F, "SELECT Status FROM GitHubProtectionApps"));
        var ping = await Deliver(w, "{\"zen\":\"x\"}", evt: "ping");
        Assert.Equal(HttpStatusCode.OK, ping.StatusCode);
        Assert.Contains("pong", await ping.Content.ReadAsStringAsync());
        var r = await Deliver(w, Body());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("disabled", await r.Content.ReadAsStringAsync());
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
        Assert.Empty(w.Gh.Reviews);
    }

    // ---- the receiver -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_missing_or_wrong_signature_is_401_with_one_answer_and_records_no_decision_and_an_unknown_App_is_404()
    {
        using var w = await Make();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Deliver(w, Body(), sign: false)).StatusCode);
        var wrong = await Deliver(w, Body(), secret: "some-other-secret-0123456789");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("GitHubProtectionSignatureInvalid", JsonDocument.Parse(await wrong.Content.ReadAsStringAsync()).RootElement.GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await Deliver(w, Body(), url: "/api/github-protection/v1/00000000-0000-0000-0000-000000000000")).StatusCode);
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
        Assert.Empty(w.Gh.Reviews);
        Assert.True(Count(w.F, "SELECT COUNT(*) FROM SyncAlerts WHERE ErrorMessage LIKE '%signature%'") >= 1, "a forged request raises an alert (never silent)");
        Assert.True(Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionApp' AND Action='Rejected'") >= 1);
        // the same body signed correctly passes: the refusal was about the signature alone
        Assert.Equal(HttpStatusCode.OK, (await Deliver(w, Body())).StatusCode);
    }

    [Fact]
    public async Task A_signature_is_for_one_body_only_so_a_captured_signature_cannot_carry_another_request_and_a_replay_cannot_change_a_rejection()
    {
        using var w = await Make();
        // REOS-171 review: a signature taken from one body, sent with another (a different deployment), is refused and decides nothing
        var signedBody = Body(deployment: 501);
        using var req = new HttpRequestMessage(HttpMethod.Post, w.HookUrl) { Content = new StringContent(Body(deployment: 502), Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("X-GitHub-Event", "deployment_protection_rule");
        req.Headers.TryAddWithoutValidation("X-GitHub-Delivery", "d-tamper");
        req.Headers.TryAddWithoutValidation("X-Hub-Signature-256", GitHubWebhookSignature.Compute(Secret, Encoding.UTF8.GetBytes(signedBody)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Anonymous(w).SendAsync(req)).StatusCode);
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
        Assert.Empty(w.Gh.Reviews);
        // a rejection stays a rejection when the same delivery is replayed after the gate was later certified: the repeat answers with the recorded state and sends nothing
        StartGate(w);
        Sql(w.F, "UPDATE StageGates SET Status='Failed',LastChangedAt='2026-10-22T11:00:00Z' WHERE Id='g1'");
        var first = await Ok(await Deliver(w, Body(), delivery: "d-fail"));
        Assert.Equal("rejected", first.GetProperty("status").GetString());
        Assert.Single(w.Gh.Reviews);
        var replay = await Ok(await Deliver(w, Body(), delivery: "d-fail"));
        Assert.Equal("duplicate", replay.GetProperty("status").GetString());
        Assert.Single(w.Gh.Reviews);
        Assert.Equal("Rejected", StateOf(w, "d-fail"));
    }

    [Fact]
    public async Task A_body_that_is_not_a_request_for_a_decision_is_400_and_other_events_and_actions_are_ignored()
    {
        using var w = await Make();
        Assert.Equal(HttpStatusCode.BadRequest, (await Deliver(w, "[1]")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Deliver(w, "not json")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Deliver(w, Body(repo: "acme/shop").Replace("/actions/runs/", "/pulls/"))).StatusCode);   // not a deployment protection callback address
        Assert.Equal(HttpStatusCode.BadRequest, (await Deliver(w, Body().Replace("\"acme/shop\"", "\"acme/other\""))).StatusCode);   // the callback names another repository
        Assert.Equal(HttpStatusCode.OK, (await Deliver(w, Body(), evt: "push")).StatusCode);
        Assert.Contains("ignored", await (await Deliver(w, Body(action: "approved"), delivery: "d-0009")).Content.ReadAsStringAsync());
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
    }

    // ---- held, approved, rejected -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_deployment_is_held_until_the_gate_is_Certified_then_approved_with_a_comment_that_links_back_and_the_gate_is_never_written()
    {
        using var w = await Make();
        var gateBefore = GateRow(w);
        var held = await Ok(await Deliver(w, Body()));
        Assert.Equal("held", held.GetProperty("status").GetString());
        Assert.Empty(w.Gh.Reviews);   // nothing is sent while it is held
        Assert.Equal("Held", StateOf(w, "d-0001"));
        Assert.Contains("Waiting for gate \"Code Freeze\"", Scalar(w.F, "SELECT Reason FROM GitHubProtectionDecisions"));

        // the pass while the gate is still Pending changes nothing and writes no new version
        var first = await Ok(await w.Rte.PostAsync("/api/v1/github-protection:check", null));
        Assert.Equal(1, first.GetProperty("rechecked").GetInt32()); Assert.Equal(0, first.GetProperty("decided").GetInt32());
        Assert.Equal(1, Count(w.F, "SELECT Version FROM GitHubProtectionDecisions"));
        StartGate(w);
        await Ok(await w.Rte.PostAsync("/api/v1/github-protection:check", null));
        Assert.Equal("Held", StateOf(w, "d-0001"));
        Assert.Contains("in progress", Scalar(w.F, "SELECT Reason FROM GitHubProtectionDecisions"));
        Assert.Empty(w.Gh.Reviews);

        CertifyGate(w);   // a person certifies it through the lifecycle rules
        var certifiedRow = GateRow(w);
        var gateAudits = Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType IN ('StageGate','Gate')");
        var pass = await Ok(await w.Rte.PostAsync("/api/v1/github-protection:check", null));
        Assert.Equal(1, pass.GetProperty("decided").GetInt32()); Assert.Equal(1, pass.GetProperty("delivered").GetInt32());
        Assert.Equal("Approved", StateOf(w, "d-0001"));
        var review = Assert.Single(w.Gh.Reviews);
        Assert.True(review.Approved);
        Assert.Equal((777L, 1001L, "acme/shop", 9_000_000_001L, "production"), (review.AppId, review.InstallationId, review.Repository, review.RunId, review.Environment));
        Assert.Contains("approved", review.Comment, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("R26.10", review.Comment);
        Assert.Contains($"{Base}/trains/t1", review.Comment);   // the link back
        Assert.Equal("Sent", Scalar(w.F, "SELECT CallbackStatus FROM GitHubProtectionDecisions"));
        // read-only on gates: the only change to the gate is the person's own certification
        Assert.Equal(certifiedRow, GateRow(w));
        Assert.NotEqual(gateBefore, certifiedRow);
        Assert.Equal(gateAudits, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType IN ('StageGate','Gate')"));   // the person's certification wrote its own rows; the protection flow added none
        // decisions are audited, filed under the release, by the system
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionDecision' AND Action='Hold' AND ReleaseTrainId='t1' AND ActorUserId IS NULL"));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionDecision' AND Action='Approve' AND ReleaseTrainId='t1' AND ActorUserId IS NULL"));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionDecision' AND Action='Delivered'"));
        // another pass answers nothing twice
        await Ok(await w.Rte.PostAsync("/api/v1/github-protection:check", null));
        Assert.Single(w.Gh.Reviews);
    }

    [Fact]
    public async Task A_deployment_whose_gate_is_already_Certified_is_approved_at_once_and_one_whose_gate_Failed_is_rejected_with_the_reason()
    {
        using var w = await Make();
        CertifyGate(w);
        var ok = await Ok(await Deliver(w, Body(), delivery: "d-ok"));
        Assert.Equal("approved", ok.GetProperty("status").GetString());
        Assert.True(Assert.Single(w.Gh.Reviews).Approved);

        using var v = await Make();
        StartGate(v);
        Sql(v.F, $"UPDATE StageGates SET Status='Failed',LastChangedByUserId='{v.RteId}',LastChangedAt='2026-10-22T17:05:00Z' WHERE Id='g1'");
        var failed = await Ok(await Deliver(v, Body(), delivery: "d-bad"));
        Assert.Equal("rejected", failed.GetProperty("status").GetString());
        var review = Assert.Single(v.Gh.Reviews);
        Assert.False(review.Approved);
        Assert.Contains("Failed", review.Comment);
        Assert.Contains("\"Code Freeze\"", review.Comment);
        Assert.Contains("rejected", review.Comment, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Rejected", StateOf(v, "d-bad"));
        Assert.Equal(1, Count(v.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionDecision' AND Action='Reject'"));
    }

    [Fact]
    public async Task A_deployment_that_cannot_be_placed_or_has_no_rule_is_rejected_with_a_readable_reason()
    {
        using var w = await Make();
        await Ok(await Deliver(w, Body(@ref: "v9.9.9", sha: new string('c', 40)), delivery: "d-norel"));
        Assert.Contains("No release in ReleaseOS is linked", Scalar(w.F, "SELECT Reason FROM GitHubProtectionDecisions WHERE DeliveryId='d-norel'"));
        await Ok(await Deliver(w, Body(env: "staging"), delivery: "d-norule"));
        Assert.Contains("no active protection rule for environment \"staging\"", Scalar(w.F, "SELECT Reason FROM GitHubProtectionDecisions WHERE DeliveryId='d-norule'"));
        await Ok(await Deliver(w, Body(repo: "acme/other"), delivery: "d-norepo"));
        Assert.Equal("Rejected", StateOf(w, "d-norepo"));
        Assert.Equal(3, w.Gh.Reviews.Count(r => !r.Approved));
        // the commit alone finds the release when the ref is a branch
        Sql(w.F, "UPDATE StageGates SET GateName='Other' WHERE Id='g1'");
        await Ok(await Deliver(w, Body(@ref: "main"), delivery: "d-nogate"));
        Assert.Contains("has no gate named \"Code Freeze\"", Scalar(w.F, "SELECT Reason FROM GitHubProtectionDecisions WHERE DeliveryId='d-nogate'"));
        // an aborted release is not approved even with a Certified gate
        Sql(w.F, "UPDATE StageGates SET GateName='Code Freeze' WHERE Id='g1'");
        CertifyGate(w);
        Sql(w.F, "UPDATE ReleaseTrains SET ArchivedAt='2026-10-23T00:00:00Z' WHERE Id='t1'");
        await Ok(await Deliver(w, Body(), delivery: "d-archived"));
        Assert.Contains("No release in ReleaseOS is linked", Scalar(w.F, "SELECT Reason FROM GitHubProtectionDecisions WHERE DeliveryId='d-archived'"));
    }

    // ---- REOS-237 (INTEG-01): the commit decides, a name alone never approves ----------------------------------------------------------------

    [Fact]
    public async Task A_deployment_of_the_certified_commit_is_approved_and_the_record_the_audit_row_and_the_comment_say_the_commit_matched()
    {
        using var w = await Make();
        CertifyGate(w);
        await Ok(await Deliver(w, Body(), delivery: "d-match"));
        Assert.Equal("Approved", StateOf(w, "d-match"));
        var review = Assert.Single(w.Gh.Reviews);
        Assert.True(review.Approved);
        Assert.Contains($"Commit {Sha[..7]} is the commit in the release manifest", review.Comment);
        Assert.Contains($"Commit {Sha[..7]}", Scalar(w.F, "SELECT Reason FROM GitHubProtectionDecisions WHERE DeliveryId='d-match'"));
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionDecision' AND Action='Approve' AND AfterJson LIKE '%{Sha}%' AND AfterJson LIKE '%is the commit in the release manifest%'"));
        // a branch run of the same commit (the ref is a branch name) is the same commit and is approved too
        await Ok(await Deliver(w, Body(@ref: "main", deployment: 502, run: 9_000_000_002), delivery: "d-branch"));
        Assert.Equal("Approved", StateOf(w, "d-branch"));
    }

    [Theory]
    [InlineData("v4.5.0")]          // the tag was moved to another commit
    [InlineData("refs/tags/v4.5.0")]
    public async Task A_deployment_whose_ref_names_the_certified_tag_but_whose_commit_differs_is_rejected_with_the_reason_even_when_the_gate_is_Certified(string reference)
    {
        using var w = await Make();
        CertifyGate(w);
        var other = new string('c', 40);
        var r = await Ok(await Deliver(w, Body(@ref: reference, sha: other), delivery: "d-moved"));
        Assert.Equal("rejected", r.GetProperty("status").GetString());
        Assert.Equal("Rejected", StateOf(w, "d-moved"));
        var review = Assert.Single(w.Gh.Reviews);
        Assert.False(review.Approved);
        Assert.Contains($"commit {other[..7]}", review.Comment);
        Assert.Contains($"certified commit {Sha[..7]}", review.Comment);
        Assert.Contains("different commit", Scalar(w.F, "SELECT Reason FROM GitHubProtectionDecisions WHERE DeliveryId='d-moved'"));
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionDecision' AND Action='Reject' AND AfterJson LIKE '%{other}%' AND AfterJson LIKE '%{Sha[..7]}%'"));
    }

    [Fact]
    public async Task A_deployment_with_no_commit_SHA_fails_closed_and_a_tag_or_branch_name_alone_never_approves()
    {
        using var w = await Make();
        CertifyGate(w);
        foreach (var (reference, delivery, id) in new[] { ("v4.5.0", "d-nosha-tag", 601L), ("main", "d-nosha-branch", 602L), (Sha, "d-sha-as-ref", 603L) })
        {
            var body = JsonSerializer.Serialize(new
            {
                action = "requested", environment = "production", deployment_callback_url = $"https://api.github.com/repos/acme/shop/actions/runs/{9_000_000_100 + id}/deployment_protection_rule",
                deployment = new { id, @ref = reference }, repository = new { full_name = "acme/shop" }, installation = new { id = 1001 },
            });
            var r = await Ok(await Deliver(w, body, delivery: delivery));
            Assert.Equal("rejected", r.GetProperty("status").GetString());
            Assert.Contains("no commit SHA", Scalar(w.F, $"SELECT Reason FROM GitHubProtectionDecisions WHERE DeliveryId='{delivery}'"));
        }
        // a malformed SHA is a missing SHA
        await Ok(await Deliver(w, Body(sha: "not-a-sha", deployment: 604, run: 9_000_000_204), delivery: "d-badsha"));
        Assert.Equal("Rejected", StateOf(w, "d-badsha"));
        Assert.DoesNotContain(w.Gh.Reviews, x => x.Approved);
        Assert.Equal(4, w.Gh.Reviews.Count);
    }

    [Fact]
    public async Task Only_the_newest_manifest_of_a_release_is_the_certified_commit_so_an_older_build_does_not_vouch_for_its_commit()
    {
        using var w = await Make();
        var older = new string('d', 40);
        Sql(w.F, $"INSERT INTO GitHubManifests(Id,ReleaseTrainId,RepositoryId,FromTag,ToTag,FromSha,ToSha,CommitCount,PullRequestCount,BuiltByUserId,BuiltAt) VALUES('gm0','t1','gr1','v4.3.0','v4.5.0-rc1','{new string('b', 40)}','{older}',1,1,'{w.RteId}','2026-10-01T00:00:00Z')");
        CertifyGate(w);
        await Ok(await Deliver(w, Body(@ref: "v4.5.0-rc1", sha: older), delivery: "d-older"));
        Assert.Equal("Rejected", StateOf(w, "d-older"));
        await Ok(await Deliver(w, Body(deployment: 502, run: 9_000_000_002), delivery: "d-newest"));
        Assert.Equal("Approved", StateOf(w, "d-newest"));
    }

    [Fact]
    public async Task A_redelivery_is_answered_200_and_counted_and_never_decided_or_sent_twice()
    {
        using var w = await Make();
        CertifyGate(w);
        var a = await Ok(await Deliver(w, Body(), delivery: "same"));
        var b = await Ok(await Deliver(w, Body(), delivery: "same"));
        Assert.Equal("duplicate", b.GetProperty("status").GetString());
        Assert.Equal(a.GetProperty("decisionId").GetString(), b.GetProperty("decisionId").GetString());
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
        Assert.Equal(1, Count(w.F, "SELECT DuplicateCount FROM GitHubProtectionDecisions"));
        Assert.Single(w.Gh.Reviews);
        // a held deployment asked about again under a new delivery id is the same wait, not a second one
        using var h = await Make();
        await Ok(await Deliver(h, Body(), delivery: "one"));
        var again = await Ok(await Deliver(h, Body(), delivery: "two"));
        Assert.Equal("duplicate", again.GetProperty("status").GetString());
        Assert.Equal(1, Count(h.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
    }

    // ---- telling GitHub fails -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_answer_GitHub_does_not_take_is_an_alert_and_retried_by_the_pass_and_one_that_succeeds_resolves_it()
    {
        using var w = await Make();
        CertifyGate(w);
        w.Gh.FailReview = new ConnectorException(ConnectorErrorKind.Server, "GitHub answered with HTTP 502", 502); w.Gh.FailCount = 1;
        var first = await Ok(await Deliver(w, Body(), delivery: "d-502"));
        Assert.Equal("Failed", first.GetProperty("callback").GetString());
        Assert.Equal("Approved", StateOf(w, "d-502"));   // the decision stands; only the answer is outstanding
        Assert.Contains("502", Scalar(w.F, "SELECT LastError FROM GitHubProtectionDecisions"));
        Assert.True(Count(w.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%could not be sent to GitHub%'") == 1);
        var pass = await Ok(await w.Rte.PostAsync("/api/v1/github-protection:check", null));
        Assert.Equal(1, pass.GetProperty("delivered").GetInt32());
        Assert.Equal("Sent", Scalar(w.F, "SELECT CallbackStatus FROM GitHubProtectionDecisions"));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SyncAlerts WHERE IsResolved=0 AND ErrorMessage LIKE '%GitHub%' AND ErrorMessage LIKE '%could not%'"));
        Assert.Single(w.Gh.Reviews);
    }

    [Fact]
    public async Task A_deployment_GitHub_no_longer_waits_for_is_not_retried_and_says_so()
    {
        using var w = await Make();
        CertifyGate(w);
        w.Gh.FailReview = new ConnectorException(ConnectorErrorKind.Server, "GitHub is no longer waiting for an answer to this deployment (HTTP 422)", 422); w.Gh.FailCount = 100;
        await Ok(await Deliver(w, Body(), delivery: "d-422"));
        Assert.Equal("Failed", Scalar(w.F, "SELECT CallbackStatus FROM GitHubProtectionDecisions"));
        Assert.True(Count(w.F, "SELECT CallbackAttempts FROM GitHubProtectionDecisions") >= 5);
        var pass = await Ok(await w.Rte.PostAsync("/api/v1/github-protection:check", null));
        Assert.Equal(0, pass.GetProperty("delivered").GetInt32()); Assert.Equal(0, pass.GetProperty("deliveryFailed").GetInt32());   // not tried again
        Assert.Contains("no longer waits", Scalar(w.F, "SELECT ErrorMessage FROM SyncAlerts WHERE IsResolved=0 ORDER BY LastOccurredAt DESC LIMIT 1"));
    }

    // ---- rules --------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Rules_need_a_linked_repository_and_are_one_per_environment_and_removing_one_makes_its_deployments_rejected()
    {
        using var w = await Make(rule: false);
        Assert.Equal("GitHubProtectionRepositoryNotLinked", await Guard(await w.Rte.PostAsJsonAsync("/api/v1/github-protection/rules", new { repositoryId = "nope", environmentName = "production", gateName = "Code Freeze" })));
        Assert.Equal("GitHubProtectionRuleInvalid", await Guard(await w.Rte.PostAsJsonAsync("/api/v1/github-protection/rules", new { repositoryId = "gr1", environmentName = " ", gateName = "Code Freeze" })));
        var rule = await Ok(await w.Rte.PostAsJsonAsync("/api/v1/github-protection/rules", new { repositoryId = "gr1", environmentName = "Production", gateName = "Code Freeze" }));
        Assert.Equal(HttpStatusCode.Created, (await w.Rte.PostAsJsonAsync("/api/v1/github-protection/rules", new { repositoryId = "gr1", environmentName = "staging", gateName = "Code Freeze" })).StatusCode);
        Assert.Equal("GitHubProtectionRuleExists", await Guard(await w.Rte.PostAsJsonAsync("/api/v1/github-protection/rules", new { repositoryId = "gr1", environmentName = "PRODUCTION", gateName = "Code Freeze" })));   // GitHub does not tell environment names apart by case
        CertifyGate(w);
        Assert.Equal("approved", (await Ok(await Deliver(w, Body(env: "production"), delivery: "d-1"))).GetProperty("status").GetString());   // matched without regard to case
        var removed = await w.Rte.DeleteAsync($"/api/v1/github-protection/rules/{Id(rule)}");
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Equal("rejected", (await Ok(await Deliver(w, Body(), delivery: "d-2"))).GetProperty("status").GetString());
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionRule' AND Action='Remove'"));
    }

    [Fact]
    public async Task Disabling_the_App_stops_the_pass_and_revoking_it_removes_the_credentials_and_the_rules_and_keeps_the_decisions()
    {
        using var w = await Make();
        await Ok(await Deliver(w, Body()));   // held
        await Ok(await w.Rte.PostAsync($"/api/v1/github-protection/apps/{w.AppId}:disable", null));
        CertifyGate(w);
        var pass = await Ok(await w.Rte.PostAsync("/api/v1/github-protection:check", null));
        Assert.Equal(0, pass.GetProperty("rechecked").GetInt32());
        Assert.Equal("Held", StateOf(w, "d-0001"));
        Assert.Empty(w.Gh.Reviews);
        Assert.Equal(HttpStatusCode.OK, (await Deliver(w, Body(), delivery: "d-x")).StatusCode);   // answered, ignored
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
        Assert.Equal(HttpStatusCode.OK, (await w.Rte.DeleteAsync($"/api/v1/github-protection/apps/{w.AppId}")).StatusCode);
        Assert.Equal("Revoked", Scalar(w.F, "SELECT Status FROM GitHubProtectionApps"));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionRules WHERE Status='Active'"));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM GitHubProtectionDecisions"));
        Assert.DoesNotContain(Directory.GetFiles(w.SecretsDir, "*", SearchOption.AllDirectories), p => p.Contains("github-protection"));
        Assert.Equal(HttpStatusCode.NotFound, (await Deliver(w, Body(), delivery: "d-y")).StatusCode);
        Assert.Equal("GitHubProtectionDisabled", await Guard(await w.Rte.PostAsync($"/api/v1/github-protection/apps/{w.AppId}:enable", null)));
    }

    [Fact]
    public async Task Held_deployments_GitHub_gave_up_on_after_30_days_are_Expired_and_never_answered()
    {
        using var w = await Make();
        // received 51 days before the test clock (a row is inserted: a received request can never be edited, so its time cannot be moved afterwards)
        Sql(w.F, $"INSERT INTO GitHubProtectionDecisions(Id,AppRowId,RuleId,DeliveryId,DeploymentId,RunId,InstallationId,Repository,EnvironmentName,Ref,Sha,ReleaseTrainId,GateId,GateName,GateStatusSeen,State,Reason,CallbackStatus,ReceivedAt) SELECT 'old1','{w.AppId}',Id,'d-0001',501,9000000001,1001,'acme/shop','production','v4.5.0','{Sha}','t1','g1','Code Freeze','Pending','Held','Waiting','None','2026-09-01T00:00:00Z' FROM GitHubProtectionRules LIMIT 1");
        ProtectionPassResult pass;
        using (WorkspaceScope.Enter(WorkspaceIds.Default)) pass = await w.F.Services.GetRequiredService<GitHubProtectionDecisionService>().RunOnceAsync();
        Assert.Equal(1, pass.Expired);
        Assert.Equal("Expired", StateOf(w, "d-0001"));
        Assert.Equal("None", Scalar(w.F, "SELECT CallbackStatus FROM GitHubProtectionDecisions"));
        Assert.True(w.Gh.Reviews.IsEmpty);
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='GitHubProtectionDecision' AND Action='Expire'"));
    }
}
