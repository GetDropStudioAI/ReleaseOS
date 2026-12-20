using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// Q-SEC-B8m: the whole upgrade path of an existing database, as an operator runs it (docs/RUNBOOK_OPERATIONS.md section 8). A database as the first
/// release left it (baseline schema, its two migrations, a team with a plain-text webhook URL) gets every db/upgrades script, then the real app starts on
/// it. At start the app converts what SQL cannot (002: the webhook URL is encrypted with the key ring), and the result must equal a fresh database:
/// the same tables, CHECKs, indexes and triggers, with the rows kept.
/// </summary>
public class UpgradePathTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "db", "schema.sql"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static void Exec(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    private static List<string> Rows(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL" : Convert.ToString(r.GetValue(i)))));
        return rows;
    }

    /// <summary>
    /// sqlite_master with comments and spacing removed (the stored DDL keeps the text it was created with), the quotes ALTER TABLE ... RENAME adds, and the
    /// spacing ALTER TABLE ... ADD COLUMN leaves around commas and parentheses ("\n, WorkspaceId ...)" where a new table has ",\n    WorkspaceId ...\n)").
    /// </summary>
    private static List<string> Shape(string path) =>
        [.. Rows(path, "SELECT type || ' ' || name || ' ' || tbl_name || ' ' || COALESCE(sql,'') FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY type, name")
            .Select(s => Regex.Replace(Regex.Replace(Regex.Replace(Regex.Replace(s, "--[^\n]*", ""), @"\s+", " "), "CREATE TABLE \"([A-Za-z_]+)\"", "CREATE TABLE $1").Trim(), @" ?([(),]) ?", "$1"))];

    [SqliteOnlyFact("by design: applies the SQLite upgrade scripts (db/upgrades) to a SQLite file; the Postgres path is generated, not scripted, and has its own test below (PgSchemaUpgrader, REOS-230)")]
    public async Task A_first_release_database_upgraded_by_the_scripts_and_started_once_equals_a_fresh_database()
    {
        using var f = new ApiFactory();
        Exec(f.DbPath, File.ReadAllText(Path.Combine(RepoRoot(), "db", "upgrades", "baseline", "schema-20260929.sql")));
        Exec(f.DbPath, """
            CREATE TABLE __EFMigrationsHistory (MigrationId TEXT NOT NULL CONSTRAINT PK___EFMigrationsHistory PRIMARY KEY, ProductVersion TEXT NOT NULL);
            INSERT INTO __EFMigrationsHistory VALUES ('20260929110130_Schema', '10.0.12'), ('20260929110136_Triggers', '10.0.12');
            INSERT INTO WebhookDestinations (Id, Name, Url, Kind) VALUES ('wd1', 'Payments channel', 'https://hooks.example.test/services/T000/B000/secret-part', 'Teams');
            INSERT INTO Teams (Id, Handle, Name, WebhookDestinationId) VALUES ('team1', 'payments', 'Payments', 'wd1');
            """);
        foreach (var script in Directory.GetFiles(Path.Combine(RepoRoot(), "db", "upgrades"), "*.sql").Order(StringComparer.Ordinal))
            Exec(f.DbPath, File.ReadAllText(script));

        (await f.CreateClient().GetAsync("/healthz")).EnsureSuccessStatusCode();   // starts the app: migrations (nothing to do), then the start-up conversion

        var row = Assert.Single(Rows(f.DbPath, "SELECT Id, Name, Host, substr(ProtectedUrl, 1, 5), length(UrlHmac), Kind FROM WebhookDestinations"));
        Assert.Equal("wd1|Payments channel|hooks.example.test|CfDJ8|64|Teams", row);
        Assert.DoesNotContain(Rows(f.DbPath, "SELECT * FROM WebhookDestinations"), r => r.Contains("secret-part"));
        Assert.Equal(["team1|wd1"], Rows(f.DbPath, "SELECT Id, WebhookDestinationId FROM Teams"));
        Assert.Equal(["team1|default", "wd1|default"], Rows(f.DbPath, "SELECT Id, WorkspaceId FROM Teams UNION ALL SELECT Id, WorkspaceId FROM WebhookDestinations ORDER BY 1"));   // REOS-104
        Assert.Empty(Rows(f.DbPath, "PRAGMA foreign_key_check"));

        using var fresh = new ApiFactory();
        (await fresh.CreateClient().GetAsync("/healthz")).EnsureSuccessStatusCode();
        Assert.Equal(Shape(fresh.DbPath), Shape(f.DbPath));
    }

    // ---- Postgres (REOS-230) ---------------------------------------------------------------------------------------------------------------

    private static string PgAdmin => ReleaseMgmt.Infrastructure.Persistence.DbSettings.NormalizePostgres(TestProvider.Dsn!);
    private static string PgCs(string db) => new Npgsql.NpgsqlConnectionStringBuilder(PgAdmin) { Database = db, Pooling = false }.ConnectionString;

    private static void PgExec(string cs, string sql)
    {
        using var c = new Npgsql.NpgsqlConnection(cs); c.Open();
        using var cmd = new Npgsql.NpgsqlCommand(sql, c) { CommandTimeout = 300 }; cmd.ExecuteNonQuery();
    }

    private static List<string> PgRows(string cs, string sql)
    {
        using var c = new Npgsql.NpgsqlConnection(cs); c.Open();
        using var cmd = new Npgsql.NpgsqlCommand(sql, c) { CommandTimeout = 300 };
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL" : Convert.ToString(r.GetValue(i)))));
        return rows;
    }

    /// <summary>Everything the schema is made of, as sorted text: columns (type, nullability, default), constraints, indexes, and every rule (trigger name, timing and the md5 of its function body).</summary>
    private static List<string> PgShape(string cs) =>
        [.. PgRows(cs, @"
            SELECT 'column ' || c.relname || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod) || ' ' || a.attnotnull || ' ' || COALESCE(pg_get_expr(d.adbin, d.adrelid), '') || ' ' || (a.attidentity <> '')
              FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
             WHERE c.relkind = 'r' AND c.relnamespace = 'public'::regnamespace AND c.relname <> '__ReosSchema' AND a.attnum > 0 AND NOT a.attisdropped
            UNION ALL SELECT 'constraint ' || c.relname || '.' || k.conname || ' ' || regexp_replace(pg_get_constraintdef(k.oid), '[()[:space:]]', '', 'g') FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid WHERE c.relnamespace = 'public'::regnamespace AND c.relname <> '__ReosSchema'
            UNION ALL SELECT 'index ' || regexp_replace(pg_get_indexdef(i.indexrelid), ' ON (ONLY )?[^ ]*?\.', ' ON ') FROM pg_index i JOIN pg_class t ON t.oid = i.indrelid WHERE t.relnamespace = 'public'::regnamespace AND t.relname <> '__ReosSchema'
            UNION ALL SELECT 'rule ' || g.tgname || ' ' || c.relname || ' ' || g.tgtype || ' ' || md5(p.prosrc) FROM pg_trigger g JOIN pg_class c ON c.oid = g.tgrelid JOIN pg_proc p ON p.oid = g.tgfoid WHERE NOT g.tgisinternal AND c.relnamespace = 'public'::regnamespace
            UNION ALL SELECT 'function ' || proname || ' ' || md5(prosrc) FROM pg_proc WHERE pronamespace = 'public'::regnamespace AND proname LIKE 'app\_%'
            ORDER BY 1")];

    private static string PgGenerate(string? schemaFile = null)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { Path.Combine(RepoRoot(), "tools", "gen_pg_schema.py") } };
        if (schemaFile is not null) { psi.ArgumentList.Add("--schema"); psi.ArgumentList.Add(schemaFile); }
        using var p = System.Diagnostics.Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync(); var sql = p.StandardOutput.ReadToEnd(); p.WaitForExit();
        Assert.True(p.ExitCode == 0, err.Result);
        return sql;
    }

    /// <summary>
    /// The Postgres twin of the test above: a database as the FIRST release left it (the baseline schema, db/upgrades/baseline, translated by the same generator) is brought to the current schema by
    /// <c>PgSchemaMigrator</c> (PgSchemaUpgrader) and must equal a fresh database column for column, constraint for constraint, index for index and rule for rule, with its rows kept. The refusals are proved too:
    /// the default mode stops the start, Expand refuses what it would have to remove, and a table whose new NOT NULL column has no value to give its rows stops the upgrade with nothing changed.
    /// </summary>
    [PostgresOnlyFact("by design: the Postgres upgrade path (PgSchemaUpgrader, REOS-230); the SQLite upgrade scripts have their own test above")]
    public async Task A_first_release_postgres_database_upgraded_by_the_migrator_equals_a_fresh_database()
    {
        var oldDdl = PgGenerate(Path.Combine(RepoRoot(), "db", "upgrades", "baseline", "schema-20260929.sql"));
        var newDdl = PgGenerate();
        Assert.NotEqual(oldDdl, newDdl);
        string old = "reos_up_old_" + Guid.NewGuid().ToString("N")[..8], fresh = "reos_up_new_" + Guid.NewGuid().ToString("N")[..8];
        foreach (var db in new[] { old, fresh }) PgExec(PgCs("postgres"), $"CREATE DATABASE \"{db}\"");
        try
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            Assert.True(await ReleaseMgmt.Infrastructure.Persistence.PgSchemaMigrator.ApplyAsync(PgCs(old), oldDdl, log));
            Assert.True(await ReleaseMgmt.Infrastructure.Persistence.PgSchemaMigrator.ApplyAsync(PgCs(fresh), newDdl, log));
            PgExec(PgCs(old), "INSERT INTO \"Teams\" (\"Id\", \"Handle\", \"Name\") VALUES ('team1', 'payments', 'Payments')");
            var before = PgShape(PgCs(old));

            // 1. the default is the old behaviour: the start stops, nothing changes
            var stop = await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseMgmt.Infrastructure.Persistence.PgSchemaMigrator.ApplyAsync(PgCs(old), newDdl, log));
            Assert.Contains("Db:Postgres:Upgrade", stop.Message);
            // 2. Expand adds only: the first release's columns and tables that the schema has since dropped are a refusal that names them, and nothing is changed
            var expand = await Assert.ThrowsAsync<ReleaseMgmt.Infrastructure.Persistence.PgUpgradeRefusedException>(() => ReleaseMgmt.Infrastructure.Persistence.PgSchemaMigrator.ApplyAsync(PgCs(old), newDdl, log, upgrade: ReleaseMgmt.Infrastructure.Persistence.PgUpgradeMode.Expand));
            Assert.Contains("nothing was changed", expand.Message); Assert.Contains("WebhookDestinations.Url", expand.Message);
            Assert.Equal(before, PgShape(PgCs(old)));
            // 3. a row that the new NOT NULL column cannot be given a value for stops the Maintenance upgrade too (the webhook URL is encrypted by the app at start, on SQLite as well: 002)
            PgExec(PgCs(old), "INSERT INTO \"WebhookDestinations\" (\"Id\", \"Name\", \"Url\", \"Kind\") VALUES ('wd1', 'Payments channel', 'https://hooks.example.test/x', 'Teams')");
            var data = await Assert.ThrowsAsync<ReleaseMgmt.Infrastructure.Persistence.PgUpgradeRefusedException>(() => ReleaseMgmt.Infrastructure.Persistence.PgSchemaMigrator.ApplyAsync(PgCs(old), newDdl, log, upgrade: ReleaseMgmt.Infrastructure.Persistence.PgUpgradeMode.Maintenance));
            Assert.Contains("NOT NULL without a default", data.Message); Assert.Equal(before.Count + 0, PgShape(PgCs(old)).Count - 0);
            PgExec(PgCs(old), "DELETE FROM \"WebhookDestinations\"");
            // 4. the upgrade, in a maintenance window
            Assert.True(await ReleaseMgmt.Infrastructure.Persistence.PgSchemaMigrator.ApplyAsync(PgCs(old), newDdl, log, upgrade: ReleaseMgmt.Infrastructure.Persistence.PgUpgradeMode.Maintenance));
            var a = PgShape(PgCs(fresh)); var b = PgShape(PgCs(old));
            Assert.True(a.SequenceEqual(b), "only in a fresh database:\n" + string.Join("\n", a.Except(b).Take(15)) + "\nonly in the upgraded one:\n" + string.Join("\n", b.Except(a).Take(15)));
            Assert.Equal(PgRows(PgCs(fresh), "SELECT \"Sha256\" FROM \"__ReosSchema\""), PgRows(PgCs(old), "SELECT \"Sha256\" FROM \"__ReosSchema\""));
            Assert.Equal(["team1|payments|Payments|default"], PgRows(PgCs(old), "SELECT \"Id\", \"Handle\"::text, \"Name\", \"WorkspaceId\" FROM \"Teams\""));   // REOS-104: the row is kept, in the default workspace
            Assert.Equal(PgRows(PgCs(fresh), "SELECT \"Id\" FROM \"Tenants\" ORDER BY 1"), PgRows(PgCs(old), "SELECT \"Id\" FROM \"Tenants\" ORDER BY 1"));   // the seed rows the first release did not have
            // run again: nothing to do
            Assert.False(await ReleaseMgmt.Infrastructure.Persistence.PgSchemaMigrator.ApplyAsync(PgCs(old), newDdl, log, upgrade: ReleaseMgmt.Infrastructure.Persistence.PgUpgradeMode.Maintenance));
            // and the rules work on the upgraded database (a rule of the new schema, not of the first release)
            var ex = Assert.ThrowsAny<Npgsql.PostgresException>(() => PgExec(PgCs(old), "INSERT INTO \"Workspaces\" (\"Id\", \"Name\", \"Slug\", \"CreatedAt\", \"TenantId\") VALUES ('w9', 'x', 'w9', app_now(), 'nobody')"));
            Assert.Equal("23503", ex.SqlState);   // the foreign key to Tenants, added by the upgrade
        }
        finally { foreach (var db in new[] { old, fresh }) try { PgExec(PgCs("postgres"), $"DROP DATABASE IF EXISTS \"{db}\" WITH (FORCE)"); } catch (Npgsql.NpgsqlException) { /* best effort */ } }
    }
}
