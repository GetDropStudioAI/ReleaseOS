using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Observability;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-206 acceptance: a synthetic failure in one tenant raises an alert that names that tenant only (a SyncAlerts row in its own workspace and a live push to it); the log scan finds
/// no customer content or secret and a tenant id on every line; an SLO report is generated; noisy neighbours and integration quota are detected; the dashboard and its API are
/// absent while the module is off; the public status page shows no tenant.
/// </summary>
public class ObservabilityTests
{
    // Ids unique to this class: WorkspaceTenants remembers workspace -> tenant for the whole process, so another class's "w-beta" in the default tenant would poison ours
    private const string Acme = "tn-obs-a", WsAcme = "w-obs-a", Beta = "tn-obs-b", WsBeta = "w-obs-b", T = "2026-12-01T00:00:00Z";
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private sealed class RecordingRealtime : IRealtimePublisher
    {
        public ConcurrentQueue<(string? Workspace, string Alert)> Alerts { get; } = new();
        public Task TrainChangedAsync(string w, string t, int v, CancellationToken ct = default) => Task.CompletedTask;
        public Task NotificationCreatedAsync(string w, string u, string n, CancellationToken ct = default) => Task.CompletedTask;
        public Task ForecastChangedAsync(string w, string t, string r, CancellationToken ct = default) => Task.CompletedTask;
        public Task SyncAlertRaisedAsync(string? w, string a, CancellationToken ct = default) { Alerts.Enqueue((w, a)); return Task.CompletedTask; }
        public Task DeploymentChangedAsync(string w, string d, int v, string? t, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed record Env(ApiFactory F, FakeTimeProvider Clock, RecordingRealtime Live) : IDisposable
    {
        public TenantMetrics Metrics => F.Services.GetRequiredService<TenantMetrics>();
        public ObservabilityEvaluator Evaluator => F.Services.GetRequiredService<ObservabilityEvaluator>();
        public void Dispose() => F.Dispose();
        public string LogText()
        {
            var text = new StringBuilder();
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(F.DbPath)!, "log-*.txt"))
            {
                using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                text.Append(new StreamReader(s).ReadToEnd());
            }
            return text.ToString();
        }
    }

    /// <summary>A host with two tenants besides the default one, a fixed clock and a recording live channel.</summary>
    private static Env Host(IReadOnlyDictionary<string, string>? settings = null)
    {
        var clock = new FakeTimeProvider(T0);
        var live = new RecordingRealtime();
        var f = new ApiFactory(settings: settings) { Clock = clock, ConfigureServices = s => { s.RemoveAll<IRealtimePublisher>(); s.AddSingleton<IRealtimePublisher>(live); } };
        using var started = f.CreateClient();
        Sql(f, $@"INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('{Acme}','Acme','acme','{T}'),('{Beta}','Beta','beta','{T}');
                 INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('{WsAcme}','Acme prod','acme-prod','{T}','{Acme}'),('{WsBeta}','Beta prod','beta-prod','{T}','{Beta}');");
        return new Env(f, clock, live);
    }

    private static void Traffic(TenantMetrics m, string tenant, int ok, int failed, double ms = 40)
    {
        for (var i = 0; i < ok; i++) m.Record(tenant, 200, ms);
        for (var i = 0; i < failed; i++) m.Record(tenant, 500, ms);
    }

    private static long Alerts(ApiFactory f, string where) => long.Parse(Scalar(f, $"SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Telemetry' AND {where}"));

    // ----- SLO arithmetic and counters -----

    [Fact]
    public void Error_budget_arithmetic()
    {
        var none = Slo.Evaluate("A", 0.99, 0, 0);
        Assert.Equal("NoData", none.Status);
        var ok = Slo.Evaluate("A", 0.99, 1000, 5);   // 0.5% bad against a 1% allowance: half the budget
        Assert.Equal(0.5, ok.BudgetUsed, 6);
        Assert.Equal(0.5, ok.BudgetRemaining, 6);
        Assert.Equal(0.5, ok.BurnRate, 6);
        Assert.Equal("Met", ok.Status);
        Assert.Equal("AtRisk", Slo.Evaluate("A", 0.99, 1000, 8).Status);
        var bad = Slo.Evaluate("A", 0.99, 1000, 30);
        Assert.Equal("Breached", bad.Status);
        Assert.True(bad.BudgetRemaining < 0);
        Assert.Equal(3.0, bad.BurnRate, 6);
    }

    [Fact]
    public void Counters_keep_tenants_apart_and_age_out_of_the_window()
    {
        var clock = new FakeTimeProvider(T0);
        var m = new TenantMetrics(clock, new ObservabilityOptions { WindowMinutes = 60 });
        Traffic(m, "a", 10, 2, 40);
        m.Record("b", 200, 4000);
        Assert.Equal(12, m.Window("a", 60).Requests);
        Assert.Equal(2, m.Window("a", 60).Errors);
        Assert.Equal(1, m.Window("b", 60).Requests);
        Assert.Equal(1, m.Window("b", 60).Slow);
        Assert.Equal(13, m.HostWindow(60).Requests);
        Assert.Equal(50, m.Window("a", 60).P95Ms);   // 12 requests of 40 ms: the 25..50 bucket
        clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(0, m.Window("a", 60).Requests);
    }

    [Theory]
    [InlineData("acme")] [InlineData("tn-1.eu_west")]
    public void A_plain_tenant_id_is_a_label(string id) => Assert.Equal(id, TenantMetrics.Normalise(id));

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("a b")] [InlineData("acme\nforged")] [InlineData("~none")] [InlineData("a@b.example")]
    public void Anything_else_is_unattributed_so_a_header_or_a_name_never_becomes_a_label(string? id) => Assert.Equal(TenantMetrics.Unattributed, TenantMetrics.Normalise(id));

