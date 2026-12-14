using Microsoft.Data.Sqlite;
using Npgsql;

namespace ReleaseMgmt.PostgresSpike.Tests;

/// <summary>REOS-198: the Postgres stand-in for SQLite's <c>GLOB</c> (<c>app_glob</c>, from the generated schema) gives the same answer as SQLite itself on every case below: the SQLite side is the real engine, not a re-statement of its rules.</summary>
public sealed class PgGlobTests(PgFixture fx) : IClassFixture<PgFixture>
{
    public static TheoryData<string, string> Cases() => new()
    {
        { "payments-api", "payments-*" }, { "payments-api", "payments-" }, { "payments-api", "*" }, { "", "*" }, { "", "" }, { "a", "" },
        { "Payments-api", "payments-*" }, { "payments-api", "PAYMENTS-*" },            // case sensitive
        { "card-portal", "card-p?rtal" }, { "card-portal", "card-p??rtal" }, { "ab", "a?" }, { "ab", "a??" },
        { "release/27.01", "release/*" }, { "release/27.01", "release/27.0?" }, { "release/27x01", "release/27.01" },   // '.' is literal
        { "a+b", "a+b" }, { "aab", "a+b" }, { "(x)", "(x)" }, { "x|y", "x|y" }, { "x", "x|y" }, { "$1", "$1" }, { "a^b", "a^b" }, { "a{2}", "a{2}" }, { "aa", "a{2}" },
        { "a\\b", "a\\b" }, { "ab", "a\\b" },
        { "cat", "[cb]at" }, { "bat", "[cb]at" }, { "rat", "[cb]at" }, { "rat", "[^cb]at" }, { "cat", "[^cb]at" }, { "b", "[a-c]" }, { "d", "[a-c]" }, { "d", "[^a-c]" },
        { "]", "[]]" }, { "a", "[]]" }, { "a", "[^]]" }, { "-", "[a-]" }, { "x", "[a-]" },
        { "line1\nline2", "line1*" }, { "line1\nline2", "line1?line2" },
        { "ÄB", "?B" }, { "é", "?" }, { "日本語", "日*" },
    };

    [PgTheory]
    [MemberData(nameof(Cases))]
    public async Task Glob_on_Postgres_agrees_with_SQLite(string value, string pattern)
    {
        using var lite = new SqliteConnection("Data Source=:memory:");
        lite.Open();
        using var lc = lite.CreateCommand();
        lc.CommandText = "SELECT $v GLOB $p";
        lc.Parameters.AddWithValue("$v", value); lc.Parameters.AddWithValue("$p", pattern);
        var expected = Convert.ToInt64(lc.ExecuteScalar()) == 1;

        var e = await fx.NewEmptyEnvAsync();
        var actual = (bool)e.Scalar("SELECT app_glob($1, $2)", value, pattern)!;
        Assert.Equal(expected, actual);
    }

    [PgFact]
    public async Task A_NULL_on_either_side_is_NULL_as_in_SQLite()
    {
        var e = await fx.NewEmptyEnvAsync();
        Assert.Null(e.Scalar("SELECT app_glob(NULL, 'a*')"));
        Assert.Null(e.Scalar("SELECT app_glob('abc', NULL)"));
    }
}
