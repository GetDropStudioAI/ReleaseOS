using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Offboarding;
using ReleaseMgmt.Infrastructure.Residency;

namespace ReleaseMgmt.Api.Offboarding;

public static class OffboardingRegistration
{
    /// <summary>
    /// REOS-205: tenant export, deletion and offboarding (docs/OFFBOARDING.md). <c>Offboarding:*</c> and <c>Retention:AuditYears</c> (every key has a default that works untouched; <c>Offboarding:Enabled</c> is off, so a host that
    /// never sets it runs none of this and the endpoints refuse), the service, and the three queue handlers (export, deletion, hourly maintenance). The queue's worker starts when <c>Offboarding:Enabled</c> is on. A bad value stops the start naming the key.
    /// </summary>
    public static IServiceCollection AddOffboarding(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(OffboardingOptions.From(config));
        services.TryAddSingleton(_ => ResidencyPolicy.From(config));
        services.AddSingleton<OffboardingService>();
        services.AddSingleton<TenantExportHandler>();
        services.AddSingleton<TenantDeleteHandler>();
        services.AddSingleton<OffboardingMaintenanceHandler>();
        services.AddSingleton<IJobHandler>(sp => sp.GetRequiredService<TenantExportHandler>());
        services.AddSingleton<IJobHandler>(sp => sp.GetRequiredService<TenantDeleteHandler>());
        services.AddSingleton<IJobHandler>(sp => sp.GetRequiredService<OffboardingMaintenanceHandler>());
        services.AddSingleton<IJobScheduleSource>(sp => sp.GetRequiredService<OffboardingMaintenanceHandler>());
        return services;
    }
}
