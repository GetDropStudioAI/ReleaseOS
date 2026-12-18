using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>
/// REOS-204, docs/BLUE_GREEN.md: <c>migrate --expand-only</c>. Applies the <c>db/upgrades</c> scripts that bring a database to this build's schema while the
/// OLD build keeps running against it. Rules, each tested:
/// <list type="bullet">
/// <item>Which scripts: the chain is read from the scripts' own guards (CHAIN 1 = the migration ids a script expects, CHAIN 3 = the ids it leaves). Starting from the ids
/// recorded in the database it follows script after script until the ids equal the ones this build knows. No path = refused, nothing run.</item>
/// <item>Only expand steps: a script numbered below <see cref="ExpandOnlyFrom"/> (a table-rebuilding maintenance-window upgrade) or one that drops or renames
/// anything is refused before any script runs, so a contract step can never go through this verb. <c>tools/upgrade_audit.py</c> proves the checked-in scripts
/// satisfy the same rule; this is the run-time backstop.</item>
/// <item>Each script is one transaction with its guard (the script's own BEGIN IMMEDIATE ... COMMIT). A failing script leaves the database as before it; scripts
/// already finished stay (they are valid steps on their own).</item>
/// <item>Nothing is skipped silently: every step is printed, a refusal or a failure is printed to the error stream and returned as a non-zero exit code.</item>
/// </list>
/// </summary>
public static class ExpandOnlyMigrator
{
    /// <summary>First online-safe script (mirrors ONLINE_FROM in tools/upgrade_audit.py). 001 to 027 rebuild tables and need a maintenance window.</summary>
    public const int ExpandOnlyFrom = 28;

    public sealed record Script(int Number, string Path, IReadOnlyList<string> Guard, IReadOnlyList<string> Result);

