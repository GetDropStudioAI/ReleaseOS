using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.GitHub.Protection;

namespace ReleaseMgmt.Api.GitHubProtection;

public static class GitHubProtectionRegistration
{
    /// <summary>
    /// REOS-171: the GitHub deployment protection rule (docs/GITHUB_PROTECTION.md). Options, the GitHub client (a test replaces <see cref="IGitHubProtectionApi"/> with a recorded fake; no live call is ever made from a test), the credential
    /// store, the App and decision services, the receiver and the pass that answers held deployments. Everything stays off until a workspace turns on the <c>deployment-gate</c> module and connects and enables an App.
    /// Needs the DbContext factory, TimeProvider, the alert writer, the tenant secrets, the module gate and the inbound limiter registered first.
    /// </summary>
    public static IServiceCollection AddGitHubProtection(this IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(GitHubProtectionOptions.From(config));
        services.TryAddSingleton<IGitHubProtectionApi>(sp => new GitHubProtectionRestApi(sp.GetRequiredService<IHttpClientFactory>(), GitHubOptions.From(config), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IGitHubProtectionCredentials, SecretStoreGitHubProtectionCredentials>();
        services.AddSingleton<GitHubProtectionService>();
        services.AddSingleton<GitHubProtectionDecisionService>();
        services.AddSingleton<GitHubProtectionReceiver>();
        services.AddSingleton<GitHubProtectionPass>();
        services.AddHostedService<GitHubProtectionWorker>();
        // REOS-201: on the durable queue (default off: the loop runs and the schedules list nothing)
        services.AddSingleton<ReleaseMgmt.Infrastructure.GitHub.Protection.GitHubProtectionJobHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<ReleaseMgmt.Infrastructure.GitHub.Protection.GitHubProtectionJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<ReleaseMgmt.Infrastructure.GitHub.Protection.GitHubProtectionJobHandler>());
        return services;
    }
}
