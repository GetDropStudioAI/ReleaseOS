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
        Exec($"CREATE DATABASE \"{name}\"");
        PgSchemaMigrator.ApplyAsync(new NpgsqlConnectionStringBuilder(For(name).ConnectionString) { Pooling = false }.ConnectionString,
            PgSchemaMigrator.LoadSchema(new ConfigurationBuilder().Build()), NullLogger.Instance).GetAwaiter().GetResult();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Exec($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)"); } catch (Exception) { /* best effort: a leftover template is dropped by the next run's cleanup */ } };
        return name;
    }

    /// <summary>A new database cloned from the template; returns its name.</summary>
    public static string Create()
    {
        var name = $"reos_api_{Environment.ProcessId}_{Interlocked.Increment(ref _n)}";
        Exec($"CREATE DATABASE \"{name}\" TEMPLATE \"{Template.Value}\"");
        return name;
    }

    public static string ConnectionString(string db) => For(db).ConnectionString;

    /// <summary>An unpooled connection string, for the raw SQL helpers of the tests (nothing keeps the database busy after they close).</summary>
    public static string RawConnectionString(string db) => new NpgsqlConnectionStringBuilder(For(db).ConnectionString) { Pooling = false }.ConnectionString;

    public static void Drop(string db)
    {
        NpgsqlConnection.ClearPool(new NpgsqlConnection(For(db).ConnectionString));
        try { Exec($"DROP DATABASE IF EXISTS \"{db}\" WITH (FORCE)"); } catch (NpgsqlException) { /* best effort: the next run drops stale reos_api_* databases */ }
    }

    /// <summary>
    /// REOS-226: runs test SQL written for SQLite on a Postgres host. Identifiers are written bare (Users, Email), so PascalCase words outside string literals are quoted; <c>$name</c> parameters become <c>@name</c>.
    /// A deliberately small shim (tests keep one spelling); anything SQLite-only in a test's SQL still fails loudly, which is the signal to fix that test.
    /// </summary>
    public static string Rewrite(string sql)
    {
        sql = System.Text.RegularExpressions.Regex.Replace(sql, @"INSERT OR IGNORE INTO ([^;]*?)\s*(;|$)", "INSERT INTO $1 ON CONFLICT DO NOTHING$2");
        sql = System.Text.RegularExpressions.Regex.Replace(sql, @"group_concat\(([^,()]+?)(,\s*('[^']*'))?\)", m => $"string_agg(({m.Groups[1].Value})::text, {(m.Groups[3].Success ? m.Groups[3].Value : "','")})").Replace("ifnull(", "coalesce(");
        var sb = new System.Text.StringBuilder();
        var parts = sql.Split('\'');   // even parts are outside string literals
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append('\'');
            sb.Append(i % 2 == 1 ? parts[i] : System.Text.RegularExpressions.Regex.Replace(parts[i].Replace('$', '@'), @"\b([A-Z][A-Za-z0-9]*[a-z][A-Za-z0-9]*)\b", "\"$1\""));
        }
        return sb.ToString();
    }

    public static object? Scalar(string db, string sql, params (string Name, object? Value)[] args)
    {
        using var c = new NpgsqlConnection(ConnectionString(db));
        c.Open();
        using var cmd = new NpgsqlCommand(Rewrite(sql), c);
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n.TrimStart('$', '@'), v ?? DBNull.Value);
        var r = cmd.ExecuteScalar();
        return r is DBNull ? null : r;
    }

    public static int NonQuery(string db, string sql)
    {
        using var c = new NpgsqlConnection(ConnectionString(db));
        c.Open();
        using var cmd = new NpgsqlCommand(Rewrite(sql), c);
        return cmd.ExecuteNonQuery();
    }
}