    [Fact]
    public void Options_are_validated_at_start_up()
    {
        var bad = new Microsoft.Extensions.Configuration.ConfigurationManager();
        bad["Observability:Slo:AvailabilityTarget"] = "1.5";
        var e = Assert.Throws<InvalidOperationException>(() => ObservabilityOptions.From(bad));
        Assert.Contains("Observability:Slo:AvailabilityTarget", e.Message);
        Assert.Equal(0.995, ObservabilityOptions.From(new Microsoft.Extensions.Configuration.ConfigurationManager()).AvailabilityTarget);   // the provisional default (Q-206a)
    }

    // ----- acceptance: a synthetic failure in one tenant -----

    [Fact]
    public async Task A_failure_in_one_tenant_raises_an_alert_naming_that_tenant_only()
    {
        using var e = Host();
        Traffic(e.Metrics, Acme, ok: 30, failed: 20);     // 40% failing against a 0.5% allowance
        Traffic(e.Metrics, Beta, ok: 60, failed: 0);      // healthy
        Traffic(e.Metrics, TenantIds.Default, ok: 40, failed: 0);

        var findings = await e.Evaluator.EvaluateAsync();

        var f = Assert.Single(findings, x => x.Rule == "ErrorBudgetBurn");
        Assert.Equal(Acme, f.Tenant);
        Assert.Contains($"'{Acme}'", f.Message);
        Assert.DoesNotContain(Beta, f.Message);
        Assert.DoesNotContain("'default'", f.Message);
        // SyncAlerts: one row, in Acme's own workspace and tenant, naming Acme and no other tenant
        Assert.Equal(1, Alerts(e.F, "1=1"));
        Assert.Equal(1, Alerts(e.F, $"WorkspaceId='{WsAcme}' AND TenantId='{Acme}' AND ErrorMessage LIKE '%{Acme}%' AND IsResolved=0"));
        Assert.Equal(0, Alerts(e.F, $"ErrorMessage LIKE '%{Beta}%' OR ErrorMessage LIKE '%default%'"));
        // the live push went to Acme's workspace only
        Assert.All(e.Live.Alerts, a => Assert.Equal(WsAcme, a.Workspace));
        Assert.NotEmpty(e.Live.Alerts);
        // a second pass repeats the same alert (deduplicated), it does not open another
        await e.Evaluator.EvaluateAsync();
        Assert.Equal(1, Alerts(e.F, "1=1"));
        Assert.Equal(2, long.Parse(Scalar(e.F, "SELECT OccurrenceCount FROM SyncAlerts WHERE SourceSystem='Telemetry'")));
    }

