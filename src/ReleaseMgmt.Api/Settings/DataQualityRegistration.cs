using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Settings;

namespace ReleaseMgmt.Api.Settings;

public static class DataQualityRegistration
{
    /// <summary>
    /// REOS-218: the rules' thresholds (<c>Sync:StaleAfterMinutes</c>, <c>DataQuality:WebhookQuietDays</c>, <c>QuietBusinessDays</c>, <c>DeploymentLookbackDays</c>, <c>MuteDefaultDays</c>, <c>MuteMaxDays</c>), the mutes file
    /// (<c>DataQuality:MutesPath</c>, default beside the database) and the service. Safe to call twice.
    /// </summary>
    public static IServiceCollection AddDataQuality(this IServiceCollection services, IConfiguration config)
    {
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(config["Db:Path"] ?? "data/releasemgmt.db"))!;
        var path = config["DataQuality:MutesPath"] is { Length: > 0 } p ? p : DataQualityMuteStore.DefaultPath(dbDir);
        services.TryAddSingleton(new DataQualityOptions(
            StaleMinutes: Math.Max(1, config.GetValue("Sync:StaleAfterMinutes", 15)),
            FailureThreshold: ReleaseMgmt.Api.Sync.SyncHealthService.FailureThreshold,
            WebhookQuietDays: Math.Max(1, config.GetValue("DataQuality:WebhookQuietDays", 7)),
            QuietBusinessDays: Math.Max(1, config.GetValue("DataQuality:QuietBusinessDays", 5)),
            DeploymentLookbackDays: Math.Max(1, config.GetValue("DataQuality:DeploymentLookbackDays", 30)),
            MuteDefaultDays: Math.Max(1, config.GetValue("DataQuality:MuteDefaultDays", 14)),
            MuteMaxDays: Math.Max(1, config.GetValue("DataQuality:MuteMaxDays", 90))));
        services.TryAddSingleton(sp => new DataQualityMuteStore(path, sp.GetRequiredService<ILogger<DataQualityMuteStore>>()));
        services.TryAddSingleton<DataQualityService>();
        return services;
    }
}
