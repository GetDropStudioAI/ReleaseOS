using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Api.Reminders;
using ReleaseMgmt.Infrastructure.Webhooks;

namespace ReleaseMgmt.Api.Webhooks;

public static class WebhookRegistration
{
    /// <summary>
    /// REOS-164: outbound webhooks (subscriptions, signing secrets, the SSRF-guarded sender, the delivery processor and its worker). Needs the DbContext factory, TimeProvider, Data Protection, the sync options, the webhook URL vault
    /// and the alert writer registered first (<c>AddSyncEngine</c>, <c>AddNotificationScheduling</c>). A test replaces <see cref="IWebhookSender"/> with a fake.
    /// </summary>
    public static IServiceCollection AddOutboundWebhooks(this IServiceCollection services, IConfiguration config, bool isDevelopment)
    {
        var options = WebhookOutOptions.From(config, isDevelopment);
        services.AddSingleton(options);
        services.TryAddSingleton(OutboundAddressPolicy.From(config));
        services.TryAddSingleton<IOutboundAddressGuard, OutboundAddressGuard>();
        services.TryAddSingleton<IWebhookSigningSecrets, DataProtectionWebhookSecrets>();
        services.AddHttpClient(OutboundWebhookSender.ClientName)
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,                       // a redirect is a second, unchecked destination
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                ConnectCallback = async (ctx, ct) =>
                {
                    // Resolve and vet here, at connect time, so the address that is checked is the address that is used.
                    var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                    var policy = sp.GetRequiredService<OutboundAddressPolicy>();
                    var ok = addrs.Where(a => options.AllowPrivateTargets || !policy.IsBlocked(a)).ToArray();
                    if (ok.Length == 0) throw new HttpRequestException("The webhook target resolves only to blocked addresses");
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try { await socket.ConnectAsync(ok, ctx.DnsEndPoint.Port, ct); return new NetworkStream(socket, ownsSocket: true); }
                    catch { socket.Dispose(); throw; }
                },
            });
        services.TryAddSingleton<IWebhookSender, OutboundWebhookSender>();
        services.AddSingleton<WebhookSubscriptionService>();
        services.AddSingleton<WebhookDeliveryProcessor>();
        services.AddHostedService<WebhookDeliveryWorker>();
        // REOS-201: on the durable queue (default off: the loop runs and the schedules list nothing)
        services.AddSingleton<WebhookSendJobHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<WebhookSendJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<WebhookSendJobHandler>());
        services.AddSingleton<WebhookOutPruneJobHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<WebhookOutPruneJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<WebhookOutPruneJobHandler>());
        return services;
    }

    /// <summary>
    /// REOS-166: the inbound webhook receiver (endpoints, Data Protection secrets, the receiver, its limiter and the retention worker). Needs the DbContext factory, TimeProvider, Data Protection, the sync options, the alert writer and
    /// <c>DeploymentService</c> registered first. A test can replace <see cref="IInboundWebhookSecrets"/>.
    /// </summary>
    public static IServiceCollection AddInboundWebhooks(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(InboundWebhookOptions.From(config));
        services.TryAddSingleton<IInboundWebhookSecrets, DataProtectionInboundSecrets>();
        services.AddSingleton<InboundLimiter>();
        services.AddSingleton<InboundWebhookService>();
        services.AddSingleton<InboundWebhookReceiver>();
        services.AddHostedService<InboundWebhookWorker>();
        // REOS-201: on the durable queue (default off: the loop runs and the schedules list nothing)
        services.AddSingleton<InboundPruneJobHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<InboundPruneJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<InboundPruneJobHandler>());
        return services;
    }
}
