using System.Buffers.Binary;
using System.Text;
using ReleaseMgmt.Domain.Secrets;

namespace ReleaseMgmt.Infrastructure.Secrets;

// The three cloud providers are written against thin client interfaces that mirror each service's Encrypt/Decrypt (or Wrap/Unwrap) call and its encryption-context semantics.
// There is no cloud SDK package and no live call in this repository: a real client (a few lines over the vendor SDK, registered as IAwsKmsClient, IAzureKeyVaultClient or
// IGcpKmsClient) is a human item (docs/TENANT_SECRETS_DESIGN.md, Built). Without one the provider's configuration key fails fast at start-up with a clear message.

public enum CloudKmsFailure { AccessDenied, ContextMismatch, KeyDisabled, KeyPendingDeletion, NotFound, Throttled, Unavailable }

/// <summary>What a client throws, in provider-neutral terms. The providers map it to <see cref="KmsException"/>.</summary>
public sealed class CloudKmsClientException(CloudKmsFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public CloudKmsFailure Failure { get; } = failure;
}

/// <summary>AWS KMS: <c>Encrypt</c>/<c>Decrypt</c> with an EncryptionContext (a decrypt with a different context fails), <c>RotateKeyOnDemand</c>, <c>ScheduleKeyDeletion</c>.</summary>
public interface IAwsKmsClient
{
    /// <summary>The key behind <paramref name="alias"/> (created when missing); returns its ARN.</summary>
    Task<string> CreateKeyAsync(string alias, CancellationToken ct);
    Task<byte[]> EncryptAsync(string keyId, byte[] plaintext, IReadOnlyDictionary<string, string> encryptionContext, CancellationToken ct);
    Task<byte[]> DecryptAsync(string keyId, byte[] ciphertext, IReadOnlyDictionary<string, string> encryptionContext, CancellationToken ct);
    Task<int> RotateKeyOnDemandAsync(string keyId, CancellationToken ct);
    Task ScheduleKeyDeletionAsync(string keyId, int pendingWindowDays, CancellationToken ct);
}

/// <summary>Azure Key Vault: <c>WrapKey</c>/<c>UnwrapKey</c> (no encryption context exists, so the provider binds the tenant inside the wrapped payload).</summary>
public interface IAzureKeyVaultClient
{
    /// <summary>The key named <paramref name="name"/> (created when missing); returns its key URL.</summary>
    Task<string> CreateKeyAsync(string name, CancellationToken ct);
    Task<byte[]> WrapKeyAsync(string keyId, byte[] plaintext, CancellationToken ct);
    Task<byte[]> UnwrapKeyAsync(string keyId, byte[] wrapped, CancellationToken ct);
    Task<int> RotateKeyAsync(string keyId, CancellationToken ct);
    Task DeleteKeyAsync(string keyId, CancellationToken ct);
}

/// <summary>Google Cloud KMS: <c>Encrypt</c>/<c>Decrypt</c> with additionalAuthenticatedData (a decrypt with other AAD fails), key versions, <c>DestroyCryptoKeyVersion</c>.</summary>
public interface IGcpKmsClient
{
    /// <summary>The crypto key named <paramref name="name"/> (created when missing); returns its resource name.</summary>
    Task<string> CreateCryptoKeyAsync(string name, CancellationToken ct);
    Task<byte[]> EncryptAsync(string keyName, byte[] plaintext, byte[] additionalAuthenticatedData, CancellationToken ct);
    Task<byte[]> DecryptAsync(string keyName, byte[] ciphertext, byte[] additionalAuthenticatedData, CancellationToken ct);
    Task<int> CreateKeyVersionAsync(string keyName, CancellationToken ct);
    Task DestroyAllKeyVersionsAsync(string keyName, CancellationToken ct);
}

/// <summary>The shared shape of the three: the wrapped bytes are <c>kekVersion (4 bytes) | provider ciphertext</c>, client failures map to <see cref="KmsException"/> with fixed messages (a provider error is never copied in).</summary>
public abstract class CloudKmsProviderBase(string kind, SecretOptions options) : IKmsProvider
{
    public string Kind => kind;

