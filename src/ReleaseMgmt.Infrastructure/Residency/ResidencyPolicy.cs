using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace ReleaseMgmt.Infrastructure.Residency;

/// <summary>The four kinds of place a region holds for a tenant (REOS-204): primary data, backups, logs, and what support staff open.</summary>
public enum ResidencyKind { Data, Backups, Logs, Support }

/// <summary>One region's places. Each root is an absolute directory (a mounted volume on the stack) and everything the region keeps lives under one of them. <see cref="ProviderRegions"/> names the cloud regions of the same residency zone (for example <c>eu-central-1</c>).</summary>
public sealed record RegionDefinition(string Id, string DataRoot, string BackupRoot, string LogRoot, string SupportRoot, IReadOnlyList<string> ProviderRegions)
{
    public string RootOf(ResidencyKind kind) => kind switch
    {
        ResidencyKind.Data => DataRoot, ResidencyKind.Backups => BackupRoot, ResidencyKind.Logs => LogRoot, ResidencyKind.Support => SupportRoot,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
    public IEnumerable<(ResidencyKind Kind, string Root)> Roots => Enum.GetValues<ResidencyKind>().Select(k => (k, RootOf(k)));
}

/// <summary>The stated recovery objectives. Provisional (Q-204c): they are configuration, not a promise, until a pilot customer fixes them. Defaults: RPO 20 minutes (the 15 minute backup interval of D3 plus 5 minutes for the backup itself and the off-box copy: a loss just before the next backup loses one whole interval, so an RPO equal to the interval has no margin) and RTO 30 minutes (the REOS-52 budget).</summary>
public sealed record RecoveryObjectives(double RpoSeconds, double RtoSeconds)
{
    public const double DefaultRpoSeconds = 1200, DefaultRtoSeconds = 1800;
}

/// <summary>
/// The outbound provider services that carry tenant content and so have a per-region endpoint (REOS-222). <see cref="CurrentEndpoint"/> is the address the code calls today (the default of its config key);
/// <see cref="DefaultHosts"/> is what each region approves unless <c>Residency:Endpoints:&lt;region&gt;:&lt;service&gt;</c> says otherwise. Customer-directed connectors (Jira, GitHub, Slack, Microsoft 365, ServiceNow) are not here:
/// the customer chooses that account and its region (docs/RESIDENCY.md section 5).
/// </summary>
public static class EndpointServices
{
    public const string EmailSendGrid = "Email:SendGrid", AiAnthropic = "Ai:Anthropic";
    public static readonly string[] All = [EmailSendGrid, AiAnthropic];

    public static string CurrentEndpoint(string service) => service switch
    {
        EmailSendGrid => "https://api.sendgrid.com",
        AiAnthropic => new Ai.Providers.AnthropicOptions().BaseUrl,   // the adapter owns its address (AiArchitectureTests): read it, never repeat it here
        _ => throw new ArgumentOutOfRangeException(nameof(service)),
    };

