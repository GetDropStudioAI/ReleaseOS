using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.Settings;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-212: Runtime settings. THE ACCEPTANCE: with no licence set a PDF export answers the readable problem plus the pointer; after an administrator picks a tier the same export succeeds with no restart. A non-admin gets
/// 403; the AI key is in no response, audit row, log line or file; and deployment configuration wins. Runs alone with the other PDF tests: they set the process-wide Pdf__QuestPdfLicense variable.
/// </summary>
[Collection("PdfEnvironment")]
public class RuntimeSettingsApiTests
{
    private const string Secret = "sk-ant-api03-ZZtopSECRET-9f8e7d6c5b4a-DoNotLogMe";
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    private static string Audits(ApiFactory f) => Scalar(f, "SELECT COALESCE(group_concat(EntityType||'|'||EntityId||'|'||Action||'|'||COALESCE(ActorUserId,'')||'|'||COALESCE(BeforeJson,'')||'|'||COALESCE(AfterJson,''), char(10)), '') FROM AuditEvents");

    private static string NewDir() => Directory.CreateTempSubdirectory("reos-rs-").FullName;
    /// <summary>Everything the host wrote to its log file (Serilog, beside the test database), read while the host is still running.</summary>
    private static string HostLog(ApiFactory f)
    {
        var sb = new StringBuilder();
        foreach (var p in Directory.EnumerateFiles(Path.GetDirectoryName(f.DbPath)!, "log-*.txt"))
        {
            using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var rd = new StreamReader(fs); sb.Append(rd.ReadToEnd());
        }
        return sb.ToString();
    }

    private static ApiFactory AiFactory(string dir, Dictionary<string, string>? extra = null)
    {
        var s = new Dictionary<string, string> { ["Ai:CredentialsDirectory"] = Path.Combine(dir, "ai"), ["RuntimeSettings:Path"] = Path.Combine(dir, "runtime-settings.json") };
        foreach (var (k, v) in extra ?? []) s[k] = v;
        return new ApiFactory(settings: s);
    }

