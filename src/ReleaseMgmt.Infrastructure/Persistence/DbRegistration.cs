using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ReleaseMgmt.Infrastructure.Persistence;

public static class DbRegistration
{
    /// <summary>SQLite, as before REOS-198.</summary>
    public static IServiceCollection AddReleaseMgmtDb(this IServiceCollection services, string connectionString) =>
        services.AddReleaseMgmtDb(new DbSettings(DbProvider.Sqlite, connectionString));

    /// <summary>The provider switch (<c>Db:Provider</c>, see <see cref="DbSettings"/>): SQLite with its per-connection PRAGMAs (D2), or Npgsql with the Glob seam and the 0/1 boolean convention.</summary>
    public static IServiceCollection AddReleaseMgmtDb(this IServiceCollection services, DbSettings settings)
    {
        services.AddSingleton(settings);
        if (settings.IsPostgres)
        {
            var options = new DbContextOptionsBuilder<PostgresReleaseDbContext>().UseNpgsql(settings.ConnectionString).AddInterceptors(PgGlobRewriter.Instance).Options;
            return services.AddSingleton<IDbContextFactory<ReleaseDbContext>>(new PostgresContextFactory(options));
        }
        return services
            .AddSingleton<SqliteConnectionInterceptor>()
            .AddDbContextFactory<ReleaseDbContext>((sp, o) => o
                .UseSqlite(settings.ConnectionString)
                .AddInterceptors(sp.GetRequiredService<SqliteConnectionInterceptor>()));
    }
}
