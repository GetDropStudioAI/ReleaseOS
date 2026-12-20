using System.Data.Common;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReleaseMgmt.Infrastructure.Offboarding;

public sealed record ArchiveFileEntry(string Path, long Bytes, string Sha256, string Kind, string? Table, long? Rows, string? Source);
public sealed record ArchiveNote(string Table, string Reason);
public sealed record ArchiveManifest(string Format, int Version, ArchiveTenant Tenant, string ExportedAt, int Tables, long Rows, string DataSha256, IReadOnlyList<ArchiveFileEntry> Files, IReadOnlyList<ArchiveNote> NotExported);
public sealed record ArchiveTenant(string Id, string Slug, string Name, string Region);
public sealed record ArchiveResult(string ArchiveSha256, long ArchiveBytes, string ManifestSha256, string DataSha256, int TableCount, long RowCount, int FileCount, ArchiveManifest Manifest);
public sealed record ImportResult(bool Matches, int Tables, long Rows, string ExpectedDataSha256, string ActualDataSha256, IReadOnlyList<string> Differences);

/// <summary>A failure that retrying cannot fix (a file the database names is missing or does not match its recorded hash). The export job turns it into a dead letter and an alert, never a silent gap.</summary>
public sealed class ArchiveException(string message) : Exception(message);

/// <summary>A write-only stream that hashes and counts what passes through it.</summary>
internal sealed class HashingStream(Stream inner, bool leaveOpen = true) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    public long Count { get; private set; }
    public string Hex() => Convert.ToHexStringLower(_hash.GetHashAndReset());
    public override void Write(byte[] buffer, int offset, int count) { _hash.AppendData(buffer, offset, count); inner.Write(buffer, offset, count); Count += count; }
    public override void Write(ReadOnlySpan<byte> buffer) { _hash.AppendData(buffer); inner.Write(buffer); Count += buffer.Length; }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { _hash.AppendData(buffer.Span); await inner.WriteAsync(buffer, ct); Count += buffer.Length; }
    public override void Flush() => inner.Flush();
    public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) { _hash.Dispose(); if (!leaveOpen) inner.Dispose(); } base.Dispose(disposing); }
}

/// <summary>
/// REOS-205: the tenant export archive. A ZIP with <c>data/&lt;Table&gt;.jsonl</c> (one JSON object per row, rows in rowid order, so the same rows always give the same bytes), the attached evidence files
/// (<c>evidence/</c>), the generated evidence packs and report files (<c>evidence-packs/</c>, each with its own manifest.csv inside), <c>manifest.json</c> (every file with its SHA-256, the tables left out and why, the
/// data checksum) and <c>SHA256SUMS</c> (the same hashes in the format <c>sha256sum -c</c> reads). The data checksum is the SHA-256 of the sorted lines <c>path TAB sha256</c> of the data files; an import into a clean
/// instance re-exports its own rows through the same code and must reproduce it (<see cref="ImportAsync"/>), table by table.
/// </summary>
public static class TenantArchive
{
    public const string Format = "releaseos-tenant-export";
    public const int FormatVersion = 1;
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // ---- one table as JSON Lines ------------------------------------------------------------------------------------------------------------

