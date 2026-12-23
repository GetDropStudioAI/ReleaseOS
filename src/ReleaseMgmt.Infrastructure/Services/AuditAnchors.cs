using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>
/// One signed line of the anchor log (REOS-238). <see cref="Kind"/> is <c>Head</c> (the chain was sealed up to <see cref="HeadId"/> whose hash is <see cref="HeadHash"/>) or <c>Retired</c> (the chain was
/// deliberately removed by a tenant purge; it repeats the last head). <see cref="Mac"/> is HMAC-SHA256 over every other field, with the key named by <see cref="Kid"/>, and <see cref="PrevMac"/> is the
/// <see cref="Mac"/> of the chain's previous anchor (64 zeros for the first), so a line cannot be removed from the middle, reordered, replayed or inserted without the key.
/// </summary>
public sealed record AuditAnchor(int V, string Chain, long Seq, string Kind, long HeadId, string HeadHash, long SealedCount, string At, string PrevMac, string Kid, string Mac);

/// <summary>What the anchors say about one chain. Status: <c>Verified</c>, <c>Failed</c> (<see cref="Detail"/> and <see cref="BadId"/> say why), <c>NotAnchored</c> (no anchor yet: never a failure on its own) or <c>NotConfigured</c>.</summary>
public sealed record AnchorCheck(string Status, string Detail, long Count, long? HeadId, string? HeadHash, string? At, long? BadId, bool Keyed)
{
    public static AnchorCheck NotConfigured { get; } = new("NotConfigured", "Anchors are switched off (Audit:Anchor:Enabled).", 0, null, null, null, null, false);
}

/// <summary>Where the anchors live and how often they are written (config <c>Audit:Anchor:*</c>).</summary>
public sealed record AuditAnchorOptions(bool Enabled, string Directory, string? SinkDirectory, TimeSpan Interval, int KeyRotationDays)
{
    public const string FileName = "audit-anchors.jsonl";
    public string PrimaryFile => Path.Combine(Directory, FileName);
    public string? SinkFile => SinkDirectory is null ? null : Path.Combine(SinkDirectory, FileName);

    /// <summary>Default directory: <c>audit-anchors</c> inside <c>Backup:Directory</c> (default data/backups). <c>Audit:Anchor:SinkDirectory</c> is an optional second copy, meant for a store the database writer cannot change (a mount with object lock, a share).</summary>
    public static AuditAnchorOptions From(IConfiguration c) => new(
        c.GetValue("Audit:Anchor:Enabled", true),
        c["Audit:Anchor:Directory"] is { Length: > 0 } d ? d : Path.Combine(c["Backup:Directory"] ?? "data/backups", "audit-anchors"),
        c["Audit:Anchor:SinkDirectory"] is { Length: > 0 } s ? s : null,
        TimeSpan.FromMinutes(Math.Clamp(c.GetValue("Audit:Anchor:IntervalMinutes", 15), 1, 24 * 60)),
        Math.Clamp(c.GetValue("Audit:Anchor:KeyRotationDays", 0), 0, 3650));
}

/// <summary>The pure parts: the canonical text a signature covers, signing, reading a log and checking it. No I/O except the one database query in <see cref="CheckAsync"/>.</summary>
public static class AuditAnchors
{
    public const string Format = "ReleaseOS.AuditAnchor.v1";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Canonical(AuditAnchor a) => string.Join('\n', Format, a.Chain, a.Seq.ToString(CultureInfo.InvariantCulture), a.Kind, a.HeadId.ToString(CultureInfo.InvariantCulture), a.HeadHash,
        a.SealedCount.ToString(CultureInfo.InvariantCulture), a.At, a.PrevMac, a.Kid);

