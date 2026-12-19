using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Tests.Shared;

/// <summary>
/// REOS-225: raw SQL in the tests is written the SQLite way (positional <c>?</c>, bare CamelCase names). This is the provider-neutral part both test projects share: <c>?</c> becomes <c>@pN</c> (both providers bind by name) and,
/// on Postgres, the bare words that are schema identifiers are quoted (the generated schema quotes every CamelCase name, EF does too). It is the first step of the Python oracle's translator (tests/reference/dialect.py)
/// and nothing more: SQLite-only functions and syntax (printf, group_concat, json_extract, PRAGMA, sqlite_master ...) are left to fail and are counted, not fixed (REOS-226).
/// </summary>
public static class RawSql
{
    private static readonly Lazy<string> Ddl = new(() => PgSchemaMigrator.LoadSchema(new ConfigurationBuilder().Build()));   // tools/gen_pg_schema.py runs once per test process

    /// <summary>The generated Postgres schema text, the one the host applies.</summary>
    public static string PostgresSchema => Ddl.Value;

    private static readonly Lazy<HashSet<string>> Identifiers = new(() =>
        Regex.Matches(Ddl.Value, "\"([A-Za-z0-9_]*[A-Z][A-Za-z0-9_]*)\"").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal));

    /// <summary>The generated Postgres schema text (the same one the host applies), generated once per test process.</summary>
    private static readonly Regex SqlToken = new(@"'(?:[^']|'')*'|""[^""]*""|[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    /// <summary>SQLite text unchanged; on Postgres the SQLite-only spellings translated (<see cref="ToPostgres"/>) and the schema identifiers quoted.</summary>
    public static string Sql(string sql) => TestProvider.IsPostgres ? QuoteIdentifiers(ToPostgres(sql)) : sql;

    // ---- SQLite spelling -> Postgres (REOS-226) ------------------------------------------------------
    // The tests keep ONE spelling of their raw SQL (SQLite's). On Postgres this translates the handful of SQLite-only constructs the suites use:
    //   PRAGMA ...;                     dropped (Postgres enforces foreign keys always; there is no file to checkpoint)
    //   INSERT OR IGNORE INTO ...       INSERT INTO ... ON CONFLICT DO NOTHING
    //   group_concat(x[, sep])          string_agg((x)::text, sep)            (one-argument form separates with ',' as SQLite does)
    //   ifnull(a, b)                    coalesce(a, b)
    //   json_extract(x, '$.a[0].b')     ((x)::json #>> '{a,0,b}')             (text result: compare with CAST(... AS INTEGER) when a number is meant)
    //   json_array_length(x)            json_array_length((x)::json)
    //   strftime('%s', x)               extract(epoch from (x)::timestamptz)::bigint
    //   ... COLLATE NOCASE              dropped
    // Anything else SQLite-only still fails loudly on Postgres: that is the signal to write the test's SQL portably.
    public static string ToPostgres(string sql)
    {
        var stmts = new List<string>();
        foreach (var raw in SplitStatements(sql))
        {
            var st = raw;
            if (Regex.IsMatch(st, @"^\s*PRAGMA\b", RegexOptions.IgnoreCase)) continue;
            var dt = Regex.Match(st, @"^\s*DROP\s+TRIGGER\s+(?:IF\s+EXISTS\s+)?""?(\w+)""?\s*$", RegexOptions.IgnoreCase);
            if (dt.Success)   // Postgres names the table too: look it up
            {
                stmts.Add($"DO $do$ DECLARE t text; n text; BEGIN SELECT event_object_table, trigger_name INTO t, n FROM information_schema.triggers WHERE trigger_name = '{dt.Groups[1].Value}' OR trigger_name ~ '^t[0-9]+_{dt.Groups[1].Value}$' LIMIT 1; IF t IS NOT NULL THEN EXECUTE format('DROP TRIGGER %I ON %I', n, t); END IF; END $do$");
                continue;
            }
            var ct = Regex.Match(st, @"^\s*CREATE\s+TRIGGER\s+(\w+)\s+(BEFORE|AFTER)\s+(INSERT|UPDATE|DELETE)\s+ON\s+(\w+)\s+BEGIN\s+SELECT\s+RAISE\(\s*ABORT\s*,\s*('(?:[^']|'')*')\s*\)\s*;?\s*END\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (ct.Success)   // a test trigger that aborts with a message: a plpgsql function raising the shipped rule error code (RE001) and the trigger on it
            {
                var g = ct.Groups;
                stmts.Add($"CREATE FUNCTION {g[1].Value}_fn() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION USING ERRCODE = 'RE001', MESSAGE = {g[5].Value}; END $f$");
                stmts.Add($"CREATE TRIGGER {g[1].Value} {g[2].Value.ToUpperInvariant()} {g[3].Value.ToUpperInvariant()} ON {g[4].Value} FOR EACH ROW EXECUTE FUNCTION {g[1].Value}_fn()");
                continue;
            }
            var rep = Regex.Match(st, @"^\s*INSERT\s+OR\s+REPLACE\s+INTO\s+(\w+)\s*\(([^)]*)\)\s*(VALUES.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (rep.Success)   // upsert on the table's primary key (a small known set; anything else must say its key here)
            {
                var table = rep.Groups[1].Value;
                if (!ReplaceKeys.TryGetValue(table, out var key)) throw new NotSupportedException($"RawSql: INSERT OR REPLACE into {table}: add its primary key to RawSql.ReplaceKeys");
                var cols = rep.Groups[2].Value.Split(',').Select(c => c.Trim()).ToList();
                var set = string.Join(", ", cols.Where(c => !key.Split(',').Select(k => k.Trim()).Contains(c)).Select(c => $"{c} = EXCLUDED.{c}"));
                stmts.Add($"INSERT INTO {table}({rep.Groups[2].Value}) {rep.Groups[3].Value.Trim()} ON CONFLICT ({key}) DO " + (set.Length == 0 ? "NOTHING" : $"UPDATE SET {set}"));
                continue;
            }
            var ignore = Regex.IsMatch(st, @"^\s*INSERT\s+OR\s+IGNORE\s+INTO\b", RegexOptions.IgnoreCase);
            if (ignore) st = Regex.Replace(st, @"INSERT\s+OR\s+IGNORE\s+INTO", "INSERT INTO", RegexOptions.IgnoreCase);
            st = RewriteCalls(st);
            st = RewriteCatalog(st);
            st = Regex.Replace(st, @"\s+COLLATE\s+NOCASE\b", "", RegexOptions.IgnoreCase);
            if (ignore) st = st.TrimEnd() + " ON CONFLICT DO NOTHING";
            stmts.Add(st);
        }
        return string.Join(";", stmts);
    }

    // sqlite_master, pragma_table_info(t), pragma_index_info(i) and "IS [NOT] <value>" read from the Postgres catalog instead (REOS-226).
    // Postgres names a trigger t<N>_<name> (the generated schema prefixes it so same-event triggers fire in file order), so the catalog view strips the prefix.
    private const string SqliteMasterView =
        "(SELECT table_name::text AS name, 'table'::text AS type, table_name::text AS tbl_name, NULL::text AS sql FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' " +
        "UNION ALL SELECT regexp_replace(t.tgname, '^t[0-9]+_', '')::text, 'trigger'::text, c.relname::text, NULL::text FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid WHERE NOT t.tgisinternal " +
        "UNION ALL SELECT indexname::text, 'index'::text, tablename::text, NULL::text FROM pg_indexes WHERE schemaname = 'public')";

    private static string RewriteCatalog(string st)
    {
        if (st.Contains("sqlite_master", StringComparison.OrdinalIgnoreCase))
            st = Regex.Replace(st, @"\bsqlite_master\b(\s+(?:AS\s+)?(?!(?:WHERE|ORDER|GROUP|LIMIT|JOIN|ON|UNION|AND|OR)\b)[A-Za-z_]\w*)?",
                m => m.Groups[1].Success ? SqliteMasterView + m.Groups[1].Value : SqliteMasterView + " AS sqlite_master", RegexOptions.IgnoreCase);
        st = Regex.Replace(st, @"\bpragma_table_info\(\s*([^)]+?)\s*\)",
            m => "(SELECT c.column_name::text AS name, CASE WHEN c.data_type IN ('bigint','integer','smallint') THEN 'INTEGER' WHEN c.data_type IN ('double precision','real','numeric') THEN 'REAL' ELSE 'TEXT' END AS type, " +
                 "CASE WHEN c.is_nullable = 'NO' THEN 1 ELSE 0 END AS \"notnull\", c.column_default::text AS dflt_value, " +
                 "CASE WHEN EXISTS (SELECT 1 FROM information_schema.key_column_usage k JOIN information_schema.table_constraints tc ON tc.constraint_name = k.constraint_name AND tc.table_schema = k.table_schema " +
                 "WHERE tc.constraint_type = 'PRIMARY KEY' AND k.table_schema = 'public' AND k.table_name = c.table_name AND k.column_name = c.column_name) THEN 1 ELSE 0 END AS pk " +
                 $"FROM information_schema.columns c WHERE c.table_schema = 'public' AND c.table_name = {m.Groups[1].Value})", RegexOptions.IgnoreCase);
        st = Regex.Replace(st, @"\bpragma_index_info\(\s*([^)]+?)\s*\)",
            m => $"(SELECT a.attname::text AS name FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY (i.indkey) WHERE ic.relname = {m.Groups[1].Value} ORDER BY array_position(i.indkey::int2[], a.attnum))", RegexOptions.IgnoreCase);
        // never inside a string literal: a value such as '**{ReleaseTitle}** is {GoNoGoDecision}.' is data, not SQL (REOS-198 found it rewritten to "IS NOT DISTINCT FROM")
        return OutsideLiterals(st, seg =>
        {
            seg = Regex.Replace(seg, @"\bIS\s+NOT\s+(?!NULL\b|TRUE\b|FALSE\b|DISTINCT\b)", "IS DISTINCT FROM ", RegexOptions.IgnoreCase);
            return Regex.Replace(seg, @"\bIS\s+(?!NOT\b|NULL\b|TRUE\b|FALSE\b|DISTINCT\b)", "IS NOT DISTINCT FROM ", RegexOptions.IgnoreCase);
        });
    }

    /// <summary>Applies <paramref name="f"/> to the parts of a statement that are outside single-quoted literals ('' is an escaped quote), leaving the literals untouched.</summary>
    private static string OutsideLiterals(string st, Func<string, string> f)
    {
        var sb = new System.Text.StringBuilder();
        var seg = new System.Text.StringBuilder();
        for (var i = 0; i < st.Length; i++)
        {
            if (st[i] != '\'') { seg.Append(st[i]); continue; }
            sb.Append(f(seg.ToString())); seg.Clear();
            var j = i + 1;
            while (j < st.Length && !(st[j] == '\'' && !(j + 1 < st.Length && st[j + 1] == '\''))) j += st[j] == '\'' ? 2 : 1;
            sb.Append(st, i, Math.Min(j, st.Length - 1) - i + 1);
            i = j;
        }
        sb.Append(f(seg.ToString()));
        return sb.ToString();
    }

    private static readonly Dictionary<string, string> ReplaceKeys = new(StringComparer.Ordinal) { ["Holidays"] = "WorkspaceId, Day", ["ChangeRecords"] = "ReleaseTrainId" };

    private static IEnumerable<string> SplitStatements(string sql)
    {
        var sb = new System.Text.StringBuilder();
        var inLit = false;
        foreach (var ch in sql)
        {
            if (ch == '\'') inLit = !inLit;
            if (ch == ';' && !inLit && !(Regex.IsMatch(sb.ToString(), @"^\s*CREATE\s+TRIGGER\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(sb.ToString(), @"\bEND\s*$", RegexOptions.IgnoreCase))) { if (sb.ToString().Trim().Length > 0) yield return sb.ToString(); sb.Clear(); continue; }
            sb.Append(ch);
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
    }

    private static readonly Regex CallStart = new(@"\b(group_concat|ifnull|json_extract|json_array_length|strftime|printf|char|hex)\s*\(", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string RewriteCalls(string s)
    {
        var sb = new System.Text.StringBuilder();
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] == '\'')   // a string literal ('' is an escaped quote): copied verbatim
            {
                var j = i + 1;
                while (j < s.Length) { if (s[j] == '\'') { if (j + 1 < s.Length && s[j + 1] == '\'') { j += 2; continue; } break; } j++; }
                sb.Append(s, i, Math.Min(j, s.Length - 1) - i + 1); i = j + 1; continue;
            }
            var m = CallStart.Match(s, i);
            if (!m.Success || m.Index != i) { sb.Append(s[i]); i++; continue; }
            var open = m.Index + m.Length - 1;
            var args = new List<string>();
            int depth = 0, start = open + 1, p = open; var lit = false;
            for (; p < s.Length; p++)
            {
                var c = s[p];
                if (c == '\'') lit = !lit;
                if (lit) continue;
                if (c == '(') depth++;
                else if (c == ')') { depth--; if (depth == 0) { args.Add(s.Substring(start, p - start)); break; } }
                else if (c == ',' && depth == 1) { args.Add(s.Substring(start, p - start)); start = p + 1; }
            }
            if (p >= s.Length) { sb.Append(s, i, s.Length - i); break; }
            sb.Append(Map(m.Groups[1].Value.ToLowerInvariant(), args.Select(x => RewriteCalls(x.Trim())).ToList()));
            i = p + 1;
        }
        return sb.ToString();
    }

    private static string Map(string fn, List<string> a)
    {
        switch (fn)
        {
            case "ifnull": return $"coalesce({string.Join(", ", a)})";
            case "group_concat":
            {
                var distinct = Regex.IsMatch(a[0], @"^DISTINCT\s", RegexOptions.IgnoreCase);
                var x = distinct ? a[0][8..].Trim() : a[0];
                return $"string_agg({(distinct ? "DISTINCT " : "")}({x})::text, {(a.Count > 1 ? a[1] : "','")})";
            }
            case "char": return $"chr({a[0]})";   // char(10) is a function in SQLite, a type name in Postgres
            case "hex":   // hex(CAST(x AS BLOB)): the UTF-8 bytes of x as upper-case hex
            {
                var mm = Regex.Match(a[0], @"^CAST\((.*)\s+AS\s+BLOB\)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                return $"upper(encode(convert_to(({(mm.Success ? mm.Groups[1].Value : a[0])})::text, 'UTF8'), 'hex'))";
            }
            case "printf":   // only zero-padded integers, printf('%064d', n)
            {
                var pm = Regex.Match(a[0], @"^'%0(\d+)d'$");
                if (!pm.Success || a.Count != 2) throw new NotSupportedException("RawSql: only printf('%0Nd', n) is translated; write the test's SQL portably");
                return $"lpad(({a[1]})::text, {pm.Groups[1].Value}, '0')";
            }
            case "json_array_length":
            {
                var target = a.Count > 1 ? $"(({a[0]})::json #> '{{{string.Join(",", Regex.Matches(a[1].Trim('\''), @"\.([A-Za-z0-9_]+)|\[(\d+)\]").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value))}}}')" : $"({a[0]})::json";
                return $"(CASE WHEN json_typeof({target}) = 'array' THEN json_array_length({target}) ELSE 0 END)";   // SQLite: 0 for a non-array
            }
            case "strftime":
                if (a[0] != "'%s'") throw new NotSupportedException("RawSql: only strftime('%s', x) is translated; write the test's SQL portably");
                return $"extract(epoch from ({a[1]})::timestamptz)::bigint";
            case "json_extract":
            {
                var path = a[1].Trim('\'');
                var steps = Regex.Matches(path, @"\.([A-Za-z0-9_]+)|\[(\d+)\]").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                return $"(({a[0]})::json #>> '{{{string.Join(",", steps)}}}')";
            }
        }
        throw new InvalidOperationException(fn);
    }

    public static string QuoteIdentifiers(string sql) =>
        SqlToken.Replace(sql, m => m.Value[0] is '\'' or '"' || !Identifiers.Value.Contains(m.Value) ? m.Value : "\"" + m.Value + "\"");

    /// <summary>Sets the command text (positional '?' to @p0, @p1 ...; identifiers quoted on Postgres) and adds the parameters.</summary>
    public static void Bind(DbCommand cmd, string sql, object?[] p)
    {
        var i = 0;
        cmd.CommandText = Regex.Replace(Sql(sql), @"\?", _ => $"@p{i++}");
        for (var k = 0; k < p.Length; k++)
        {
            var prm = cmd.CreateParameter();
            prm.ParameterName = $"@p{k}";
            prm.Value = p[k] ?? DBNull.Value;
            cmd.Parameters.Add(prm);
        }
    }

    /// <summary>Rows of a query as strings (null as ""), for assertions; either provider.</summary>
    public static List<string[]> Rows(DbConnection c, string sql, params object?[] p)
    {
        using var cmd = c.CreateCommand();
        Bind(cmd, sql, p);
        using var r = cmd.ExecuteReader();
        var l = new List<string[]>();
        while (r.Read()) l.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "").ToArray());
        return l;
    }

    // ---- schema introspection, either provider ---------------------------------------------------------
    /// <summary>Base tables of the database, by name (the SQLite internals and the EF history table are included as they are).</summary>
    public static List<string> Tables(DbConnection c) => (TestProvider.IsPostgres
        ? Rows(c, "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE' ORDER BY table_name")
        : Rows(c, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name")).Select(r => r[0]).ToList();

    /// <summary>The tables a table's foreign keys point at (one entry per key column set).</summary>
    public static List<string> ForeignKeyTargets(DbConnection c, string table) => (TestProvider.IsPostgres
        ? Rows(c, "SELECT confrelid::regclass::text FROM pg_constraint WHERE contype='f' AND conrelid=(quote_ident(?))::regclass", table).Select(r => r[0].Trim('"'))
        : Rows(c, $"SELECT \"table\" FROM pragma_foreign_key_list('{table.Replace("'", "''")}')").Select(r => r[0])).ToList();

    public static List<string> Columns(DbConnection c, string table) => (TestProvider.IsPostgres
        ? Rows(c, "SELECT column_name FROM information_schema.columns WHERE table_schema='public' AND table_name=? ORDER BY ordinal_position", table)
        : Rows(c, $"SELECT name FROM pragma_table_info('{table.Replace("'", "''")}')")).Select(r => r[0]).ToList();

    public static void Run(DbConnection c, string sql, params object?[] p)
    {
        using var cmd = c.CreateCommand();
        Bind(cmd, sql, p);
        if (string.IsNullOrWhiteSpace(cmd.CommandText)) return;   // a SQLite-only statement (PRAGMA ...) that has no Postgres counterpart
        cmd.ExecuteNonQuery();
    }

    public static object? Scalar(DbConnection c, string sql, params object?[] p)
    {
        using var cmd = c.CreateCommand();
        Bind(cmd, sql, p);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }
}

/// <summary>
/// REOS-226: what a test asserts when a database rule (trigger abort, CHECK, FOREIGN KEY, UNIQUE, NOT NULL) must refuse a raw write, on either provider. SQLite raises <c>SqliteException</c>, Postgres <c>PostgresException</c>;
/// both are <see cref="DbException"/>. The returned exception carries the provider's message plus the SQLite spelling of the constraint kind ("CHECK constraint failed", ...), so one assertion text serves both.
/// </summary>
public static class DbAssert
{
    public static Exception Throws(Action a)
    {
        try { a(); }
        catch (DbException e) { return new DbRuleException(Normalise(e.Message), e); }
        catch (InvalidOperationException e) when (e.InnerException is DbException d) { return new DbRuleException(Normalise(d.Message), d); }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException e) when (e.GetBaseException() is DbException d) { return new DbRuleException(Normalise(d.Message), d); }
        Xunit.Assert.Fail("expected the database to refuse the statement (a trigger, CHECK, FOREIGN KEY, UNIQUE or NOT NULL rule), but it ran");
        return null!;
    }

    public static string Normalise(string m)
    {
        if (m.Contains("violates check constraint")) m += " | CHECK constraint failed";
        if (m.Contains("violates foreign key constraint")) m += " | FOREIGN KEY constraint failed";
        if (m.Contains("violates unique constraint") || m.Contains("duplicate key value")) m += " | UNIQUE constraint failed";
        if (m.Contains("violates not-null constraint")) m += " | NOT NULL constraint failed";
        return m;
    }
}

public sealed class DbRuleException(string message, Exception inner) : Exception(message, inner);
