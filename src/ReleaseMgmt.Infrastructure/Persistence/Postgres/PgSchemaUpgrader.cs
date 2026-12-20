using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>What a Postgres start does when the database carries an older schema than this build generates (<c>Db:Postgres:Upgrade</c>).</summary>
public enum PgUpgradeMode
{
    /// <summary>Stop the start with the reason (REOS-198: forward-only, the default).</summary>
    Refuse,
    /// <summary>Expand only (REOS-230): add what is missing (tables, columns, constraints, indexes, seed rows), re-create every rule; refuse anything that would remove or reshape what the old build still has.</summary>
    Expand,
    /// <summary>A maintenance window (REOS-230): the same, and also drop the tables, columns, constraints and indexes the new schema no longer has.</summary>
    Maintenance,
}

/// <summary>The upgrade could not be done safely: nothing was changed (it is one transaction), and the message lists every reason.</summary>
public sealed class PgUpgradeRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// REOS-230: the Postgres counterpart of <c>db/upgrades</c> (the SQLite upgrade scripts). The SQLite scripts are hand-written; the Postgres schema is generated from db/schema.sql
/// (<c>tools/gen_pg_schema.py</c>), so the upgrade is generated too: the schema this build generates is applied to a scratch schema inside the upgrade's own transaction, the catalogs of the live
/// and the scratch schema are compared (tables, columns with type, default and nullability, constraints by definition, indexes by definition), and the difference is applied. The rules are not diffed:
/// every trigger and trigger function is dropped and re-created from the generated schema, in file order (the order decides which rule's message a caller sees), which is exactly what the SQLite
/// "Triggers" migration does for a rebuilt table. The whole upgrade is one transaction under the advisory lock: it commits whole or leaves the database as it was.
/// What it will NOT do silently: add a NOT NULL column without a default to a table that has rows, or (in <see cref="PgUpgradeMode.Expand"/>) drop or reshape anything. Those stop the start with the
/// list, because a script cannot know what value an existing row should get; the operator writes that one data step (as db/upgrades does for 002) and runs the upgrade again.
/// </summary>
public static class PgSchemaUpgrader
{
    private sealed record Col(string Table, string Name, string Type, bool NotNull, string? Default, bool Identity);
    /// <summary>A constraint. <see cref="Same"/> compares definitions without parentheses and spaces: Postgres deparses the same CHECK as nested or flat ANDs depending on whether it was written in CREATE TABLE or in ALTER TABLE ADD CONSTRAINT.</summary>
    private sealed record Con(string Table, string Name, char Kind, string Def)
    {
        public string Key => Regex.Replace(Def, @"[()\s]", "");
        public bool Same(Con? other) => other is not null && other.Key == Key;
    }
    private sealed record Idx(string Table, string Name, string Def);
    private sealed record Catalog(HashSet<string> Tables, List<Col> Columns, List<Con> Constraints, List<Idx> Indexes);
    private sealed record Block(string Kind, string Name, string Sql);