    public static string Mac(byte[] key, AuditAnchor a) => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical(a))));

    public static string KeyId(byte[] key) => Convert.ToHexStringLower(SHA256.HashData(key))[..16];

    public static AuditAnchor Sign(byte[] key, AuditAnchor a) { var u = a with { Kid = KeyId(key), Mac = "" }; return u with { Mac = Mac(key, u) }; }

    public static string Line(AuditAnchor a) => JsonSerializer.Serialize(a, Json);

    /// <summary>Every anchor of a file, in file order. A line that is not an anchor is a problem (a final line cut short by a crash is not: it was never complete).</summary>
    public static (List<AuditAnchor> Anchors, string? Problem) Read(string path)
    {
        var list = new List<AuditAnchor>();
        if (!File.Exists(path)) return (list, null);
        string text;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) using (var sr = new StreamReader(fs, Encoding.UTF8)) text = sr.ReadToEnd();
        var endsClean = text.Length == 0 || text[^1] == '\n';
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            try
            {
                var a = JsonSerializer.Deserialize<AuditAnchor>(lines[i], Json);
                if (a is null || a.V != 1 || a.Chain is null || a.Mac is null || a.PrevMac is null || a.HeadHash is null || a.Kid is null) throw new JsonException("incomplete");
                list.Add(a);
            }
            catch (JsonException)
            {
                if (i == lines.Length - 1 && !endsClean) continue;   // the write that was cut off
                return (list, $"line {i + 1} of {path} is not an anchor");
            }
        }
        return (list, null);
    }

    /// <summary>Checks one chain's anchors in file order: sequence numbers 1, 2, 3 ..., each PrevMac the Mac before it, nothing after a Retired record and (when <paramref name="keyFor"/> is given) every signature.</summary>
    public static string? Validate(IReadOnlyList<AuditAnchor> chain, Func<string, byte[]?>? keyFor)
    {
        var prev = AuditChain.Genesis;
        for (var i = 0; i < chain.Count; i++)
        {
            var a = chain[i];
            if (a.Seq != i + 1) return $"anchor {i + 1} of the chain has sequence number {a.Seq}: an anchor was removed, repeated or replayed";
            if (a.PrevMac != prev) return $"anchor {a.Seq} does not follow anchor {a.Seq - 1}: the anchor log was cut or edited";
            if (a.Kind is not ("Head" or "Retired")) return $"anchor {a.Seq} has an unknown kind";
            if (a.Kind == "Retired" && i != chain.Count - 1) return $"anchor {a.Seq} retires the chain but later anchors follow it";
            if (keyFor is not null)
            {
                var key = keyFor(a.Kid);
                if (key is null) return $"anchor {a.Seq} is signed with key {a.Kid}, which this host does not have";
                if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Mac(key, a)), Encoding.ASCII.GetBytes(a.Mac))) return $"anchor {a.Seq} does not carry a valid signature: it was forged or edited";
            }
            prev = a.Mac;
        }
        return null;
    }

    private static AnchorCheck Failed(string why, long count, AuditAnchor? last, long? bad, bool keyed) => new("Failed", why, count, last?.HeadId, last?.HeadHash, last?.At, bad, keyed);

    /// <summary>
    /// The anchors against the database, for one chain. <paramref name="sources"/> are the copies of the log (the backup directory and the optional sink): each is checked alone, they must agree, and one that has fewer anchors than another
    /// is reported (a cut or replayed log). The anchored heads must be rows of the chain with the anchored hash: a rewritten and re-sealed row, a removed tail and a removed chain all fail here though the chain is consistent in itself.
    /// </summary>
    public static async Task<AnchorCheck> CheckAsync(DbConnection c, string chainId, IReadOnlyList<(string Name, List<AuditAnchor> Anchors, string? ReadProblem)> sources, Func<string, byte[]?>? keyFor, CancellationToken ct = default)
    {
        var keyed = keyFor is not null;
        if (sources.Count == 0) return AnchorCheck.NotConfigured;
        var mine = new List<(string Name, List<AuditAnchor> List)>();
        foreach (var (name, anchors, problem) in sources)
        {
            if (problem is not null) return Failed($"The anchor log {name} cannot be read: {problem}", 0, null, null, keyed);
            var list = anchors.Where(a => a.Chain == chainId).ToList();
            if (Validate(list, keyFor) is { } bad) return Failed($"The anchor log {name}: {bad}", list.Count, list.LastOrDefault(), list.LastOrDefault()?.HeadId, keyed);
            mine.Add((name, list));
        }
        var longest = mine.MaxBy(m => m.List.Count)!;
        foreach (var m in mine)
        {
            for (var i = 0; i < m.List.Count; i++)
                if (m.List[i].Mac != longest.List[i].Mac) return Failed($"The anchor logs {m.Name} and {longest.Name} disagree at anchor {i + 1}", longest.List.Count, longest.List.Last(), longest.List[i].HeadId, keyed);
            if (m.List.Count < longest.List.Count) return Failed($"The anchor log {m.Name} has {m.List.Count} anchors for this chain but {longest.Name} has {longest.List.Count}: it was cut short or replaced by an older copy (or is catching up)", longest.List.Count, longest.List.Last(), longest.List[m.List.Count].HeadId, keyed);
        }
        var all = longest.List;
        var cond = chainId == AuditChain.HostChain ? "\"WorkspaceId\" IS NULL" : "\"WorkspaceId\" = @c";
        if (all.Count == 0) return new("NotAnchored", "No head of this chain has been anchored yet.", 0, null, null, null, null, keyed);
        var last = all[^1];
        long rows;
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM \"AuditEvents\" WHERE {cond}";
            if (chainId != AuditChain.HostChain) { var p = cmd.CreateParameter(); p.ParameterName = "@c"; p.Value = chainId; cmd.Parameters.Add(p); }
            rows = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        if (last.Kind == "Retired")
            return rows == 0 ? new("Verified", $"The chain was retired at {last.At} (its tenant's audit data was purged).", all.Count, last.HeadId, last.HeadHash, last.At, null, keyed)
                             : Failed("The chain was retired by a purge but rows of it exist again", all.Count, last, last.HeadId, keyed);
        if (rows == 0) return Failed($"The chain was anchored up to row {last.HeadId} but has no rows now: the whole chain was removed", all.Count, last, last.HeadId, keyed);
        var heads = all.Where(a => a.Kind == "Head").Select(a => a.HeadId).Distinct().ToList();
        var found = new Dictionary<long, string?>();
        for (var i = 0; i < heads.Count; i += 400)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT \"Id\", \"Hash\" FROM \"AuditEvents\" WHERE {cond} AND \"Id\" IN ({string.Join(',', heads.Skip(i).Take(400).Select(x => x.ToString(CultureInfo.InvariantCulture)))})";   // ids are parsed longs, never text
            if (chainId != AuditChain.HostChain) { var p = cmd.CreateParameter(); p.ParameterName = "@c"; p.Value = chainId; cmd.Parameters.Add(p); }
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) found[r.GetInt64(0)] = r.IsDBNull(1) ? null : r.GetString(1);
        }
        foreach (var a in all)
        {
            if (!found.TryGetValue(a.HeadId, out var hash)) return Failed($"Row {a.HeadId}, anchored at {a.At}, is missing from the chain: rows were removed", all.Count, last, a.HeadId, keyed);
            if (hash != a.HeadHash) return Failed($"Row {a.HeadId} no longer has the hash anchored at {a.At}: the row or an earlier one was rewritten and the chain sealed again", all.Count, last, a.HeadId, keyed);
        }
        return new("Verified", $"{all.Count} anchor(s); the last, at {last.At}, covers rows up to {last.HeadId}.", all.Count, last.HeadId, last.HeadHash, last.At, null, keyed);
    }
}

