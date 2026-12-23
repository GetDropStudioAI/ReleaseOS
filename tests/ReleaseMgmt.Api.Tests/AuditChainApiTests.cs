using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using ReleaseMgmt.Infrastructure.Services;
using System.Net.Http.Json;
using System.Text.Json;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>REOS-114 over HTTP and the command line: the background sealer chains the audit log, the integrity endpoint reports it, and tampering is named at its first row, raised as an alert, and found by the verify verb.</summary>
public class AuditChainApiTests
{
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static ApiFactory Sealing() => new(settings: new Dictionary<string, string> { ["Audit:Seal:Enabled"] = "true", ["Audit:Seal:IntervalSeconds"] = "1", ["Audit:Seal:StartDelaySeconds"] = "0" });

    private static async Task<JsonElement> UntilSealed(HttpClient rte, string query = "")
    {
        for (var i = 0; i < 600; i++)   // 60 s: a 10 s budget was missed on a loaded Windows runner (2026-12-18); the sealer itself ticks every second
        {
            var r = await Json(await rte.GetAsync("/api/v1/audit/integrity" + query));
            if (r.GetProperty("pendingRows").GetInt64() == 0 && r.GetProperty("sealedRows").GetInt64() > 0) return r;
            await Task.Delay(100);
        }
        throw new TimeoutException("the sealer did not catch up");
    }