    private static readonly Regex Number = new(@"^(\d{3})_.*\.sql$", RegexOptions.Compiled);
    private static readonly Regex Ids = new(@"\d{14}_[A-Za-z]+", RegexOptions.Compiled);
    // A statement that removes or reshapes: refused. `DROP TABLE _upgrade_guard` is the script's own TEMP guard table; DROP TRIGGER is allowed (a replaced rule). Rows inside
    // trigger bodies are not statements of the script, which is why scripts are split where SQLite says a statement is complete, as tools/upgrade_audit.py does.
    private static readonly Regex Destructive = new(
        @"^(?:DROP\s+(?:TABLE|INDEX|VIEW)\s+(?:IF\s+EXISTS\s+)?(?!_upgrade_guard\b)|ALTER\s+TABLE\s+\S+\s+(?!ADD\s+COLUMN\b)|DELETE\s+FROM\s+(?!__EFMigrationsHistory\b)|UPDATE\s+(?!__EFMigrationsHistory\b))|\bRENAME\b|\bDROP\s+COLUMN\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string StripLineComments(string line)
    {
        var quote = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\'') quote = !quote;
            else if (!quote && line[i] == '-' && i + 1 < line.Length && line[i + 1] == '-') return line[..i];
        }
        return line;
    }

    /// <summary>The script's statements, split where SQLite says a statement is complete (a CREATE TRIGGER body is one statement). Comments removed.</summary>
    public static IReadOnlyList<string> Statements(string sql)
    {
        SQLitePCL.Batteries_V2.Init();
        var result = new List<string>();
        var buf = new System.Text.StringBuilder();
        foreach (var line in sql.Replace("\r\n", "\n").Split('\n'))
        {
            buf.Append(StripLineComments(line)).Append('\n');
            if (SQLitePCL.raw.sqlite3_complete(buf.ToString()) != 0) { var s = buf.ToString().Trim(); if (s.Length > 0) result.Add(s); buf.Clear(); }
        }
        if (buf.ToString().Trim().Length > 0) result.Add(buf.ToString().Trim());
        return result;
    }

    public static IReadOnlyList<Script> LoadScripts(string dir)
    {
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"The upgrade scripts directory '{dir}' does not exist: the image must carry db/upgrades (or pass --upgrades <dir>).");
        var list = new List<Script>();
        foreach (var file in Directory.GetFiles(dir, "*.sql").OrderBy(f => f, StringComparer.Ordinal))
        {
            var m = Number.Match(System.IO.Path.GetFileName(file));
            if (!m.Success) continue;
            var statements = Statements(File.ReadAllText(file));
            // the guard is the ids the INSERT INTO _upgrade_guard statement compares with; the result is the ids the script records in the history
            var guard = statements.Where(s => s.StartsWith("INSERT INTO _upgrade_guard", StringComparison.OrdinalIgnoreCase)).SelectMany(s => Ids.Matches(s).Select(x => x.Value)).ToList();
            var result = statements.Where(s => s.StartsWith("INSERT INTO __EFMigrationsHistory", StringComparison.OrdinalIgnoreCase)).SelectMany(s => Ids.Matches(s).Select(x => x.Value)).ToList();
            list.Add(new Script(int.Parse(m.Groups[1].Value), file, guard, result));
        }
        return list;
    }

    /// <summary>The scripts to run, in order, to take a database from <paramref name="current"/> to <paramref name="target"/>. Empty = nothing to do. Throws when no chain exists.</summary>
    public static IReadOnlyList<Script> Plan(IReadOnlyList<Script> scripts, IReadOnlyCollection<string> current, IReadOnlyCollection<string> target)
    {
        var plan = new List<Script>();
        var cur = current.Order(StringComparer.Ordinal).ToList();
        var goal = target.Order(StringComparer.Ordinal).ToList();
        while (!cur.SequenceEqual(goal))
        {
            var next = scripts.FirstOrDefault(s => s.Guard.Count > 0 && s.Guard.Order(StringComparer.Ordinal).SequenceEqual(cur))
                ?? throw new InvalidOperationException($"No upgrade script expects the migrations recorded in the database ({string.Join(", ", cur)}); this build needs ({string.Join(", ", goal)}). Nothing was run.");
            if (plan.Contains(next) || plan.Count > scripts.Count) throw new InvalidOperationException("The upgrade scripts form a loop. Nothing was run.");
            plan.Add(next);
            cur = next.Result.Order(StringComparer.Ordinal).ToList();
        }
        return plan;
    }

    /// <summary>Refusal reasons (empty = every script in the plan is an expand step).</summary>
    public static IReadOnlyList<string> Refusals(IEnumerable<Script> plan)
    {
        var why = new List<string>();
        foreach (var s in plan)
        {
            var name = System.IO.Path.GetFileName(s.Path);
            if (s.Number < ExpandOnlyFrom) { why.Add($"{name}: scripts below {ExpandOnlyFrom:000} rebuild tables and need a maintenance window with the app stopped, not --expand-only"); continue; }
            foreach (var st in Statements(File.ReadAllText(s.Path)))
            {
                var one = Regex.Replace(st, @"\s+", " ");
                if (Destructive.IsMatch(one))
                    why.Add($"{name}: '{(one.Length > 70 ? one[..70] : one)}' is a contract step (it removes or reshapes something the old build still uses); it needs its own release");
            }
        }
        return why;
    }

    /// <summary>The verb. Returns the process exit code (0 done or nothing to do, 1 a step failed, 2 refused).</summary>
    public static int Run(string dbFile, string upgradesDir, TextWriter @out, TextWriter err)
    {
        try
        {
            if (!File.Exists(dbFile)) { err.WriteLine($"No database at '{dbFile}': a fresh database is created by the application's own start-up migration, not by --expand-only."); return 2; }
            var scripts = LoadScripts(upgradesDir);
            string[] known;
            using (var ctx = new ReleaseDbContext(new DbContextOptionsBuilder<ReleaseDbContext>().UseSqlite($"Data Source={dbFile};Pooling=False").Options))
                known = ctx.Database.GetMigrations().ToArray();
            var current = ReadHistory(dbFile);
            if (current.Count == 0) { err.WriteLine("The database has no migration history: it was never migrated. Refused."); return 2; }
            var plan = Plan(scripts, current, known);
            if (plan.Count == 0) { @out.WriteLine("Nothing to do: the database is at this build's schema."); return 0; }
            var refusals = Refusals(plan);
            if (refusals.Count > 0)
            {
                foreach (var r in refusals) err.WriteLine("REFUSED " + r);
                err.WriteLine("Nothing was run.");
                return 2;
            }
            foreach (var s in plan)
            {
                var name = System.IO.Path.GetFileName(s.Path);
                try { Execute(dbFile, File.ReadAllText(s.Path)); }
                catch (SqliteException e)
                {
                    err.WriteLine($"FAILED {name}: {e.Message}. The script is one transaction: the database is as it was before this step.");
                    return 1;
                }
                @out.WriteLine($"applied {name}");
            }
            @out.WriteLine($"expand-only migration done: {plan.Count} script(s).");
            return 0;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or SqliteException)
        {
            err.WriteLine("REFUSED " + e.Message);
            return 2;
        }
    }

    private static List<string> ReadHistory(string dbFile)
    {
        using var c = new SqliteConnection($"Data Source={dbFile};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId";
        var ids = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    private static void Execute(string dbFile, string script)
    {
        using var c = new SqliteConnection($"Data Source={dbFile};Pooling=False");
        c.Open();
        using (var pragma = c.CreateCommand()) { pragma.CommandText = "PRAGMA busy_timeout=5000;"; pragma.ExecuteNonQuery(); }
        using var cmd = c.CreateCommand();
        cmd.CommandText = script;
        cmd.ExecuteNonQuery();   // a failure mid-script leaves BEGIN IMMEDIATE open; closing the connection rolls it back
    }
}
