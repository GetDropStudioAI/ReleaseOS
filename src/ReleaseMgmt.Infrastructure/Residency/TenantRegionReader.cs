using Microsoft.Data.Sqlite;
using Npgsql;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Residency;

/// <summary>REOS-224: the residency audit reads the tenants (id, region) of the stack's own database on either provider. Read-only, one query. A SQLite database that does not exist yet has no tenants to check
/// (a fresh install); a Postgres database that cannot be read throws, so the caller reports a finding instead of skipping the check.</summary>
public static class TenantRegionReader
{
    public static Task<List<(string, string)>> ReadAsync(DbSettings settings, CancellationToken ct = default) =>
        settings.IsPostgres ? ReadPostgresAsync(settings.HostConnectionString ?? settings.ConnectionString, ct)   // REOS-229: every tenant of the database, so the host role
        : ReadSqliteAsync(settings.ConnectionString, ct);

    public static async Task<List<(string, string)>> ReadPostgresAsync(string connectionString, CancellationToken ct = default)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT \"Id\", \"Region\" FROM \"Tenants\"", c);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var stored = new List<(string, string)>();
        while (await rd.ReadAsync(ct)) stored.Add((rd.GetString(0), rd.GetString(1)));
        return stored;
    }

    /// <summary><paramref name="connectionString"/> is the SQLite <c>Data Source=...</c> string of <see cref="DbSettings"/>; opened read-only, never created.</summary>
    public static async Task<List<(string, string)>> ReadSqliteAsync(string connectionString, CancellationToken ct = default)
    {
        var file = new SqliteConnectionStringBuilder(connectionString).DataSource;
        var stored = new List<(string, string)>();
        if (!File.Exists(Path.GetFullPath(file))) return stored;
        await using var c = new SqliteConnection(new SqliteConnectionStringBuilder(connectionString) { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, Region FROM Tenants";
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) stored.Add((rd.GetString(0), rd.GetString(1)));
        return stored;
    }
}
