using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Infrastructure.Residency;

namespace ReleaseMgmt.Infrastructure.Tests.Residency;

/// <summary>
/// REOS-204. A tenant is pinned to a region by configuration, and every data, backup, log and support path for it resolves only inside that region.
/// The tests use real directories under a temp root (so symbolic links and dot segments are resolved by the file system, not by string checks) and the
/// checked-in stack configuration under infra/stack-config.
/// </summary>
public sealed class ResidencyPolicyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("reos-residency-").FullName;
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private string R(string region, string kind) { var p = Path.Combine(_root, region, kind); Directory.CreateDirectory(p); return p; }

    private static RegionDefinition Def(string id, Func<string, string, string> root, params string[] provider) =>
        new(id, root(id, "data"), root(id, "backups"), root(id, "logs"), root(id, "support"), provider);

    private ResidencyPolicy Policy(Dictionary<string, string>? tenants = null, string stack = "eu", string defaultRegion = "eu") =>
        new(true, stack, defaultRegion, [Def("us", R, "us-east-1"), Def("eu", R, "eu-central-1")], tenants ?? new() { ["acme-eu"] = "eu", ["acme-us"] = "us", ["default"] = "eu" }, new(900, 1800));

    [Theory]
    [InlineData("acme-eu", "eu")]
    [InlineData("acme-us", "us")]
    [InlineData("0197b7c2-6d3e-7a11-9c4f-2b5e8d1a7f60", "eu")]   // a UUID, unpinned: the default region
    public void A_tenant_resolves_to_its_pinned_region_or_the_default(string tenant, string region) => Assert.Equal(region, Policy().RegionOf(tenant));

    [Theory]
    [InlineData("")] [InlineData("..")] [InlineData("a/b")] [InlineData("a\\b")] [InlineData("A")] [InlineData("x.y")] [InlineData(" x")] [InlineData("../eu")]
    public void An_unsafe_tenant_id_is_refused_before_it_can_shape_a_path(string tenant) => Assert.Throws<ResidencyViolationException>(() => Policy().PathFor(tenant, ResidencyKind.Data));

    [Fact]
    public void A_tenant_pinned_to_an_undefined_region_is_refused_not_guessed() =>
        Assert.Throws<ResidencyViolationException>(() => Policy(new() { ["acme"] = "apac" }).RegionOf("acme"));

    [Fact]
    public void Every_kind_of_path_for_every_tenant_lies_inside_the_tenants_own_region_and_nowhere_else()
    {
        var policy = Policy();
        foreach (var tenant in new[] { "acme-eu", "acme-us", "default", "0197b7c2-6d3e-7a11-9c4f-2b5e8d1a7f60" })
        {
            var mine = policy.Region(policy.RegionOf(tenant));
            var other = policy.Regions.Single(r => r.Id != mine.Id);
            foreach (var kind in Enum.GetValues<ResidencyKind>())
            {
                foreach (var rel in new[] { "", "x.db", "a/b/c.log", "./a/../b" })
                {
                    var p = policy.PathFor(tenant, kind, rel);
                    Assert.True(ResidencyPolicy.IsInside(mine.RootOf(kind), p), $"{tenant}/{kind}/{rel} -> {p} not inside {mine.RootOf(kind)}");
                    Assert.All(other.Roots, x => Assert.False(ResidencyPolicy.IsInside(x.Root, p), $"{p} is inside the {other.Id} region's {x.Kind} root"));
                }
            }
        }
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("../../us/data/acme-us/steal.db")]
    [InlineData("a/../../../us/data/y")]
    [InlineData("/etc/passwd")]
    public void A_relative_path_that_climbs_out_or_is_rooted_is_refused(string rel)
    {
        var policy = Policy();
        foreach (var kind in Enum.GetValues<ResidencyKind>()) Assert.Throws<ResidencyViolationException>(() => policy.PathFor("acme-eu", kind, rel));
    }

    [Fact]
    public void A_symbolic_link_inside_the_region_that_points_into_another_region_is_refused()
    {
        if (OperatingSystem.IsWindows()) return;   // creating links needs a privilege there; the logic is the same and is exercised on Linux and macOS
        var policy = Policy();
        var usData = R("us", "data");
        var euTenantDir = policy.PathFor("acme-eu", ResidencyKind.Data);
        Directory.CreateDirectory(euTenantDir);
        Directory.CreateSymbolicLink(Path.Combine(euTenantDir, "shortcut"), usData);   // eu/data/acme-eu/shortcut -> us/data
        var ex = Assert.Throws<ResidencyViolationException>(() => policy.PathFor("acme-eu", ResidencyKind.Data, "shortcut/acme-eu.db"));
        Assert.Contains("outside the eu region", ex.Message);
    }

    [Fact]
    public void A_stack_refuses_a_tenant_pinned_to_another_region() // the call tenant provisioning must make (Q-204f)
    {
        var policy = Policy(stack: "eu");
        policy.EnsureServedHere("acme-eu");
        var ex = Assert.Throws<ResidencyViolationException>(() => policy.EnsureServedHere("acme-us"));
        Assert.Contains("pinned to the us region", ex.Message);
    }

    [Fact]
    public void A_clean_policy_audits_clean() => Assert.Empty(Policy().Audit());

    [Fact]
    public void The_audit_finds_nested_regions_shared_provider_regions_wrong_zone_and_bad_pins()
    {
        var p = new ResidencyPolicy(true, "eu", "eu",
            [new("us", "/r/us", "/r/us-b", "/r/us-l", "/r/us-s", ["us-east-1", "eu-west-1"]),
             new("eu", "/r/us/inside", "/r/eu-b", "/r/eu-l", "/r/eu-s", ["eu-west-1", "bogus"])],
            new Dictionary<string, string> { ["t1"] = "apac", ["Bad Id"] = "eu" }, new(900, 1800));
        var rules = p.Audit().Select(f => f.Rule).ToHashSet();
        Assert.Superset(new HashSet<string> { "regions-separate", "provider-region-one-zone", "provider-region-zone", "provider-region", "tenant-region", "tenant-id" }, rules);
    }

    [Fact]
    public void The_stack_audit_finds_a_path_outside_the_stacks_region_and_a_default_region_that_is_not_the_stack()
    {
        var policy = Policy(stack: "eu", defaultRegion: "us");
        var eu = policy.Region("eu"); var us = policy.Region("us");
        var effective = new Dictionary<string, (ResidencyKind, string)>
        {
            ["Db:Path"] = (ResidencyKind.Data, Path.Combine(eu.DataRoot, "releasemgmt.db")),
            ["Backup:Directory"] = (ResidencyKind.Backups, Path.Combine(us.BackupRoot, "x")),            // a US backup place for an EU stack
            ["Logging:File"] = (ResidencyKind.Logs, Path.Combine(eu.DataRoot, "logs", "a.log")),          // the right region, the wrong kind of place
        };
        var findings = policy.AuditStack(effective);
        Assert.Contains(findings, f => f.Rule == "stack-paths" && f.Subject == "Backup:Directory");
        Assert.Contains(findings, f => f.Rule == "stack-paths" && f.Subject == "Logging:File");
        Assert.DoesNotContain(findings, f => f.Subject == "Db:Path");
        Assert.Contains(findings, f => f.Rule == "default-region-is-stack");
    }

    [Fact]
    public void Objectives_have_provisional_defaults_and_must_be_positive_numbers()
    {
        var empty = ResidencyPolicy.From(new ConfigurationBuilder().Build());
        Assert.Equal(1200, empty.Objectives.RpoSeconds); Assert.Equal(1800, empty.Objectives.RtoSeconds);
        var bad = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Residency:Objectives:RtoSeconds"] = "-5" }).Build();
        Assert.Throws<ResidencyViolationException>(() => ResidencyPolicy.From(bad));
    }

    // ------------------------------------------------------------------------------------------------------------------------------ the checked-in stack configuration (the configuration audit)

    private static string RepoRoot() { for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent) if (File.Exists(Path.Combine(d.FullName, "ReleaseMgmt.sln"))) return d.FullName; throw new InvalidOperationException("repository root not found"); }
    private static IConfiguration Stack(string name) => new ConfigurationBuilder().AddJsonFile(Path.Combine(RepoRoot(), "infra", "stack-config", name + ".json")).Build();

    [Theory]
    [InlineData("us")]
    [InlineData("eu")]
    public void The_checked_in_stack_configuration_passes_its_own_residency_audit_and_the_host_guard(string stack)
    {
        var cfg = Stack(stack);
        var policy = ResidencyPolicy.From(cfg);
        Assert.Equal(stack, policy.StackRegion);
        Assert.Empty(policy.AuditStack(ResidencyPolicy.EffectiveLocations(cfg)));
        ResidencyPolicy.Enforce(cfg);   // does not throw
    }

    [Fact]
    public void Both_stacks_carry_the_same_region_table_so_neither_can_drift_from_the_other()
    {
        var us = ResidencyPolicy.From(Stack("us")); var eu = ResidencyPolicy.From(Stack("eu"));
        Assert.Equal(us.Regions.OrderBy(r => r.Id).Select(r => (r.Id, r.DataRoot, r.BackupRoot, r.LogRoot, r.SupportRoot, string.Join(',', r.ProviderRegions))),
                     eu.Regions.OrderBy(r => r.Id).Select(r => (r.Id, r.DataRoot, r.BackupRoot, r.LogRoot, r.SupportRoot, string.Join(',', r.ProviderRegions))));
        Assert.Equal(us.Objectives, eu.Objectives);
    }

    [Fact]
    public void The_host_guard_stops_a_stack_whose_backup_directory_is_in_another_region()
    {
        var cfg = new ConfigurationBuilder().AddJsonFile(Path.Combine(RepoRoot(), "infra", "stack-config", "eu.json"))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:Directory"] = "/mnt/reos/us/backups" }).Build();
        var ex = Assert.Throws<ResidencyViolationException>(() => ResidencyPolicy.Enforce(cfg));
        Assert.Contains("Backup:Directory", ex.Message);
    }

    [Fact]
    public void The_host_guard_stops_a_stack_that_left_the_default_data_directory_in_place()
    {
        // Db:Path unset = "data/releasemgmt.db" beside the working directory: not in any region, so an enabled stack refuses to start rather than guess.
        var values = Stack("eu").AsEnumerable().Where(kv => kv.Value is not null && !kv.Key.StartsWith("Db:", StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var ex = Assert.Throws<ResidencyViolationException>(() => ResidencyPolicy.Enforce(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
        Assert.Contains("Db:Path", ex.Message);
    }

    [Fact]
    public void Residency_off_changes_nothing_for_a_self_hosted_install()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Path"] = "/anywhere/x.db" }).Build();
        Assert.False(ResidencyPolicy.Enforce(cfg).Enabled);
    }

    // ------------------------------------------------------------------------------------------------------------------------------ REOS-222: provider endpoints per region

    private static IConfiguration Cfg(IConfiguration stack, Dictionary<string, string?> over) => new ConfigurationBuilder().AddConfiguration(stack).AddInMemoryCollection(over).Build();

    [Fact]
    public void Each_region_approves_only_its_own_provider_hosts_and_the_us_keeps_todays_endpoints()
    {
        var us = ResidencyPolicy.From(Stack("us")); var eu = ResidencyPolicy.From(Stack("eu"));
        Assert.Equal(["api.sendgrid.com"], us.AllowedHosts("us", EndpointServices.EmailSendGrid));
        Assert.Equal(["api.anthropic.com"], us.AllowedHosts("us", EndpointServices.AiAnthropic));
        Assert.Equal(["api.eu.sendgrid.com"], eu.AllowedHosts("eu", EndpointServices.EmailSendGrid));
        Assert.Empty(eu.AllowedHosts("eu", EndpointServices.AiAnthropic));   // no EU AI path is approved (Q-222b)
        // The built-in defaults say the same with no table at all, and today's endpoints are the US ones.
        Assert.Equal(EndpointServices.CurrentEndpoint(EndpointServices.EmailSendGrid), "https://" + EndpointServices.DefaultHosts("us", EndpointServices.EmailSendGrid)[0]);
        Assert.Equal(EndpointServices.CurrentEndpoint(EndpointServices.AiAnthropic), "https://" + EndpointServices.DefaultHosts("us", EndpointServices.AiAnthropic)[0]);
    }

    [Theory]
    [InlineData("Email:SendGrid", "https://api.sendgrid.com")]            // the US host
    [InlineData("Email:SendGrid", "https://api.sendgrid.com/")]
    [InlineData("Email:SendGrid", "http://api.eu.sendgrid.com")]          // right host, not https
    [InlineData("Email:SendGrid", "https://user:pw@api.eu.sendgrid.com")] // credentials in the address
    [InlineData("Email:SendGrid", "https://api.eu.sendgrid.com.evil.example")]
    [InlineData("Ai:Anthropic", "https://api.anthropic.com")]             // no EU AI endpoint is approved
    [InlineData("Ai:Anthropic", "https://eu.example.com")]
    public void An_eu_stack_refuses_a_non_eu_or_unapproved_endpoint(string service, string url)
    {
        var policy = ResidencyPolicy.From(Stack("eu"));
        Assert.Throws<ResidencyViolationException>(() => policy.EnsureEndpointAllowed(service, new Uri(url)));
    }

    [Fact]
    public void An_eu_stack_accepts_the_eu_email_endpoint_and_an_owner_approved_eu_ai_host()
    {
        ResidencyPolicy.From(Stack("eu")).EnsureEndpointAllowed(EndpointServices.EmailSendGrid, new Uri("https://api.eu.sendgrid.com"));
        var approved = ResidencyPolicy.From(Cfg(Stack("eu"), new() { ["Residency:Endpoints:eu:Ai:Anthropic"] = "eu.ai.example.org" }));
        approved.EnsureEndpointAllowed(EndpointServices.AiAnthropic, new Uri("https://eu.ai.example.org/v1"));
        Assert.Throws<ResidencyViolationException>(() => approved.EnsureEndpointAllowed(EndpointServices.AiAnthropic, new Uri("https://api.anthropic.com")));
    }

    [Fact]
    public void The_us_stack_still_calls_the_current_endpoints_and_refuses_the_eu_one()
    {
        var us = ResidencyPolicy.From(Stack("us"));
        us.EnsureEndpointAllowed(EndpointServices.EmailSendGrid, new Uri(EndpointServices.CurrentEndpoint(EndpointServices.EmailSendGrid)));
        us.EnsureEndpointAllowed(EndpointServices.AiAnthropic, new Uri(EndpointServices.CurrentEndpoint(EndpointServices.AiAnthropic)));
        Assert.Throws<ResidencyViolationException>(() => us.EnsureEndpointAllowed(EndpointServices.EmailSendGrid, new Uri("https://api.eu.sendgrid.com")));
    }

    [Fact]
    public void Without_residency_nothing_is_checked_so_a_self_hosted_install_is_unaffected()
    {
        var policy = ResidencyPolicy.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Residency:Enabled"] = "false" }).Build());
        policy.EnsureEndpointAllowed(EndpointServices.AiAnthropic, new Uri("https://anything.example.org"));
    }

    [Fact]
    public void The_host_guard_stops_an_eu_stack_whose_mail_provider_is_set_to_the_us_endpoint()
    {
        var cfg = Cfg(Stack("eu"), new() { ["Notifications:Smtp:Enabled"] = "true", ["Notifications:Email:Provider"] = "SendGrid", ["Notifications:Email:ApiBase"] = "https://api.sendgrid.com" });
        var ex = Assert.Throws<ResidencyViolationException>(() => ResidencyPolicy.Enforce(cfg));
        Assert.Contains("Notifications:Email:ApiBase", ex.Message);
        // The same stack with the EU endpoint, and with the provider left at the default (SMTP to an operator relay), starts.
        ResidencyPolicy.Enforce(Cfg(Stack("eu"), new() { ["Notifications:Smtp:Enabled"] = "true", ["Notifications:Email:Provider"] = "SendGrid" }));
        ResidencyPolicy.Enforce(Cfg(Stack("eu"), new() { ["Notifications:Smtp:Enabled"] = "true", ["Notifications:Email:Provider"] = "Smtp", ["Notifications:Email:ApiBase"] = "https://api.sendgrid.com" }));
    }

    [Fact]
    public void SendGrid_left_with_no_address_on_an_eu_stack_with_no_ApiBase_in_config_is_refused_because_the_default_is_the_us_host()
    {
        var values = Stack("eu").AsEnumerable().Where(kv => kv.Value is not null && !kv.Key.StartsWith("Notifications:", StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value);
        values["Notifications:Smtp:Enabled"] = "true"; values["Notifications:Email:Provider"] = "SendGrid";
        var ex = Assert.Throws<ResidencyViolationException>(() => ResidencyPolicy.Enforce(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
        Assert.Contains("api.sendgrid.com", ex.Message);
    }

    [Fact]
    public void The_host_guard_stops_an_eu_stack_with_an_explicit_us_ai_address_but_leaves_ai_off_by_default()
    {
        ResidencyPolicy.Enforce(Stack("eu"));   // no AI address set: the stack starts, and AI is refused at call time
        var ex = Assert.Throws<ResidencyViolationException>(() => ResidencyPolicy.Enforce(Cfg(Stack("eu"), new() { ["Ai:Anthropic:BaseUrl"] = "https://api.anthropic.com" })));
        Assert.Contains("Ai:Anthropic:BaseUrl", ex.Message);
    }
}