    /// <summary>US keeps today's endpoints. EU email: SendGrid's regional endpoint (works only with an EU-regional account: Q-222a). EU AI: none until the owner approves a provider path (Q-222b), so AI is refused on an EU stack. Any other region: none.</summary>
    public static IReadOnlyList<string> DefaultHosts(string region, string service) => (region, service) switch
    {
        ("us", EmailSendGrid) => ["api.sendgrid.com"],
        ("us", AiAnthropic) => [new Uri(CurrentEndpoint(AiAnthropic)).Host],
        ("eu", EmailSendGrid) => ["api.eu.sendgrid.com"],
        _ => [],
    };
}

public sealed record ResidencyFinding(string Rule, string Subject, string Message);

/// <summary>Raised when a path would leave the tenant's region, or the configuration cannot be trusted. Never silent (CLAUDE.md rule 8).</summary>
public sealed class ResidencyViolationException(string message) : InvalidOperationException(message);

/// <summary>
/// Data residency (REOS-204): a tenant is pinned to one region by configuration, and every place its data, backups, logs and support material can be
/// is resolved through this policy, which refuses anything outside that region's roots. No schema is involved (the tenant's region is the key
/// <c>Residency:Tenants:&lt;tenantId&gt;</c>; a tenant with no entry takes <c>Residency:DefaultRegion</c>, default <c>us</c>).
/// <para>Config: <c>Residency:Enabled</c> (default false: a self-hosted install is unaffected), <c>Residency:StackRegion</c> (the region this deployment runs in),
/// <c>Residency:DefaultRegion</c>, <c>Residency:Regions:&lt;id&gt;:{DataRoot,BackupRoot,LogRoot,SupportRoot,ProviderRegions}</c>,
/// <c>Residency:Tenants:&lt;tenantId&gt;</c>, <c>Residency:Objectives:{RpoSeconds,RtoSeconds}</c>.</para>
/// What this does not do is in docs/RESIDENCY.md (it cannot see a cloud account; the infrastructure audit, tools/infra_audit.py, covers the code that creates it).
/// </summary>
public sealed partial class ResidencyPolicy
{
    /// <summary>A tenant id names a place, so it is letters, digits and hyphens only ('default' or a UUID); anything else (dots, slashes, spaces) is refused before it can shape a path.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")] private static partial Regex SafeId();
    [GeneratedRegex("^[a-z]{2}-[a-z]+-[0-9]+$")] private static partial Regex ProviderRegionName();

    private readonly Dictionary<string, RegionDefinition> _regions;
    private readonly Dictionary<string, string> _tenants;
    private readonly object _pins = new();
    public bool Enabled { get; }
    public string StackRegion { get; }
    public string DefaultRegion { get; }
    public RecoveryObjectives Objectives { get; }
    public IReadOnlyCollection<RegionDefinition> Regions => _regions.Values;
    public IReadOnlyDictionary<string, string> TenantRegions { get { lock (_pins) return new Dictionary<string, string>(_tenants, StringComparer.Ordinal); } }

    private readonly Dictionary<(string Region, string Service), string[]> _endpoints;

    public ResidencyPolicy(bool enabled, string stackRegion, string defaultRegion, IEnumerable<RegionDefinition> regions, IReadOnlyDictionary<string, string> tenants, RecoveryObjectives objectives,
        IReadOnlyDictionary<(string Region, string Service), string[]>? endpoints = null)
    {
        Enabled = enabled; StackRegion = stackRegion; DefaultRegion = defaultRegion; Objectives = objectives;
        _endpoints = endpoints is null ? [] : new(endpoints);
        _regions = regions.ToDictionary(r => r.Id, StringComparer.Ordinal);
        _tenants = new Dictionary<string, string>(tenants, StringComparer.Ordinal);
    }