    [Fact]
    public async Task No_licence_is_refused_with_the_pointer_and_an_admin_choice_lets_the_same_export_run_without_a_restart()
    {
        var e = await PdfExportTests.Setup(null); using var _f = e.F;
        var before = await e.Rte.PostAsJsonAsync("/api/v1/trains/t1/export-jobs", new { kind = "ReleaseReport" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, before.StatusCode);
        var refusal = await Json(before);
        Assert.Equal("ExportLicence", refusal.GetProperty("guard").GetString());
        Assert.Contains("licence is not configured", refusal.GetProperty("message").GetString());
        Assert.Contains("Runtime settings", refusal.GetProperty("message").GetString());

        var state = await Json(await e.Rte.GetAsync("/api/v1/runtime-settings"));
        Assert.Equal("NotSet", state.GetProperty("pdf").GetProperty("state").GetString());
        Assert.False(state.GetProperty("pdf").GetProperty("ready").GetBoolean());

        var set = await e.Rte.PutAsJsonAsync("/api/v1/runtime-settings/pdf-licence", new { tier = "Community", confirmedEligibility = true });
        Assert.True(set.StatusCode == HttpStatusCode.OK, await set.Content.ReadAsStringAsync());
        var pdf = (await Json(set)).GetProperty("pdf");
        Assert.Equal("SetHere", pdf.GetProperty("state").GetString());
        Assert.Equal("Community", pdf.GetProperty("tier").GetString());
        Assert.True(pdf.GetProperty("ready").GetBoolean());
        Assert.Equal("rte", pdf.GetProperty("confirmedBy").GetString());

        // The same host, the same export, no restart.
        var job = await PdfExportTests.Enqueue(e.Rte, "ReleaseReport");
        await e.Run();
        Assert.Equal("Done", Scalar(e.F, $"SELECT Status FROM ExportJobs WHERE Id='{job.GetProperty("id").GetString()}'"));

        // Who confirmed is in the audit row, in the same commit as the write.
        var rteId = UserId(e.F, "rte@x.com");
        Assert.Equal("1", Scalar(e.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RuntimeSettings' AND EntityId='pdf-licence' AND Action='LicenceChosen' AND ActorUserId='{rteId}' AND WorkspaceId IS NULL AND AfterJson LIKE '%\"confirmedByUserId\":\"{rteId}\"%' AND AfterJson LIKE '%\"tier\":\"Community\"%'"));

        // Choosing the same tier again writes nothing; choosing another is a change with the old tier in the row.
        Assert.Equal(HttpStatusCode.OK, (await e.Rte.PutAsJsonAsync("/api/v1/runtime-settings/pdf-licence", new { tier = "community", confirmedEligibility = true })).StatusCode);
        Assert.Equal("1", Scalar(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RuntimeSettings' AND EntityId='pdf-licence'"));
        Assert.Equal(HttpStatusCode.OK, (await e.Rm.PutAsJsonAsync("/api/v1/runtime-settings/pdf-licence", new { tier = "Professional", confirmedEligibility = true })).StatusCode);
        Assert.Equal("1", Scalar(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RuntimeSettings' AND Action='LicenceChanged' AND BeforeJson LIKE '%Community%' AND AfterJson LIKE '%Professional%'"));
    }

    [Theory]
    [InlineData("Community", false, "RuntimeLicenceConfirm")]
    [InlineData("Evaluation", true, "RuntimeLicenceTier")]
    [InlineData("Freeware", true, "RuntimeLicenceTier")]
    [InlineData("", true, "RuntimeLicenceTier")]
    public async Task A_tier_is_saved_only_when_it_is_one_of_the_three_and_eligibility_is_confirmed(string tier, bool confirmed, string guard)
    {
        var e = await PdfExportTests.Setup(null); using var _f = e.F;
        var r = await e.Rte.PutAsJsonAsync("/api/v1/runtime-settings/pdf-licence", new { tier, confirmedEligibility = confirmed });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal(guard, (await Json(r)).GetProperty("guard").GetString());
        Assert.Equal("0", Scalar(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RuntimeSettings'"));
        Assert.Equal("NotSet", (await Json(await e.Rte.GetAsync("/api/v1/runtime-settings"))).GetProperty("pdf").GetProperty("state").GetString());   // nothing was chosen for them
    }

    [Fact]
    public async Task Only_administrators_may_read_or_change_runtime_settings()
    {
        var e = await PdfExportTests.Setup(null); using var _f = e.F;
        foreach (var c in new[] { e.Gov, e.Viewer })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/v1/runtime-settings")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("/api/v1/runtime-settings/pdf-licence", new { tier = "Community", confirmedEligibility = true })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("/api/v1/runtime-settings/ai-provider", new { provider = "anthropic" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("/api/v1/runtime-settings/ai-key", new { key = Secret })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.DeleteAsync("/api/v1/runtime-settings/ai-key")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsync("/api/v1/runtime-settings/ai-key:test", null)).StatusCode);
        }
        Assert.Equal("0", Scalar(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType IN ('RuntimeSettings','AiKey')"));
        using var anon = e.F.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/runtime-settings")).StatusCode);
    }

    [Fact]
    public async Task A_licence_set_by_the_deployment_wins_and_the_screen_cannot_change_it()
    {
        var e = await PdfExportTests.Setup("Enterprise"); using var _f = e.F;   // Pdf__QuestPdfLicense=Enterprise in the environment
        var pdf = (await Json(await e.Rte.GetAsync("/api/v1/runtime-settings"))).GetProperty("pdf");
        Assert.Equal("SetByDeployment", pdf.GetProperty("state").GetString());
        Assert.True(pdf.GetProperty("readOnly").GetBoolean());
        Assert.Equal("Enterprise", pdf.GetProperty("tier").GetString());
        var r = await e.Rte.PutAsJsonAsync("/api/v1/runtime-settings/pdf-licence", new { tier = "Community", confirmedEligibility = true });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("RuntimeSetByDeployment", (await Json(r)).GetProperty("guard").GetString());
        Assert.Equal("0", Scalar(e.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RuntimeSettings'"));
        // The deployment's value is the one in force, even if a file from an earlier time names another tier.
        var options = e.F.Services.GetRequiredService<ExportOptions>();
        e.F.Services.GetRequiredService<RuntimeSettingsStore>().Update(s => s.PdfLicense = "Community");
        Assert.Equal("Enterprise", options.EffectiveLicense);
        Assert.Null(options.LicenseProblem);
    }

    [Fact]
    public async Task The_ai_key_is_write_only_and_appears_in_no_response_audit_row_log_line_or_file()
    {
        Environment.SetEnvironmentVariable("Pdf__QuestPdfLicense", null);
        var dir = NewDir();
        using var f = AiFactory(dir);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var seen = new StringBuilder();
        async Task<string> Body(HttpResponseMessage r) { var t = await r.Content.ReadAsStringAsync(); seen.AppendLine(t); return t; }

        Assert.Equal("False", (await Json(await rte.GetAsync("/api/v1/runtime-settings"))).GetProperty("ai").GetProperty("keyPresent").GetBoolean().ToString());
        var put = await rte.PutAsJsonAsync("/api/v1/runtime-settings/ai-key", new { key = Secret });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        await Body(put);
        var ai = (await Json(await rte.GetAsync("/api/v1/runtime-settings"))).GetProperty("ai");
        Assert.True(ai.GetProperty("keyPresent").GetBoolean());
        Assert.Equal("rte", ai.GetProperty("keyChangedBy").GetString());
        Assert.False(string.IsNullOrEmpty(ai.GetProperty("keyChangedAt").GetString()));
        await Body(await rte.GetAsync("/api/v1/runtime-settings"));
        await Body(await rte.GetAsync("/api/v1/ai/status"));
        // Replace it (a second audit row), test the connection against a host that is not there, and clear it (the old endpoints share the service).
        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/runtime-settings/ai-key", new { key = Secret + "-second" })).StatusCode);
        var test = await Body(await rte.PostAsync("/api/v1/runtime-settings/ai-key:test", null));
        Assert.Contains("\"outcome\"", test);
        Assert.Equal(HttpStatusCode.NoContent, (await rte.PutAsJsonAsync("/api/v1/ai/key", new { key = Secret + "-third" })).StatusCode);
        // An empty key is refused and its words never echo input.
        var empty = await rte.PutAsJsonAsync("/api/v1/runtime-settings/ai-key", new { key = "  " });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.StatusCode);

        var audit = Audits(f);
        var hostLog = HostLog(f);
        Assert.Contains("The AI provider key was set", hostLog);   // the log does say that it happened (so the search below is not searching nothing)
        Assert.Equal("3", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='AiKey' AND Action='Set' AND WorkspaceId IS NULL"));
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(p => (p, Text: File.ReadAllText(p))).ToList();
        Assert.Contains(files, x => x.p.EndsWith("provider.key"));   // the Data Protection file exists...
        foreach (var needle in new[] { Secret, Secret[..14], Secret[^10..] })
        {
            Assert.DoesNotContain(needle, seen.ToString());
            Assert.DoesNotContain(needle, audit);
            Assert.DoesNotContain(needle, hostLog);
            Assert.DoesNotContain(files, x => x.Text.Contains(needle));   // ...and holds it only protected, the settings file holds none of it
        }
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='AiKey' AND Action='Set' AND AfterJson LIKE '%\"replaced\":false%'"));

        var del = await rte.DeleteAsync("/api/v1/runtime-settings/ai-key");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        Assert.False((await Json(del)).GetProperty("ai").GetProperty("keyPresent").GetBoolean());
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='AiKey' AND Action='Removed'"));
        // Clearing when there is none writes nothing.
        Assert.Equal(HttpStatusCode.OK, (await rte.DeleteAsync("/api/v1/runtime-settings/ai-key")).StatusCode);
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='AiKey' AND Action='Removed'"));
    }

    [Fact]
    public async Task Test_connection_says_no_key_refused_with_the_reason_or_unreachable_in_plain_words()
    {
        Environment.SetEnvironmentVariable("Pdf__QuestPdfLicense", null);
        using var stub = new StubProvider(401);
        var dir = NewDir();
        using var f = AiFactory(dir, extra: new() { ["Ai:Anthropic:BaseUrl"] = stub.Url, ["Ai:MaxRetries"] = "0" });
        var rte = await As(f, Roles.RTE, "rte@x.com");

        var none = await Json(await rte.PostAsync("/api/v1/runtime-settings/ai-key:test", null));
        Assert.Equal("NoKey", none.GetProperty("outcome").GetString());

        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/runtime-settings/ai-key", new { key = Secret })).StatusCode);
        var refused = await Json(await rte.PostAsync("/api/v1/runtime-settings/ai-key:test", null));
        Assert.Equal("Refused", refused.GetProperty("outcome").GetString());
        Assert.Contains("did not accept the key", refused.GetProperty("message").GetString());
        Assert.Contains("401", refused.GetProperty("message").GetString());
        Assert.Equal(Secret, stub.LastApiKey);   // the key reached the provider, in its header only
        Assert.DoesNotContain(Secret, refused.ToString());

        stub.Status = 200;
        var works = await Json(await rte.PostAsync("/api/v1/runtime-settings/ai-key:test", null));
        Assert.Equal("Works", works.GetProperty("outcome").GetString());
        Assert.Contains("\"max_tokens\":8", stub.LastBody);
        Assert.DoesNotContain("Release", stub.LastBody);   // a fixed ping: no workspace data leaves

        stub.Status = 429;
        Assert.Contains("429", (await Json(await rte.PostAsync("/api/v1/runtime-settings/ai-key:test", null))).GetProperty("message").GetString());
        stub.Dispose();
        var gone = await Json(await rte.PostAsync("/api/v1/runtime-settings/ai-key:test", null));
        Assert.Equal("Unreachable", gone.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task The_ai_provider_choice_applies_without_a_restart_and_a_deployment_value_wins()
    {
        Environment.SetEnvironmentVariable("Pdf__QuestPdfLicense", null);
        var dir = NewDir();
        using (var f = AiFactory(dir))
        {
            var rte = await As(f, Roles.RTE, "rte@x.com");
            var ai = (await Json(await rte.GetAsync("/api/v1/runtime-settings"))).GetProperty("ai");
            Assert.Equal("anthropic", ai.GetProperty("provider").GetString());
            Assert.Equal("Default", ai.GetProperty("providerSource").GetString());
            var r = await rte.PutAsJsonAsync("/api/v1/runtime-settings/ai-provider", new { provider = "fake" });   // Development hosts offer the built-in test provider
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("fake", (await Json(await rte.GetAsync("/api/v1/ai/status"))).GetProperty("provider").GetString());   // the platform's own status reads the new provider at once
            var bad = await rte.PutAsJsonAsync("/api/v1/runtime-settings/ai-provider", new { provider = "carrier-pigeon" });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
            Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='RuntimeSettings' AND EntityId='ai-provider' AND AfterJson LIKE '%fake%'"));
            var test = await Json(await rte.PostAsync("/api/v1/runtime-settings/ai-key:test", null));
            Assert.Equal("Works", test.GetProperty("outcome").GetString());   // the fake needs no key
        }
        using var pinned = AiFactory(NewDir(), extra: new() { ["Ai:Provider"] = "anthropic" });
        var rte2 = await As(pinned, Roles.RTE, "rte@x.com");
        var ai2 = (await Json(await rte2.GetAsync("/api/v1/runtime-settings"))).GetProperty("ai");
        Assert.True(ai2.GetProperty("providerReadOnly").GetBoolean());
        Assert.Equal("Deployment", ai2.GetProperty("providerSource").GetString());
        Assert.Equal("RuntimeSetByDeployment", (await Json(await rte2.PutAsJsonAsync("/api/v1/runtime-settings/ai-provider", new { provider = "fake" }))).GetProperty("guard").GetString());
    }

    [Fact]
    public async Task A_settings_file_that_cannot_be_read_is_reported_and_logged_not_ignored()
    {
        Environment.SetEnvironmentVariable("Pdf__QuestPdfLicense", null);
        var dir = NewDir();
        File.WriteAllText(Path.Combine(dir, "runtime-settings.json"), "{ this is not json");
        using var f = AiFactory(dir);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var view = await Json(await rte.GetAsync("/api/v1/runtime-settings"));
        Assert.Contains("could not be read", view.GetProperty("problem").GetString());
        Assert.Equal("NotSet", view.GetProperty("pdf").GetProperty("state").GetString());
        Assert.Contains("could not be read", HostLog(f));
        // Saving writes a fresh, valid file and clears the problem.
        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/runtime-settings/pdf-licence", new { tier = "Community", confirmedEligibility = true })).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await Json(await rte.GetAsync("/api/v1/runtime-settings"))).GetProperty("problem").ValueKind);
    }

    /// <summary>A stand-in for the provider's address: answers the status it is told and keeps what it was sent.</summary>
    private sealed class StubProvider : IDisposable
    {
        private readonly System.Net.HttpListener _l = new();
        public string Url { get; }
        public int Status { get; set; }
        public string? LastApiKey { get; private set; }
        public string LastBody { get; private set; } = "";
        public StubProvider(int status)
        {
            Status = status;
            var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); port.Start(); var p = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
            Url = $"http://127.0.0.1:{p}";
            _l.Prefixes.Add(Url + "/"); _l.Start();
            _ = Task.Run(async () =>
            {
                while (_l.IsListening)
                {
                    try
                    {
                        var ctx = await _l.GetContextAsync();
                        LastApiKey = ctx.Request.Headers["x-api-key"];
                        using (var rd = new StreamReader(ctx.Request.InputStream)) LastBody = await rd.ReadToEndAsync();
                        ctx.Response.StatusCode = Status;
                        var body = Encoding.UTF8.GetBytes(Status == 200 ? "{\"content\":[{\"type\":\"text\",\"text\":\"OK\"}],\"usage\":{\"input_tokens\":5,\"output_tokens\":1}}" : "{\"error\":\"no\"}");
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(body); ctx.Response.Close();
                    }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                }
            });
        }
        public void Dispose() { try { _l.Close(); } catch (ObjectDisposedException) { } }
    }
}