/// <summary>
/// The anchor signing keys (CLAUDE.md rule 11): one file, <c>keys.json</c> under the credentials directory, each key protected with ASP.NET Data Protection (so a copy of the file elsewhere is unreadable) and never in SQLite or configuration.
/// The newest key signs; older ones stay so that old anchors still verify after a rotation.
/// </summary>
public sealed class AuditAnchorKeys(IDataProtectionProvider provider, string directory, TimeProvider time)
{
    public const string Purpose = "ReleaseMgmt.Audit.Anchor.Key.v1";
    private sealed record Entry(string Kid, string CreatedAt, string Protected);
    private sealed record Store(string Active, List<Entry> Keys);
    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);
    private readonly object _gate = new();
    private string FilePath => Path.Combine(directory, "keys.json");

    private Store? Load() => File.Exists(FilePath) ? JsonSerializer.Deserialize<Store>(File.ReadAllText(FilePath), AuditAnchors.Json) : null;

    private void Save(Store s)
    {
        Directory.CreateDirectory(directory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, AuditAnchors.Json));
        File.Move(tmp, FilePath, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { /* best effort: the keys are encrypted anyway */ }
        }
    }

    private Entry Add(Store? s)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var e = new Entry(AuditAnchors.KeyId(key), time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), _protector.Protect(Convert.ToBase64String(key)));
        var list = s?.Keys ?? [];
        list.Add(e);
        Save(new Store(e.Kid, list));
        return e;
    }

    private byte[] Open(Entry e)
    {
        try { return Convert.FromBase64String(_protector.Unprotect(e.Protected)); }
        catch (CryptographicException) { throw new InvalidOperationException("The audit anchor key cannot be read (the Data Protection key ring changed or the file was copied from another host)"); }
    }

    /// <summary>The signing key; the first call makes one.</summary>
    public byte[] Active()
    {
        lock (_gate)
        {
            var s = Load();
            var e = s?.Keys.FirstOrDefault(k => k.Kid == s.Active) ?? Add(s);
            return Open(e);
        }
    }

    /// <summary>Makes a new signing key. Earlier ones are kept for verifying earlier anchors. Returns its id.</summary>
    public string Rotate() { lock (_gate) return Add(Load()).Kid; }

    /// <summary>The key with this id, or null.</summary>
    public byte[]? Find(string kid) { lock (_gate) { var e = Load()?.Keys.FirstOrDefault(k => k.Kid == kid); return e is null ? null : Open(e); } }

    public (string Kid, DateTime CreatedAt)? ActiveInfo() { lock (_gate) { var s = Load(); var e = s?.Keys.FirstOrDefault(k => k.Kid == s.Active); return e is null ? null : (e.Kid, DateTime.Parse(e.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)); } }
}