    protected abstract Task<string> CreateKeyAsync(string name, string tenantId, CancellationToken ct);
    protected abstract Task<byte[]> EncryptAsync(string keyRef, byte[] plaintext, string tenantId, CancellationToken ct);
    protected abstract Task<byte[]> DecryptAsync(string keyRef, byte[] ciphertext, string tenantId, CancellationToken ct);
    protected abstract Task<int> RotateAsync(string keyRef, CancellationToken ct);
    protected abstract Task DestroyAsync(string keyRef, CancellationToken ct);

    private async Task<T> Mapped<T>(Func<Task<T>> call, string what)
    {
        try { return await call(); }
        catch (CloudKmsClientException ex)
        {
            throw ex.Failure switch
            {
                CloudKmsFailure.AccessDenied or CloudKmsFailure.ContextMismatch => new KmsException(KmsErrorKind.Denied, $"{kind} KMS refused to {what}: access denied or the encryption context does not match", ex),
                CloudKmsFailure.KeyDisabled or CloudKmsFailure.KeyPendingDeletion => new KmsException(KmsErrorKind.KeyDestroyed, $"{kind} KMS key is disabled or scheduled for deletion; cannot {what}", ex),
                CloudKmsFailure.NotFound => new KmsException(KmsErrorKind.Unavailable, $"{kind} KMS key was not found; cannot {what}", ex),
                _ => new KmsException(KmsErrorKind.Unavailable, $"{kind} KMS is unavailable or throttled; cannot {what}; retry later", ex),
            };
        }
    }

    public async Task<KmsKey> CreateKekAsync(string tenantId, CancellationToken ct = default)
    {
        if (!SecretOptions.IsSafeId(tenantId)) throw new KmsException(KmsErrorKind.Denied, "The tenant id cannot name a key");
        var keyRef = await Mapped(() => CreateKeyAsync(options.KeyPrefix + tenantId, tenantId, ct), "create the key");
        return new KmsKey(keyRef, 1);
    }

    public async Task<KmsWrapped> WrapAsync(string keyRef, ReadOnlyMemory<byte> plaintextDataKey, KmsContext context, CancellationToken ct = default)
    {
        var ciphertext = await Mapped(() => EncryptAsync(keyRef, plaintextDataKey.ToArray(), context.TenantId, ct), "wrap the data key");
        var version = Math.Max(1, _versions.GetValueOrDefault(keyRef, 1));
        var blob = new byte[4 + ciphertext.Length];
        BinaryPrimitives.WriteInt32BigEndian(blob, version);
        ciphertext.CopyTo(blob, 4);
        return new KmsWrapped(blob, keyRef, version);
    }

    public async Task<byte[]> UnwrapAsync(string keyRef, ReadOnlyMemory<byte> wrapped, KmsContext context, CancellationToken ct = default)
    {
        if (wrapped.Length <= 4) throw new KmsException(KmsErrorKind.Denied, $"The wrapped key is not a {kind} wrapped key");
        return await Mapped(() => DecryptAsync(keyRef, wrapped[4..].ToArray(), context.TenantId, ct), "unwrap the data key");
    }

    // The version RotateKekAsync last reported in this process. After a restart a wrap reports 1; TenantKeyService records max(rotated version, wrap's) so the row is right (the version is metadata: the KMS picks the version itself).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _versions = new();

    public async Task<int> RotateKekAsync(string keyRef, CancellationToken ct = default)
    {
        var v = await Mapped(() => RotateAsync(keyRef, ct), "rotate the key");
        _versions[keyRef] = v;
        return v;
    }

    public Task DestroyKekAsync(string keyRef, CancellationToken ct = default) => Mapped(async () => { await DestroyAsync(keyRef, ct); return 0; }, "destroy the key");

    protected static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}