    [Fact]
    public async Task The_alert_resolves_when_the_tenant_recovers()
    {
        using var e = Host();
        Traffic(e.Metrics, Acme, ok: 10, failed: 30);
        await e.Evaluator.EvaluateAsync();
        Assert.Equal(1, Alerts(e.F, "IsResolved=0"));
        e.Clock.Advance(TimeSpan.FromMinutes(20));   // the failures leave the 15-minute alert window
        Traffic(e.Metrics, Acme, ok: 50, failed: 0);
        await e.Evaluator.EvaluateAsync();
        Assert.Equal(0, Alerts(e.F, "IsResolved=0"));
        Assert.Equal(1, Alerts(e.F, "IsResolved=1"));
    }

    [Fact]
    public async Task A_quiet_tenant_is_never_alerted_on_a_handful_of_failures()
    {
        using var e = Host();
        Traffic(e.Metrics, Acme, ok: 1, failed: 3);   // under Observability:Alert:MinRequests
        Assert.Empty(await e.Evaluator.EvaluateAsync());
        Assert.Equal(0, Alerts(e.F, "1=1"));
    }

    [Fact]
    public async Task A_slow_tenant_burns_its_latency_budget()
    {
        using var e = Host();
        Traffic(e.Metrics, Beta, ok: 40, failed: 0, ms: 2000);
        var findings = await e.Evaluator.EvaluateAsync();
        Assert.Equal(new[] { "LatencyBudgetBurn" }, findings.Select(x => x.Rule).ToArray());
        Assert.Equal(1, Alerts(e.F, $"WorkspaceId='{WsBeta}' AND TenantId='{Beta}'"));
    }

    [Fact]
    public async Task A_tenant_taking_most_of_the_hosts_requests_is_a_noisy_neighbour_and_is_told_so_without_naming_the_others()
    {
        using var e = Host();
        Traffic(e.Metrics, Acme, ok: 900, failed: 0);
        Traffic(e.Metrics, Beta, ok: 100, failed: 0);
        var findings = await e.Evaluator.EvaluateAsync();
        var noisy = Assert.Single(findings);
        Assert.Equal(("NoisyNeighbour", Acme), (noisy.Rule, noisy.Tenant));
        Assert.DoesNotContain(Beta, noisy.Message);
        Assert.Equal(1, Alerts(e.F, $"WorkspaceId='{WsAcme}' AND Kind='RateLimited'"));
        Assert.Equal(0, Alerts(e.F, $"WorkspaceId='{WsBeta}'"));
    }

    [Fact]
    public async Task Integration_quota_is_counted_per_tenant_and_warns_then_alerts()
    {
        using var e = Host(new Dictionary<string, string> { ["Observability:Quota:DailyCalls"] = "100", ["Observability:Quota:Integrations:jira"] = "10" });
        e.Metrics.RecordIntegrationCall(Acme, "jira", 8);
        e.Metrics.RecordIntegrationCall(Acme, "webhook", 5);
        e.Metrics.RecordIntegrationCall(Beta, "jira", 1);
        Assert.Equal(new[] { ("jira", 8L, "Warning"), ("webhook", 5L, "Ok") }, e.Metrics.Quota(Acme).Select(q => (q.Integration, q.Used, q.Status)).ToArray());
        Assert.Equal("Ok", e.Metrics.Quota(Beta).Single(q => q.Integration == "jira").Status);   // Beta's use is its own
        var warn = Assert.Single(await e.Evaluator.EvaluateAsync());
        Assert.Equal(("QuotaWarning", Acme), (warn.Rule, warn.Tenant));
        e.Metrics.RecordIntegrationCall(Acme, "jira", 2);
        var hit = Assert.Single(await e.Evaluator.EvaluateAsync());
        Assert.Equal("QuotaExhausted", hit.Rule);
        Assert.Equal(1, Alerts(e.F, $"WorkspaceId='{WsAcme}' AND IsResolved=0 AND ErrorMessage LIKE '%jira%'"));   // the warning resolved, the exhausted one is open
        e.Clock.Advance(TimeSpan.FromDays(1));   // a new UTC day
        Assert.Empty(await e.Evaluator.EvaluateAsync());
        Assert.Equal(0, Alerts(e.F, "IsResolved=0"));
    }

