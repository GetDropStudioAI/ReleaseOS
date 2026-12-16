using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>
/// One consistent read of many tables, never blocking a writer (REOS-198: one seam instead of two copies in CommHydrationService and ExportModelLoader).
/// SQLite: a DEFERRED transaction (plain BEGIN; EF's own would issue BEGIN IMMEDIATE and hold the write lock for the whole read), whose WAL snapshot is fixed by the first read.
/// Postgres: REPEATABLE READ, which is a snapshot taken at the first statement and takes no lock a writer waits on.
/// </summary>
public static class ReadSnapshot
{
    public static async Task<IDbContextTransaction> BeginAsync(ReleaseDbContext db, CancellationToken ct)
    {
        if (db.Database.IsNpgsql()) return await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.OpenConnectionAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        var tx = conn.BeginTransaction(IsolationLevel.ReadCommitted, deferred: true);
        return await db.Database.UseTransactionAsync(tx, ct) ?? throw new InvalidOperationException("The read transaction could not be attached");
    }
}