    public static ResidencyPolicy From(IConfiguration c)
    {
        var enabled = c.GetValue<bool>("Residency:Enabled");
        var regions = new List<RegionDefinition>();
        foreach (var r in c.GetSection("Residency:Regions").GetChildren())
        {
            string Root(string key) => Normalize(r[key] ?? throw new ResidencyViolationException($"Residency:Regions:{r.Key}:{key} is not set"));
            var provider = (r["ProviderRegions"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            regions.Add(new RegionDefinition(r.Key, Root("DataRoot"), Root("BackupRoot"), Root("LogRoot"), Root("SupportRoot"), provider));
        }
        var tenants = c.GetSection("Residency:Tenants").GetChildren().ToDictionary(t => t.Key, t => t.Value ?? "", StringComparer.Ordinal);
        double Sec(string key, double fallback)
        {
            var raw = c[$"Residency:Objectives:{key}"];
            if (raw is null) return fallback;
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v <= 0) throw new ResidencyViolationException($"Residency:Objectives:{key} is '{raw}'; it must be a positive number of seconds");
            return v;
        }
        var endpoints = new Dictionary<(string, string), string[]>();
        foreach (var r in regions)
            foreach (var service in EndpointServices.All)
                if (c[$"Residency:Endpoints:{r.Id}:{service}"] is { } raw)
                    endpoints[(r.Id, service)] = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(h => h.ToLowerInvariant()).ToArray();
        return new ResidencyPolicy(enabled, c["Residency:StackRegion"] ?? "", c["Residency:DefaultRegion"] ?? "us", regions, tenants,
            new RecoveryObjectives(Sec("RpoSeconds", RecoveryObjectives.DefaultRpoSeconds), Sec("RtoSeconds", RecoveryObjectives.DefaultRtoSeconds)), endpoints);
    }

    /// <summary>
    /// The hosts a region lets <paramref name="service"/> (one of <see cref="EndpointServices"/>) call: <c>Residency:Endpoints:&lt;region&gt;:&lt;service&gt;</c> (comma-separated hosts, replaces the built-in default for that region),
    /// else <see cref="EndpointServices.DefaultHosts"/>. An empty result means the region has no approved endpoint for the service (the provider must not be called there).
    /// </summary>
    public IReadOnlyList<string> AllowedHosts(string region, string service) =>
        _endpoints.TryGetValue((region, service), out var h) ? h : EndpointServices.DefaultHosts(region, service);

    /// <summary>
    /// The guard an outbound email or AI provider call makes (REOS-222): with <see cref="Enabled"/>, the endpoint must be https, carry no credentials in the address, and name a host the stack's own region approves for
    /// that service. A US endpoint on an EU stack, an unknown host, or a service the region has no endpoint for throws <see cref="ResidencyViolationException"/>. Without residency (a self-hosted install) nothing is checked.
    /// </summary>
    public void EnsureEndpointAllowed(string service, Uri endpoint)
    {
        if (!Enabled) return;
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps) throw new ResidencyViolationException($"{service} endpoint '{endpoint}' must be an absolute https address");
        if (endpoint.UserInfo.Length > 0) throw new ResidencyViolationException($"{service} endpoint must not carry credentials in the address");
        var allowed = AllowedHosts(StackRegion, service);
        if (allowed.Count == 0) throw new ResidencyViolationException($"{service} has no approved endpoint in the {StackRegion} region (set Residency:Endpoints:{StackRegion}:{service} once the provider offers one there); it must not be called from this stack");
        if (!allowed.Contains(endpoint.Host, StringComparer.OrdinalIgnoreCase))
            throw new ResidencyViolationException($"{service} endpoint host '{endpoint.Host}' is not approved for the {StackRegion} region (approved: {string.Join(", ", allowed)})");
    }

    /// <summary>The audit of the endpoints this host is configured to use right now: email through SendGrid (when email is enabled with that provider) and an explicitly set AI base address. AI with no explicit address is checked at call time. Empty = clean.</summary>
    public IReadOnlyList<ResidencyFinding> AuditEndpoints(IConfiguration c)
    {
        var f = new List<ResidencyFinding>();
        if (!Enabled) return f;
        void Check(string key, string service, string? address, string fallback)
        {
            try { EnsureEndpointAllowed(service, new Uri(string.IsNullOrWhiteSpace(address) ? fallback : address.Trim(), UriKind.Absolute)); }
            catch (Exception ex) when (ex is ResidencyViolationException or UriFormatException) { f.Add(new("endpoints", key, ex.Message)); }
        }
        if (string.Equals(c["Notifications:Smtp:Enabled"], "true", StringComparison.OrdinalIgnoreCase) && string.Equals((c["Notifications:Email:Provider"] ?? "Smtp").Trim(), "SendGrid", StringComparison.OrdinalIgnoreCase))
            Check("Notifications:Email:ApiBase", EndpointServices.EmailSendGrid, c["Notifications:Email:ApiBase"], EndpointServices.CurrentEndpoint(EndpointServices.EmailSendGrid));
        if (c["Ai:Anthropic:BaseUrl"] is { Length: > 0 } ai && c["Ai:Provider"]?.Trim() != "fake")
            Check("Ai:Anthropic:BaseUrl", EndpointServices.AiAnthropic, ai, ai);
        return f;
    }