    /// <summary>Writes the tenant's rows of one table to <paramref name="output"/> as JSON Lines (rows in rowid order). Returns the row count.</summary>
    public static async Task<long> WriteTableAsync(DbConnection c, DbTransaction? tx, IReadOnlyDictionary<string, TableRef> map, string table, string tenantId, Stream output, CancellationToken ct)
    {
        var order = await TenantDataMap.RowOrderAsync(c, tx, table, ct);
        await using var cmd = TenantDataMap.Command(c, tx, $"SELECT * FROM \"{table}\" WHERE {TenantDataMap.Predicate(map, table)} ORDER BY {order}", ("@t", tenantId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        long rows = 0;
        using var ms = new MemoryStream();
        while (await r.ReadAsync(ct))
        {
            ms.SetLength(0);
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                for (var i = 0; i < r.FieldCount; i++)
                {
                    w.WritePropertyName(r.GetName(i));
                    if (r.IsDBNull(i)) { w.WriteNullValue(); continue; }
                    switch (r.GetValue(i))
                    {
                        case long l: w.WriteNumberValue(l); break;
                        case int n: w.WriteNumberValue(n); break;
                        case double d when double.IsFinite(d): w.WriteNumberValue(d); break;
                        case string s: w.WriteStringValue(s); break;
                        case byte[] b: w.WriteStartObject(); w.WriteString("$b64", Convert.ToBase64String(b)); w.WriteEndObject(); break;
                        case var other: throw new ArchiveException($"{table}.{r.GetName(i)} holds a value of type {other.GetType().Name} that the export format cannot carry");
                    }
                }
                w.WriteEndObject();
            }
            ms.WriteByte((byte)'\n');
            ms.Position = 0; await ms.CopyToAsync(output, ct);
            rows++;
        }
        return rows;
    }

    private static string Sha(IEnumerable<(string Path, string Sha)> files) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => $"{f.Path}\t{f.Sha}\n")))));

    public static string DataChecksum(IEnumerable<ArchiveFileEntry> files) => Sha(files.Where(f => f.Kind == "data").Select(f => (f.Path, f.Sha256)));

    private static string SafeName(string name)
    {
        var s = new string([.. name.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_')]).Trim('.');
        return s.Length == 0 ? "file" : s.Length > 100 ? s[..100] : s;
    }

    // ---- write -------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the archive to <paramref name="zipPath"/> (the caller moves it into place). Reads the database inside one read transaction (a consistent snapshot). Attached files and generated packs are copied by hash:
    /// a file the database names but the disk does not have, or whose bytes no longer match the recorded SHA-256, is an <see cref="ArchiveException"/> (an export that silently lacked evidence would be worse than none).
    /// </summary>
    public static async Task<ArchiveResult> WriteAsync(DbConnection c, string tenantId, ArchiveTenant tenant, DateTime exportedAt, string zipPath, Func<string, string?> attachmentPath, Func<string, string?> exportFilePath, CancellationToken ct)
    {
        var map = await TenantDataMap.ClassifyAsync(c, null, ct);
        var entries = new List<ArchiveFileEntry>();
        var skipped = new List<ArchiveNote>();
        await using var snapshot = TenantDataMap.IsPostgres(c) ? await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct) : await c.BeginTransactionAsync(ct);   // Postgres: one snapshot for the whole export (READ COMMITTED would take one per statement)
        await using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        ArchiveManifest? built; byte[]? builtBytes;
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
        {
            var stamp = new DateTimeOffset(exportedAt, TimeSpan.Zero);
            // data files
            foreach (var t in map.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (TenantDataMap.NotExported.TryGetValue(t, out var why)) { skipped.Add(new(t, why)); continue; }
                var path = $"data/{t}.jsonl";
                var e = zip.CreateEntry(path, CompressionLevel.Optimal); e.LastWriteTime = stamp;
                long rows; string hash;
                await using (var es = e.Open()) await using (var hs = new HashingStream(es))
                {
                    rows = await WriteTableAsync(c, snapshot, map, t, tenantId, hs, ct);
                    await hs.FlushAsync(ct); hash = hs.Hex();
                    entries.Add(new(path, hs.Count, hash, "data", t, rows, null));
                }
            }
            // attached evidence files
            var attachments = new List<(string Id, string Train, string FileName, string Path, string Sha, long Size)>();
            await using (var cmd = TenantDataMap.Command(c, snapshot, $"SELECT \"Id\", \"ReleaseTrainId\", \"FileName\", \"StoragePath\", \"Sha256\", \"SizeBytes\" FROM \"Attachments\" WHERE {TenantDataMap.Predicate(map, "Attachments")} ORDER BY \"Id\"", ("@t", tenantId)))
            await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) attachments.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5)));
            foreach (var a in attachments)
                entries.Add(await CopyFileAsync(zip, stamp, $"evidence/{a.Train}/{a.Id}-{SafeName(a.FileName)}", "evidence", attachmentPath(a.Path), $"attachment {a.Id} ({a.FileName})", a.Sha, ct, source: $"Attachments:{a.Id}"));
            // generated evidence packs and reports
            var packs = new List<(string Id, string FileName, string Path, string? Sha)>();
            await using (var cmd = TenantDataMap.Command(c, snapshot, $"SELECT \"Id\", \"FileName\", \"StoragePath\", \"Sha256\" FROM \"ExportJobs\" WHERE \"Status\"='Done' AND \"StoragePath\" IS NOT NULL AND {TenantDataMap.Predicate(map, "ExportJobs")} ORDER BY \"Id\"", ("@t", tenantId)))
            await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) packs.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
            foreach (var p in packs)
                entries.Add(await CopyFileAsync(zip, stamp, $"evidence-packs/{p.Id}-{SafeName(p.FileName)}", "evidence-pack", exportFilePath(p.Path), $"export {p.Id} ({p.FileName})", p.Sha, ct, source: $"ExportJobs:{p.Id}"));
            // manifest
            var dataFiles = entries.Where(f => f.Kind == "data").ToList();
            var manifest = new ArchiveManifest(Format, FormatVersion, tenant, exportedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), dataFiles.Count, dataFiles.Sum(f => f.Rows ?? 0), DataChecksum(entries),
                [.. entries.OrderBy(f => f.Path, StringComparer.Ordinal)], skipped);
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJson);
            var me = zip.CreateEntry("manifest.json", CompressionLevel.Optimal); me.LastWriteTime = stamp;
            await using (var s = me.Open()) await s.WriteAsync(manifestBytes, ct);
            var sums = string.Concat(manifest.Files.Select(f => $"{f.Sha256}  {f.Path}\n"));
            var se = zip.CreateEntry("SHA256SUMS", CompressionLevel.Optimal); se.LastWriteTime = stamp;
            await using (var s = se.Open()) await s.WriteAsync(Encoding.UTF8.GetBytes(sums), ct);
            await snapshot.CommitAsync(ct);
            await fs.FlushAsync(ct);
            built = manifest; builtBytes = manifestBytes;
        }
        var m = built!; var mb = builtBytes!;
        fs.Position = 0;
        var archiveSha = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
        return new(archiveSha, fs.Length, Convert.ToHexStringLower(SHA256.HashData(mb)), m.DataSha256, m.Tables, m.Rows, m.Files.Count(f => f.Kind != "data"), m);
    }

    private static async Task<ArchiveFileEntry> CopyFileAsync(ZipArchive zip, DateTimeOffset stamp, string entryPath, string kind, string? fullPath, string what, string? expectedSha, CancellationToken ct, string source)
    {
        if (fullPath is null || !File.Exists(fullPath)) throw new ArchiveException($"The stored file of {what} is missing, so the export cannot be complete. Restore it from a backup, then request the export again");
        var e = zip.CreateEntry(entryPath, CompressionLevel.Optimal); e.LastWriteTime = stamp;
        string hash; long bytes;
        await using (var src = File.OpenRead(fullPath)) await using (var es = e.Open()) await using (var hs = new HashingStream(es))
        {
            await src.CopyToAsync(hs, ct); await hs.FlushAsync(ct); hash = hs.Hex(); bytes = hs.Count;
        }
        if (expectedSha is not null && !string.Equals(expectedSha, hash, StringComparison.OrdinalIgnoreCase))
            throw new ArchiveException($"The stored file of {what} no longer matches the SHA-256 recorded for it (recorded {expectedSha[..12]}, found {hash[..12]}): the export would carry altered evidence. Restore it from a backup, then request the export again");
        return new(entryPath, bytes, hash, kind, null, null, source);
    }

    // ---- check and import ---------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads manifest.json and checks every file in the ZIP against its recorded SHA-256 (and that no file is unlisted). Returns the manifest and the problems found.</summary>
    public static async Task<(ArchiveManifest Manifest, byte[] ManifestBytes, List<string> Problems)> ReadAndCheckAsync(string zipPath, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var me = zip.GetEntry("manifest.json") ?? throw new ArchiveException("The archive has no manifest.json");
        byte[] bytes;
        await using (var s = me.Open()) { using var ms = new MemoryStream(); await s.CopyToAsync(ms, ct); bytes = ms.ToArray(); }
        var manifest = JsonSerializer.Deserialize<ArchiveManifest>(bytes, ManifestJson) ?? throw new ArchiveException("manifest.json is empty");
        if (manifest.Format != Format || manifest.Version != FormatVersion) throw new ArchiveException($"The archive is '{manifest.Format}' version {manifest.Version}; this build reads '{Format}' version {FormatVersion}");
        var problems = new List<string>();
        var listed = manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        foreach (var f in manifest.Files)
        {
            var e = zip.GetEntry(f.Path);
            if (e is null) { problems.Add($"{f.Path}: missing from the archive"); continue; }
            await using var es = e.Open();
            var h = Convert.ToHexStringLower(await SHA256.HashDataAsync(es, ct));
            if (!string.Equals(h, f.Sha256, StringComparison.Ordinal)) problems.Add($"{f.Path}: SHA-256 differs from the manifest");
        }
        foreach (var e in zip.Entries.Where(e => e.FullName is not ("manifest.json" or "SHA256SUMS") && !listed.ContainsKey(e.FullName))) problems.Add($"{e.FullName}: in the archive but not in the manifest");
        if (DataChecksum(manifest.Files) != manifest.DataSha256) problems.Add("the data checksum in the manifest does not match its file hashes");
        return (manifest, bytes, problems);
    }

    /// <summary>
    /// Imports the archive into a CLEAN instance (<paramref name="target"/>: a migrated database that does not hold the tenant) and compares: every table is loaded in foreign-key order in one transaction with the rules
    /// suspended (the rows are already valid; their cascades must not fire twice), the rules come back, no foreign key may dangle, and then the instance re-exports its own rows through the same code and each table's hash
    /// must equal the manifest's. "Matches" is true only when the archive's files match their hashes, every table reproduced exactly, and the data checksum is equal.
    /// </summary>
    public static async Task<ImportResult> ImportAsync(string zipPath, DbConnection target, CancellationToken ct)
    {
        var (manifest, _, problems) = await ReadAndCheckAsync(zipPath, ct);
        if (problems.Count > 0) return new(false, 0, 0, manifest.DataSha256, "", problems);
        var map = await TenantDataMap.ClassifyAsync(target, null, ct);
        await using (var cmd = TenantDataMap.Command(target, null, "SELECT COUNT(*) FROM \"Tenants\" WHERE \"Id\" = @id", ("@id", manifest.Tenant.Id)))
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) != 0) throw new InvalidOperationException($"The target instance already holds tenant '{manifest.Tenant.Id}': an import goes into a clean instance");
        var dataFiles = manifest.Files.Where(f => f.Kind == "data").ToList();
        var tables = await TenantDataMap.ParentsFirstAsync(target, null, dataFiles.Select(f => f.Table!), ct);
        long rows = 0;
        using var zip = ZipFile.OpenRead(zipPath);
        await using (var tx = await target.BeginTransactionAsync(ct))
        {
            var pg = TenantDataMap.IsPostgres(target);
            if (!pg) await using (var defer = TenantDataMap.Command(target, tx, "PRAGMA defer_foreign_keys = ON")) await defer.ExecuteNonQueryAsync(ct);   // Postgres: parents are loaded first and the keys are checked row by row
            var rules = await RuleSuspension.SuspendAsync(target, tx, ct);
            foreach (var t in tables)
            {
                if (!map.ContainsKey(t)) throw new InvalidOperationException($"The archive has rows of {t}, which this instance's schema does not have");
                var targetCols = await TenantDataMap.ColumnsAsync(target, tx, t, ct);
                using var reader = new StreamReader(zip.GetEntry($"data/{t}.jsonl")!.Open(), Encoding.UTF8);
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) is not null)
                {
                    if (line.Length == 0) continue;
                    using var doc = JsonDocument.Parse(line);
                    var props = doc.RootElement.EnumerateObject().ToList();
                    foreach (var p in props) if (!targetCols.Contains(p.Name)) throw new InvalidOperationException($"{t}.{p.Name} is in the archive but not in this instance's schema");
                    await using var ins = target.CreateCommand(); ins.Transaction = tx;
                    ins.CommandText = $"INSERT INTO \"{t}\" ({string.Join(", ", props.Select(p => $"\"{p.Name}\""))}) VALUES ({string.Join(", ", props.Select((_, i) => $"@p{i}"))})";
                    for (var i = 0; i < props.Count; i++)
                    {
                        var prm = ins.CreateParameter(); prm.ParameterName = $"@p{i}";
                        var v = props[i].Value;
                        prm.Value = v.ValueKind switch
                        {
                            JsonValueKind.Null => DBNull.Value,
                            JsonValueKind.String => v.GetString()!,
                            JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDouble(),
                            JsonValueKind.Object when v.TryGetProperty("$b64", out var b) => Convert.FromBase64String(b.GetString()!),
                            _ => throw new InvalidOperationException($"{t}.{props[i].Name} holds a value the import cannot read"),
                        };
                        ins.Parameters.Add(prm);
                    }
                    await ins.ExecuteNonQueryAsync(ct); rows++;
                }
            }
            await RuleSuspension.RestoreAsync(target, tx, rules, ct);
            if (!pg) await using (var fk = TenantDataMap.Command(target, tx, "PRAGMA foreign_key_check")) await using (var r = await fk.ExecuteReaderAsync(ct))
                if (await r.ReadAsync(ct)) throw new InvalidOperationException($"The import left a dangling reference in {r.GetString(0)}");
            await tx.CommitAsync(ct);
        }
        // re-export what the clean instance now holds, table by table
        var diffs = new List<string>(); var actual = new List<ArchiveFileEntry>();
        foreach (var f in dataFiles)
        {
            await using var hs = new HashingStream(Stream.Null);
            var n = await WriteTableAsync(target, null, map, f.Table!, manifest.Tenant.Id, hs, ct);
            var h = hs.Hex();
            actual.Add(f with { Sha256 = h, Rows = n });
            if (h != f.Sha256) diffs.Add($"{f.Table}: the imported rows differ from the export ({n} rows, expected {f.Rows})");
        }
        var actualData = DataChecksum(actual);
        if (actualData != manifest.DataSha256 && diffs.Count == 0) diffs.Add("the data checksum differs");
        return new(diffs.Count == 0, dataFiles.Count, rows, manifest.DataSha256, actualData, diffs);
    }
}