/// <summary>What one anchoring pass did.</summary>
public sealed record AnchorRun(int Written, IReadOnlyList<string> NotAnchored, string? Failure);

/// <summary>
/// REOS-238, finding DATA-02. Writes each chain's sealed head as a signed line to a store the database writer does not control (a file in the backup directory, and optionally a second copy in <c>Audit:Anchor:SinkDirectory</c>),
/// on a schedule (<c>Audit:Anchor:IntervalMinutes</c>, 15) and only when the head moved. A chain is never anchored while it fails to verify, so an anchor never vouches for tampered history. Checking the chain against the anchors
/// (<see cref="CheckChainAsync"/>) is what turns "the chain is consistent" into "the chain is the one that was published": it needs the key to rewrite history, and the key is not in the database.
/// A failure to write is logged, raised as an <c>Audit/IntegrityFailed</c> alert keyed "anchor" (SyncAlerts and the live push, rule 8) and retried, never swallowed.
/// </summary>
public sealed class AuditAnchorService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, AuditAnchorOptions options, AuditAnchorKeys keys, SyncAlertWriter? alerts = null, ILogger<AuditAnchorService>? log = null)
{
    public const string AlertKey = "anchor";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _nextDue = DateTimeOffset.MinValue;
    public AuditAnchorOptions Options => options;
    private static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private string Now => Iso(time.GetUtcNow().UtcDateTime);

    private List<(string Name, List<AuditAnchor> Anchors, string? ReadProblem)> Sources()
    {
        var l = new List<(string, List<AuditAnchor>, string?)>();
        var (a, p) = AuditAnchors.Read(options.PrimaryFile); l.Add(("in the backup directory", a, p));
        if (options.SinkFile is { } s) { var (b, q) = AuditAnchors.Read(s); l.Add(("in the sink", b, q)); }
        return l;
    }