    // ----- SLO report -----

    [Fact]
    public void The_slo_report_is_generated_with_the_targets_and_every_tenant()
    {
        using var e = Host();
        Traffic(e.Metrics, Acme, ok: 90, failed: 10);
        Traffic(e.Metrics, Beta, ok: 100, failed: 0);
        var report = Slo.Report(e.Metrics, e.F.Services.GetRequiredService<ObservabilityOptions>(), T0.UtcDateTime, e.Metrics.Tenants());
        Assert.Contains("# SLO report", report);
        Assert.Contains("99.50%", report);                       // the provisional availability target
        Assert.Contains("Observability:Slo:AvailabilityTarget", report);
        Assert.Matches(@"\| tn-obs-a \| 100 \| 90\.00% \| Breached \|", report);
        Assert.Matches(@"\| tn-obs-b \| 100 \| 100\.00% \| Met \|", report);
        var dir = Environment.GetEnvironmentVariable("REOS_SLO_REPORT_DIR");
        if (!string.IsNullOrEmpty(dir)) File.WriteAllText(Path.Combine(dir, "slo-report.md"), report);
    }

    // ----- module gate and who sees what -----

    private static async Task<HttpClient> Rte(Env e, string tenant = "default") => tenant == "default" ? await As(e.F, "RTE", "rte@default.example") : await InTenant(e.F, tenant);

