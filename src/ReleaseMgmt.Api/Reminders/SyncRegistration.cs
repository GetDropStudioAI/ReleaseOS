using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Comms;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.Microsoft365;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Secrets;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Api.Reminders;

public static class SyncRegistration
{
    /// <summary>
    /// REOS-39/40/41: the ITSM sync engine. Registers the Data Protection key ring and credential store, the SSRF-guarded HTTP client for the read
    /// connectors, the poller and watchdog (hosted), and the Connectors service. Needs TimeProvider, IAlertSink and the DbContext factory registered first;
    /// SyncAlertWriter is added here if AddNotificationScheduling has not already added it.
    /// Config: Sync:PollSeconds, Sync:WindowPollSeconds, Sync:TimeoutSeconds, Sync:MaxResponseBytes, Sync:BackoffBaseSeconds, Sync:WatchdogSeconds, Sync:StartDelaySeconds,
    /// Sync:Enabled, Sync:AllowPrivateTargets, Sync:AllowedHosts (outside Development default *.atlassian.net, *.service-now.com on 443), Sync:Nat64Prefixes, Sync:WindowToleranceMinutes, Sync:Credentials:Directory (default: "secrets" beside the database),
    /// DataProtection:KeysDirectory (default: "keys" beside the database; back it up, D12), Connectors:{Jira|ServiceNow}:BaseUrl, Connectors:ServiceNow:TokenPath.
    /// </summary>
    public static IServiceCollection AddSyncEngine(this IServiceCollection services, IConfiguration config, bool isDevelopment)
    {
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(config["Db:Path"] ?? "data/releasemgmt.db"))!;
        var options = SyncOptions.From(config, Path.Combine(dbDir, "secrets"), isDevelopment);   // REOS-75: outside Development the host list defaults to Atlassian Cloud and ServiceNow
        services.AddSingleton(options);
        services.TryAddSingleton(OutboundAddressPolicy.From(config));   // REOS-77: Sync:Nat64Prefixes, validated now (a bad value stops the start)
        services.AddSingleton<IWebhookUrlVault, DataProtectionWebhookUrlVault>();   // REOS-73: webhook addresses encrypted at rest (Q-053e)

        services.AddDataProtection().SetApplicationName("ReleaseMgmt")
            .PersistKeysToFileSystem(new DirectoryInfo(config["DataProtection:KeysDirectory"] ?? Path.Combine(dbDir, "keys")));
        services.AddTenantSecrets(config);   // REOS-202: per-tenant envelope encryption for the credential files below (Secrets:Kms:Provider, default Local)

