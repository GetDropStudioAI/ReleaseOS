using System.Reflection;
using System.Text.RegularExpressions;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>db/schema.sql, embedded verbatim, split into the statements the two migrations apply.</summary>
public static partial class SchemaSql
{
    private static readonly string Full = Load();

    private static string Load()
    {
        using var s = typeof(SchemaSql).Assembly.GetManifestResourceStream("schema.sql")
                      ?? throw new InvalidOperationException("schema.sql is not embedded");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>CREATE TABLE and CREATE INDEX statements, in file order.</summary>
    public static IReadOnlyList<string> TablesAndIndexes() =>
        [.. TableRegex().Matches(Full).Select(m => m.Value), .. IndexRegex().Matches(Full).Select(m => m.Value)];

    /// <summary>The triggers ON one table, verbatim and in file order: what a rebuild of that table must re-apply, since dropping a table drops its triggers.</summary>
    public static IReadOnlyList<string> TriggersOn(string table) =>
        [.. Triggers().Where(t => Regex.IsMatch(t, $@"^CREATE TRIGGER \w+ [^\n]*\bON {Regex.Escape(table)}\b"))];

    /// <summary>INSERT statements: rows every database starts with (the default workspace), applied after the tables and indexes.</summary>
    public static IReadOnlyList<string> Rows() => [.. RowRegex().Matches(Full).Select(m => m.Value)];

    /// <summary>CREATE TRIGGER statements, verbatim and in file order (same-event triggers fire newest-first).</summary>
    public static IReadOnlyList<string> Triggers() => [.. TriggerRegex().Matches(Full).Select(m => m.Value)];

    /// <summary>The (table, column) pairs declared <c>COLLATE NOCASE</c>: the columns the Postgres schema makes <c>citext</c> (tools/gen_pg_schema.py). Npgsql sends a string parameter as <c>text</c>, and
    /// <c>citext = text</c> resolves to the case-SENSITIVE text comparison, so the Postgres model must tell EF these columns are citext for a service's "name already taken" check to match as SQLite's does.</summary>
    public static IReadOnlyList<(string Table, string Column)> NoCaseColumns()
    {
        var result = new List<(string, string)>();
        foreach (var t in TablesAndIndexes().Where(x => x.StartsWith("CREATE TABLE ", StringComparison.Ordinal)))
        {
            var table = Regex.Match(t, @"^CREATE TABLE (\w+)").Groups[1].Value;
            foreach (var line in t.Split('\n'))
            {
                var code = line.Contains("--", StringComparison.Ordinal) ? line[..line.IndexOf("--", StringComparison.Ordinal)] : line;
                var m = Regex.Match(code, @"^\s+(\w+)\s+TEXT\b.*\bCOLLATE NOCASE\b");
                if (m.Success) result.Add((table, m.Groups[1].Value));
            }
        }
        return result;
    }

    [GeneratedRegex(@"^CREATE TABLE \w+ \(.*?^\);", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex TableRegex();

    [GeneratedRegex(@"^CREATE (UNIQUE )?INDEX [^;]*;", RegexOptions.Multiline)]
    private static partial Regex IndexRegex();

    [GeneratedRegex(@"^INSERT INTO \w+ [^;]*;", RegexOptions.Multiline)]
    private static partial Regex RowRegex();

    [GeneratedRegex(@"^CREATE TRIGGER \w+.*?\bEND;", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex TriggerRegex();
}