    public RegionDefinition Region(string id) => _regions.TryGetValue(id, out var r) ? r : throw new ResidencyViolationException($"region '{id}' is not defined under Residency:Regions");

    /// <summary>The region a tenant is pinned to. An unknown tenant id shape, or a region that is not defined, is refused rather than guessed.</summary>
    public string RegionOf(string tenantId)
    {
        if (!SafeId().IsMatch(tenantId)) throw new ResidencyViolationException($"tenant id '{tenantId}' is not a safe id (lower-case letters, digits and hyphens)");
        string id;
        lock (_pins) id = _tenants.TryGetValue(tenantId, out var pinned) ? pinned : DefaultRegion;
        _ = Region(id);
        return id;
    }

    /// <summary>
    /// The place for <paramref name="relative"/> inside the tenant's region, for <paramref name="kind"/>: <c>&lt;region root&gt;/&lt;tenantId&gt;/&lt;relative&gt;</c>.
    /// The result is checked to be inside that region's root for that kind and inside the tenant's own folder (after dot segments and any symbolic link on the way are resolved); a relative
    /// path that is rooted, climbs out, or points at another region's place throws <see cref="ResidencyViolationException"/>.
    /// </summary>
    public string PathFor(string tenantId, ResidencyKind kind, string relative = "")
    {
        var region = Region(RegionOf(tenantId));
        if (Path.IsPathRooted(relative) || relative.StartsWith('/') || relative.StartsWith('\\')) throw new ResidencyViolationException($"'{relative}' is an absolute path; a tenant's {kind} path is relative to its region");
        var tenantDir = Normalize(Path.Combine(region.RootOf(kind), tenantId));
        var path = Normalize(Path.Combine(tenantDir, relative));
        EnsureInside(region, kind, path);
        // Also confined to the tenant's own folder: staying in the region is not enough if it reaches a sibling tenant's folder.
        if (!IsInside(RealPath(tenantDir), RealPath(path))) throw new ResidencyViolationException($"'{relative}' leaves the tenant's own folder '{tenantDir}'");
        return path;
    }

    /// <summary>
    /// A host-level place inside the stack's own region (the stack's database holds all of its region's tenants, so it has no per-tenant folder):
    /// <c>&lt;stack region's root for kind&gt;/&lt;relative&gt;</c>, with the same checks as <see cref="PathFor"/>.
    /// </summary>
    public string StackPath(ResidencyKind kind, string relative = "")
    {
        var region = Region(StackRegion);
        if (Path.IsPathRooted(relative) || relative.StartsWith('/') || relative.StartsWith('\\')) throw new ResidencyViolationException($"'{relative}' is an absolute path; a stack path is relative to its region");
        var path = Normalize(Path.Combine(region.RootOf(kind), relative));
        EnsureInside(region, kind, path);
        return path;
    }

    /// <summary>Throws unless <paramref name="path"/> is inside <paramref name="region"/>'s root for <paramref name="kind"/>.</summary>
    public static void EnsureInside(RegionDefinition region, ResidencyKind kind, string path)
    {
        var root = RealPath(region.RootOf(kind));
        var real = RealPath(path);
        if (!IsInside(root, real)) throw new ResidencyViolationException($"'{path}' resolves to '{real}', outside the {region.Id} region's {kind} root '{root}'");
    }

