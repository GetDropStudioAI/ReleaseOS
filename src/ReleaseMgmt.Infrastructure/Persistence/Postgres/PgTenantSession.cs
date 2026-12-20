using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using ReleaseMgmt.Domain.Common;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>
/// REOS-229: which tenant a context's database work belongs to, and the one statement that tells Postgres. A context names it directly (<see cref="ReleaseDbContext.TenantId"/>, the signed-in person's) or through
/// its workspace (a background pass inside <c>WorkspaceScope.Enter</c>: the tenant of that workspace, read once through the <b>host role</b> and remembered, because a workspace never changes tenant, trg_Tn_Workspaces_*).
/// Neither: null, and the next query fails with SQLSTATE RE002 (<c>app_tenant()</c>), which is the point.
/// </summary>
public sealed class PgTenantResolver(string hostConnectionString)
{
    private readonly ConcurrentDictionary<string, string> _tenantOfWorkspace = new();

    public const string SetTenantSql = "SELECT set_config('app.tenant_id', @t, @local)";

    public string? TenantOf(DbContext? context)
    {
        if (context is not ReleaseDbContext db) return null;
        if (db.TenantId is { } tenant) return tenant;
        return db.WorkspaceId is { } ws ? TenantOfWorkspace(ws) : null;
    }

    public string? TenantOfWorkspace(string ws)
    {
        if (_tenantOfWorkspace.TryGetValue(ws, out var known)) return known;
        using var c = new NpgsqlConnection(hostConnectionString);
        c.Open();
        using var cmd = new NpgsqlCommand("SELECT \"TenantId\" FROM \"Workspaces\" WHERE \"Id\" = @id", c);
        cmd.Parameters.AddWithValue("id", ws);
        return Remember(ws, cmd.ExecuteScalar());
    }

    public async Task<string?> TenantOfAsync(DbContext? context, CancellationToken ct)
    {
        if (context is not ReleaseDbContext db) return null;
        if (db.TenantId is { } tenant) return tenant;
        return db.WorkspaceId is { } ws ? await TenantOfWorkspaceAsync(ws, ct) : null;
    }

    public async Task<string?> TenantOfWorkspaceAsync(string ws, CancellationToken ct)
    {
        if (_tenantOfWorkspace.TryGetValue(ws, out var known)) return known;
        await using var c = new NpgsqlConnection(hostConnectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT \"TenantId\" FROM \"Workspaces\" WHERE \"Id\" = @id", c);
        cmd.Parameters.AddWithValue("id", ws);
        return Remember(ws, await cmd.ExecuteScalarAsync(ct));
    }

    private string? Remember(string workspace, object? value)
    {
        if (value is not string tenant) return null;   // no such workspace (e.g. the "~none" of a non-member): no tenant, so RE002, never a guess
        _tenantOfWorkspace[workspace] = tenant;
        return tenant;
    }

    internal static DbCommand SetTenant(DbConnection connection, string tenant, bool local, DbTransaction? tx)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = SetTenantSql;
        cmd.Transaction = tx;
        var t = cmd.CreateParameter(); t.ParameterName = "t"; t.Value = tenant; cmd.Parameters.Add(t);
        var l = cmd.CreateParameter(); l.ParameterName = "local"; l.Value = local; cmd.Parameters.Add(l);
        return cmd;
    }
}

/// <summary>
/// Sets <c>app.tenant_id</c> for the connection a context opens (application role only). A statement outside an explicit transaction is its own transaction, where a transaction-local setting would be gone
/// before the statement ran, so the connection carries the tenant for its lease (<c>set_config(..., false)</c>); Npgsql resets session state when the connection goes back to the pool (<c>RESET ALL</c>), so a
/// pooled connection never carries a tenant to the next request, and a test proves it. <see cref="PgTenantTransactionInterceptor"/> then sets it transaction-local at the start of every transaction.
/// </summary>
public sealed class PgTenantConnectionInterceptor(PgTenantResolver resolver) : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (resolver.TenantOf(eventData.Context) is not { } tenant) return;
        using var cmd = PgTenantResolver.SetTenant(connection, tenant, false, null);
        cmd.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (await resolver.TenantOfAsync(eventData.Context, cancellationToken) is not { } tenant) return;
        await using var cmd = PgTenantResolver.SetTenant(connection, tenant, false, null);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Runs <c>SELECT set_config('app.tenant_id', '&lt;tenant&gt;', true)</c> as the first statement of every transaction the context starts (the transaction-local form: gone at COMMIT or ROLLBACK).</summary>
public sealed class PgTenantTransactionInterceptor(PgTenantResolver resolver) : DbTransactionInterceptor
{
    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        if (resolver.TenantOf(eventData.Context) is { } tenant)
        {
            using var cmd = PgTenantResolver.SetTenant(connection, tenant, true, result);
            cmd.ExecuteNonQuery();
        }
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        if (await resolver.TenantOfAsync(eventData.Context, cancellationToken) is { } tenant)
        {
            await using var cmd = PgTenantResolver.SetTenant(connection, tenant, true, result);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        return result;
    }
}

/// <summary>
/// Hands out Postgres contexts as the <see cref="IDbContextFactory{TContext}"/> of <see cref="ReleaseDbContext"/> every service already takes, on one of two connections (REOS-229):
/// the <b>application role</b> (RLS applies; the tenant is set per connection and per transaction), or, only for a flow that declared itself host-wide with no tenant and no workspace
/// (<see cref="TenantScope.HostWide"/> / <see cref="WorkspaceScope.HostWide"/>), the <b>host role</b>. A flow that declared nothing gets the application role and no tenant: its first query fails with RE002.
/// </summary>
public sealed class PostgresContextFactory(DbContextOptions<PostgresReleaseDbContext> application, DbContextOptions<PostgresReleaseDbContext>? host = null, bool unscopedAsHost = false) : IDbContextFactory<ReleaseDbContext>
{
    /// <param name="unscopedAsHost">Test harness only (Infrastructure.Tests, REOS-229): a flow that entered nothing at all and is not in strict mode gets the host role, the Postgres counterpart of SQLite's "no scope, no filter" that
    /// most service tests were written against. The host never sets it: there an unscoped flow gets the application role and fails with RE002.</param>
    public static PostgresContextFactory Create(DbSettings settings, PgTenantResolver? resolver = null, bool unscopedAsHost = false)
    {
        var hostCs = settings.HostConnectionString ?? settings.ConnectionString;
        resolver ??= new PgTenantResolver(hostCs);
        var app = new DbContextOptionsBuilder<PostgresReleaseDbContext>().UseNpgsql(settings.ConnectionString)
            .AddInterceptors(PgGlobRewriter.Instance, new PgTenantConnectionInterceptor(resolver), new PgTenantTransactionInterceptor(resolver)).Options;
        var host = settings.HostConnectionString is null ? null
            : new DbContextOptionsBuilder<PostgresReleaseDbContext>().UseNpgsql(hostCs).AddInterceptors(PgGlobRewriter.Instance).Options;
        return new PostgresContextFactory(app, host, unscopedAsHost);
    }

    /// <summary>True when the work running now is host-wide with nothing narrower entered (no tenant, no workspace).</summary>
    public static bool IsHostWideFlow => TenantScope.IsHostWide && TenantScope.Current is null && WorkspaceScope.Current is null;

    public bool UseHostRole => IsHostWideFlow || (unscopedAsHost && !TenantScope.IsStrict && TenantScope.Current is null && WorkspaceScope.Current is null);

    public ReleaseDbContext CreateDbContext() => new PostgresReleaseDbContext(UseHostRole && host is not null ? host : application);
    public Task<ReleaseDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
}
