using Microsoft.Extensions.DependencyInjection;

namespace ReleaseMgmt.Infrastructure.Drafts;

public static class DraftServiceCollectionExtensions
{
    /// <summary>REOS-188: registers the release-notes and stakeholder-message drafts. Needs the AI platform (<c>AddAiPlatform</c>) and the database context factory. An <c>IReleaseManifestSource</c> registered later (a GitHub connector) is picked up without a change here.</summary>
    public static IServiceCollection AddReleaseDrafts(this IServiceCollection services)
    {
        services.AddSingleton<DraftFactReader>();
        services.AddSingleton<PirFactReader>();   // REOS-192
        services.AddSingleton<PirClusterService>();
        services.AddSingleton<ReleaseDraftService>();
        return services;
    }
}
