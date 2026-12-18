using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Residency;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-224: SQLite-isms left in shipped code, each found by a grep of src/ and fixed to work on both providers (these run on SQLite and, with REOS_TEST_PROVIDER=Postgres, on Postgres):
/// UNIQUE races detected by message text, the offline CLI verbs that looked for a SQLite file, and the residency audit that skipped its tenant check on Postgres.
/// </summary>
public class ProviderPortabilityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reos-pp-").FullName;
    private readonly List<string> _handles = [];

    public void Dispose() { TestDb.ReleaseFiles(); TestDb.DropAll(_handles); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string NewDb()
    {
        var h = TestDb.CreateMigrated(_dir, $"pp{_handles.Count}.db");
        _handles.Add(h);
        return h;
    }

    private static Tenants Tenant(string id, string slug, string region = "us") => new() { Id = id, Name = id, Slug = slug, Region = region, CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) };

    [Fact]
    public async Task A_duplicate_key_is_a_unique_violation_on_either_provider_and_the_old_message_test_is_not()
    {
        var db = NewDb();
        await using var ctx = TestDb.Context(db);
        ctx.Set<Tenants>().Add(Tenant("acme", "acme")); await ctx.SaveChangesAsync();
        await using var again = TestDb.Context(db);
        again.Set<Tenants>().Add(Tenant("acme", "acme-2"));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => again.SaveChangesAsync());
        Assert.True(DbRules.IsUniqueViolation(ex));
        Assert.True(DbRules.IsDbRule(ex));                       // and it still maps to a 422 DbRule
        // The spelling the four catch sites used (GitHubProtectionDecisionService, EmailDelivery): true on SQLite, false on Postgres ("duplicate key value violates unique constraint").
        var textual = ex.InnerException?.Message.Contains("UNIQUE", StringComparison.Ordinal) == true;
        Assert.Equal(!TestDb.IsPostgres, textual);
    }

    [Fact]
    public async Task A_not_unique_failure_is_not_taken_for_a_race()
    {
        var db = NewDb();
        await using var ctx = TestDb.Context(db);
        ctx.Set<Tenants>().Add(Tenant("bad", "bad", region: "mars"));   // CHECK (Region IN ('us','eu'))
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());
        Assert.False(DbRules.IsUniqueViolation(ex));
        Assert.True(DbRules.IsDbRule(ex));
    }

    [Fact]
    public void No_shipped_code_decides_a_unique_race_by_the_text_of_the_exception()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var offenders = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}") && !f.EndsWith("DbRules.cs", StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select((l, i) => (f, n: i + 1, l)))
            .Where(x => x.l.Contains("InnerException?.Message.Contains(\"UNIQUE\"", StringComparison.Ordinal))
            .Select(x => $"{Path.GetRelativePath(src, x.f)}:{x.n}").ToList();
        Assert.True(offenders.Count == 0, "Use DbRules.IsUniqueViolation(ex): Postgres words the failure in lower case. Found: " + string.Join(", ", offenders));
    }

    [Fact]
    public async Task The_residency_audit_reads_the_tenants_of_the_database_it_runs_on()
    {
        var db = NewDb();
        await using (var ctx = TestDb.Context(db))
        {
            ctx.Set<Tenants>().AddRange(Tenant("acme", "acme"), Tenant("globex", "globex", "eu"));
            await ctx.SaveChangesAsync();
        }
        var rows = await TenantRegionReader.ReadAsync(TestDb.Settings(db));
        Assert.Contains(("acme", "us"), rows);
        Assert.Contains(("globex", "eu"), rows);
        Assert.Contains(("default", "us"), rows);
    }

    [Fact]
    public async Task The_residency_audit_fails_loudly_on_a_database_it_cannot_read_and_has_nothing_to_check_in_a_fresh_sqlite_install()
    {
        if (TestDb.IsPostgres)
        {
            var missing = new DbSettings(DbProvider.Postgres, TestDb.Settings(NewDb()).ConnectionString.Replace("reos_it_", "reos_gone_", StringComparison.Ordinal));
            await Assert.ThrowsAnyAsync<Npgsql.NpgsqlException>(() => TenantRegionReader.ReadAsync(missing));   // the CLI turns this into a finding, never a skipped check
        }
        else
            Assert.Empty(await TenantRegionReader.ReadAsync(DbSettings.Sqlite(Path.Combine(_dir, "none.db"))));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("Sqlite", false)]
    [InlineData("sqlite", false)]
    [InlineData("Postgres", true)]
    [InlineData("postgresql", true)]
    public void The_sqlite_file_verbs_refuse_a_host_configured_for_postgres(string? provider, bool refused)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(provider is null ? [] : new Dictionary<string, string?> { ["Db:Provider"] = provider }).Build();
        var why = DbSettings.SqliteOnlyVerbRefusal(cfg, "restore");
        Assert.Equal(refused, why is not null);
        if (refused) { Assert.Contains("restore", why); Assert.Contains("Not supported on Postgres", why); }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "db", "schema.sql"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
