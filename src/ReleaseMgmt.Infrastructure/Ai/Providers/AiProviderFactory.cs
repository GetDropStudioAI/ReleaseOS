using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Infrastructure.Settings;

namespace ReleaseMgmt.Infrastructure.Ai.Providers;

/// <summary>Builds the configured adapter. In this folder because only this folder may name an adapter.</summary>
public static class AiProviderFactory
{
    public static IAiProvider Create(IServiceProvider sp)
    {
        var o = sp.GetRequiredService<IOptionsMonitor<AiOptions>>();
        // REOS-212: the provider is chosen on every call (Ai:Provider in configuration wins, else the Runtime settings screen), so a change needs no restart. Both adapters are cheap; the HTTP one is built on first use.
        var config = sp.GetRequiredService<IConfiguration>();
        if (config["Ai:Provider"]?.Trim() == "fake") return new FakeAiClient();   // the deployment chose the test provider: nothing can switch it, and tests read it back as a FakeAiClient
        var anthropic = new Lazy<IAiProvider>(() =>
        {
            // No logging handler on this client: the framework's HttpClient logging can record headers, and one of them carries the key.
            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
            return new AnthropicAiClient(http, sp.GetRequiredService<IAiKeyStore>(), o, sp.GetRequiredService<TimeProvider>(),
                u => ReleaseMgmt.Infrastructure.Residency.ResidencyPolicy.From(config).EnsureEndpointAllowed(ReleaseMgmt.Infrastructure.Residency.EndpointServices.AiAnthropic, u));   // REOS-222
        });
        return new RuntimeAiProvider(anthropic, new FakeAiClient(), config, sp.GetService<RuntimeSettingsStore>());
    }
}
