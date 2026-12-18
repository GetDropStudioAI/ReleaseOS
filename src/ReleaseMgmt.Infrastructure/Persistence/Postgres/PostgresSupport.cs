using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>
/// The application model on Npgsql (REOS-198, plan stage B3). Everything the SQLite provider gives for free is spelled out here, so the list IS the seam:
/// <c>bool</c> stays a 0/1 bigint (schema.sql and the generated Postgres schema keep booleans as integers), and the SQLite-only <c>EF.Functions.Glob</c> maps to the schema's own
/// <c>app_glob(val, pat)</c> helper through <see cref="PgGlobRewriter"/> and <see cref="PgFunctions.Glob"/>. <c>int</c> and the text timestamps need nothing (the generated schema types INTEGER as bigint,
/// the converters in <see cref="AppDbContext"/> produce text). SQLite runs <see cref="ReleaseDbContext"/> itself, untouched.
/// </summary>
public class PostgresReleaseDbContext(DbContextOptions options) : ReleaseDbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        base.ConfigureConventions(b);
        b.Properties<bool>().HaveConversion<BoolToZeroOneConverter<long>>();
    }

    protected override void OnModelCreating(ModelBuilder mb)
    {
        base.OnModelCreating(mb);
        mb.HasDbFunction(typeof(PgFunctions).GetMethod(nameof(PgFunctions.Glob))!).HasName(PgFunctions.GlobName);
        // COLLATE NOCASE columns are citext on Postgres; EF must type their parameters as citext too, or "Name == x" compares case-sensitively (see SchemaSql.NoCaseColumns)
        var noCase = SchemaSql.NoCaseColumns().ToHashSet();
        foreach (var entity in mb.Model.GetEntityTypes())
            foreach (var prop in entity.GetProperties().Where(p => p.ClrType == typeof(string)))
                if (entity.GetTableName() is { } table && noCase.Contains((table, prop.GetColumnName())))
                    prop.SetColumnType("citext");
    }
}

/// <summary>The Postgres twin of <c>EF.Functions.Glob</c> (SQLite-only, seven call sites in the services): a static method mapped to <c>app_glob</c>, which the generated schema defines
/// (its translated triggers use it too; <c>PgGlobTests</c> compares it with SQLite's own <c>glob()</c> on 44 cases).</summary>
public static class PgFunctions
{
    public const string GlobName = "app_glob";
    public static bool Glob(string? matchExpression, string? pattern) => throw new NotSupportedException("translated to app_glob(...) by EF; not callable client-side");
}

/// <summary>Rewrites every <c>EF.Functions.Glob(value, pattern)</c> to <see cref="PgFunctions.Glob"/> before EF translates the query: the one Glob seam, so the services keep a single spelling for both providers.</summary>
public sealed class PgGlobRewriter : IQueryExpressionInterceptor
{
    public static readonly PgGlobRewriter Instance = new();
    private static readonly System.Reflection.MethodInfo Sqlite = typeof(SqliteDbFunctionsExtensions).GetMethod(nameof(SqliteDbFunctionsExtensions.Glob), [typeof(DbFunctions), typeof(string), typeof(string)])!;
    private static readonly System.Reflection.MethodInfo Pg = typeof(PgFunctions).GetMethod(nameof(PgFunctions.Glob))!;
    // SQLite's LIKE is case-insensitive for ASCII; Postgres' is not. The two services that filter with EF.Functions.Like keep one spelling and get ILIKE here (REOS-226).
    private static readonly System.Reflection.MethodInfo Like2 = typeof(DbFunctionsExtensions).GetMethod(nameof(DbFunctionsExtensions.Like), [typeof(DbFunctions), typeof(string), typeof(string)])!;
    private static readonly System.Reflection.MethodInfo Like3 = typeof(DbFunctionsExtensions).GetMethod(nameof(DbFunctionsExtensions.Like), [typeof(DbFunctions), typeof(string), typeof(string), typeof(string)])!;
    private static readonly System.Reflection.MethodInfo ILike2 = typeof(NpgsqlDbFunctionsExtensions).GetMethod(nameof(NpgsqlDbFunctionsExtensions.ILike), [typeof(DbFunctions), typeof(string), typeof(string)])!;
    private static readonly System.Reflection.MethodInfo ILike3 = typeof(NpgsqlDbFunctionsExtensions).GetMethod(nameof(NpgsqlDbFunctionsExtensions.ILike), [typeof(DbFunctions), typeof(string), typeof(string), typeof(string)])!;

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) => new Visitor().Visit(queryExpression);

    private sealed class Visitor : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node) =>
            node.Method == Sqlite ? Expression.Call(Pg, Visit(node.Arguments[1]), Visit(node.Arguments[2]))
            : node.Method == Like2 ? Expression.Call(ILike2, node.Arguments.Select(a => Visit(a)!))
            : node.Method == Like3 ? Expression.Call(ILike3, node.Arguments.Select(a => Visit(a)!))
            : base.VisitMethodCall(node);
    }
}

/// <summary>Hands out Postgres contexts as the <see cref="IDbContextFactory{TContext}"/> of <see cref="ReleaseDbContext"/> every service already takes.</summary>
public sealed class PostgresContextFactory(DbContextOptions<PostgresReleaseDbContext> options) : IDbContextFactory<ReleaseDbContext>
{
    public ReleaseDbContext CreateDbContext() => new PostgresReleaseDbContext(options);
    public Task<ReleaseDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
}

/// <summary>A feature that is still written for SQLite only (REOS-198 lists them): answered as 501 <c>NotSupportedOnProvider</c> by the API's exception handler, never a 500 and never silent.</summary>
public sealed class ProviderNotSupportedException(string feature, string provider = "Postgres")
    : NotSupportedException($"{feature} is not available on {provider} yet (REOS-198 step 1 covers the app seam; this feature is still SQLite-only)")
{
    public const string Guard = "NotSupportedOnProvider";
}