    /// <summary>Anchors when the interval has passed since the last pass (the sealer's loops call this every tick).</summary>
    public async Task<AnchorRun?> AnchorIfDueAsync(CancellationToken ct = default)
    {
        if (!options.Enabled || time.GetUtcNow() < _nextDue) return null;
        var run = await AnchorAsync(ct);
        _nextDue = time.GetUtcNow() + (run.Failure is null && run.NotAnchored.Count == 0 ? options.Interval : TimeSpan.FromMinutes(1));   // after a failure, look again soon
        return run;
    }

    public async Task<AnchorRun> AnchorAsync(CancellationToken ct = default)
    {
        if (!options.Enabled) return new(0, [], null);
        using var _ = WorkspaceScope.HostWide();
        await _gate.WaitAsync(ct);
        try
        {
            var run = await WriteAsync(ct);
            if (alerts is not null)
            {
                if (run.NotAnchored.Count > 0) await alerts.RaiseAsync("Audit", "IntegrityFailed", AlertKey, $"Not anchored, because it does not verify: {string.Join(", ", run.NotAnchored)}", ct: ct);
                else await alerts.ResolveAsync("Audit", "IntegrityFailed", AlertKey, ct);
            }
            return run;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogError(ex, "Writing the audit chain anchors failed");
            if (alerts is not null)
            {
                try { await alerts.RaiseAsync("Audit", "IntegrityFailed", AlertKey, $"The audit chain heads could not be anchored: {ex.GetType().Name}: {ex.Message}", ct: ct); }
                catch (Exception e2) when (e2 is not OperationCanceledException) { log?.LogError(e2, "The anchor failure could not be raised as an alert either"); }
            }
            return new(0, [], $"{ex.GetType().Name}: {ex.Message}");
        }
        finally { _gate.Release(); }
    }