    private static readonly Regex BlockHead = new(@"^-- (?<kind>[a-z-]+): (?<name>.+)$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex RuleName = new(@"^t[0-9]+_", RegexOptions.Compiled);

    public static IReadOnlyList<(string Kind, string Name, string Sql)> Blocks(string ddl) => [.. Split(ddl).Select(b => (b.Kind, b.Name, b.Sql))];

    private static List<Block> Split(string ddl)
    {
        var heads = BlockHead.Matches(ddl);
        var list = new List<Block>();
        for (var i = 0; i < heads.Count; i++)
        {
            var start = heads[i].Index + heads[i].Length;
            var end = i + 1 < heads.Count ? heads[i + 1].Index : ddl.Length;
            list.Add(new(heads[i].Groups["kind"].Value, heads[i].Groups["name"].Value.Trim(), ddl[start..end].Trim()));
        }
        return list;
    }

    /// <summary>Brings the schema the connection's current schema holds to <paramref name="ddl"/>. Runs inside <paramref name="tx"/>; the caller commits.</summary>
    public static async Task<IReadOnlyList<string>> UpgradeAsync(NpgsqlConnection c, NpgsqlTransaction tx, string ddl, PgUpgradeMode mode, ILogger log, CancellationToken ct)
    {
        var maintenance = mode == PgUpgradeMode.Maintenance;
        var blocks = Split(ddl);
        var live = (string)(await ScalarAsync(c, tx, "SELECT current_schema()", ct))!;
        var scratch = "reos_upgrade_" + Guid.NewGuid().ToString("N");
        var done = new List<string>(); var refusals = new List<string>();

        await ExecAsync(c, tx, $"CREATE SCHEMA \"{scratch}\"", ct);
        await SetPathAsync(c, tx, $"\"{scratch}\", public", ct);
        await ExecAsync(c, tx, ddl, ct);                                                        // the schema this build generates, in the scratch schema
        var want = await ReadAsync(c, tx, scratch, ct);
        await SetPathAsync(c, tx, $"\"{live}\", public", ct);
        var have = await ReadAsync(c, tx, live, ct);
        have.Tables.Remove(PgSchemaMigrator.MarkerTable);

        // what would be refused, found first, so a refusal changes nothing
        foreach (var t in have.Tables.Except(want.Tables).Order(StringComparer.Ordinal))
            if (!maintenance) refusals.Add($"table {t} is not in this build's schema (a drop: run the upgrade in Maintenance mode in a maintenance window)");
        var haveCols = have.Columns.ToDictionary(x => (x.Table, x.Name));
        var wantCols = want.Columns.ToDictionary(x => (x.Table, x.Name));
        foreach (var col in want.Columns.Where(x => have.Tables.Contains(x.Table) && !haveCols.ContainsKey((x.Table, x.Name))))
            if (col.NotNull && col.Default is null && !col.Identity && await ScalarAsync(c, tx, $"SELECT EXISTS (SELECT 1 FROM \"{col.Table}\")", ct) is true)
                refusals.Add($"{col.Table}.{col.Name} is NOT NULL without a default and {col.Table} has rows: give existing rows a value first (a data step), then run the upgrade again");
        foreach (var col in have.Columns.Where(x => want.Tables.Contains(x.Table) && !wantCols.ContainsKey((x.Table, x.Name))))
            if (!maintenance) refusals.Add($"column {col.Table}.{col.Name} is not in this build's schema (a drop: Maintenance mode)");
        foreach (var col in have.Columns.Where(x => wantCols.TryGetValue((x.Table, x.Name), out var w) && w.Type != x.Type))
            refusals.Add($"column {col.Table}.{col.Name} is {col.Type} here and {wantCols[(col.Table, col.Name)].Type} in this build's schema: changing a type is not an upgrade this tool does");
        var haveCon = have.Constraints.ToDictionary(x => (x.Table, x.Name));
        var wantCon = want.Constraints.ToDictionary(x => (x.Table, x.Name));
        foreach (var k in have.Constraints.Where(x => want.Tables.Contains(x.Table) && (!wantCon.TryGetValue((x.Table, x.Name), out var w) || !x.Same(w)) && !want.Constraints.Any(o => o.Table == x.Table && x.Same(o))))
            if (!maintenance) refusals.Add($"constraint {k.Table}.{k.Name} ({k.Def}) is not in this build's schema (a reshape: Maintenance mode)");
        if (refusals.Count > 0) { await DropScratchAsync(c, tx, scratch, live, ct); throw new PgUpgradeRefusedException("The Postgres schema cannot be upgraded safely, nothing was changed:\n - " + string.Join("\n - ", refusals)); }

        // 1. extension, functions, aggregate
        foreach (var b in blocks.Where(b => b.Kind is "extension" or "function"))
        { await ExecAsync(c, tx, b.Sql, ct); }
        foreach (var b in blocks.Where(b => b.Kind == "aggregate"))
            if (await ScalarAsync(c, tx, $"SELECT 1 FROM pg_proc WHERE proname = '{b.Name}' AND pronamespace = '{live}'::regnamespace AND prokind = 'a'", ct) is null) await ExecAsync(c, tx, b.Sql, ct);
        // 2. new tables (their foreign keys and constraints come with step 4)
        foreach (var b in blocks.Where(b => b.Kind == "table" && !have.Tables.Contains(b.Name))) { await ExecAsync(c, tx, b.Sql, ct); done.Add($"table {b.Name} created"); }
        // what the live schema holds now (the new tables came with their own keys, checks and indexes; their foreign keys come with step 4)
        have = await ReadAsync(c, tx, live, ct); have.Tables.Remove(PgSchemaMigrator.MarkerTable);
        haveCols = have.Columns.ToDictionary(x => (x.Table, x.Name));
        haveCon = have.Constraints.ToDictionary(x => (x.Table, x.Name));
        // 3. columns
        foreach (var col in want.Columns.Where(x => have.Tables.Contains(x.Table) && !haveCols.ContainsKey((x.Table, x.Name))))
        {
            var empty = await ScalarAsync(c, tx, $"SELECT EXISTS (SELECT 1 FROM \"{col.Table}\")", ct) is not true;
            var notNull = col.NotNull && (col.Default is not null || col.Identity || empty);
            await ExecAsync(c, tx, $"ALTER TABLE \"{col.Table}\" ADD COLUMN \"{col.Name}\" {col.Type}{(col.Identity ? " GENERATED BY DEFAULT AS IDENTITY" : "")}{(col.Default is not null ? $" DEFAULT {col.Default}" : "")}{(notNull ? " NOT NULL" : "")}", ct);
            done.Add($"column {col.Table}.{col.Name} added");
        }
        // 3b. seed rows the new schema adds (rows that exist are left alone), before the constraints: the new foreign keys point at them (TenantId DEFAULT 'default')
        foreach (var b in blocks.Where(b => b.Kind == "data"))
        {
            var sql = b.Sql.TrimEnd().TrimEnd(';');
            var inserted = await ExecAsync(c, tx, sql.Contains("ON CONFLICT", StringComparison.OrdinalIgnoreCase) ? sql : sql + " ON CONFLICT DO NOTHING", ct);
            if (inserted > 0) done.Add($"seed row added: {b.Name}");
        }
        // 4. constraints: drop what is gone or changed (Maintenance), add what is missing, keys before checks before references
        foreach (var k in have.Constraints.Where(x => want.Tables.Contains(x.Table) && (!wantCon.TryGetValue((x.Table, x.Name), out var w) || !x.Same(w))))
        { await ExecAsync(c, tx, $"ALTER TABLE \"{k.Table}\" DROP CONSTRAINT \"{k.Name}\"", ct); done.Add($"constraint {k.Table}.{k.Name} dropped"); }
        var haveAfter = have.Constraints.Where(x => wantCon.TryGetValue((x.Table, x.Name), out var w) && x.Same(w)).Select(x => (x.Table, x.Name)).ToHashSet();
        foreach (var k in want.Constraints.Where(x => !haveAfter.Contains((x.Table, x.Name))).OrderBy(x => "pucf".IndexOf(x.Kind)))
        { await ExecAsync(c, tx, $"ALTER TABLE \"{k.Table}\" ADD CONSTRAINT \"{k.Name}\" {k.Def}", ct); done.Add($"constraint {k.Table}.{k.Name} added"); }
        // 5. indexes
        var haveIdx = have.Indexes.ToDictionary(x => x.Name); var wantIdx = want.Indexes.ToDictionary(x => x.Name);
        foreach (var i in have.Indexes.Where(x => want.Tables.Contains(x.Table) && (!wantIdx.TryGetValue(x.Name, out var w) || w.Def != x.Def)))
        {
            if (!maintenance) { log.LogWarning("Index {Index} on {Table} is not in this build's schema and was left in place (Expand mode)", i.Name, i.Table); continue; }
            await ExecAsync(c, tx, $"DROP INDEX \"{i.Name}\"", ct); haveIdx.Remove(i.Name); done.Add($"index {i.Name} dropped");
        }
        foreach (var b in blocks.Where(b => b.Kind == "index" && !haveIdx.ContainsKey(b.Name))) { await ExecAsync(c, tx, b.Sql, ct); done.Add($"index {b.Name} created"); }
        // 6. drop tables the new schema no longer has (Maintenance), after their constraints and indexes
        foreach (var t in have.Tables.Except(want.Tables).Order(StringComparer.Ordinal)) { await ExecAsync(c, tx, $"DROP TABLE \"{t}\" CASCADE", ct); done.Add($"table {t} dropped"); }
        foreach (var col in have.Columns.Where(x => want.Tables.Contains(x.Table) && !wantCols.ContainsKey((x.Table, x.Name)))) { await ExecAsync(c, tx, $"ALTER TABLE \"{col.Table}\" DROP COLUMN \"{col.Name}\" CASCADE", ct); done.Add($"column {col.Table}.{col.Name} dropped"); }
        // 7. every rule, re-created in file order
        var triggers = new List<(string Table, string Name)>(); var functions = new List<string>();
        await using (var cmd = new NpgsqlCommand($"SELECT c.relname, t.tgname FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid WHERE NOT t.tgisinternal AND c.relnamespace = '{live}'::regnamespace", c, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) if (RuleName.IsMatch(r.GetString(1))) triggers.Add((r.GetString(0), r.GetString(1)));
        await using (var cmd = new NpgsqlCommand($"SELECT proname FROM pg_proc WHERE pronamespace = '{live}'::regnamespace AND prokind = 'f'", c, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) if (RuleName.IsMatch(r.GetString(0))) functions.Add(r.GetString(0));
        foreach (var (table, name) in triggers) await ExecAsync(c, tx, $"DROP TRIGGER \"{name}\" ON \"{table}\"", ct);
        foreach (var f in functions) await ExecAsync(c, tx, $"DROP FUNCTION \"{f}\"()", ct);
        var rules = 0;
        foreach (var b in blocks.Where(b => b.Kind is "trigger-function" or "trigger")) { await ExecAsync(c, tx, b.Sql, ct); if (b.Kind == "trigger") rules++; }
        done.Add($"{rules} rules re-created ({triggers.Count} before)");
        await DropScratchAsync(c, tx, scratch, live, ct);
        return done;
    }

    private static async Task DropScratchAsync(NpgsqlConnection c, NpgsqlTransaction tx, string scratch, string live, CancellationToken ct)
    {
        await SetPathAsync(c, tx, $"\"{live}\", public", ct);
        await ExecAsync(c, tx, $"DROP SCHEMA \"{scratch}\" CASCADE", ct);
    }

    private static Task SetPathAsync(NpgsqlConnection c, NpgsqlTransaction tx, string path, CancellationToken ct) => ExecAsync(c, tx, $"SET LOCAL search_path = {path}", ct);

    private static async Task<Catalog> ReadAsync(NpgsqlConnection c, NpgsqlTransaction tx, string schema, CancellationToken ct)
    {
        var cat = new Catalog([], [], [], []);
        await using (var cmd = new NpgsqlCommand($"SELECT relname FROM pg_class WHERE relkind = 'r' AND relnamespace = '{schema}'::regnamespace", c, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) cat.Tables.Add(r.GetString(0));
        await using (var cmd = new NpgsqlCommand($@"SELECT c.relname, a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, pg_get_expr(d.adbin, d.adrelid), a.attidentity <> ''
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE c.relkind = 'r' AND c.relnamespace = '{schema}'::regnamespace AND a.attnum > 0 AND NOT a.attisdropped ORDER BY c.relname, a.attnum", c, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) cat.Columns.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetBoolean(5)));
        await using (var cmd = new NpgsqlCommand($"SELECT c.relname, k.conname, k.contype::text, pg_get_constraintdef(k.oid) FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid WHERE c.relnamespace = '{schema}'::regnamespace AND k.contype IN ('p','u','c','f') ORDER BY c.relname, k.conname", c, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) cat.Constraints.Add(new(r.GetString(0), r.GetString(1), r.GetString(2)[0], r.GetString(3)));
        await using (var cmd = new NpgsqlCommand($@"SELECT t.relname, i.relname, pg_get_indexdef(i.oid) FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid JOIN pg_class t ON t.oid = x.indrelid
            WHERE t.relnamespace = '{schema}'::regnamespace AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conindid = x.indexrelid) ORDER BY i.relname", c, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) cat.Indexes.Add(new(r.GetString(0), r.GetString(1), Regex.Replace(r.GetString(2), @" ON (ONLY )?[^ ]*?\.", " ON ")));
        return cat;
    }

    private static async Task<int> ExecAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx) { CommandTimeout = 600 };
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is DBNull ? null : v;
    }
}