        services.AddHttpClient(ConnectorHttp.ClientName)
            .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan)   // ConnectorHttp bounds every call itself (Sync:TimeoutSeconds)
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,                       // a redirect is a second, unchecked destination
                UseProxy = false,                                // the connect callback below is the SSRF check, and a proxy would bypass it
                ConnectTimeout = options.Timeout,
                ConnectCallback = async (ctx, ct) =>
                {
                    // Resolve and vet here, at connect time, so the address that is checked is the address that is used.
                    var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                    var policy = sp.GetRequiredService<OutboundAddressPolicy>();
                    var ok = addrs.Where(a => options.AllowPrivateTargets || !policy.IsBlocked(a)).ToArray();
                    if (ok.Length == 0) throw new HttpRequestException("The connector host resolves only to blocked addresses");
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try { await socket.ConnectAsync(ok, ctx.DnsEndPoint.Port, ct); return new NetworkStream(socket, ownsSocket: true); }
                    catch { socket.Dispose(); throw; }
                },
            });

        services.TryAddSingleton<SyncAlertWriter>();
        services.AddSingleton<ICredentialStore, DataProtectionCredentialStore>();
        services.AddSingleton<IConnectorFactory>(sp => new ConnectorFactory(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ICredentialStore>(), options,
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<OutboundAddressPolicy>().IsBlocked));
        services.AddSingleton<SyncCycleWriter>();
        // REOS-168 (D61): Jira write-back (opt-in, approval by default), its OAuth 3LO client, the worker that sends it, and the inbound push of issue statuses.
        services.AddSingleton<JiraOAuth>();
        services.AddSingleton<IJiraWriterFactory>(sp => new JiraWriterFactory(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ICredentialStore>(), options, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<JiraOAuth>(), sp.GetRequiredService<OutboundAddressPolicy>().IsBlocked));
        services.AddSingleton<JiraWritebackService>();
        services.AddHostedService<JiraWritebackWorker>();
        // REOS-201: on the durable queue with Jobs:Queue:Jira / Jobs:Queue:ServiceNow (default off: the loops run and the schedules list nothing)
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sync.WritebackPass>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sync.JiraWritebackJobHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<ReleaseMgmt.Infrastructure.Sync.JiraWritebackJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<ReleaseMgmt.Infrastructure.Sync.JiraWritebackJobHandler>());
        services.AddSingleton<JiraInboundSync>();
        // REOS-169 (D61, D64): ServiceNow write-back (opt-in, approval by default, an explicit change model), its OAuth client-credentials writer, the worker, and the CAB approval read back as a gate input.
        services.AddSingleton<IServiceNowWriterFactory>(sp => new ServiceNowWriterFactory(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ICredentialStore>(), options, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<OutboundAddressPolicy>().IsBlocked));
        services.AddSingleton<ServiceNowWritebackService>();
        services.AddHostedService<ServiceNowWritebackWorker>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sync.ServiceNowWritebackJobHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<ReleaseMgmt.Infrastructure.Sync.ServiceNowWritebackJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<ReleaseMgmt.Infrastructure.Sync.ServiceNowWritebackJobHandler>());
        // REOS-172 (D61): Microsoft 365 write-back (Outlook calendar events and Teams posts), opt-in with approval by default, delegated Entra permissions, secrets in the per-tenant store. The pass runs in the
        // in-process worker, or on the durable queue with Jobs:Queue:Microsoft365 (the worker then does not start).
        services.AddSingleton<Microsoft365OAuth>();
        services.AddSingleton<IGraphClientFactory, GraphClientFactory>();
        services.AddSingleton<Microsoft365Planner>();
        services.AddSingleton<Microsoft365Service>();
        services.AddSingleton<Microsoft365Pass>();
        services.AddSingleton<Microsoft365PassHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<Microsoft365PassHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<Microsoft365PassHandler>());
        services.AddHostedService<Microsoft365Worker>();
        // REOS-170 (D61): the GitHub App, read-only. The REST client uses the same SSRF-guarded HTTP client as the connectors; its host (api.github.com by default) is on its own list, GitHub:AllowedHosts.
        var gh = GitHubOptions.From(config);
        if (ConnectorUrlPolicy.Validate(gh.ApiBase.ToString(), isDevelopment, options.AllowPrivateTargets, gh.AllowedHosts, null, new UrlLabels("GitHub:ApiBaseUrl", "https://api.github.com", "GitHub:AllowedHosts", "Sync:AllowPrivateTargets")) is { } ghProblem)
            throw new InvalidOperationException(ghProblem);
        services.AddSingleton(gh);
        services.AddSingleton<IGitHubAppCredentials, DataProtectionGitHubAppCredentials>();
        services.AddSingleton<IGitHubApi>(sp => new GitHubRestApi(sp.GetRequiredService<IHttpClientFactory>(), gh, sp.GetRequiredService<IGitHubAppCredentials>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<GitHubAppService>();
        services.AddSingleton<GitHubEventSync>();
        // REOS-200: per-tenant single sign-on (OIDC and SAML) and SCIM. The identity provider is reached through the same SSRF-guarded client; secrets are Data Protection files, never rows.
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.ITenantSsoCredentials, ReleaseMgmt.Infrastructure.Sso.DataProtectionTenantSsoCredentials>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.ISsoHttp, ReleaseMgmt.Infrastructure.Sso.ConnectorSsoHttp>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.OidcTenantFlow>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.SamlResponseValidator>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.IAssertionReplayStore, ReleaseMgmt.Infrastructure.Sso.DbAssertionReplayStore>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.SsoAlerts>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.SsoIdentityResolver>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.TenantSsoService>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.ScimService>();
        services.AddSingleton<SyncPollerService>();
        services.AddHostedService(sp => sp.GetRequiredService<SyncPollerService>());
        services.AddSingleton<SyncWatchdogService>();
        services.AddHostedService(sp => sp.GetRequiredService<SyncWatchdogService>());
        // REOS-201 (group A): the poller and the watchdog on the durable queue with Jobs:Queue:SyncPoller / Jobs:Queue:SyncWatchdog (off by default; the loops then do not run)
        services.AddSingleton<SyncPollJobHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<SyncPollJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<SyncPollJobHandler>());
        services.AddSingleton<SyncWatchdogJobHandler>();
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<SyncWatchdogJobHandler>());
        services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<SyncWatchdogJobHandler>());
        services.AddSingleton(sp => new ConnectorService(sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<ReleaseMgmt.Infrastructure.Persistence.ReleaseDbContext>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ICredentialStore>(), sp.GetRequiredService<IConnectorFactory>(), sp.GetRequiredService<SyncAlertWriter>(),
            options, sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<OutboundAddressPolicy>().IsBlocked, sp.GetService<ReleaseMgmt.Domain.Services.IRealtimePublisher>()));
        return services;
    }
}
