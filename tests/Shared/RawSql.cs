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

    /// <summary>SQLite text unchanged; on Postgres the schema identifiers quoted.</summary>
    public static string Sql(string sql) => TestProvider.IsPostgres ? QuoteIdentifiers(sql) : sql;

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

    public static void Run(DbConnection c, string sql, params object?[] p)
    {
        using var cmd = c.CreateCommand();
        Bind(cmd, sql, p);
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
