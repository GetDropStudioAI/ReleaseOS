using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.Provisioning;
using ReleaseMgmt.Infrastructure.Residency;

namespace ReleaseMgmt.Api.Offboarding;

public static class ProvisioningRegistration
{
    /// <summary>REOS-221: tenant provisioning with a region. <c>Provisioning:Enabled</c> is off by default (a self-hosted install has one tenant): the endpoints then refuse. Shares the residency policy singleton with offboarding.</summary>
    public static IServiceCollection AddProvisioning(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(ProvisioningOptions.From(config));
        services.TryAddSingleton(_ => ResidencyPolicy.From(config));
        services.AddSingleton<TenantProvisioningService>();
        return services;
    }
}
