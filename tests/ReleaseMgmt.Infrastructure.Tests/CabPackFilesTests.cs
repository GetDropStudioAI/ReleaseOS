using System.Security.Cryptography;
using System.Text.Json;
using ReleaseMgmt.Infrastructure.Exports;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>REOS-181: the files the evidence pack generates for CAB change requests are deterministic, hashed over their own bytes, safely named and listed in manifest.csv after the attachments.</summary>
public class CabPackFilesTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);

    private static CabPackChange Change(string key, string title = "Move the ledger") =>
        new("id-" + key, key, title, "Normal", "Approved", "Medium", "Rae Tran", T0, T0.AddHours(1), T0.AddHours(5), null, null, T0.AddDays(2), T0.AddDays(2).AddHours(1), "Restore the snapshot",
            [new CabPackDecision("Approved", "Gov Officer", T0.AddHours(5), "Tested, \"quoted\" and = odd", false, "Weekly CAB")]);

    [Fact]
    public void The_same_changes_give_the_same_bytes_and_each_hash_is_the_sha256_of_its_bytes()
    {
        var a = CabPackFiles.Build([Change("CHG-0001"), Change("CHG-0002")]);
        var b = CabPackFiles.Build([Change("CHG-0001"), Change("CHG-0002")]);
        Assert.Equal(["cab/CHG-0001.json", "cab/CHG-0002.json"], a.Select(f => f.Path));
        for (var i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].Bytes, b[i].Bytes);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(a[i].Bytes)), a[i].Sha256);
        }
        Assert.NotEqual(a[0].Sha256, a[1].Sha256);
    }

    [Fact]
    public void A_file_holds_the_request_and_its_decisions_with_utc_instants_and_survives_odd_text()
    {
        var f = CabPackFiles.Build([Change("CHG-0001")]).Single();
        var json = JsonDocument.Parse(f.Bytes).RootElement;
        Assert.Equal("2026-12-01T15:00:00Z", json.GetProperty("createdAt").GetString());
        Assert.Equal("2026-12-01T20:00:00Z", json.GetProperty("decidedAt").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("closedAt").ValueKind);
        var d = json.GetProperty("decisions")[0];
        Assert.Equal("Tested, \"quoted\" and = odd", d.GetProperty("rationale").GetString());
        Assert.Equal("Weekly CAB", d.GetProperty("meeting").GetString());
    }

    [Fact]
    public void Keys_that_differ_only_in_characters_a_file_name_cannot_hold_do_not_overwrite_each_other_or_escape_the_folder()
    {
        var files = CabPackFiles.Build([Change("CHG/../1"), Change("CHG..\\1"), Change("../../etc")]);
        Assert.Equal(files.Count, files.Select(f => f.Path.ToLowerInvariant()).Distinct().Count());
        Assert.All(files, f => { Assert.StartsWith("cab/", f.Path); Assert.DoesNotContain("../", f.Path); Assert.DoesNotContain("/..", f.Path); Assert.DoesNotContain('\\', f.Path); Assert.Equal(1, f.Path.Count(c => c == '/')); });
    }

    [Fact]
    public void The_manifest_lists_the_generated_files_after_the_attachments_with_their_hash_and_size()
    {
        var files = CabPackFiles.Build([Change("CHG-0001")]);
        var csv = EvidenceZip.ManifestCsv([], new ReleaseInfo("RLS-1", "Rae", "Ops", null, null, "CERT", ["Staging"], "Payments"), files, T0);
        var lines = csv.TrimEnd().Split("\r\n");
        Assert.Equal(2, lines.Length);
        Assert.StartsWith($"CHG-0001.json,{files[0].Bytes.Length},{files[0].Sha256},ChangeRequest: CHG-0001,ReleaseOS (generated),2026-12-01T15:00:00Z,true,cab/CHG-0001.json,Payments,RLS-1,Rae,Ops,Staging", lines[1]);
        Assert.Equal(EvidenceZip.ManifestHeader.Length, lines[1].Split(',').Length);
        Assert.Single(EvidenceZip.ManifestCsv([], null).TrimEnd().Split("\r\n"));   // no generated files: exactly the header, as before
    }
}
