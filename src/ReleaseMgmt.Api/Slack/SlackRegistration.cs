using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Slack;

namespace ReleaseMgmt.Api.Slack;

public static class SlackRegistration
{
    /// <summary>
    /// REOS-173: the Slack app (docs/SLACK.md). Options, the Web API client (a test replaces <see cref="ISlackWebApi"/> with a recorded fake; no live call is ever made from a test), the credential store, the connection and message services,
    /// the receiver and the runner. The queue's <c>slack.send</c> handler is registered always (a type new with the queue has no legacy loop), but the queue's worker starts only when <c>Jobs:Worker:Enabled</c> or <c>Slack:Enabled</c> says so.
    /// Needs the DbContext factory, TimeProvider, the alert writer, the job queue, the tenant secrets and the inbound limiter registered first.
    /// </summary>
    public static IServiceCollection AddSlackApp(this IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(SlackOptions.From(config));
        services.TryAddSingleton<ISlackWebApi, SlackWebApi>();
        services.TryAddSingleton<ISlackCredentials, SecretStoreSlackCredentials>();
        services.AddSingleton<SlackConnectionService>();
        services.AddSingleton<SlackMessageService>();
        services.AddSingleton<SlackSendHandler>();
        services.AddSingleton<IJobHandler>(sp => sp.GetRequiredService<SlackSendHandler>());
        services.AddSingleton<SlackActionRunner>();
        services.AddSingleton<SlackReceiver>();
        return services;
    }
}
