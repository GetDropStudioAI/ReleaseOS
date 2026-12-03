using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Infrastructure.Settings;

namespace ReleaseMgmt.Infrastructure.Ai.Providers;

/// <summary>Where the provider in use was chosen. The deployment's <c>Ai:Provider</c> wins; then the administrator's choice on the Runtime settings screen; else the default.</summary>
public enum AiProviderSource { Deployment, Settings, Default }

/// <summary>
/// REOS-212: the provider in use, read on every call, so choosing a provider on the Runtime settings screen needs no restart. A value of <c>Ai:Provider</c> in configuration or the environment still wins
/// (the deployment decided); the screen then shows it read-only. It delegates to the adapter; it adds no rule, and the governed client stays the only way to it.
/// </summary>
public sealed class RuntimeAiProvider(Lazy<IAiProvider> anthropic, IAiProvider fake, IConfiguration config, RuntimeSettingsStore? store) : IAiProvider
{
    public const string Default = "anthropic";
    public static readonly string[] Known = ["anthropic", "fake"];

    public static (string Name, AiProviderSource Source) Resolve(IConfiguration config, RuntimeSettingsStore? store)
    {
        if (config[$"{AiOptions.Section}:Provider"] is { } d && !string.IsNullOrWhiteSpace(d)) return (d.Trim(), AiProviderSource.Deployment);
        if (store?.Current.AiProvider is { } s && Known.Contains(s)) return (s, AiProviderSource.Settings);
        return (Default, AiProviderSource.Default);
    }

    private IAiProvider Inner => Resolve(config, store).Name == "fake" ? fake : anthropic.Value;
    public string Name => Inner.Name;
    public bool RequiresKey => Inner.RequiresKey;
    public Task<AiProviderResponse> CompleteAsync(AiProviderRequest request, CancellationToken ct) => Inner.CompleteAsync(request, ct);
    public Task<IReadOnlyList<AiProviderResponse?>> CompleteBatchAsync(IReadOnlyList<AiProviderRequest> requests, CancellationToken ct) => Inner.CompleteBatchAsync(requests, ct);
}
