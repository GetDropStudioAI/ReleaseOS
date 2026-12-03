using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.Settings;

namespace ReleaseMgmt.Api.Settings;

public static class RuntimeSettingsRegistration
{
    /// <summary>
    /// REOS-212: the host settings file (<c>RuntimeSettings:Path</c>, default <c>runtime-settings.json</c> beside the database) and the service that changes it. Safe to call twice (the PDF export registration needs the store
    /// for its options, the screen needs the service). Needs ExportOptions, IAiKeyStore, AiConnectionTester, TimeProvider and the DbContext factory registered by the host.
    /// </summary>
    public static IServiceCollection AddRuntimeSettings(this IServiceCollection services, IConfiguration config, bool isDevelopment)
    {
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(config["Db:Path"] ?? "data/releasemgmt.db"))!;
        var path = config["RuntimeSettings:Path"] is { Length: > 0 } p ? p : RuntimeSettingsStore.DefaultPath(dbDir);
        services.TryAddSingleton(sp => new RuntimeSettingsStore(path, sp.GetRequiredService<ILogger<RuntimeSettingsStore>>()));
        services.TryAddSingleton(sp => ActivatorUtilities.CreateInstance<RuntimeSettingsService>(sp, isDevelopment));
        return services;
    }
}
