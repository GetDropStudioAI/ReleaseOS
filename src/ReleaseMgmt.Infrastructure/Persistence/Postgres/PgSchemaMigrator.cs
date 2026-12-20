using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>The generated Postgres schema, generated once per process and handed to whoever needs it (the host's start, the tenant export's clean-instance check in a scratch schema; REOS-230).</summary>
public sealed class PgSchemaSource(Func<string> load)
{
    private readonly Lazy<string> _ddl = new(load, LazyThreadSafetyMode.ExecutionAndPublication);
    public string Ddl => _ddl.Value;
}

/// <summary>
/// The Postgres counterpart of the two SQLite migrations (Schema, Triggers): applies the schema <c>tools/gen_pg_schema.py</c> derives from db/schema.sql (tables, indexes, 1 function + 1 trigger per rule,
/// the seed rows), once, in one transaction, under an advisory lock so two hosts starting together do not race. A one-row marker table records the SHA-256 of what was applied. REOS-198 builds
/// forward-only and for an empty database: a database whose marker differs from the schema this build generates, or that has tables but no marker, stops the start with the reason (the SQLite
/// upgrade scripts in db/upgrades are SQLite DDL; the Postgres upgrade path is a later story).
/// </summary>
public static class PgSchemaMigrator
{
    public const string MarkerTable = "__ReosSchema";
    private const long LockKey = 0x52454F53_0198;

