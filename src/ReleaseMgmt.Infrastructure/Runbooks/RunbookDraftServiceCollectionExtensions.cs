using Microsoft.Extensions.DependencyInjection;

namespace ReleaseMgmt.Infrastructure.Runbooks;

public static class RunbookDraftServiceCollectionExtensions
{
    /// <summary>REOS-191: registers the runbook and rollback drafts, the apply step and rehearsal tracking. Needs the AI platform (<c>AddAiPlatform</c>) and the database context factory.</summary>
    public static IServiceCollection AddRunbookDrafts(this IServiceCollection services)
    {
        services.AddSingleton<RunbookDraftFactReader>();
        services.AddSingleton<RunbookDraftService>();
        services.AddSingleton<RunbookDraftApplyService>();
        services.AddSingleton<RunbookAssurance>();
        return services;
    }
}