    /// <summary>
    /// REOS-221: pins a tenant to the region its database row names (<c>Tenants.Region</c>), so the policy resolves the tenant's data, backup, log and support places from the stored region, not only from configuration.
    /// A tenant already pinned to a different region (by configuration or an earlier call) is refused: a region is fixed at creation and never silently changed. Pinning the same region again is a no-op.
    /// </summary>
    public void Pin(string tenantId, string region)
    {
        if (!SafeId().IsMatch(tenantId)) throw new ResidencyViolationException($"tenant id '{tenantId}' is not a safe id (lower-case letters, digits and hyphens)");
        _ = Region(region);
        lock (_pins)
        {
            if (_tenants.TryGetValue(tenantId, out var existing) && existing != region)
                throw new ResidencyViolationException($"tenant '{tenantId}' is pinned to the {existing} region and cannot be pinned to {region}: a tenant's region is fixed at creation (moving it is an export and an import)");
            _tenants[tenantId] = region;
        }
    }

    /// <summary>
    /// REOS-221: the tenants stored in this stack's database against the stack's region. Each tenant whose stored region is not this stack's, is not a defined region, or differs from a configuration pin is one finding
    /// (a tenant created in the EU must never be held in the US database, and the reverse). Empty = clean. With residency off there is nothing to enforce and nothing is reported.
    /// </summary>
    public IReadOnlyList<ResidencyFinding> AuditTenants(IEnumerable<(string Id, string Region)> stored)
    {
        var f = new List<ResidencyFinding>();
        if (!Enabled) return f;
        foreach (var (id, region) in stored)
        {
            if (id == "default") continue;   // the install's own tenant: pinned by Residency:DefaultRegion, which the stack audit already ties to the stack region
            if (!_regions.ContainsKey(region)) f.Add(new("tenant-region-defined", $"Tenants:{id}", $"tenant '{id}' is in region '{region}', which is not defined under Residency:Regions"));
            else if (region != StackRegion) f.Add(new("tenant-in-stack-region", $"Tenants:{id}", $"tenant '{id}' is in the {region} region but is stored on the {StackRegion} stack: its data would leave {region}"));
            string? pinned; lock (_pins) _tenants.TryGetValue(id, out pinned);
            if (pinned is not null && pinned != region) f.Add(new("tenant-pin-matches-row", $"Residency:Tenants:{id}", $"configuration pins tenant '{id}' to {pinned} but its row says {region}"));
        }
        return f;
    }

    /// <summary>The start-up guard for stored tenants: with residency on, a database that holds a tenant of another region does not start (fail fast). Pins every stored tenant otherwise.</summary>
    public void EnforceStoredTenants(IEnumerable<(string Id, string Region)> stored)
    {
        var list = stored.ToList();
        if (!Enabled) return;
        var findings = AuditTenants(list);
        if (findings.Count > 0) throw new ResidencyViolationException("Residency: " + string.Join("; ", findings.Select(x => x.Message)));
        foreach (var (id, region) in list) if (id != "default") Pin(id, region);
    }

