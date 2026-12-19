using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using ReleaseMgmt.Domain.Common;
using UglyToad.PdfPig;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-181 (D56, D63): CAB output that can be audited and measured. The minutes PDF of a meeting, the change requests and CAB decisions inside the evidence pack (each with a SHA-256 manifest entry), and the
/// metrics M25 to M28 with their CSV and XLSX exports. THE ACCEPTANCE: the metrics tie out to the change lists (every figure is recomputed here from <c>GET /cab/changes</c>, a different way), and with the CAB
/// module off none of it exists: the endpoints answer 404 and the analytics index, workbook and evidence pack carry no CAB entry.
/// </summary>
[Collection("PdfEnvironment")]
public class CabMinutesAndMetricsTests
{
    private const string Licence = "Pdf__QuestPdfLicense";
    private const string W = "2026-12-01T15:00:00Z", W2 = "2026-12-01T16:00:00Z";

    private static async Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string url, object? body = null, int? ifMatch = null)
    {
        using var req = new HttpRequestMessage(m, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (ifMatch is int v) req.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{v}\""));
        return await c.SendAsync(req);
    }
    private static async Task<JsonElement> Ok(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }
    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;
    private static int Ver(JsonElement e) => e.GetProperty("version").GetInt32();
    private static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));
    private static string Text(byte[] pdf) { using var d = PdfDocument.Open(pdf); return string.Join("\n", d.GetPages().Select(p => p.Text)); }
    private static string Squash(string s) => new([.. s.Where(c => !char.IsWhiteSpace(c))]);

    private sealed record World(ApiFactory F, HttpClient Rte, HttpClient Rm, HttpClient Gov, HttpClient Viewer, string RteId, string RmId, string GovId) : IDisposable { public void Dispose() => F.Dispose(); }

    private static async Task<World> Make(bool cab = true, string? licence = "Community")
    {
        Environment.SetEnvironmentVariable(Licence, licence);   // read once, when the host starts
        var f = new ApiFactory();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        if (cab) (await Send(rte, HttpMethod.Post, "/api/v1/modules/cab:enable", new { }, 0)).EnsureSuccessStatusCode();
        return new World(f, rte, rm, gov, viewer, UserId(f, "rte@x.com"), UserId(f, "rm@x.com"), UserId(f, "gov@x.com"));
    }

    // ============================================================ the minutes PDF ============================================================

    [Fact]
    public async Task The_minutes_pdf_holds_attendees_items_decisions_comments_conflicts_and_times_in_utc_with_the_display_zone()
    {
        using var w = await Make();
        var change = await Ok(await Send(w.Rte, HttpMethod.Post, "/api/v1/cab/changes", new { title = "Move the ledger database", changeType = "Normal", rollbackNote = "Restore the snapshot", plannedStartAt = W, plannedEndAt = W2 }));
        change = await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/changes/{Id(change)}:submit", new { }, Ver(change)));
        var m = await Ok(await Send(w.Rm, HttpMethod.Post, "/api/v1/cab/meetings", new { title = "Weekly CAB", startsAt = W, endsAt = W2, chairUserId = w.RmId, attendeeUserIds = new[] { w.GovId, w.RteId }, location = "Room 4" }));
        m = await Ok(await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}/agenda", new { changeRequestId = Id(change), notes = "Ask about the rollback window" }, Ver(m)));
        m = await Ok(await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}:start", new { }, Ver(m)));
        await Ok(await Send(w.Gov, HttpMethod.Post, $"/api/v1/cab/changes/{Id(change)}/decisions", new { decision = "Approved", rationale = "Rollback tested on staging", meetingId = Id(m) }, Ver(change)));
        m = await Ok(await Send(w.Rm, HttpMethod.Patch, $"/api/v1/cab/meetings/{Id(m)}", new { minutes = "Agreed to proceed on Tuesday." }, Ver(m)));

        var res = await w.Viewer.GetAsync($"/api/v1/cab/meetings/{Id(m)}/minutes.pdf");   // any signed-in role reads, like the meeting itself
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/pdf", res.Content.Headers.ContentType!.MediaType);
        var bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(bytes, 0, 5));
        Assert.Equal(Sha(bytes), res.Headers.GetValues("X-Content-SHA256").Single());
        Assert.True(res.Headers.CacheControl!.NoStore && res.Headers.CacheControl.Private);

        var t = Text(bytes);
        foreach (var expected in new[] { "CAB minutes", "Weekly CAB", "Room 4", "Attendees", "Chair", "CHG-0001", "Move the ledger database", "Approved", "Rollback tested on staging", "Ask about the rollback window",
                     "Agreed to proceed on Tuesday.", "Conflicts", "This meeting" })
            Assert.Contains(expected, t.Replace("\n", " "));
        // D51: 15:00 UTC is 09:00 CT on 1 December (CST, UTC−6): the UTC time carries the label and the display zone's reading follows it
        Assert.Contains("UTC", t);
        Assert.Contains("CT", t);
        Assert.Matches(@"15:00.{0,3}16:00 UTC \(09:00.{0,3}10:00 CT\)", t.Replace("\n", " "));
        // every attendee of the roll is named
        foreach (var a in (await Ok(await w.Rm.GetAsync($"/api/v1/cab/meetings/{Id(m)}"))).GetProperty("attendees").EnumerateArray())
            Assert.Contains(a.GetProperty("person").GetProperty("name").GetString()!, t);
    }

    [Fact]
    public async Task The_minutes_pdf_lists_the_conflicts_found_for_an_item()
    {
        using var w = await Make();
        Sql(w.F, "INSERT INTO Holidays(WorkspaceId,Day,Name) VALUES('default','2026-12-01','Founders Day')");
        var change = await Ok(await Send(w.Rte, HttpMethod.Post, "/api/v1/cab/changes", new { title = "On a holiday", changeType = "Normal", rollbackNote = "Redeploy", plannedStartAt = W, plannedEndAt = W2 }));
        change = await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/changes/{Id(change)}:submit", new { }, Ver(change)));
        var m = await Ok(await Send(w.Rm, HttpMethod.Post, "/api/v1/cab/meetings", new { title = "CAB", startsAt = "2026-12-03T15:00:00Z", endsAt = "2026-12-03T16:00:00Z", chairUserId = w.RmId }));
        await Ok(await Send(w.Rm, HttpMethod.Post, $"/api/v1/cab/meetings/{Id(m)}/agenda", new { changeRequestId = Id(change) }, Ver(m)));
        var conflicts = await Ok(await w.Rm.GetAsync($"/api/v1/cab/meetings/{Id(m)}/conflicts"));
        var first = conflicts.GetProperty("items")[0].GetProperty("conflicts");
        Assert.True(first.GetArrayLength() >= 1, "the change sits on a blackout day");
        var bytes = await (await w.Rm.GetAsync($"/api/v1/cab/meetings/{Id(m)}/minutes.pdf")).Content.ReadAsByteArrayAsync();
        var t = Text(bytes).Replace("\n", " ");
        Assert.Contains(first[0].GetProperty("ruleLabel").GetString()!, t);   // the PDF prints what the conflicts endpoint returns
    }

    [Fact]
    public async Task The_minutes_pdf_answers_404_for_an_unknown_meeting_401_when_signed_out_and_404_when_the_module_is_off()
    {
        using var w = await Make();
        Assert.Equal(HttpStatusCode.NotFound, (await w.Rm.GetAsync("/api/v1/cab/meetings/nope/minutes.pdf")).StatusCode);
        var m = await Ok(await Send(w.Rm, HttpMethod.Post, "/api/v1/cab/meetings", new { title = "CAB", startsAt = W, endsAt = W2, chairUserId = w.RmId }));
        var anon = w.F.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/api/v1/cab/meetings/{Id(m)}/minutes.pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await w.Rm.GetAsync($"/api/v1/cab/meetings/{Id(m)}/minutes.pdf")).StatusCode);
        (await Send(w.Rte, HttpMethod.Post, "/api/v1/modules/cab:disable", new { }, 1)).EnsureSuccessStatusCode();   // the data is kept, the endpoint is gone
        var off = await w.Rm.GetAsync($"/api/v1/cab/meetings/{Id(m)}/minutes.pdf");
        Assert.Equal(HttpStatusCode.NotFound, off.StatusCode);
        Assert.Empty(await off.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Without_a_licence_the_minutes_say_so_in_a_readable_422_like_the_other_pdfs()
    {
        using var w = await Make(licence: null);
        try
        {
            var m = await Ok(await Send(w.Rm, HttpMethod.Post, "/api/v1/cab/meetings", new { title = "CAB", startsAt = W, endsAt = W2, chairUserId = w.RmId }));
            var r = await w.Rm.GetAsync($"/api/v1/cab/meetings/{Id(m)}/minutes.pdf");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            var body = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
            Assert.Contains("Pdf:QuestPdfLicense", body.GetProperty("message").GetString());
        }
        finally { Environment.SetEnvironmentVariable(Licence, "Community"); }
    }

    // ============================================================ the evidence pack ============================================================

    private static async Task<(PdfExportTests.Env Env, string Key)> PackWorld(bool cab, bool linkChange = true)
    {
        var e = await PdfExportTests.Setup();
        string key = "";
        if (cab)
        {
            (await Send(e.Rte, HttpMethod.Post, "/api/v1/modules/cab:enable", new { }, 0)).EnsureSuccessStatusCode();
            if (linkChange)
            {
                var ch = await Ok(await Send(e.Rte, HttpMethod.Post, "/api/v1/cab/changes", new { title = "Deploy R26.10, with = and , in it", changeType = "Normal", releaseTrainId = "t1", rollbackNote = "Roll back", plannedStartAt = W, plannedEndAt = W2 }));
                ch = await Ok(await Send(e.Rte, HttpMethod.Post, $"/api/v1/cab/changes/{Id(ch)}:submit", new { }, Ver(ch)));
                await Ok(await Send(e.Gov, HttpMethod.Post, $"/api/v1/cab/changes/{Id(ch)}/decisions", new { decision = "Approved", rationale = "Reviewed against the evidence" }, Ver(ch)));
                key = ch.GetProperty("key").GetString()!;
            }
        }
        return (e, key);
    }

    private static async Task<(ZipArchive Zip, byte[] Bytes, string Manifest)> Pack(PdfExportTests.Env e)
    {
        var id = (await PdfExportTests.Enqueue(e.Rte, "EvidencePack", "zip")).GetProperty("id").GetString()!;
        await e.Run();
        var res = await e.Rte.GetAsync($"/api/v1/export-jobs/{id}/file");
        res.EnsureSuccessStatusCode();
        var bytes = await res.Content.ReadAsByteArrayAsync();
        var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        return (zip, bytes, new StreamReader(zip.GetEntry("manifest.csv")!.Open(), Encoding.UTF8).ReadToEnd());
    }

    private static byte[] Entry(ZipArchive z, string name) { using var s = z.GetEntry(name)!.Open(); var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray(); }

    [SqliteOnlyFact("analytics by design: the evidence pack embeds the metric snapshot computed by db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task The_evidence_pack_carries_the_linked_change_requests_and_decisions_with_sha256_manifest_entries_that_match_the_bytes_and_the_pdf()
    {
        var (e, key) = await PackWorld(cab: true); using var _f = e.F;
        var (zip, _, manifest) = await Pack(e);
        using var _z = zip;
        var path = $"cab/{key}.json";
        Assert.Contains(path, zip.Entries.Select(x => x.FullName));

        var bytes = Entry(zip, path);
        var json = JsonDocument.Parse(bytes).RootElement;
        Assert.Equal(key, json.GetProperty("changeKey").GetString());
        Assert.Equal("Approved", json.GetProperty("status").GetString());
        var decision = json.GetProperty("decisions").EnumerateArray().Single();
        Assert.Equal("Approved", decision.GetProperty("decision").GetString());
        Assert.Equal("Reviewed against the evidence", decision.GetProperty("rationale").GetString());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", decision.GetProperty("decidedAt").GetString()!);   // UTC ISO-8601

        // the manifest lists it: header unchanged, two attachments first, the CAB file after them, hashed over exactly the bytes in the ZIP
        var lines = manifest.TrimEnd().Split("\r\n");
        Assert.Equal("name,size,sha256,gate_or_task,uploader,uploaded_at,locked,zip_path,workspace,release_key,owner,team,environments", lines[0]);
        Assert.Equal(4, lines.Length);
        var row = lines.Single(l => l.Contains(path));
        Assert.Equal(lines[^1], row);
        Assert.Contains($",{bytes.Length},{Sha(bytes)},", row);
        Assert.Contains($"ChangeRequest: {key}", row);
        Assert.Contains("ReleaseOS (generated)", row);

        // the PDF in the pack prints the same hash (section 10), so the paper and the manifest agree
        var pdf = Entry(zip, zip.Entries.Single(x => x.FullName.EndsWith(".pdf")).FullName);
        var text = Text(pdf);
        Assert.Contains("CAB change requests and decisions (1)", text.Replace("\n", " "));
        Assert.Contains(Sha(bytes), Squash(text));
        Assert.Contains(key, text);
        Assert.Contains("Reviewed against the evidence", text.Replace("\n", " "));
    }

    [SqliteOnlyFact("analytics by design: the evidence pack embeds the metric snapshot computed by db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task The_pdf_only_pack_has_the_cab_section_but_no_extra_files()
    {
        var (e, key) = await PackWorld(cab: true); using var _f = e.F;
        var id = (await PdfExportTests.Enqueue(e.Rte, "EvidencePack", "pdf")).GetProperty("id").GetString()!;
        await e.Run();
        var pdf = await (await e.Rte.GetAsync($"/api/v1/export-jobs/{id}/file")).Content.ReadAsByteArrayAsync();
        Assert.Contains(key, Text(pdf));
    }

    [SqliteOnlyFact("analytics by design: the evidence pack embeds the metric snapshot computed by db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task With_the_module_on_and_no_change_linked_the_pack_says_so_and_adds_no_files()
    {
        var (e, _) = await PackWorld(cab: true, linkChange: false); using var _f = e.F;
        var (zip, _, manifest) = await Pack(e);
        using var _z = zip;
        Assert.DoesNotContain(zip.Entries, x => x.FullName.StartsWith("cab/"));
        Assert.Equal(3, manifest.TrimEnd().Split("\r\n").Length);
        var text = Text(Entry(zip, zip.Entries.Single(x => x.FullName.EndsWith(".pdf")).FullName)).Replace("\n", " ");
        Assert.Contains("CAB change requests and decisions (0)", text);
        Assert.Contains("No change request is linked to this train", text);
    }

    [SqliteOnlyFact("analytics by design: the evidence pack embeds the metric snapshot computed by db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task With_the_module_off_the_pack_has_no_cab_file_no_manifest_row_and_no_heading_even_when_changes_exist()
    {
        var (e, key) = await PackWorld(cab: true); using var _f = e.F;
        (await Send(e.Rte, HttpMethod.Post, "/api/v1/modules/cab:disable", new { }, 1)).EnsureSuccessStatusCode();   // the change and its decision are still in the database
        Assert.Equal("1", Scalar(e.F, $"SELECT COUNT(*) FROM ChangeRequests WHERE ChangeKey='{key}'"));
        var (zip, _, manifest) = await Pack(e);
        using var _z = zip;
        Assert.DoesNotContain(zip.Entries, x => x.FullName.StartsWith("cab/"));
        Assert.DoesNotContain("cab/", manifest);
        Assert.DoesNotContain("ChangeRequest", manifest);
        Assert.Equal(3, manifest.TrimEnd().Split("\r\n").Length);
        var text = Text(Entry(zip, zip.Entries.Single(x => x.FullName.EndsWith(".pdf")).FullName)).Replace("\n", " ");
        Assert.DoesNotContain("CAB change requests", text);
        Assert.DoesNotContain("CAB decisions", text); Assert.DoesNotContain("Files in the ZIP", text);
    }

    [SqliteOnlyFact("analytics by design: the evidence pack embeds the metric snapshot computed by db/analytics.sql (SQLite SQL, not ported to Postgres, REOS-198 step 3)")]
    public async Task A_workspace_that_never_enabled_the_module_gets_the_pack_it_always_got()
    {
        var (e, _) = await PackWorld(cab: false); using var _f = e.F;
        var (zip, _, manifest) = await Pack(e);
        using var _z = zip;
        Assert.DoesNotContain(zip.Entries, x => x.FullName.StartsWith("cab/"));
        Assert.Equal(3, manifest.TrimEnd().Split("\r\n").Length);
    }

    // ============================================================ the metrics ============================================================

    private sealed record Chg(string Key, string Type, string Created, string? Submitted, string? Decided, string? Implemented, string? Train);

    /// <summary>Changes written through the real triggers with chosen stamps (the service stamps the clock; these tests need known gaps), linked to releases that ended well, badly or were aborted.</summary>
    private static void Seed(World w, params (string Id, string Type, string Created, int SubmitH, string? Decision, int DecideH, int? ImplementH, string? Train)[] changes)
    {
        Sql(w.F, @"
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CurrentStatus,CloseCode,ActualEndAt,CreatedAt,UpdatedAt) VALUES
              ('tok','Good','2026-11-10','Complete','Successful','2026-11-10T10:00:00Z','2026-11-01T00:00:00Z','2026-11-10T10:00:00Z'),
              ('tbad','Bad','2026-11-11','Complete','Unsuccessful','2026-11-11T10:00:00Z','2026-11-01T00:00:00Z','2026-11-11T10:00:00Z'),
              ('tabort','Aborted','2026-11-12','Aborted',NULL,'2026-11-12T10:00:00Z','2026-11-01T00:00:00Z','2026-11-12T10:00:00Z'),
              ('topen','Open','2026-12-30','Planning',NULL,NULL,'2026-11-01T00:00:00Z','2026-11-01T00:00:00Z');");
        static string At(string iso, int hours) => DateTime.Parse(iso, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal).AddHours(hours).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        foreach (var c in changes)
        {
            var sub = At(c.Created, c.SubmitH);
            var sb = new StringBuilder($"INSERT INTO ChangeRequests(Id,ChangeKey,Title,ChangeType,RequestedByUserId,CreatedByUserId,ReleaseTrainId,CreatedAt) VALUES('{c.Id}','CHG-{c.Id}','Change {c.Id}','{c.Type}','{w.RteId}','{w.RteId}',{(c.Train is null ? "NULL" : $"'{c.Train}'")},'{c.Created}');");
            sb.Append($"UPDATE ChangeRequests SET Status='Submitted', SubmittedAt='{sub}', LastChangedByUserId='{w.RteId}' WHERE Id='{c.Id}';");
            if (c.Decision is not null)
            {
                var dec = At(sub, c.DecideH);
                sb.Append($"INSERT INTO CabDecisions(Id,ChangeRequestId,Decision,DecidedByUserId,DecidedAt) VALUES('d-{c.Id}','{c.Id}','{c.Decision}','{w.GovId}','{dec}');");
                sb.Append($"UPDATE ChangeRequests SET Status='{c.Decision}', DecidedByUserId='{w.GovId}', DecidedAt='{dec}', LastChangedByUserId='{w.GovId}' WHERE Id='{c.Id}';");
            }
            if (c.ImplementH is int ih) sb.Append($"UPDATE ChangeRequests SET Status='Implemented', ImplementedAt='{At(c.Created, ih)}', LastChangedByUserId='{w.RteId}' WHERE Id='{c.Id}';");
            Sql(w.F, sb.ToString());
        }
    }

    private static Task SeedStandard(World w)
    {
        Seed(w,
            ("a1", "Standard", "2026-11-02T08:00:00Z", 1, "Approved", 5, 30, "tok"),
            ("a2", "Standard", "2026-11-03T08:00:00Z", 2, "Approved", 8, 50, "tok"),
            ("a3", "Standard", "2026-11-04T08:00:00Z", 1, "Approved", 3, 20, "tbad"),
            ("n1", "Normal", "2026-11-05T08:00:00Z", 3, "Approved", 27, 120, "tok"),
            ("n2", "Normal", "2026-11-06T08:00:00Z", 4, "Approved", 52, 200, "tok"),
            ("n3", "Normal", "2026-11-07T08:00:00Z", 2, "Approved", 30, 96, "tbad"),
            ("n4", "Normal", "2026-11-08T08:00:00Z", 5, "Approved", 100, 310, "tabort"),
            ("n5", "Normal", "2026-11-09T08:00:00Z", 3, "Rejected", 20, null, null),
            ("n6", "Normal", "2026-11-10T08:00:00Z", 2, null, 0, null, null),
            ("n7", "Normal", "2026-11-11T08:00:00Z", 2, "Approved", 40, 70, "topen"),   // implemented, but its release has not ended: counted, not measured
            ("n8", "Normal", "2026-11-12T08:00:00Z", 2, "Approved", 10, 60, null),       // implemented with no release at all: counted, not measured
            ("e1", "Emergency", "2026-11-13T08:00:00Z", 1, null, 0, 4, "tbad"),
            ("e2", "Emergency", "2026-11-14T08:00:00Z", 1, null, 0, 6, "tok"));
        return Task.CompletedTask;
    }

    private const string Q = "?from=2026-11-01&to=2026-12-31&now=2026-12-01T12:00:00Z";

    private static async Task<JsonElement[]> Rows(HttpClient c, string metric)
    {
        var body = await Ok(await c.GetAsync($"/api/v1/analytics/{metric}{Q}"));
        return [.. body.GetProperty("rows").EnumerateArray()];
    }
    private static async Task<List<JsonElement>> Changes(HttpClient c) => [.. (await Ok(await c.GetAsync("/api/v1/cab/changes"))).EnumerateArray()];
    private static DateTime T(JsonElement e, string p) => DateTime.Parse(e.GetProperty(p).GetString()!, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
    private static bool Has(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String;
    private static double? Median(IEnumerable<double> xs) { var s = xs.Order().ToArray(); return s.Length == 0 ? null : s[(s.Length + 1) / 2 - 1]; }
    private static double? P90(IEnumerable<double> xs) { var s = xs.Order().ToArray(); return s.Length == 0 ? null : s[Math.Max(1, (int)(0.9 * s.Length + 0.999)) - 1]; }
    private static void Near(double? want, JsonElement got, string what)
    {
        if (want is null) { Assert.Equal(JsonValueKind.Null, got.ValueKind); return; }
        Assert.True(Math.Abs(want.Value - got.GetDouble()) <= 0.051, $"{what}: metric says {got.GetDouble()}, the list says {want}");
    }
    private static JsonElement Row(JsonElement[] rows, string type) => rows.Single(r => r.GetProperty("changeType").GetString() == type);

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task Change_lead_time_ties_out_to_the_change_list()
    {
        using var w = await Make(); await SeedStandard(w);
        var list = await Changes(w.Rte);
        var rows = await Rows(w.Rte, "M25");
        Assert.Equal(["Standard", "Normal", "Emergency", "All"], rows.Select(r => r.GetProperty("changeType").GetString()!));
        foreach (var type in new[] { "Standard", "Normal", "Emergency", "All" })
        {
            var hours = list.Where(c => (type == "All" || c.GetProperty("changeType").GetString() == type) && Has(c, "implementedAt")).Select(c => (T(c, "implementedAt") - T(c, "createdAt")).TotalHours).ToList();
            var row = Row(rows, type);
            Assert.Equal(hours.Count, row.GetProperty("changes").GetInt64());
            Near(Median(hours), row.GetProperty("medianH"), $"{type} median");
            Near(P90(hours), row.GetProperty("p90H"), $"{type} p90");
            Near(hours.Max(), row.GetProperty("maxH"), $"{type} max");
        }
        Assert.Equal(rows.Where(r => r.GetProperty("changeType").GetString() != "All").Sum(r => r.GetProperty("changes").GetInt64()), Row(rows, "All").GetProperty("changes").GetInt64());
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task Change_approval_time_ties_out_to_the_change_list_and_leaves_out_an_emergency_implemented_before_any_decision()
    {
        using var w = await Make(); await SeedStandard(w);
        var list = await Changes(w.Rte);
        var rows = await Rows(w.Rte, "M26");
        Assert.DoesNotContain(rows, r => r.GetProperty("changeType").GetString() == "Emergency");   // e1 and e2 were implemented first and never approved before
        foreach (var type in new[] { "Standard", "Normal", "All" })
        {
            var hours = list.Where(c => (type == "All" || c.GetProperty("changeType").GetString() == type) && Has(c, "decidedAt") && Has(c, "submittedAt")).Select(c => (T(c, "decidedAt") - T(c, "submittedAt")).TotalHours).ToList();
            var row = Row(rows, type);
            Assert.Equal(hours.Count, row.GetProperty("decided").GetInt64());
            Near(Median(hours), row.GetProperty("medianH"), $"{type} median");
            Near(P90(hours), row.GetProperty("p90H"), $"{type} p90");
            Near(hours.Max(), row.GetProperty("maxH"), $"{type} max");
        }
        // a Rejected change counts: it was decided (n5, 20 h)
        Assert.Contains(list, c => c.GetProperty("status").GetString() == "Rejected");
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task Emergency_share_ties_out_to_the_change_list_and_does_not_count_cancelled_changes()
    {
        using var w = await Make(); await SeedStandard(w);
        Sql(w.F, $@"INSERT INTO ChangeRequests(Id,ChangeKey,Title,ChangeType,RequestedByUserId,CreatedByUserId,CreatedAt) VALUES('x1','CHG-x1','Cancelled one','Emergency','{w.RteId}','{w.RteId}','2026-11-15T08:00:00Z');
            UPDATE ChangeRequests SET Status='Submitted', SubmittedAt='2026-11-15T09:00:00Z', LastChangedByUserId='{w.RteId}' WHERE Id='x1';
            UPDATE ChangeRequests SET Status='Cancelled', LastChangedByUserId='{w.RteId}' WHERE Id='x1';");
        var list = (await Changes(w.Rte)).Where(c => c.GetProperty("status").GetString() != "Cancelled").ToList();
        var row = (await Rows(w.Rte, "M27")).Single();
        Assert.Equal(list.Count, row.GetProperty("changes").GetInt64());
        foreach (var (type, col) in new[] { ("Standard", "standard"), ("Normal", "normal"), ("Emergency", "emergency") })
            Assert.Equal(list.Count(c => c.GetProperty("changeType").GetString() == type), row.GetProperty(col).GetInt64());
        Near(Math.Round(100.0 * list.Count(c => c.GetProperty("changeType").GetString() == "Emergency") / list.Count, 1), row.GetProperty("emergencyPct"), "share");
        Assert.Equal(row.GetProperty("changes").GetInt64(), row.GetProperty("standard").GetInt64() + row.GetProperty("normal").GetInt64() + row.GetProperty("emergency").GetInt64());
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task Change_failure_rate_by_type_ties_out_to_the_changes_and_the_releases_they_shipped_in()
    {
        using var w = await Make(); await SeedStandard(w);
        var list = await Changes(w.Rte);
        var trains = new Dictionary<string, (string Status, string? Close)> { ["tok"] = ("Complete", "Successful"), ["tbad"] = ("Complete", "Unsuccessful"), ["tabort"] = ("Aborted", null), ["topen"] = ("Planning", null) };
        var rows = await Rows(w.Rte, "M28");
        foreach (var type in new[] { "Standard", "Normal", "Emergency", "All" })
        {
            var mine = list.Where(c => (type == "All" || c.GetProperty("changeType").GetString() == type) && Has(c, "implementedAt")).ToList();
            var ended = mine.Where(c => c.GetProperty("release").ValueKind == JsonValueKind.Object && trains[c.GetProperty("release").GetProperty("id").GetString()!].Status is "Complete" or "Aborted").ToList();
            var failed = ended.Where(c => { var t = trains[c.GetProperty("release").GetProperty("id").GetString()!]; return t.Status == "Aborted" || t.Close == "Unsuccessful"; }).ToList();
            var row = Row(rows, type);
            Assert.Equal(mine.Count, row.GetProperty("implemented").GetInt64());
            Assert.Equal(ended.Count, row.GetProperty("measured").GetInt64());
            Assert.Equal(failed.Count, row.GetProperty("failed").GetInt64());
            Near(ended.Count == 0 ? null : Math.Round(100.0 * failed.Count / ended.Count, 1), row.GetProperty("changeFailPct"), $"{type} rate");
        }
        // concrete: 11 implemented, 9 measured (n7's release is still open and n8 has none), 4 failed (a3, n3, n4 aborted, e1)
        var all = Row(rows, "All");
        Assert.Equal(11, all.GetProperty("implemented").GetInt64());
        Assert.Equal(9, all.GetProperty("measured").GetInt64());
        Assert.Equal(4, all.GetProperty("failed").GetInt64());
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task The_period_narrows_the_metrics_the_way_it_narrows_the_list()
    {
        using var w = await Make(); await SeedStandard(w);
        var body = await Ok(await w.Rte.GetAsync("/api/v1/analytics/M25?from=2026-11-02&to=2026-11-03&now=2026-12-01T12:00:00Z"));   // a1 (implemented 3 Nov 14:00) only; a2 follows on 5 Nov
        var all = body.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("changeType").GetString() == "All");
        Assert.Equal(1, all.GetProperty("changes").GetInt64());
        Assert.Equal(30.0, all.GetProperty("medianH").GetDouble());
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task Metrics_exports_in_csv_and_xlsx_carry_the_same_rows_as_the_json()
    {
        using var w = await Make(); await SeedStandard(w);
        foreach (var metric in new[] { "M25", "M26", "M27", "M28" })
        {
            var body = await Ok(await w.Rte.GetAsync($"/api/v1/analytics/{metric}{Q}"));
            var columns = body.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToArray();
            var rows = body.GetProperty("rows").EnumerateArray().ToArray();

            var csvRes = await w.Rte.GetAsync($"/api/v1/analytics/{metric}/csv{Q}");
            Assert.Equal(HttpStatusCode.OK, csvRes.StatusCode);
            Assert.Equal("text/csv", csvRes.Content.Headers.ContentType!.MediaType);
            var csv = Encoding.UTF8.GetString(await csvRes.Content.ReadAsByteArrayAsync()).TrimStart('\uFEFF').TrimEnd().Split("\r\n");
            Assert.Equal(rows.Length + 1, csv.Length);
            Assert.StartsWith(columns[0], csv[0]);
            for (var i = 0; i < rows.Length; i++)
            {
                var cells = csv[i + 1].Split(',');
                Assert.Equal(columns.Length, cells.Length);
                for (var c = 0; c < columns.Length; c++)
                {
                    var v = rows[i].GetProperty(Camel(columns[c]));
                    var want = v.ValueKind switch { JsonValueKind.Null => "", JsonValueKind.String => v.GetString()!, _ => v.GetDouble().ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture) };
                    Assert.Equal(want, cells[c]);
                }
            }

            var xr = await w.Rte.GetAsync($"/api/v1/analytics/{metric}/xlsx{Q}");
            Assert.Equal(HttpStatusCode.OK, xr.StatusCode);
            using var wb = new XLWorkbook(new MemoryStream(await xr.Content.ReadAsByteArrayAsync()));
            var ws = wb.Worksheet(metric);
            Assert.Equal(rows.Length + 1, ws.RangeUsed()!.RowCount());
            for (var i = 0; i < rows.Length; i++)
            {
                var first = rows[i].EnumerateObject().First().Value;
                var cell = ws.Cell(i + 2, 1);
                if (first.ValueKind == JsonValueKind.String) Assert.Equal(first.GetString(), cell.GetString()); else Assert.Equal(first.GetDouble(), cell.GetDouble());
            }
        }
    }

    private static string Camel(string snake) { var p = snake.Split('_'); return p[0] + string.Concat(p.Skip(1).Select(x => char.ToUpperInvariant(x[0]) + x[1..])); }

    // ============================================================ the module off ============================================================

    private static async Task<string[]> Index(HttpClient c) => [.. (await Ok(await c.GetAsync("/api/v1/analytics"))).EnumerateArray().Select(m => m.GetProperty("id").GetString()!)];
    private static async Task<int> WorkbookSheets(HttpClient c)
    {
        var r = await c.GetAsync($"/api/v1/analytics/xlsx{Q}");
        r.EnsureSuccessStatusCode();
        using var wb = new XLWorkbook(new MemoryStream(await r.Content.ReadAsByteArrayAsync()));
        return wb.Worksheets.Count;
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task With_the_module_off_the_analytics_index_workbook_and_every_cab_metric_route_do_not_exist()
    {
        using var w = await Make(cab: false);
        Assert.Equal(Enumerable.Range(1, 24).Concat(Enumerable.Range(29, 8)).Select(i => $"M{i}"), await Index(w.Rte));   // REOS-215: M29..M36 (gates) are core, so they are listed with the module off too   // the analytics tab entries are absent
        Assert.Equal(33, await WorkbookSheets(w.Rte));                                    // Parameters + the 24 core metrics and the 8 gate metrics (REOS-215)
        foreach (var m in new[] { "M25", "M26", "M27", "M28", "m25", "change_lead_time", "emergency_share" })
            foreach (var suffix in new[] { "", "/xlsx", "/csv" })
            {
                var r = await w.Rte.GetAsync($"/api/v1/analytics/{m}{suffix}{Q}");
                Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{m}{suffix}: {(int)r.StatusCode}");
                Assert.Empty(await r.Content.ReadAsByteArrayAsync());
            }
        Assert.Equal(HttpStatusCode.OK, (await w.Rte.GetAsync($"/api/v1/analytics/M1{Q}")).StatusCode);   // the core is untouched
        Assert.Equal(HttpStatusCode.OK, (await w.Rte.GetAsync($"/api/v1/analytics/M1/csv{Q}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Rte.GetAsync("/api/v1/cab/changes")).StatusCode);
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task Switching_the_module_on_adds_the_four_metrics_everywhere_and_switching_it_off_removes_them_but_keeps_the_data()
    {
        using var w = await Make(); await SeedStandard(w);
        Assert.Equal(Enumerable.Range(1, 36).Select(i => $"M{i}"), await Index(w.Rte));
        Assert.Equal(37, await WorkbookSheets(w.Rte));
        var entry = (await Ok(await w.Rte.GetAsync("/api/v1/analytics"))).EnumerateArray().Single(m => m.GetProperty("id").GetString() == "M25");
        Assert.Equal("cab", entry.GetProperty("module").GetString());

        (await Send(w.Rte, HttpMethod.Post, "/api/v1/modules/cab:disable", new { }, 1)).EnsureSuccessStatusCode();
        Assert.Equal(Enumerable.Range(1, 24).Concat(Enumerable.Range(29, 8)).Select(i => $"M{i}"), await Index(w.Rte));   // REOS-215: M29..M36 (gates) are core, so they are listed with the module off too
        Assert.Equal(33, await WorkbookSheets(w.Rte));
        Assert.Equal(HttpStatusCode.NotFound, (await w.Rte.GetAsync($"/api/v1/analytics/M28{Q}")).StatusCode);
        Assert.Equal("11", Scalar(w.F, "SELECT COUNT(*) FROM ChangeRequests WHERE ImplementedAt IS NOT NULL"));
    }

    [SqliteOnlyFact("analytics by design: depends on db/analytics.sql (metrics, snapshots, workbooks), SQLite SQL not ported to Postgres (REOS-198 step 3)")]
    public async Task The_full_workbook_with_the_module_on_holds_a_sheet_per_cab_metric_with_the_json_rows()
    {
        using var w = await Make(); await SeedStandard(w);
        var r = await w.Rte.GetAsync($"/api/v1/analytics/xlsx{Q}");
        using var wb = new XLWorkbook(new MemoryStream(await r.Content.ReadAsByteArrayAsync()));
        Assert.Equal(["Parameters", .. Enumerable.Range(1, 36).Select(i => $"M{i}")], wb.Worksheets.Select(s => s.Name).ToArray());
        foreach (var metric in new[] { "M25", "M26", "M27", "M28" })
            Assert.Equal((await Rows(w.Rte, metric)).Length + 1, wb.Worksheet(metric).RangeUsed()!.RowCount());
    }

    [Fact]
    public async Task Signed_out_callers_get_401_for_the_new_routes()
    {
        using var w = await Make(); await SeedStandard(w);
        var anon = w.F.CreateClient();
        foreach (var url in new[] { $"/api/v1/analytics/M25/csv{Q}", $"/api/v1/analytics/M25{Q}", "/api/v1/cab/meetings/x/minutes.pdf" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(url)).StatusCode);
    }
}