    /// <summary>The generated schema: the file named by <c>Db:Postgres:SchemaFile</c> when set (a deployment that ships it pre-generated), otherwise <c>tools/gen_pg_schema.py</c> run from the repository
    /// (found upward from the application directory; interpreter <c>Db:Postgres:Python</c>, default python3, python on Windows).</summary>
    public static string LoadSchema(IConfiguration config)
    {
        var file = config["Db:Postgres:SchemaFile"];
        if (!string.IsNullOrWhiteSpace(file)) return File.ReadAllText(file);
        var script = FindUpward("tools/gen_pg_schema.py")
            ?? throw new InvalidOperationException("The Postgres schema is generated from db/schema.sql by tools/gen_pg_schema.py, which was not found above the application directory; set Db:Postgres:SchemaFile to a pre-generated file");
        var python = config["Db:Postgres:Python"] ?? (OperatingSystem.IsWindows() ? "python" : "python3");
        var psi = new ProcessStartInfo(python) { RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { script, "--with-rls" } };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {python} to generate the Postgres schema");
        var stderr = p.StandardError.ReadToEndAsync();
        var sql = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"gen_pg_schema.py failed ({p.ExitCode}): {stderr.Result}");
        return sql;
    }

    private static string? FindUpward(string relative)
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
            {
                var f = Path.Combine(d.FullName, relative);
                if (File.Exists(f)) return f;
            }
        return null;
    }

    /// <summary>
    /// REOS-224: SQLite sorts and compares text by bytes (BINARY); Postgres by the database's collation. On a database made with a locale (en_US.UTF-8, the usual default) <c>ORDER BY Name</c> lists in a different order than
    /// SQLite and than the <c>StringComparer.Ordinal</c> the services use in memory. Null when the collation is byte ordered (C, POSIX, C.UTF-8); otherwise the warning the host logs at every start.
    /// </summary>
    public static string? CollationWarning(string? datCollate) =>
        datCollate is null || datCollate is "C" or "POSIX" || datCollate.StartsWith("C.", StringComparison.OrdinalIgnoreCase) ? null
        : $"This Postgres database sorts text by the locale '{datCollate}', not by bytes as SQLite does: lists ordered by a name, title or slug can appear in a different order than on SQLite. Create the database with LC_COLLATE 'C' (CREATE DATABASE ... LC_COLLATE 'C' LC_CTYPE 'C.UTF-8' TEMPLATE template0) to match";

    public const string CollationAlertSource = "SyncEngine", CollationAlertKind = "Mismatch", CollationAlertKey = "postgres-collation";

    /// <summary>The database's LC_COLLATE (REOS-230, Q-198c): the start raises a SyncAlert while <see cref="CollationWarning"/> is not null and resolves it once the database is byte ordered.</summary>
    public static async Task<string?> ReadCollationAsync(string connectionString, CancellationToken ct = default)
    {
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await c.OpenAsync(ct);
        return (string?)await ScalarAsync(c, "SELECT datcollate FROM pg_database WHERE datname = current_database()", ct);
    }

    /// <summary>Keeps the collation alert in step with the database: raised (once, updated in place) while the collation is not byte ordered, resolved when it is. Returns true while the alert is open.</summary>
    public static async Task<bool> SyncCollationAlertAsync(string? datCollate, ReleaseMgmt.Infrastructure.Reminders.SyncAlertWriter alerts, CancellationToken ct = default)
    {
        if (CollationWarning(datCollate) is { } warning)
        {
            await alerts.RaiseAsync(CollationAlertSource, CollationAlertKind, CollationAlertKey, warning, ct: ct);
            return true;
        }
        await alerts.ResolveAsync(CollationAlertSource, CollationAlertKind, CollationAlertKey, ct);
        return false;
    }

    /// <summary>Applies <paramref name="ddl"/> to an empty database. Returns true when it applied, false when the database already carries exactly this schema.</summary>
    /// <param name="applicationRole">REOS-229: the role the application connects as (no BYPASSRLS). When given, it is granted table and sequence rights in the schema after the DDL (every start, idempotent; the marker table is
    /// kept from it). <paramref name="connectionString"/> must be the host role, which owns the tables. A role that does not exist stops the start with the reason.</param>
    /// <param name="upgrade">REOS-230: Refuse (default) stops on an older schema; Expand or Maintenance applies the generated upgrade in one transaction.</param>
    public static async Task<bool> ApplyAsync(string connectionString, string ddl, ILogger log, CancellationToken ct = default, string? applicationRole = null, PgUpgradeMode upgrade = PgUpgradeMode.Refuse)
    {
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ddl))).ToLowerInvariant();
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await c.OpenAsync(ct);
        if (CollationWarning((string?)await ScalarAsync(c, "SELECT datcollate FROM pg_database WHERE datname = current_database()", ct)) is { } collation) log.LogWarning("{Collation}", collation);
        await ExecAsync(c, $"SELECT pg_advisory_lock({LockKey})", ct);
        try
        {
            if (await ScalarAsync(c, $"SELECT to_regclass('\"{MarkerTable}\"')::text", ct) is string)
            {
                var applied = (string?)await ScalarAsync(c, $"SELECT \"Sha256\" FROM \"{MarkerTable}\" WHERE \"Id\" = 1", ct);
                if (applied == sha) { await GrantAsync(c, applicationRole, ct); return false; }
                if (upgrade != PgUpgradeMode.Refuse)
                {
                    // REOS-230: the generated upgrade (PgSchemaUpgrader), one transaction: it commits whole or the database stays as it was
                    await using var up = await c.BeginTransactionAsync(ct);
                    var steps = await PgSchemaUpgrader.UpgradeAsync(c, up, ddl, upgrade, log, ct);
                    await ExecAsync(c, $"UPDATE \"{MarkerTable}\" SET \"Sha256\" = '{sha}', \"AppliedAt\" = '{DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'}' WHERE \"Id\" = 1", ct, up);
                    await up.CommitAsync(ct);
                    log.LogWarning("Postgres schema upgraded from {From} to {To} ({Mode}): {Steps}", applied?[..12], sha[..12], upgrade, steps.Count == 0 ? "no structural change" : string.Join("; ", steps.Take(40)) + (steps.Count > 40 ? $"; ... {steps.Count - 40} more" : ""));
                    await GrantAsync(c, applicationRole, ct);   // REOS-229: new tables of the upgrade get the application role its rights
                    return true;
                }
                throw new InvalidOperationException($"The Postgres database carries schema {applied?[..12]} but this build generates {sha[..12]}: forward-only, set Db:Postgres:Upgrade to Expand (add only) or Maintenance (also drops) to upgrade it, restore into a new database, or run the matching build.");
            }
            if (await ScalarAsync(c, "SELECT to_regclass('\"Workspaces\"')::text", ct) is string)
                throw new InvalidOperationException($"The Postgres database has release tables but no {MarkerTable} marker: it was not created by this app. Refusing to apply the schema over it.");

            await using var tx = await c.BeginTransactionAsync(ct);
            await ExecAsync(c, ddl, ct, tx);
            await ExecAsync(c, $"CREATE TABLE \"{MarkerTable}\" (\"Id\" bigint PRIMARY KEY CHECK (\"Id\" = 1), \"Sha256\" text NOT NULL, \"AppliedAt\" text NOT NULL)", ct, tx);
            await using (var ins = new NpgsqlCommand($"INSERT INTO \"{MarkerTable}\" VALUES (1, @s, @t)", c, tx))
            {
                ins.Parameters.AddWithValue("s", sha);
                ins.Parameters.AddWithValue("t", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));   // bookkeeping about the schema, not a business timestamp: no service clock involved
                await ins.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            await GrantAsync(c, applicationRole, ct);
            log.LogInformation("Postgres schema applied ({Sha})", sha[..12]);
            return true;
        }
        finally { await ExecAsync(c, $"SELECT pg_advisory_unlock({LockKey})", CancellationToken.None); }
    }

    /// <summary>The application role reads and writes the tables (the policies decide which rows) and uses the identity sequences; it owns nothing, cannot change the schema and cannot see the schema marker.</summary>
    private static async Task GrantAsync(NpgsqlConnection c, string? role, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(role)) return;
        if (await ScalarAsync(c, $"SELECT 1 FROM pg_roles WHERE rolname = {Literal(role)}", ct) is null)
            throw new InvalidOperationException($"The application role '{role}' (Db:Postgres:ApplicationRole) does not exist on this Postgres server: create the roles first (tools/pg_roles.sql, docs/TENANCY.md)");
        var schema = (string)(await ScalarAsync(c, "SELECT current_schema()", ct))!;
        var s = Ident(schema); var r = Ident(role);
        await ExecAsync(c, $"GRANT USAGE ON SCHEMA {s} TO {r}; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {s} TO {r}; GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA {s} TO {r}; REVOKE ALL ON {s}.\"{MarkerTable}\" FROM {r}", ct);
    }

    private static string Ident(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    private static string Literal(string value) => "'" + value.Replace("'", "''") + "'";

    private static async Task ExecAsync(NpgsqlConnection c, string sql, CancellationToken ct, NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is DBNull ? null : v;
    }
}
