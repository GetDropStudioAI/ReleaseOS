namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>REOS-226: the SQLite-to-Postgres spelling translator of the shared test SQL helper is a pure function, so it is proved on every run (SQLite or Postgres).</summary>
public class RawSqlTranslatorTests
{
    [Fact]
    public void Pragmas_are_dropped_and_insert_or_ignore_becomes_on_conflict()
    {
        Assert.Equal("INSERT INTO T(a) VALUES(1) ON CONFLICT DO NOTHING", RawSql.ToPostgres("PRAGMA foreign_keys=ON; INSERT OR IGNORE INTO T(a) VALUES(1);").Trim());
        Assert.Equal("", RawSql.ToPostgres("PRAGMA foreign_keys=ON;"));
        Assert.StartsWith("DO $do$", RawSql.ToPostgres("DROP TRIGGER trg_Audit_NoDelete"));
        Assert.Contains("'PRAGMA x; INSERT OR IGNORE'", RawSql.ToPostgres("INSERT INTO T(a) VALUES('PRAGMA x; INSERT OR IGNORE')"));
    }

    [Fact]
    public void Functions_are_rewritten_with_balanced_arguments()
    {
        Assert.Equal("SELECT string_agg((a||'|'||COALESCE(b,''))::text, ',') FROM T", RawSql.ToPostgres("SELECT group_concat(a||'|'||COALESCE(b,'')) FROM T"));
        Assert.Equal("SELECT string_agg((a)::text, ';') FROM T", RawSql.ToPostgres("SELECT group_concat(a, ';') FROM T"));
        Assert.Equal("SELECT string_agg(DISTINCT (a)::text, ',') FROM T", RawSql.ToPostgres("SELECT group_concat(DISTINCT a) FROM T"));
        Assert.Equal("SELECT coalesce(a, 0) FROM T", RawSql.ToPostgres("SELECT ifnull(a, 0) FROM T"));
        Assert.Equal("SELECT ((AfterJson)::json #>> '{0,row}')", RawSql.ToPostgres("SELECT json_extract(AfterJson,'$[0].row')"));
        Assert.Equal("SELECT ((AfterJson)::json #>> '{a,b}')", RawSql.ToPostgres("SELECT json_extract(AfterJson,'$.a.b')"));
        Assert.Equal("SELECT (CASE WHEN json_typeof((X)::json) = 'array' THEN json_array_length((X)::json) ELSE 0 END)", RawSql.ToPostgres("SELECT json_array_length(X)"));
        Assert.Equal("SELECT extract(epoch from (ExpiresAt)::timestamptz)::bigint", RawSql.ToPostgres("SELECT strftime('%s',ExpiresAt)"));
        Assert.Equal("SELECT lpad((7)::text, 64, '0')", RawSql.ToPostgres("SELECT printf('%064d',7)"));
        Assert.Equal("SELECT 'a'||chr(10)||'b'", RawSql.ToPostgres("SELECT 'a'||char(10)||'b'"));
        Assert.Equal("SELECT upper(encode(convert_to((Body)::text, 'UTF8'), 'hex')) FROM T", RawSql.ToPostgres("SELECT hex(CAST(Body AS BLOB)) FROM T"));
        Assert.Equal("SELECT a FROM T ORDER BY a", RawSql.ToPostgres("SELECT a FROM T ORDER BY a COLLATE NOCASE"));
    }

    [Fact]
    public void Test_triggers_and_upserts_are_translated()
    {
        var t = RawSql.ToPostgres("CREATE TRIGGER trg_x BEFORE INSERT ON Attachments BEGIN SELECT RAISE(ABORT, 'simulated rule'); END;");
        Assert.Contains("CREATE FUNCTION trg_x_fn()", t);
        Assert.Contains("MESSAGE = 'simulated rule'", t);
        Assert.Contains("CREATE TRIGGER trg_x BEFORE INSERT ON Attachments FOR EACH ROW EXECUTE FUNCTION trg_x_fn()", t);
        Assert.Equal("INSERT INTO Holidays(Day,Name) VALUES('d','n') ON CONFLICT (WorkspaceId, Day) DO UPDATE SET Name = EXCLUDED.Name", RawSql.ToPostgres("INSERT OR REPLACE INTO Holidays(Day,Name) VALUES('d','n')"));
        Assert.DoesNotContain("?", RawSql.ToPostgres("DROP TRIGGER trg_x"));   // '?' is the positional-parameter marker of Bind
    }

    [Fact]
    public void Literals_are_left_alone()
    {
        const string s = "SELECT 'group_concat(x) ifnull(y)' , 'it''s ifnull(z)'";
        Assert.Equal(s, RawSql.ToPostgres(s));
    }

    [Fact]
    public void A_refusal_is_normalised_to_the_sqlite_wording_of_the_constraint_kind()
    {
        Assert.Contains("CHECK constraint failed", DbAssert.Normalise("new row for relation \"x\" violates check constraint \"c\""));
        Assert.Contains("FOREIGN KEY constraint failed", DbAssert.Normalise("insert violates foreign key constraint \"f\""));
        Assert.Contains("UNIQUE constraint failed", DbAssert.Normalise("duplicate key value violates unique constraint \"u\""));
    }
}
