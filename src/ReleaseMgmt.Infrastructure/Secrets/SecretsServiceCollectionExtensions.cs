using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Secrets;

public static class SecretsServiceCollectionExtensions
{
    /// <summary>
    /// REOS-202: per-tenant envelope encryption for the credential files. Needs Data Protection, <c>TimeProvider</c>, the <c>ReleaseDbContext</c> factory and (for the Sync/AI stores) their options from the host;
    /// idempotent (called by both the sync engine and the AI platform). Config: <c>Secrets:Kms:Provider</c> = Local (default) | Aws | Azure | Gcp. A cloud provider needs its client
    /// (<see cref="IAwsKmsClient"/>, <see cref="IAzureKeyVaultClient"/> or <see cref="IGcpKmsClient"/>) registered by the host, otherwise start-up fails with a message that says so.
    /// </summary>
    public static IServiceCollection AddTenantSecrets(this IServiceCollection services, IConfiguration config)
    {
        var o = SecretOptions.From(config);   // an unknown provider name stops the start here
        services.TryAddSingleton(o);
        services.TryAddSingleton<SyncAlertWriter>();
        services.TryAddSingleton<SecretAccessRecorder>();
        services.TryAddSingleton<ISecretTenantResolver, SecretTenantResolver>();
        services.TryAddSingleton<IKmsProvider>(sp => CreateProvider(sp, o));
        services.TryAddSingleton<TenantKeyService>();
        services.TryAddSingleton<ITenantKeyService>(sp => sp.GetRequiredService<TenantKeyService>());
        services.TryAddSingleton<ITenantDataKeys>(sp => sp.GetRequiredService<TenantKeyService>());
        services.TryAddSingleton<ISecretEnvelope, SecretEnvelope>();
        services.TryAddSingleton<SecretFileStore>();
        services.TryAddSingleton<SecretMigrator>();
        services.TryAddSingleton<TenantSecretsAdminService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, KmsProviderCheck>());
        return services;
    }

    public static IKmsProvider CreateProvider(IServiceProvider sp, SecretOptions o) => o.Provider switch
    {
        KmsKinds.Local => new LocalKmsProvider(sp.GetRequiredService<IDataProtectionProvider>(), o),
        KmsKinds.Aws => new AwsKmsProvider(sp.GetService<IAwsKmsClient>() ?? throw Missing(o, nameof(IAwsKmsClient)), o),
        KmsKinds.Azure => new AzureKeyVaultProvider(sp.GetService<IAzureKeyVaultClient>() ?? throw Missing(o, nameof(IAzureKeyVaultClient)), o),
        KmsKinds.Gcp => new GcpKmsProvider(sp.GetService<IGcpKmsClient>() ?? throw Missing(o, nameof(IGcpKmsClient)), o),
        _ => throw new InvalidOperationException($"Secrets:Kms:Provider '{o.Provider}' is not supported"),
    };

    private static InvalidOperationException Missing(SecretOptions o, string client) =>
        new($"Secrets:Kms:Provider is {o.Provider}, but no {client} is registered. This build contains no cloud SDK: register an implementation of {client} (a thin adapter over the vendor SDK) in the host, or set Secrets:Kms:Provider to Local");

    /// <summary>Resolves the provider when the host starts, so a cloud provider without a client stops the start with its clear message instead of failing at the first secret.</summary>
    private sealed class KmsProviderCheck(IServiceProvider sp) : IHostedService
    {
        public Task StartAsync(CancellationToken ct) { _ = sp.GetRequiredService<IKmsProvider>(); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