    [Fact]
    public async Task Anchors_are_served_to_the_audit_screen_a_forged_line_turns_the_integrity_status_to_failed_and_exports_name_the_head()
    {
        using var f = Sealing();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Assert.True((await rte.PostAsJsonAsync("/api/v1/services", new { serviceKey = "payments-api", name = "Payments API" })).IsSuccessStatusCode);
        var sealedNow = await UntilSealed(rte);
        var anchors = f.Services.GetRequiredService<AuditAnchorService>();
        Assert.Null((await anchors.AnchorAsync()).Failure);

        var a = await Json(await rte.GetAsync("/api/v1/audit/anchors"));
        var check = a.GetProperty("check");
        Assert.Equal("Verified", check.GetProperty("status").GetString());
        Assert.True(check.GetProperty("keyed").GetBoolean());
        Assert.True(check.GetProperty("count").GetInt64() >= 1);
        Assert.Equal(JsonValueKind.Number, a.GetProperty("recent")[0].GetProperty("headId").ValueKind);
        var integrity = await Json(await rte.GetAsync("/api/v1/audit/integrity?recheck=true"));
        Assert.Equal("Verified", integrity.GetProperty("anchor").GetProperty("status").GetString());

        // the CSV export names the head it was cut at (the same one the anchors and the integrity endpoint report)
        var csv = await rte.GetAsync("/api/v1/audit.csv");
        Assert.Equal(sealedNow.GetProperty("headHash").GetString(), csv.Headers.GetValues("X-Audit-Chain-Head-Hash").Single());
        Assert.Equal(sealedNow.GetProperty("headId").GetInt64().ToString(), csv.Headers.GetValues("X-Audit-Chain-Head-Id").Single());

        // a line forged without the key (right shape, right link, wrong signature) is refused and the audit screen's status fails
        var file = anchors.Options.PrimaryFile;
        var good = ReleaseMgmt.Infrastructure.Services.AuditAnchors.Read(file).Anchors;
        var last = good.Last(x => x.Chain == "default");
        var forged = last with { Seq = last.Seq + 1, PrevMac = last.Mac, Mac = new string('a', 64) };
        File.AppendAllText(file, ReleaseMgmt.Infrastructure.Services.AuditAnchors.Line(forged) + "\n");
        var bad = await Json(await rte.GetAsync("/api/v1/audit/integrity?recheck=true"));
        Assert.Equal("Failed", bad.GetProperty("status").GetString());
        Assert.Equal("Failed", bad.GetProperty("anchor").GetProperty("status").GetString());
        Assert.Contains("valid signature", bad.GetProperty("anchor").GetProperty("detail").GetString());
        Assert.Equal("Failed", (await Json(await rte.GetAsync("/api/v1/audit/anchors"))).GetProperty("check").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await (await As(f, Roles.Viewer, "viewer@x.com")).GetAsync("/api/v1/audit/anchors")).StatusCode);   // AuditRead only
    }

    [Fact]
    public async Task The_sealer_chains_new_audit_rows_and_a_tampered_row_is_named_raised_and_found_by_the_verify_verb()
    {
        using var f = Sealing();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Assert.True((await rte.PostAsJsonAsync("/api/v1/services", new { serviceKey = "payments-api", name = "Payments API" })).IsSuccessStatusCode);
        Assert.True((await rte.PostAsJsonAsync("/api/v1/services", new { serviceKey = "ledger", name = "Ledger" })).IsSuccessStatusCode);

        var ok = await UntilSealed(rte);
        Assert.Equal(("Verified", true, 0L), (ok.GetProperty("status").GetString(), ok.GetProperty("hashChained").GetBoolean(), ok.GetProperty("pendingRows").GetInt64()));
        Assert.Equal(JsonValueKind.Null, ok.GetProperty("firstBad").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, ok.GetProperty("headHash").ValueKind);
        Assert.Equal(0, long.Parse(Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE Hash IS NULL")));
        var run = await Json(await rte.GetAsync("/api/v1/audit/integrity?recheck=true"));
        Assert.Equal("Verified", run.GetProperty("status").GetString());

        // the verify verb agrees on a copy of the database
        AssertCli(await Verify(f), 0, "verified");

        // an attacker with file access removes the append-only trigger and edits a sealed row
        var victim = Scalar(f, "SELECT Id FROM AuditEvents WHERE Hash IS NOT NULL AND WorkspaceId = 'default' ORDER BY Id LIMIT 1 OFFSET 1");
        Sql(f, "DROP TRIGGER trg_Audit_NoUpdate");
        Sql(f, $"UPDATE AuditEvents SET AfterJson = '{{\"tampered\":true}}' WHERE Id = {victim}");

        var bad = await Json(await rte.GetAsync("/api/v1/audit/integrity?recheck=true"));
        Assert.Equal("Failed", bad.GetProperty("status").GetString());
        Assert.Equal(long.Parse(victim), bad.GetProperty("firstBad").GetProperty("id").GetInt64());
        Assert.False(string.IsNullOrWhiteSpace(bad.GetProperty("firstBad").GetProperty("reason").GetString()));
        var alerts = (await Json(await rte.GetAsync("/api/v1/sync/alerts"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(alerts, a => a.GetProperty("source").GetString() == "Audit" && a.GetProperty("kind").GetString() == "IntegrityFailed" && !a.GetProperty("isResolved").GetBoolean());

        AssertCli(await Verify(f), 1, $"FAILED at row {victim}");
    }

    [Fact]
    public async Task Deleting_the_newest_sealed_rows_is_found_because_the_chain_head_remembers_them()
    {
        using var f = Sealing();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        for (var i = 0; i < 3; i++) Assert.True((await rte.PostAsJsonAsync("/api/v1/services", new { serviceKey = $"svc-{i}", name = $"Svc {i}" })).IsSuccessStatusCode);
        await UntilSealed(rte);
        var newest = Scalar(f, "SELECT MAX(Id) FROM AuditEvents WHERE WorkspaceId = 'default'");
        Sql(f, "DROP TRIGGER trg_Audit_NoDelete");
        Sql(f, $"DELETE FROM AuditEvents WHERE Id = {newest}");
        var bad = await Json(await rte.GetAsync("/api/v1/audit/integrity?recheck=true"));
        Assert.Equal("Failed", bad.GetProperty("status").GetString());
        AssertCli(await Verify(f), 1, null);
    }

    /// <summary>The verify verb reads a SQLite file. On a Postgres host it must refuse (exit 2, "Not supported on Postgres", REOS-224) rather than look for a file: that is what is asserted there.</summary>
    private static void AssertCli((int Exit, string Output) r, int sqliteExit, string? sqliteOutput)
    {
        if (TestProvider.IsPostgres) { Assert.Equal(2, r.Exit); Assert.Contains("Not supported on Postgres", r.Output); return; }
        Assert.Equal(sqliteExit, r.Exit);
        if (sqliteOutput is not null) Assert.Contains(sqliteOutput, r.Output);
    }

    /// <summary>Runs the real command line (`ReleaseMgmt.Api verify-audit <file>`) against a copy of the host's database.</summary>
    private static async Task<(int Exit, string Output)> Verify(ApiFactory f)
    {
        if (f.PgDb is not null)
        {
            // REOS-224: the offline verify-audit verb works on a SQLite file and refuses a Postgres configuration (exit 2) instead of looking for a file; that refusal is what the CLI leg asserts on Postgres.
            var pg = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { Path.Combine(AppContext.BaseDirectory, "ReleaseMgmt.Api.dll"), "verify-audit", "none.db" }, Environment = { ["Db__Provider"] = "Postgres" } };
            using var pp = Process.Start(pg)!;
            var o = await pp.StandardOutput.ReadToEndAsync() + await pp.StandardError.ReadToEndAsync();
            await pp.WaitForExitAsync();
            return (pp.ExitCode, o);
        }
        var copy = Path.Combine(Path.GetTempPath(), $"verify-{Guid.NewGuid():N}.db");
        try
        {
            using (var src = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.DbPath};Pooling=False")) { src.Open(); using var dst = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={copy};Pooling=False"); dst.Open(); src.BackupDatabase(dst); }
            var dll = Path.Combine(AppContext.BaseDirectory, "ReleaseMgmt.Api.dll");
            var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { dll, "verify-audit", copy } };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync() + await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (p.ExitCode, output);
        }
        finally { SqlitePoolGate.ClearAll(); try { File.Delete(copy); } catch (IOException) { } }
    }
}
