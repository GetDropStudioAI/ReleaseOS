using Xunit.Abstractions;
using Xunit.Sdk;

namespace ReleaseMgmt.Tests.Shared;

/// <summary>
/// REOS-225: which database the xUnit suites run on, chosen by one environment variable. Default (unset, or anything but "Postgres") is SQLite exactly as before.
/// <c>REOS_TEST_PROVIDER=Postgres</c> with <c>REOS_PG_DSN</c> (the variable the Postgres oracle already uses) runs the same tests on Postgres. Postgres selected without a DSN is an error, never a quiet fall back to SQLite.
/// This file is linked into every test project that has a provider switch (tests/Shared).
/// </summary>
public static class TestProvider
{
    public const string ProviderVariable = "REOS_TEST_PROVIDER";
    public const string DsnVariable = "REOS_PG_DSN";

    public static bool IsPostgres { get; } = Resolve();

    /// <summary>REOS-229: the suites run as the <b>application role</b> (<c>REOS_PG_APP_DSN</c>: NOBYPASSRLS, tenant row-level security applies) and use the <b>host role</b> (<c>REOS_PG_HOST_DSN</c>: BYPASSRLS, owns the tables) the way the host does.
    /// <c>REOS_PG_DSN</c> stays the administrator that creates and drops the per-test databases (tools/pg_roles.sql makes the two roles). Each DSN's database name is replaced per test.</summary>
    public const string AppDsnVariable = "REOS_PG_APP_DSN";
    public const string HostDsnVariable = "REOS_PG_HOST_DSN";

    public static string? Dsn => Environment.GetEnvironmentVariable(DsnVariable);
    public static string? AppDsn => Environment.GetEnvironmentVariable(AppDsnVariable);
    public static string? HostDsn => Environment.GetEnvironmentVariable(HostDsnVariable);

    private static bool Resolve()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(ProviderVariable), "Postgres", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(Dsn))
            throw new InvalidOperationException($"{ProviderVariable}=Postgres needs {DsnVariable} (for example postgresql://postgres@localhost:5432/reos_test). Refusing to fall back to SQLite silently.");
        foreach (var v in new[] { AppDsnVariable, HostDsnVariable })
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v)))
                throw new InvalidOperationException($"{ProviderVariable}=Postgres needs {v} (the application / host role of tools/pg_roles.sql, for example postgresql://reos_app:pw@localhost:5432/reos_test). The suites run as the application role (REOS-229); refusing to fall back to the administrator silently.");
        return true;
    }

    public static string SkipMessage(string reason) => $"SqliteOnly: {reason} (skipped on Postgres, {ProviderVariable}=Postgres)";
}

/// <summary>Marks a test that only makes sense on SQLite (it opens the database file, uses a PRAGMA, a SQLite backup or migration, ...). On Postgres it is reported as Skipped with the reason, never silently dropped. Filter with <c>--filter "Category=SqliteOnly"</c>.</summary>
[TraitDiscoverer("ReleaseMgmt.Tests.Shared.SqliteOnlyTraitDiscoverer", "ReleaseMgmt." + AssemblyMarker.Name)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SqliteOnlyFactAttribute : FactAttribute, ITraitAttribute
{
    public SqliteOnlyFactAttribute(string reason) { Reason = reason; if (TestProvider.IsPostgres) Skip = TestProvider.SkipMessage(reason); }
    public string Reason { get; }
}

[TraitDiscoverer("ReleaseMgmt.Tests.Shared.SqliteOnlyTraitDiscoverer", "ReleaseMgmt." + AssemblyMarker.Name)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SqliteOnlyTheoryAttribute : TheoryAttribute, ITraitAttribute
{
    public SqliteOnlyTheoryAttribute(string reason) { Reason = reason; if (TestProvider.IsPostgres) Skip = TestProvider.SkipMessage(reason); }
    public string Reason { get; }
}

public sealed class SqliteOnlyTraitDiscoverer : ITraitDiscoverer
{
    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute) => [new("Category", "SqliteOnly")];
}

/// <summary>Marks a test that only makes sense on Postgres (REOS-230: the Postgres upgrade path has no SQLite twin; its SQLite counterpart is a separate test of the same property). On SQLite it is reported as Skipped with the reason. Filter with <c>--filter "Category=PostgresOnly"</c>.</summary>
[TraitDiscoverer("ReleaseMgmt.Tests.Shared.PostgresOnlyTraitDiscoverer", "ReleaseMgmt." + AssemblyMarker.Name)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PostgresOnlyFactAttribute : FactAttribute, ITraitAttribute
{
    public PostgresOnlyFactAttribute(string reason) { Reason = reason; if (!TestProvider.IsPostgres) Skip = $"PostgresOnly: {reason} (skipped on SQLite)"; }
    public string Reason { get; }
}

public sealed class PostgresOnlyTraitDiscoverer : ITraitDiscoverer
{
    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute) => [new("Category", "PostgresOnly")];
}
