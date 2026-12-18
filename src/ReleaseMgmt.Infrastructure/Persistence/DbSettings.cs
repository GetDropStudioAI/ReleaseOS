using Microsoft.Extensions.Configuration;
using Npgsql;

namespace ReleaseMgmt.Infrastructure.Persistence;

public enum DbProvider { Sqlite, Postgres }

/// <summary>
/// REOS-198: which database the host runs on. <c>Db:Provider</c> = <c>Sqlite</c> (the default, unchanged) or <c>Postgres</c>. SQLite uses <c>Db:Path</c>; Postgres takes its connection
/// string from <c>Db:Postgres:ConnectionString</c> (a <c>postgresql://</c> URL or an Npgsql key=value string), supplied by the environment (<c>Db__Postgres__ConnectionString</c>) or the
/// host's secret store, never by a committed appsettings file. A missing or unknown value stops the start (fail fast, CLAUDE.md rule 8).
/// </summary>
public sealed record DbSettings(DbProvider Provider, string ConnectionString)
{
    public bool IsPostgres => Provider == DbProvider.Postgres;

    public static DbSettings Sqlite(string path) => new(DbProvider.Sqlite, $"Data Source={path}");

    public static DbSettings From(IConfiguration config)
    {
        var name = config["Db:Provider"];
        if (string.IsNullOrWhiteSpace(name) || name.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
            return Sqlite(config["Db:Path"] ?? "data/releasemgmt.db");
        if (name.Equals("Postgres", StringComparison.OrdinalIgnoreCase) || name.Equals("Postgresql", StringComparison.OrdinalIgnoreCase))
        {
            var cs = config["Db:Postgres:ConnectionString"];
            if (string.IsNullOrWhiteSpace(cs))
                throw new InvalidOperationException("Db:Provider is Postgres but Db:Postgres:ConnectionString is not set (give it through the environment, Db__Postgres__ConnectionString, never a committed file)");
            return new(DbProvider.Postgres, NormalizePostgres(cs));
        }
        throw new InvalidOperationException($"Db:Provider '{name}' is not one of Sqlite, Postgres");
    }

    /// <summary>
    /// REOS-224: the offline CLI verbs <c>restore</c>, <c>verify-audit</c> and <c>migrate --expand-only</c> work on a SQLite file. Run against a host configured for Postgres they used to look for a file that
    /// is not there (and report "no database" or skip); now they say what is wrong and exit 2. Null when the host is on SQLite and the verb may go on.
    /// </summary>
    public static string? SqliteOnlyVerbRefusal(IConfiguration config, string verb)
    {
        var name = config["Db:Provider"];
        if (string.IsNullOrWhiteSpace(name) || name.Equals("Sqlite", StringComparison.OrdinalIgnoreCase)) return null;
        return $"'{verb}' works on a SQLite database file; this host is configured for {name} (Db:Provider). Not supported on Postgres: use pg_dump/pg_restore or the database service for backups, and the generated Postgres schema (applied at start) for upgrades. Nothing was run.";
    }

    /// <summary>Accepts the <c>postgresql://user:pw@host:port/db</c> form the Python oracle takes as well as an Npgsql key=value string.</summary>
    public static string NormalizePostgres(string s)
    {
        if (!s.StartsWith("postgres", StringComparison.OrdinalIgnoreCase) || !s.Contains("://", StringComparison.Ordinal)) return s;
        var u = new Uri(s);
        var b = new NpgsqlConnectionStringBuilder { Host = u.Host, Port = u.Port > 0 ? u.Port : 5432, Database = u.AbsolutePath.Trim('/') };
        if (!string.IsNullOrEmpty(u.UserInfo))
        {
            var p = u.UserInfo.Split(':', 2);
            b.Username = Uri.UnescapeDataString(p[0]);
            if (p.Length > 1) b.Password = Uri.UnescapeDataString(p[1]);
        }
        return b.ConnectionString;
    }
}
