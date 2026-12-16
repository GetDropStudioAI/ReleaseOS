using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>
/// Trigger RAISE(ABORT) and constraint failures surface as SqliteException (code 19) on SQLite and as PostgresException on Postgres (REOS-198): SQLSTATE RE001 is a rule trigger
/// (the generated schema raises every rule with it; the message is the rule text, exactly SQLite's), class 23 is a constraint, worded like SQLite's "UNIQUE constraint failed: Table.Column"
/// so callers, and the one text special-case below, keep working. Callers map them to 422 DbRule.
/// </summary>
public static class DbRules
{
    /// <summary>The SQLSTATE the generated Postgres schema raises for every rule trigger (tools/gen_pg_schema.py RAISE_SQLSTATE).</summary>
    public const string RuleSqlState = "RE001";

    public static bool TryGetMessage(Exception ex, out string message)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is SqliteException { SqliteErrorCode: 19 } s)
            {
                // "SQLite Error 19: 'Gate lockout: …'." -> the rule text
                var m = s.Message;
                var a = m.IndexOf('\'');
                var b = m.LastIndexOf('\'');
                message = a >= 0 && b > a ? m[(a + 1)..b] : m;
                return Finish(ref message);
            }
            if (e is PostgresException p && TryGetPostgresMessage(p, out message)) return Finish(ref message);
            if (e.InnerException is null) break;
        }
        message = "";
        return false;
    }

    private static bool Finish(ref string message)
    {
        // RT2 (D48): the version's one-release-per-place index is a plain UNIQUE failure, which names the index and nothing else; say what it means (the service checks first, this covers a race).
        if (message.Contains("UX_Trains_VersionSlot", StringComparison.Ordinal)) message = "The version already has a release of this type (and Beta number); a version has one for each type";
        return true;
    }

    private static bool TryGetPostgresMessage(PostgresException p, out string message)
    {
        message = p.SqlState switch
        {
            RuleSqlState => p.MessageText,
            PostgresErrorCodes.UniqueViolation => $"UNIQUE constraint failed: {p.TableName}.{p.ConstraintName}",
            PostgresErrorCodes.ForeignKeyViolation => $"FOREIGN KEY constraint failed: {p.TableName}.{p.ConstraintName}",
            PostgresErrorCodes.NotNullViolation => $"NOT NULL constraint failed: {p.TableName}.{p.ColumnName}",
            PostgresErrorCodes.CheckViolation => $"CHECK constraint failed: {p.TableName}.{p.ConstraintName}",
            _ => "",
        };
        return message.Length > 0;
    }

    public static bool IsDbRule(DbUpdateException ex) => TryGetMessage(ex, out _);

    /// <summary>A primary-key or UNIQUE failure, on either provider.</summary>
    public static bool IsUniqueViolation(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is SqliteException { SqliteErrorCode: 19 } s && s.Message.Contains("UNIQUE", StringComparison.Ordinal)) return true;
            if (e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) return true;
            if (e.InnerException is null) break;
        }
        return false;
    }

    /// <summary>Any constraint or rule failure that is not just "busy": SQLite code 19, or a Postgres rule or integrity-constraint error.</summary>
    public static bool IsConstraint(Exception ex) => TryGetMessage(ex, out _);

    /// <summary>The database is momentarily unavailable to this writer: SQLITE_BUSY / SQLITE_LOCKED, or Postgres lock_not_available, serialization_failure, deadlock_detected. Safe to answer 503 and retry.</summary>
    public static bool IsBusy(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is SqliteException { SqliteErrorCode: 5 or 6 }) return true;
            if (e is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected }) return true;
            if (e.InnerException is null) break;
        }
        return false;
    }
}