public sealed class AwsKmsProvider(IAwsKmsClient client, SecretOptions options) : CloudKmsProviderBase(KmsKinds.Aws, options)
{
    protected override Task<string> CreateKeyAsync(string name, string tenantId, CancellationToken ct) => client.CreateKeyAsync("alias/" + name, ct);
    protected override Task<byte[]> EncryptAsync(string keyRef, byte[] pt, string tenantId, CancellationToken ct) => client.EncryptAsync(keyRef, pt, new Dictionary<string, string> { ["tenant"] = tenantId }, ct);
    protected override Task<byte[]> DecryptAsync(string keyRef, byte[] ct_, string tenantId, CancellationToken ct) => client.DecryptAsync(keyRef, ct_, new Dictionary<string, string> { ["tenant"] = tenantId }, ct);
    protected override Task<int> RotateAsync(string keyRef, CancellationToken ct) => client.RotateKeyOnDemandAsync(keyRef, ct);
    protected override Task DestroyAsync(string keyRef, CancellationToken ct) => client.ScheduleKeyDeletionAsync(keyRef, 7, ct);   // 7 days is AWS's minimum; the key is disabled at once
}

public sealed class AzureKeyVaultProvider(IAzureKeyVaultClient client, SecretOptions options) : CloudKmsProviderBase(KmsKinds.Azure, options)
{
    // Key Vault has no encryption context: the tenant travels inside the wrapped payload (length-prefixed) and is checked after the unwrap.
    protected override Task<string> CreateKeyAsync(string name, string tenantId, CancellationToken ct) => client.CreateKeyAsync(name, ct);

    protected override Task<byte[]> EncryptAsync(string keyRef, byte[] pt, string tenantId, CancellationToken ct)
    {
        var t = Utf8(tenantId);
        var payload = new byte[2 + t.Length + pt.Length];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)t.Length);
        t.CopyTo(payload, 2); pt.CopyTo(payload, 2 + t.Length);
        return client.WrapKeyAsync(keyRef, payload, ct);
    }

    protected override async Task<byte[]> DecryptAsync(string keyRef, byte[] ct_, string tenantId, CancellationToken ct)
    {
        var payload = await client.UnwrapKeyAsync(keyRef, ct_, ct);
        if (payload.Length < 2) throw new CloudKmsClientException(CloudKmsFailure.ContextMismatch, "malformed payload");
        var n = BinaryPrimitives.ReadUInt16BigEndian(payload);
        if (payload.Length < 2 + n || !payload.AsSpan(2, n).SequenceEqual(Utf8(tenantId))) throw new CloudKmsClientException(CloudKmsFailure.ContextMismatch, "tenant binding does not match");
        return payload[(2 + n)..];
    }

    protected override Task<int> RotateAsync(string keyRef, CancellationToken ct) => client.RotateKeyAsync(keyRef, ct);
    protected override Task DestroyAsync(string keyRef, CancellationToken ct) => client.DeleteKeyAsync(keyRef, ct);
}

public sealed class GcpKmsProvider(IGcpKmsClient client, SecretOptions options) : CloudKmsProviderBase(KmsKinds.Gcp, options)
{
    protected override Task<string> CreateKeyAsync(string name, string tenantId, CancellationToken ct) => client.CreateCryptoKeyAsync(name, ct);
    protected override Task<byte[]> EncryptAsync(string keyRef, byte[] pt, string tenantId, CancellationToken ct) => client.EncryptAsync(keyRef, pt, Utf8(tenantId), ct);
    protected override Task<byte[]> DecryptAsync(string keyRef, byte[] ct_, string tenantId, CancellationToken ct) => client.DecryptAsync(keyRef, ct_, Utf8(tenantId), ct);
    protected override Task<int> RotateAsync(string keyRef, CancellationToken ct) => client.CreateKeyVersionAsync(keyRef, ct);
    protected override Task DestroyAsync(string keyRef, CancellationToken ct) => client.DestroyAllKeyVersionsAsync(keyRef, ct);
}