    private static async Task<HttpClient> InTenant(ApiFactory f, string tenant)
    {
        var (ws, user) = tenant == Acme ? (WsAcme, "u-acme") : (WsBeta, "u-beta");
        Sql(f, $@"INSERT INTO Users(Id,Email,DisplayName,Role,Handle,TenantId) VALUES('{user}','rte@{tenant}.example','RTE','RTE','{user}','{tenant}');
                 INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('{ws}','{user}','RTE','{T}','{tenant}');");
        return await As(f, "RTE", $"rte@{tenant}.example");
    }

    [Fact]
    public async Task While_the_module_is_off_the_endpoints_answer_404_and_it_is_not_in_the_list_of_enabled_ones()
    {
        using var e = Host();
        var rte = await Rte(e);
        foreach (var p in new[] { "/api/v1/observability/tenant", "/api/v1/observability/slo-report", "/api/v1/observability/operator" })
            Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync(p)).StatusCode);
        var m = (await rte.PostAsJsonAsync("/api/v1/modules/observability:enable", new { })); m.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await rte.GetAsync("/api/v1/observability/tenant")).StatusCode);
        (await rte.PostAsJsonAsync("/api/v1/modules/observability:disable", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync("/api/v1/observability/tenant")).StatusCode);
    }

    [Fact]
    public async Task A_tenant_reads_only_its_own_numbers_and_only_the_operator_sees_every_tenant()
    {
        using var e = Host();
        Traffic(e.Metrics, Acme, ok: 30, failed: 20);
        Traffic(e.Metrics, Beta, ok: 70, failed: 0);
        await e.Evaluator.EvaluateAsync();
        var acme = await InTenant(e.F, Acme);
        var op = await Rte(e);
        (await acme.PostAsJsonAsync("/api/v1/modules/observability:enable", new { })).EnsureSuccessStatusCode();
        (await op.PostAsJsonAsync("/api/v1/modules/observability:enable", new { })).EnsureSuccessStatusCode();

        var own = JsonDocument.Parse(await acme.GetStringAsync("/api/v1/observability/tenant")).RootElement;
        Assert.Equal(Acme, own.GetProperty("tenant").GetString());
        Assert.False(own.GetProperty("isOperator").GetBoolean());
        Assert.Equal("Breached", own.GetProperty("slo").GetProperty("availability").GetProperty("status").GetString());
        Assert.Single(own.GetProperty("alerts").EnumerateArray());
        var json = own.GetRawText();
        Assert.DoesNotContain(Beta, json);
        // no parameter changes the tenant; the operator view and the all-tenant report are 404 for a tenant
        Assert.Equal(Acme, JsonDocument.Parse(await acme.GetStringAsync($"/api/v1/observability/tenant?tenant={Beta}")).RootElement.GetProperty("tenant").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await acme.GetAsync("/api/v1/observability/operator")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await acme.GetAsync("/api/v1/observability/slo-report?scope=all")).StatusCode);
        var own404 = await acme.GetStringAsync("/api/v1/observability/slo-report");
        Assert.Contains(Acme, own404); Assert.DoesNotContain(Beta, own404);

        var all = await op.GetStringAsync("/api/v1/observability/slo-report?scope=all");
        Assert.Contains(Acme, all); Assert.Contains(Beta, all);
        var operatorView = JsonDocument.Parse(await op.GetStringAsync("/api/v1/observability/operator")).RootElement;
        Assert.Contains(operatorView.GetProperty("findings").EnumerateArray(), x => x.GetProperty("tenant").GetString() == Acme);
        // a viewer is refused outright
        var viewer = await As(e.F, "Viewer", "viewer@default.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/observability/tenant")).StatusCode);
    }

    [Fact]
    public async Task Requests_are_counted_for_the_signed_in_persons_tenant()
    {
        using var e = Host();
        var acme = await InTenant(e.F, Acme);
        for (var i = 0; i < 3; i++) (await acme.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await acme.GetAsync("/api/v1/trains/no-such");   // a 404 is the caller's, not an error
        await acme.GetAsync("/healthz");                 // not counted
        var w = e.Metrics.Window(Acme, 60);
        Assert.True(w.Requests >= 4, $"expected the API calls to be counted, got {w.Requests}");
        Assert.Equal(0, w.Errors);
        Assert.Equal(0, e.Metrics.Window(TenantIds.Default, 60).Requests);
    }

    // ----- public status page -----

    [Fact]
    public async Task The_public_status_page_is_anonymous_and_shows_no_tenant_or_customer_content()
    {
        using var e = Host();
        Traffic(e.Metrics, Acme, ok: 30, failed: 20);
        Traffic(e.Metrics, Beta, ok: 70, failed: 0);
        var anon = e.F.CreateClient();
        var r = await anon.GetAsync("/status.json");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await r.Content.ReadAsStringAsync();
        foreach (var forbidden in new[] { Acme, Beta, "tn-", WsAcme, "default", "@" })
            Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
        var j = JsonDocument.Parse(body).RootElement;
        Assert.Contains(j.GetProperty("overall").GetString(), new[] { "Operational", "Degraded", "Outage" });
        Assert.Equal(4, j.GetProperty("components").GetArrayLength());
        Assert.Equal(120, j.GetProperty("availability").GetProperty("total").GetInt64());   // host-wide, no tenant's share
        Assert.Equal("public, max-age=15", r.Headers.CacheControl!.ToString());
    }

    // ----- tenant on every log line, none of the customer's content -----

    [Fact]
    public async Task Every_log_event_carries_a_tenant_id_and_the_ambient_tenant_is_the_one_printed()
    {
        using var e = Host();
        var log = e.F.Services.GetRequiredService<ILoggerFactory>().CreateLogger("probe");
        using (TenantScope.Enter(Acme)) log.LogWarning("probe inside a tenant");
        using (TenantScope.HostWide()) log.LogWarning("probe host-wide");
        // "outside any tenant": a clean flow (on Postgres the test method itself is host-wide, PostgresTestThread.cs, which this probe must not inherit)
        Task outside; using (ExecutionContext.SuppressFlow()) outside = Task.Run(() => log.LogWarning("probe outside"));
        await outside;
        var text = e.LogText();
        Assert.Contains("[WRN] probe inside a tenant [tenant=tn-obs-a]", text);
        Assert.Contains("[WRN] probe host-wide [tenant=host]", text);
        Assert.Contains("[WRN] probe outside [tenant=none]", text);
    }

    [Fact]
    public async Task The_log_scan_finds_no_customer_content_or_secret_and_a_tenant_slot_on_every_line()
    {
        using var e = Host();
        const string CanaryTitle = "CANARY-RELEASE-TITLE-9c41", CanaryTask = "CANARY-TASK-TEXT-5b27";
        var acme = await InTenant(e.F, Acme);
        Sql(e.F, $@"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt,WorkspaceId,TenantId) VALUES('t-acme','{CanaryTitle}','2026-12-30','Low','{T}','{T}','{WsAcme}','{Acme}');
                           INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status,LastChangedByUserId) VALUES('g-acme','t-acme','Gate','Standard',1,5,'2026-12-20','Gated','u-acme','Pending','u-acme');
                           INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder) VALUES('k-acme','g-acme','{CanaryTask}','u-acme',1);");

        // reads, writes, refusals, malformed input and a token, as a person of the tenant
        await acme.GetStringAsync("/api/v1/trains");
        await acme.GetStringAsync("/api/v1/trains/t-acme");
        await acme.GetAsync("/api/v1/trains/nope");
        var illegal = await acme.PostAsJsonAsync("/api/v1/trains/t-acme:advance", new { to = "Executing" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, illegal.StatusCode);
        await acme.PostAsync("/api/v1/trains/t-acme:advance", new StringContent("{ not json", Encoding.UTF8, "application/json"));
        var token = await acme.PostAsJsonAsync("/api/v1/api-tokens", new { name = "CANARY-TOKEN-NAME-77aa", scopes = new[] { "trains:read" } });
        var tokenText = await token.Content.ReadAsStringAsync();
        var secret = JsonDocument.Parse(tokenText).RootElement.TryGetProperty("secret", out var s) ? s.GetString() : null;
        await e.F.CreateClient().GetAsync("/api/v1/trains");   // anonymous: 401
        // and a failed tenant: its alert is logged
        Traffic(e.Metrics, Acme, ok: 5, failed: 40);
        await e.Evaluator.EvaluateAsync();

        var text = e.LogText();
        Assert.False(string.IsNullOrWhiteSpace(text), "the host wrote no log");
        foreach (var canary in new[] { CanaryTitle, CanaryTask, "CANARY-TOKEN-NAME-77aa", "rte@tn-obs-a.example", "rte@default.example" })
            Assert.DoesNotContain(canary, text, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(secret)) Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"Bearer\s+[A-Za-z0-9._~+/=-]{16,}"), text);
        Assert.DoesNotMatch(new Regex(@"(?i)(password|passwd|client_secret|api[_-]?key)\s*[=:]\s*\S{6,}"), text);
        Assert.DoesNotMatch(new Regex(@"(?i)set-cookie|\.AspNetCore\.Cookies"), text);

        // every event line ends with the tenant slot: "<time> <zone> [LVL] message [tenant=id]"; stack-trace lines continue the previous event
        var line = new Regex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \[[A-Z]{3}\] .* \[tenant=[A-Za-z0-9._-]+\]\r?$");
        var events = text.Split('\n').Where(l => Regex.IsMatch(l, @"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} ")).ToList();
        Assert.NotEmpty(events);
        Assert.All(events, l => Assert.Matches(line, l));
        // the synthetic failure was logged with the tenant it concerns in the message and nobody else's
        Assert.Contains(events, l => l.Contains("ALERT ErrorBudgetBurn for tenant tn-obs-a"));
        Assert.DoesNotContain(events, l => l.Contains("ALERT") && l.Contains(Beta));
    }
}