    /// <summary>The audit of the policy itself: regions exist and are pairwise separate, tenants are pinned to defined regions, provider regions belong to one zone each. Empty = clean.</summary>
    public IReadOnlyList<ResidencyFinding> Audit()
    {
        var f = new List<ResidencyFinding>();
        if (_regions.Count == 0) f.Add(new("regions-defined", "Residency:Regions", "no region is defined"));
        if (Enabled && !_regions.ContainsKey(StackRegion)) f.Add(new("stack-region", "Residency:StackRegion", $"'{StackRegion}' is not a defined region"));
        if (!_regions.ContainsKey(DefaultRegion)) f.Add(new("default-region", "Residency:DefaultRegion", $"'{DefaultRegion}' is not a defined region"));
        foreach (var (tenant, region) in TenantRegions)
        {
            if (!SafeId().IsMatch(tenant)) f.Add(new("tenant-id", tenant, "not a safe tenant id"));
            if (!_regions.ContainsKey(region)) f.Add(new("tenant-region", tenant, $"pinned to '{region}', which is not a defined region"));
        }
        var all = _regions.Values.SelectMany(r => r.Roots.Select(x => (Region: r.Id, x.Kind, Root: x.Root))).ToList();
        foreach (var a in all)
            foreach (var b in all)
                if (a.Region != b.Region && IsInside(a.Root, b.Root))   // equal roots count as inside
                    f.Add(new("regions-separate", $"{a.Region}/{a.Kind}", $"root '{a.Root}' contains {b.Region}'s {b.Kind} root '{b.Root}': regions must not share or nest places"));
        foreach (var r in _regions.Values)
            foreach (var p in r.ProviderRegions)
                if (!ProviderRegionName().IsMatch(p)) f.Add(new("provider-region", $"{r.Id}", $"'{p}' is not a cloud region name"));
        foreach (var g in _regions.Values.SelectMany(r => r.ProviderRegions.Select(p => (Region: r.Id, p))).GroupBy(x => x.p).Where(g => g.Select(x => x.Region).Distinct().Count() > 1))
            f.Add(new("provider-region-one-zone", g.Key, $"listed under regions {string.Join(", ", g.Select(x => x.Region).Distinct())}; a cloud region belongs to one residency zone"));
        foreach (var r in _regions.Values)
            foreach (var p in r.ProviderRegions.Where(p => ProviderRegionName().IsMatch(p) && p.Split('-')[0] != ZonePrefix(r.Id)))
                f.Add(new("provider-region-zone", r.Id, $"'{p}' is not in the {r.Id} zone (expected a '{ZonePrefix(r.Id)}-' region)"));
        return f;
    }

    /// <summary>Cloud region prefix of a residency zone (<c>us</c> and <c>eu</c> are the two stacks of REOS-204; other zones use their own id).</summary>
    public static string ZonePrefix(string regionId) => regionId;

    /// <summary>
    /// The audit of one running stack against the effective configuration of its host: this stack's data, key ring, secrets, attachments, backups and
    /// logs are all inside the stack's own region, and an unpinned tenant lands in this stack's region.
    /// <paramref name="effective"/> maps each location to the path the host will actually use (see <see cref="EffectiveLocations"/>).
    /// </summary>
    public IReadOnlyList<ResidencyFinding> AuditStack(IReadOnlyDictionary<string, (ResidencyKind Kind, string Path)> effective)
    {
        var f = new List<ResidencyFinding>(Audit());
        if (!_regions.TryGetValue(StackRegion, out var stack)) return f;
        foreach (var (name, (kind, path)) in effective)
        {
            try { EnsureInside(stack, kind, path); }
            catch (ResidencyViolationException ex) { f.Add(new("stack-paths", name, ex.Message)); }
        }
        if (DefaultRegion != StackRegion)
            f.Add(new("default-region-is-stack", "Residency:DefaultRegion", $"'{DefaultRegion}' but this stack is '{StackRegion}': a tenant with no pin must land in the region that holds this database"));
        return f;
    }

    /// <summary>
    /// The guard a tenant-provisioning or sign-in path calls before it writes a tenant's rows on this stack: the tenant's pinned region must be this stack's.
    /// (Tenant provisioning is not built yet, Q-204f; this is the call it must make. A tenant never moves region by configuration alone: moving is an export and re-import.)
    /// </summary>
    public void EnsureServedHere(string tenantId)
    {
        var region = RegionOf(tenantId);
        if (region != StackRegion) throw new ResidencyViolationException($"tenant '{tenantId}' is pinned to the {region} region and must not be written on the {StackRegion} stack");
    }

