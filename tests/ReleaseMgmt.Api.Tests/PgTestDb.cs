using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-198 step 1 (not the full harness switch, which is step 2): lets <see cref="ApiFactory"/> run a host on Postgres. Opt in with <c>REOS_TEST_PROVIDER=Postgres</c> and <c>REOS_PG_DSN</c> (the variable the
/// Postgres oracle already uses); anything else is SQLite exactly as before. Each host gets its own database, cloned from one template that holds the generated schema (applied once per test process by the
/// shipped <see cref="PgSchemaMigrator"/>), so a host starts in milliseconds and the app's own start-up finds the schema marker and applies nothing. Tests that open <c>ApiFactory.DbPath</c> with SQLite
/// directly cannot work on a Postgres host: that is the harness gap step 2 closes, and the REOS-198 finish report counts them.
/// </summary>
public static class PgTestDb
{
    public static bool Enabled { get; } = string.Equals(Environment.GetEnvironmentVariable("REOS_TEST_PROVIDER"), "Postgres", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("REOS_PG_DSN"));

    private static readonly string AdminCs = Enabled ? DbSettings.NormalizePostgres(Environment.GetEnvironmentVariable("REOS_PG_DSN")!) : "";
    private static string AppCs => DbSettings.NormalizePostgres(Environment.GetEnvironmentVariable(ReleaseMgmt.Tests.Shared.TestProvider.AppDsnVariable) ?? throw new InvalidOperationException("REOS_PG_APP_DSN is not set (REOS-229)"));
    private static string HostCs => DbSettings.NormalizePostgres(Environment.GetEnvironmentVariable(ReleaseMgmt.Tests.Shared.TestProvider.HostDsnVariable) ?? throw new InvalidOperationException("REOS_PG_HOST_DSN is not set (REOS-229)"));
    public static string AppRole => new NpgsqlConnectionStringBuilder(AppCs).Username!;
    private static string HostRole => new NpgsqlConnectionStringBuilder(HostCs).Username!;
    private static NpgsqlConnectionStringBuilder ForRole(string cs, string db) => new(cs) { Database = db, Pooling = true, MaxPoolSize = 12, MinPoolSize = 0, ConnectionIdleLifetime = 5, ConnectionPruningInterval = 2, Timeout = 30 };
    private static readonly Lazy<string> Template = new(CreateTemplate);
    private static int _n;

    private static NpgsqlConnectionStringBuilder For(string db) => new(AdminCs) { Database = db, Pooling = true, MaxPoolSize = 12, MinPoolSize = 0, ConnectionIdleLifetime = 5, ConnectionPruningInterval = 2, Timeout = 30 };

    private static void Exec(string sql)
    {
        using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(AdminCs) { Pooling = false }.ConnectionString);
        c.Open();
        using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 120 };
        cmd.ExecuteNonQuery();
    }

    private static string CreateTemplate()
    {
        var name = "reos_api_tpl_" + Guid.NewGuid().ToString("N")[..8];
        Exec($"CREATE DATABASE \"{name}\" OWNER \"{HostRole}\"");   // REOS-229: owned by the host role, which applies the schema and grants the application role
        PgSchemaMigrator.ApplyAsync(new NpgsqlConnectionStringBuilder(ForRole(HostCs, name).ConnectionString) { Pooling = false }.ConnectionString,
            PgSchemaMigrator.LoadSchema(new ConfigurationBuilder().Build()), NullLogger.Instance, default, AppRole).GetAwaiter().GetResult();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Exec($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)"); } catch (Exception) { /* best effort: a leftover template is dropped by the next run's cleanup */ } };
        return name;
    }

    /// <summary>A new database cloned from the template; returns its name.</summary>
    public static string Create()
    {
        var name = $"reos_api_{Environment.ProcessId}_{Interlocked.Increment(ref _n)}";
        Exec($"CREATE DATABASE \"{name}\" TEMPLATE \"{Template.Value}\" OWNER \"{HostRole}\"");
        return name;
    }

    /// <summary>The application role's connection string (<c>Db:Postgres:ConnectionString</c>).</summary>
    public static string ConnectionString(string db) => ForRole(AppCs, db).ConnectionString;

    /// <summary>The host role's connection string (<c>Db:Postgres:HostConnectionString</c>).</summary>
    public static string HostConnectionString(string db) => ForRole(HostCs, db).ConnectionString;

    /// <summary>An unpooled connection string, for the raw SQL helpers of the tests (nothing keeps the database busy after they close).</summary>
    public static string RawConnectionString(string db) => new NpgsqlConnectionStringBuilder(For(db).ConnectionString) { Pooling = false }.ConnectionString;

    public static void Drop(string db)
    {
        foreach (var cs in new[] { AdminCs, AppCs, HostCs }) NpgsqlConnection.ClearPool(new NpgsqlConnection(ForRole(cs, db).ConnectionString));
        try { Exec($"DROP DATABASE IF EXISTS \"{db}\" WITH (FORCE)"); } catch (NpgsqlException) { /* best effort: the next run drops stale reos_api_* databases */ }
    }
}