    private async Task<AnchorRun> WriteAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(options.Directory);
        if (options.SinkDirectory is not null) Directory.CreateDirectory(options.SinkDirectory);
        if (options.KeyRotationDays > 0 && keys.ActiveInfo() is { } info && time.GetUtcNow().UtcDateTime - info.CreatedAt >= TimeSpan.FromDays(options.KeyRotationDays)) keys.Rotate();
        var key = keys.Active();
        SyncSink();   // a sink that was away catches up first, so a lagging copy is not mistaken for a cut log
        var sources = Sources();
        var written = 0; var skipped = new List<string>();
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        var c = db.Database.GetDbConnection();
        var heads = new List<(string Chain, long LastId, string LastHash, long Count)>();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT \"ChainId\", \"LastId\", \"LastHash\", \"SealedCount\" FROM \"AuditChainHeads\" ORDER BY \"ChainId\"";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) heads.Add((r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetInt64(3)));
        }
        foreach (var h in heads)
        {
            var mine = sources[0].Anchors.Where(a => a.Chain == h.Chain).ToList();
            if (mine.Count > 0 && mine[^1].Kind == "Head" && mine[^1].HeadId == h.LastId && mine[^1].HeadHash == h.LastHash) continue;   // nothing new
            var v = await AuditChainService.VerifyChainAsync(c, h.Chain, ct);
            if (v.Status != "Verified") { skipped.Add($"{(h.Chain == AuditChain.HostChain ? "host-wide rows" : h.Chain)} (row {v.FirstBad?.Id}: {v.FirstBad?.Reason})"); continue; }
            var chk = await AuditAnchors.CheckAsync(c, h.Chain, sources, AuditKeyFor(key), ct);
            if (chk.Status == "Failed") { skipped.Add($"{(h.Chain == AuditChain.HostChain ? "host-wide rows" : h.Chain)} (anchors: {chk.Detail})"); continue; }
            if (mine.Count > 0 && mine[^1].Kind == "Retired") { skipped.Add($"{h.Chain} (retired)"); continue; }
            var a = AuditAnchors.Sign(key, new AuditAnchor(1, h.Chain, (mine.Count > 0 ? mine[^1].Seq : 0) + 1, "Head", h.LastId, h.LastHash, h.Count, Now, mine.Count > 0 ? mine[^1].Mac : AuditChain.Genesis, "", ""));
            Append(options.PrimaryFile, a);
            sources[0].Anchors.Add(a);
            written++;
        }
        SyncSink();
        return new(written, skipped, null);
    }

    private Func<string, byte[]?> AuditKeyFor(byte[] active) => kid => kid == AuditAnchors.KeyId(active) ? active : keys.Find(kid);

    private static void Append(string path, AuditAnchor a)
    {
        var bytes = Encoding.UTF8.GetBytes(AuditAnchors.Line(a) + "\n");
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        if (fs.Length > 0) { using var rd = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); rd.Seek(-1, SeekOrigin.End); if (rd.ReadByte() != '\n') fs.WriteByte((byte)'\n'); }   // a torn last line is closed, not glued to
        fs.Write(bytes);
        fs.Flush(flushToDisk: true);
    }

    /// <summary>The sink gets every line the primary has and it does not (it may have been away). A sink that holds something the primary does not is left alone: the check reports it.</summary>
    private void SyncSink()
    {
        if (options.SinkFile is not { } sink) return;
        var (p, pp) = AuditAnchors.Read(options.PrimaryFile); var (s, sp) = AuditAnchors.Read(sink);
        if (pp is not null || sp is not null || s.Count > p.Count) return;
        for (var i = 0; i < s.Count; i++) if (s[i].Mac != p[i].Mac) return;
        for (var i = s.Count; i < p.Count; i++) Append(sink, p[i]);
    }

    /// <summary>The anchors against this database for one chain (the audit screen and the verifier read this). Needs the key, so a forged line is caught too.</summary>
    public async Task<AnchorCheck> CheckChainAsync(DbConnection c, string chainId, CancellationToken ct = default)
    {
        if (!options.Enabled) return AnchorCheck.NotConfigured;
        try { return await AuditAnchors.CheckAsync(c, chainId, Sources(), kid => keys.Find(kid), ct); }
        catch (InvalidOperationException ex) { return new("Failed", ex.Message, 0, null, null, null, null, true); }   // the key cannot be read: that is a finding, not a crash
    }

    /// <summary>Every chain id that has an anchor, so a chain removed together with its head row is still looked for.</summary>
    public IEnumerable<string> AnchoredChains() => options.Enabled ? Sources().SelectMany(s => s.Anchors).Select(a => a.Chain).Distinct() : [];

    public IReadOnlyList<AuditAnchor> Recent(string chainId, int n = 20) => AuditAnchors.Read(options.PrimaryFile).Anchors.Where(a => a.Chain == chainId).TakeLast(n).Reverse().ToList();

    /// <summary>A tenant purge removed these workspace chains on purpose (REOS-239 owns the host-wide chain, which this does not touch): a signed Retired record tells the verifier they are meant to be gone.</summary>
    public async Task RetireChainsAsync(IEnumerable<string> chainIds, CancellationToken ct = default)
    {
        if (!options.Enabled) return;
        using var _ = WorkspaceScope.HostWide();
        await _gate.WaitAsync(ct);
        try
        {
            var key = keys.Active();
            var all = AuditAnchors.Read(options.PrimaryFile).Anchors;
            foreach (var chain in chainIds.Where(x => x != AuditChain.HostChain).Distinct())
            {
                var mine = all.Where(a => a.Chain == chain).ToList();
                if (mine.Count == 0 || mine[^1].Kind == "Retired") continue;
                var last = mine[^1];
                Append(options.PrimaryFile, AuditAnchors.Sign(key, last with { Seq = last.Seq + 1, Kind = "Retired", At = Now, PrevMac = last.Mac }));
            }
            SyncSink();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogError(ex, "Retiring the anchors of purged audit chains failed");
            if (alerts is not null) await alerts.RaiseAsync("Audit", "IntegrityFailed", AlertKey + "-retire", $"The anchors of purged audit chains could not be retired; the verifier will report them missing: {ex.GetType().Name}: {ex.Message}", ct: ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Makes a new signing key now (old anchors stay valid under the old one). Returns the new key's id.</summary>
    public string RotateKey() => keys.Rotate();
}