    /// <summary>The places this host will use, resolved with the same defaults as the application (Db:Path, DataProtection:KeysDirectory, Sync:Credentials:Directory, Attachments:Directory, Backup:Directory, Logging:File).</summary>
    public static IReadOnlyDictionary<string, (ResidencyKind Kind, string Path)> EffectiveLocations(IConfiguration c)
    {
        var db = Path.GetFullPath(c["Db:Path"] ?? "data/releasemgmt.db");
        var dbDir = Path.GetDirectoryName(db)!;
        var creds = Path.GetFullPath(c["Sync:Credentials:Directory"] ?? Path.Combine(dbDir, "secrets"));
        return new Dictionary<string, (ResidencyKind, string)>
        {
            ["Db:Path"] = (ResidencyKind.Data, db),
            ["DataProtection:KeysDirectory"] = (ResidencyKind.Data, Path.GetFullPath(c["DataProtection:KeysDirectory"] ?? Path.Combine(dbDir, "keys"))),
            ["Sync:Credentials:Directory"] = (ResidencyKind.Data, creds),
            ["Secrets:Kms:Local:Directory"] = (ResidencyKind.Data, Path.GetFullPath(c["Secrets:Kms:Local:Directory"] ?? Path.Combine(creds, "kek"))),
            ["Attachments:Directory"] = (ResidencyKind.Data, Path.GetFullPath(c["Attachments:Directory"] ?? "data/attachments")),
            ["Backup:Directory"] = (ResidencyKind.Backups, Path.GetFullPath(c["Backup:Directory"] ?? "data/backups")),
            ["Logging:File"] = (ResidencyKind.Logs, Path.GetFullPath(c["Logging:File"] ?? "logs/releasemgmt-.log")),
        };
    }

    /// <summary>Start-up guard (fail fast, rule 8): with <c>Residency:Enabled</c> a host whose configuration puts anything outside its region does not start. Returns the policy.</summary>
    public static ResidencyPolicy Enforce(IConfiguration c)
    {
        var policy = From(c);
        if (!policy.Enabled) return policy;
        var findings = policy.AuditStack(EffectiveLocations(c)).Concat(policy.AuditEndpoints(c)).ToList();
        if (findings.Count > 0) throw new ResidencyViolationException("Residency configuration refused: " + string.Join("; ", findings.Select(x => $"[{x.Rule}] {x.Subject}: {x.Message}")));
        return policy;
    }

    // ---------------------------------------------------------------------------------------------------------------------------- path helpers

    private static StringComparison Comparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Normalize(string p) => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) is { Length: > 0 } s ? s : Path.GetFullPath(p);

    public static bool IsInside(string root, string path)
    {
        // Either separator spells the same place (the audit compares configured roots as written: on Windows '/r/us' must still contain '/r/us/inside').
        var sep = Path.DirectorySeparatorChar;
        var r = root.Replace(Path.AltDirectorySeparatorChar, sep).TrimEnd(sep);
        path = path.Replace(Path.AltDirectorySeparatorChar, sep);
        return string.Equals(path, r, Comparison) || path.StartsWith(r + sep, Comparison);
    }

    /// <summary>The path with every existing symbolic link on it resolved: the deepest existing ancestor is resolved, the rest (not yet created) is appended unchanged.</summary>
    private static string RealPath(string path)
    {
        var full = Normalize(path);
        var tail = new Stack<string>();
        var cur = full;
        while (!(Directory.Exists(cur) || File.Exists(cur)))
        {
            var parent = Path.GetDirectoryName(cur);
            if (parent is null) return full;
            tail.Push(Path.GetFileName(cur));
            cur = parent;
        }
        var resolved = Resolve(cur);
        while (tail.Count > 0) resolved = Path.Combine(resolved, tail.Pop());
        return Normalize(resolved);
    }

    private static string Resolve(string existing)
    {
        // Resolve links on each component from the top so a link in the middle of the path is followed too.
        var parts = existing.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var root = Path.GetPathRoot(existing) ?? "";
        var cur = root;
        foreach (var part in parts.Skip(root.Length > 0 && OperatingSystem.IsWindows() ? 1 : 0))
        {
            cur = Path.Combine(cur, part);
            FileSystemInfo info = Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur);
            if (info.LinkTarget is not null && info.ResolveLinkTarget(true) is { } target) cur = target.FullName;
        }
        return cur;
    }
}
