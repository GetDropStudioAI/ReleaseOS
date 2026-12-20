using System.Data.Common;
using Microsoft.Data.Sqlite;
using Npgsql;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Analytics;

/// <summary>Which SQL the analytics statements are written in (REOS-198): the SQLite file db/analytics.sql, or its generated Postgres form db/analytics.pg.sql.</summary>
public enum AnalyticsDialect { Sqlite, Postgres }

/// <summary>Opens the connection analytics reads from. The connection must be read-only (Q-046c).</summary>
public interface IAnalyticsConnectionFactory
{
    Task<DbConnection> OpenAsync(CancellationToken ct = default);
    /// <summary>The dialect of the connections this factory opens.</summary>
    AnalyticsDialect Dialect => AnalyticsDialect.Sqlite;
}

/// <summary>
/// Read-only connection to a SQLite file: <c>Mode=ReadOnly</c> (the file cannot be written, and a database that is not in WAL, such as the
/// unmigrated fixtures/seed.db, is left byte-for-byte alone) plus <c>PRAGMA query_only=ON</c>, <c>foreign_keys=ON</c>, <c>busy_timeout=5000</c>.
/// <c>journal_mode=WAL</c> is not issued: it is a write to the file header, and the app connection that owns the file has already set it (persistent).
/// </summary>
public sealed class SqliteAnalyticsConnectionFactory(string connectionStringOrPath) : IAnalyticsConnectionFactory
{
    private readonly string _cs = Build(connectionStringOrPath);

    private static string Build(string s)
    {
        var b = new SqliteConnectionStringBuilder(s.Contains('=') ? s : $"Data Source={s}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        return b.ToString();
    }

    public async Task<DbConnection> OpenAsync(CancellationToken ct = default)
    {
        var c = new SqliteConnection(_cs);
        try
        {
            await c.OpenAsync(ct);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA query_only=ON;";
            await cmd.ExecuteNonQueryAsync(ct);
            return c;
        }
        catch { await c.DisposeAsync(); throw; }
    }
}

/// <summary>
/// The Postgres host's analytics connection (REOS-198). Read-only the way the SQLite one is: <c>default_transaction_read_only = on</c> for the session, so a statement that wrote would be refused
/// by the server whatever the SQL says. The connection string is the app's own (<c>Db:Postgres:ConnectionString</c>); pooling stays on, as every Npgsql use does.
/// </summary>
public sealed class PostgresAnalyticsConnectionFactory(string connectionString, PgTenantResolver? resolver = null, string? hostConnectionString = null) : IAnalyticsConnectionFactory
{
    public AnalyticsDialect Dialect => AnalyticsDialect.Postgres;

    public async Task<DbConnection> OpenAsync(CancellationToken ct = default)
    {
        // REOS-229: a flow that declared itself host-wide with no tenant and no workspace reads as the host role (like its contexts); every other flow is the application role, under the policies
        var c = new NpgsqlConnection(hostConnectionString is not null && PostgresContextFactory.IsHostWideFlow ? hostConnectionString : connectionString);
        try
        {
            await c.OpenAsync(ct);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SET default_transaction_read_only = on";
            await cmd.ExecuteNonQueryAsync(ct);
            // REOS-229: this connection is the application role's, so the tenant row-level security applies to it too: the tenant of the flow (the person's, or the one of the workspace entered). None: the first query fails RE002.
            var tenant = TenantScope.Current ?? (resolver is not null && WorkspaceScope.Current is { } ws ? await resolver.TenantOfWorkspaceAsync(ws, ct) : null);
            if (tenant is not null)
            {
                await using var set = PgTenantResolver.SetTenant(c, tenant, false, null);
                await set.ExecuteNonQueryAsync(ct);
            }
            return c;
        }
        catch { await c.DisposeAsync(); throw; }
    }
}

/// <summary>Small helpers for the few hand-written statements that run on an analytics connection (the PirDue and GateAge maps), which exist in both dialects.</summary>
internal static class AnalyticsCommands
{
    public static bool IsPostgres(DbConnection c) => c is NpgsqlConnection;

    /// <summary>Binds a text parameter by bare name: <c>$name</c> on SQLite, <c>@name</c> on Postgres.</summary>
    public static void Text(DbCommand cmd, string name, string value)
    {
        if (cmd is NpgsqlCommand) cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Text) { Value = value });
        else cmd.Parameters.Add(new SqliteParameter("$" + name, value));
    }
}
