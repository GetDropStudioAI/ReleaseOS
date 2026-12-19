using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Tests.Residency;

/// <summary>
/// REOS-204 (docs/BLUE_GREEN.md): <c>migrate --expand-only</c>, and the proof that the OLD build keeps working against a database the expand steps have advanced.
/// "The old build" is the schema at upgrade 027 (the last maintenance-window script): its migration ids, its tables, and the statements it issues (<see cref="OldBuildWrites"/>).
/// The steps are the real scripts 028 to 038 from db/upgrades, run by the same code the migrate task runs.
/// </summary>
public sealed class ExpandOnlyMigratorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reos-expand-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static readonly string[] OldBuildIds = ["20261204015145_Schema", "20261204015209_Triggers"];   // history after upgrade 027

    /// <summary>What the old build writes: inserts, updates and a delete on tables from before 028, naming only the columns it knows. Each must work before AND after the expand steps.</summary>
    private static readonly string[] OldBuildWrites =
    [
        "INSERT INTO Users (Id, Email, DisplayName, Role) VALUES ('u2', 'old@build.example', 'Old', 'ReleaseManager')",
        "INSERT INTO Workspaces (Id, Name, Slug, CreatedAt) VALUES ('w2', 'W2', 'w2', '2026-01-01T00:00:00Z')",
        "INSERT INTO Notifications (Id, UserId, Kind, EntityType, EntityId, Message, CreatedAt) VALUES ('n1', 'u2', 'Info', 'Train', 't1', 'hello', '2026-01-01T00:00:00Z')",
        "UPDATE Users SET DisplayName = 'Renamed', Version = Version + 1 WHERE Id = 'u2'",
        "UPDATE Workspaces SET Name = 'W2b', Version = Version + 1 WHERE Id = 'w2'",
        "UPDATE Notifications SET Message = 'changed', Version = Version + 1 WHERE Id = 'n1'",
        "DELETE FROM Notifications WHERE Id = 'n1'",
    ];

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "db", "schema.sql"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static string UpgradesDir => Path.Combine(RepoRoot(), "db", "upgrades");

    private static void Exec(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    private static string Scalar(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToString(cmd.ExecuteScalar())!;
    }

    private static ReleaseDbContext Open(string path) => TestDb.Context(path);

    /// <summary>The database the old build left: the baseline plus every script up to <paramref name="upTo"/>, read from <paramref name="scriptsDir"/>, one user in it.</summary>
    private string DatabaseAt(int upTo, string name = "releasemgmt.db", string? scriptsDir = null)
    {
        var path = Path.Combine(_dir, name);
        Exec(path, File.ReadAllText(Path.Combine(RepoRoot(), "db", "upgrades", "baseline", "schema-20260929.sql")));
        Exec(path, """
            CREATE TABLE __EFMigrationsHistory (MigrationId TEXT NOT NULL CONSTRAINT PK___EFMigrationsHistory PRIMARY KEY, ProductVersion TEXT NOT NULL);
            INSERT INTO __EFMigrationsHistory VALUES ('20260929110130_Schema', '10.0.12'), ('20260929110136_Triggers', '10.0.12');
            INSERT INTO Users (Id, Email, DisplayName, Role) VALUES ('u1', 'gov@corp.example', 'Gov', 'GovernanceOfficer');
            """);
        foreach (var script in Directory.GetFiles(scriptsDir ?? UpgradesDir, "*.sql").Order(StringComparer.Ordinal).Take(upTo))
            Exec(path, File.ReadAllText(script));
        return path;
    }

    private static string History(string path) => Scalar(path, "SELECT group_concat(MigrationId, ',') FROM (SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId)");

    private string CopyUpgrades(string name)
    {
        var copy = Path.Combine(_dir, name);
        Directory.CreateDirectory(copy);
        foreach (var f in Directory.GetFiles(UpgradesDir, "*.sql")) File.Copy(f, Path.Combine(copy, Path.GetFileName(f)));
        return copy;
    }

    private static (int Code, string Out, string Err) Run(string db, string scripts)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = ExpandOnlyMigrator.Run(db, scripts, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [SqliteOnlyFact("the expand/contract migrator rewrites the SQLite schema")]
    public void The_plan_from_the_old_builds_schema_is_exactly_scripts_028_to_038_in_order()
    {
        var scripts = ExpandOnlyMigrator.LoadScripts(UpgradesDir);
        string[] known;
        using (var ctx = Open(Path.Combine(_dir, "x.db"))) known = ctx.Database.GetMigrations().ToArray();
        var plan = ExpandOnlyMigrator.Plan(scripts, OldBuildIds, known);
        Assert.Equal(Enumerable.Range(28, 11), plan.Select(s => s.Number));
        Assert.Empty(ExpandOnlyMigrator.Refusals(plan));
        Assert.Empty(ExpandOnlyMigrator.Plan(scripts, known, known));   // at this build's schema: nothing to do
    }

    [SqliteOnlyFact("the expand/contract migrator rewrites the SQLite schema")]
    public async Task The_old_build_keeps_reading_and_writing_after_the_expand_steps_and_can_restart()
    {
        // first, the writes are really what the old schema accepts (a probe that fails on the old database proves nothing about the new one)
        var before = DatabaseAt(27, "before.db");
        Assert.Equal(string.Join(',', OldBuildIds), History(before));
        foreach (var w in OldBuildWrites) Exec(before, w);

        var path = DatabaseAt(27);
        var oldShape = TableColumns(path);
        var (code, @out, err) = Run(path, UpgradesDir);
        Assert.True(code == 0, err);
        for (var n = 28; n <= 38; n++) Assert.Contains($"applied {n:000}_", @out);

        // the old build's own start-up decision, with ITS known ids (what an old-colour task does when it restarts): not refused, and it does not migrate
        Assert.Equal(UpgradeState.AheadOfThisBuild, UpgradeGuard.Classify(OldBuildIds, History(path).Split(',')));
        // its writes
        foreach (var w in OldBuildWrites) Exec(path, w);
        Assert.Equal("Renamed", Scalar(path, "SELECT DisplayName FROM Users WHERE Id = 'u2'"));
        Assert.Equal("default", Scalar(path, "SELECT TenantId FROM Workspaces WHERE Id = 'w2'"));   // the new column took its default, not an error
        // every table the old build knows keeps its columns in order; every column added since is nullable or has a default (the old INSERT leaves it out)
        var newShape = TableColumns(path);
        foreach (var (table, cols) in oldShape)
        {
            Assert.True(newShape.ContainsKey(table), $"{table} disappeared");
            Assert.Equal(cols.Select(c => c.Name), newShape[table].Take(cols.Count).Select(c => c.Name));
            foreach (var added in newShape[table].Skip(cols.Count))
                Assert.True(!added.NotNull || added.HasDefault, $"{table}.{added.Name} is required and has no default: the old build's INSERT would fail");
        }

        // and the NEW build starts on it: nothing pending, and the objects equal a freshly migrated database
        await using (var db = Open(path))
        {
            Assert.Equal(UpgradeState.Current, await UpgradeGuard.EnsureNoManualUpgradePendingAsync(db));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }
        var fresh = Path.Combine(_dir, "fresh.db");
        await using (var f = Open(fresh)) await f.Database.MigrateAsync();
        const string Names = "SELECT group_concat(type || ':' || name, ',') FROM (SELECT type, name FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EF%' ORDER BY type, name)";   // EF's own lock table is created on the first migrate
        Assert.Equal(Scalar(fresh, Names), Scalar(path, Names));
    }

    private sealed record Col(string Name, bool NotNull, bool HasDefault);

    private static Dictionary<string, List<Col>> TableColumns(string path)
    {
        var result = new Dictionary<string, List<Col>>();
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        var tables = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var r = cmd.ExecuteReader(); while (r.Read()) tables.Add(r.GetString(0));
        }
        foreach (var t in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info(\"{t}\")";
            using var r = cmd.ExecuteReader();
            var cols = new List<Col>();
            while (r.Read()) cols.Add(new Col(r.GetString(1), r.GetInt32(3) == 1 || r.GetInt32(5) > 0, !r.IsDBNull(4)));
            result[t] = cols;
        }
        return result;
    }

    [SqliteOnlyFact("the expand/contract migrator rewrites the SQLite schema")]
    public void A_database_at_this_builds_schema_has_nothing_to_do()
    {
        var path = DatabaseAt(38);
        var (code, @out, err) = Run(path, UpgradesDir);
        Assert.Equal(0, code); Assert.Equal("", err);
        Assert.Contains("Nothing to do", @out);
    }

    [SqliteOnlyFact("the expand/contract migrator rewrites the SQLite schema")]
    public void A_maintenance_window_script_is_refused_before_anything_runs()
    {
        var path = DatabaseAt(0);   // the baseline: the chain starts with the table-rebuilding 001
        var before = History(path);
        var (code, _, err) = Run(path, UpgradesDir);
        Assert.Equal(2, code);
        Assert.Contains("001_", err); Assert.Contains("maintenance window", err); Assert.Contains("Nothing was run", err);
        Assert.Equal(before, History(path));
    }

    [SqliteOnlyTheory("the expand/contract migrator rewrites the SQLite schema")]
    [InlineData("DROP TABLE Notifications;")]
    [InlineData("DROP INDEX IX_Notifications_User;")]
    [InlineData("ALTER TABLE Users DROP COLUMN Handle;")]
    [InlineData("ALTER TABLE Users RENAME TO Users2;")]
    [InlineData("DELETE FROM Notifications;")]
    [InlineData("UPDATE Users SET IsActive = 0;")]
    public void A_contract_statement_in_a_later_script_is_refused_and_no_earlier_step_runs(string statement)
    {
        var scripts = CopyUpgrades("tampered-" + Math.Abs(statement.GetHashCode()));
        var last = Directory.GetFiles(scripts, "036_*.sql").Single();
        File.WriteAllText(last, File.ReadAllText(last).Replace("COMMIT;", statement + "\nCOMMIT;"));
        var path = DatabaseAt(27);
        var (code, _, err) = Run(path, scripts);
        Assert.Equal(2, code);
        Assert.Contains("REFUSED 036_", err); Assert.Contains("contract step", err);
        Assert.Equal(string.Join(',', OldBuildIds), History(path));   // 028 to 035 did not run either: the whole plan is judged first
    }

    [SqliteOnlyFact("the expand/contract migrator rewrites the SQLite schema")]
    public void A_failing_step_rolls_back_alone_and_stops_with_exit_1()
    {
        var scripts = CopyUpgrades("failing");
        var s31 = Directory.GetFiles(scripts, "031_*.sql").Single();
        File.WriteAllText(s31, File.ReadAllText(s31).Replace("COMMIT;", "INSERT INTO NoSuchTable VALUES (1);\nCOMMIT;"));
        var path = DatabaseAt(27);
        var (code, @out, err) = Run(path, scripts);
        Assert.Equal(1, code);
        Assert.Contains("FAILED 031_", err);
        Assert.Contains("applied 030_", @out); Assert.DoesNotContain("applied 031_", @out);
        var s30 = ExpandOnlyMigrator.LoadScripts(UpgradesDir).Single(s => s.Number == 30);
        Assert.Equal(string.Join(',', s30.Result), History(path));   // 028 to 030 stand; 031 left nothing
        Assert.Equal("0", Scalar(path, "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('Jobs', 'JobSchedules')"));   // 031's tables were not left half-made
    }

    [SqliteOnlyFact("the expand/contract migrator rewrites the SQLite schema")]
    public void No_database_or_no_history_or_an_unknown_state_is_refused_not_guessed()
    {
        Assert.Equal(2, Run(Path.Combine(_dir, "missing.db"), UpgradesDir).Code);
        var empty = Path.Combine(_dir, "empty.db");
        Exec(empty, "CREATE TABLE __EFMigrationsHistory (MigrationId TEXT NOT NULL PRIMARY KEY, ProductVersion TEXT NOT NULL);");
        Assert.Equal(2, Run(empty, UpgradesDir).Code);
        var odd = Path.Combine(_dir, "odd.db");
        Exec(odd, "CREATE TABLE __EFMigrationsHistory (MigrationId TEXT NOT NULL PRIMARY KEY, ProductVersion TEXT NOT NULL); INSERT INTO __EFMigrationsHistory VALUES ('20200101000000_Schema', '1');");
        var (code, _, err) = Run(odd, UpgradesDir);
        Assert.Equal(2, code); Assert.Contains("No upgrade script expects", err);
        Assert.Equal(2, Run(odd, Path.Combine(_dir, "no-such-dir")).Code);
    }
}
