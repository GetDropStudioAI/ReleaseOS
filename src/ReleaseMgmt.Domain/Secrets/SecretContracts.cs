using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Secrets;

// Per-tenant secrets (REOS-202, docs/TENANT_SECRETS_DESIGN.md): envelope encryption. A tenant has data keys (DEK) stored only wrapped by a KMS-held key-encryption key (KEK);
// the secrets themselves are files in envelope form (AES-256-GCM, AAD = tenant|secretName). Nothing here ever carries a secret value in a message or a log.

/// <summary>The KMS the key-encryption keys live in (<c>Secrets:Kms:Provider</c>). The values are the ones <c>TenantKeys.ProviderKind</c> allows.</summary>
public static class KmsKinds
{
    public const string Local = "Local", Aws = "Aws", Azure = "Azure", Gcp = "Gcp";
    public static readonly string[] All = [Local, Aws, Azure, Gcp];
}

/// <summary>The encryption context every wrap and unwrap carries: a wrapped key unwraps only under its own tenant.</summary>
public sealed record KmsContext(string TenantId);

/// <summary>A key-encryption key as the provider knows it: a non-secret reference (ARN, key URL, purpose) and its current version.</summary>
public sealed record KmsKey(string KeyRef, int KekVersion);

/// <summary>A data key wrapped by the KEK, and the key reference and version that wrapped it.</summary>
public sealed record KmsWrapped(byte[] Wrapped, string KeyRef, int KekVersion);

public enum KmsErrorKind
{
    /// <summary>The provider refused: the encryption context names another tenant, or the caller may not use the key.</summary>
    Denied,
    /// <summary>The KEK was destroyed (crypto-shredding) or is scheduled for deletion.</summary>
    KeyDestroyed,
    /// <summary>The KEK cannot be reached or read now (key ring changed, throttled, network, key disabled or missing); retrying or restoring may help.</summary>
    Unavailable,
    /// <summary>The configuration names a provider with no client registered.</summary>
    NotConfigured,
}

/// <summary>A KMS failure, mapped from the provider's own error. The message never holds key material or a secret.</summary>
public sealed class KmsException(KmsErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public KmsErrorKind Kind { get; } = kind;
}

/// <summary>
/// The key-encryption-key service. Implementations: Local (default; the Data Protection key ring protects per-tenant KEK files), AWS KMS, Azure Key Vault, Google Cloud KMS
/// (the three written against thin client interfaces, no cloud SDK). The wrapped bytes identify the KEK version that made them, so an unwrap needs no version argument.
/// </summary>
public interface IKmsProvider
{
    string Kind { get; }
    /// <summary>The tenant's KEK, creating it when it does not exist (idempotent).</summary>
    Task<KmsKey> CreateKekAsync(string tenantId, CancellationToken ct = default);
    Task<KmsWrapped> WrapAsync(string keyRef, ReadOnlyMemory<byte> plaintextDataKey, KmsContext context, CancellationToken ct = default);
    /// <summary>Throws <see cref="KmsException"/> (Denied when the context is another tenant's, KeyDestroyed after <see cref="DestroyKekAsync"/>).</summary>
    Task<byte[]> UnwrapAsync(string keyRef, ReadOnlyMemory<byte> wrapped, KmsContext context, CancellationToken ct = default);
    /// <summary>A new KEK version; older versions keep unwrapping what they wrapped. Returns the new version.</summary>
    Task<int> RotateKekAsync(string keyRef, CancellationToken ct = default);
    /// <summary>Irreversible: after this nothing wrapped by the KEK can be unwrapped. Idempotent.</summary>
    Task DestroyKekAsync(string keyRef, CancellationToken ct = default);
}

/// <summary>A secret does not belong to the tenant asking (header, AAD or key lookup). Logged <c>Denied</c>. The message never holds the secret.</summary>
public sealed class SecretTenantMismatchException(string message) : Exception(message);

/// <summary>The tenant's keys were destroyed (crypto-shredding): its secrets are unrecoverable.</summary>
public sealed class TenantKeyDestroyedException(string tenantId) : Exception($"The keys of tenant '{tenantId}' were destroyed; its secrets are unrecoverable and must be entered again")
{
    public string TenantId { get; } = tenantId;
}

public enum SecretUnreadableReason
{
    /// <summary>The Data Protection key ring (or the KMS) cannot unwrap the tenant key: the ring changed, or the KMS is unreachable.</summary>
    KeyRingChanged,
    KeyDestroyed,
    /// <summary>The stored value is not an envelope or a legacy blob this build can parse.</summary>
    Corrupt,
}

/// <summary>A stored secret cannot be read. The message is readable and never holds the secret.</summary>
public sealed class SecretUnreadableException(SecretUnreadableReason reason, string message, Exception? inner = null) : Exception(message, inner)
{
    public SecretUnreadableReason Reason { get; } = reason;
}

public static class SecretOperations
{
    public const string Read = "Read", Write = "Write", Delete = "Delete", Rewrap = "Rewrap", Rotate = "Rotate", Shred = "Shred", Migrate = "Migrate";
}

public static class SecretOutcomes
{
    public const string Ok = "Ok", Denied = "Denied", Failed = "Failed";
}

/// <summary>The guards <see cref="ITenantKeyService"/> returns as 422 <c>{guard, message}</c>.</summary>
public static class SecretGuards
{
    public const string SlugMismatch = "SlugMismatch";
    public const string ReasonRequired = "ReasonRequired";
    public const string ActorRequired = "ActorRequired";
    public const string NothingToShred = "NothingToShred";
    public const string TenantKeyDestroyed = "TenantKeyDestroyed";
    public const string UnknownTenant = "UnknownTenant";
    public const string KmsFailed = "KmsFailed";
}

/// <summary>A tenant key row as the API may show it: never the wrapped key.</summary>
public sealed record TenantKeyInfo(string Id, string TenantId, int KeyVersion, string ProviderKind, string KmsKeyRef, int KekVersion, string Status,
    DateTime CreatedAt, DateTime? RewrappedAt, DateTime? RetiredAt, DateTime? DestroyedAt, string? DestroyReason, int Version);

public sealed record RewrapSummary(int Tenants, int KeysRewrapped, int KekVersion);

public sealed record ShredResult(string TenantId, int KeysDestroyed, DateTime DestroyedAt);

/// <summary>Key lifecycle for a tenant (CLAUDE.md rule 3: one audit row per write in the same transaction, Version stamped, time from the injected clock).</summary>
public interface ITenantKeyService
{
    /// <summary>The tenant's Active key, created (and its KEK) on first use.</summary>
    Task<TenantKeyInfo> EnsureKeyAsync(string tenantId, Actor? actor = null, CancellationToken ct = default);
    /// <summary>A new data key (new KeyVersion); the old one is Retired and still decrypts. <paramref name="ifMatch"/> is the Active key row's Version (409 when it moved).</summary>
    Task<ServiceResult<TenantKeyInfo>> RotateDataKeyAsync(string tenantId, Actor? actor = null, int? ifMatch = null, CancellationToken ct = default);
    /// <summary>KEK rotation: a new KEK version, every non-destroyed data key of the tenant re-wrapped; no secret is re-encrypted and readers are never blocked.</summary>
    Task<ServiceResult<RewrapSummary>> RewrapAsync(string tenantId, Actor? actor = null, CancellationToken ct = default);
    /// <summary>The same for every tenant that holds keys (the scheduled or on-demand rotation).</summary>
    Task<ServiceResult<RewrapSummary>> RewrapAllAsync(Actor? actor = null, CancellationToken ct = default);
    /// <summary>Crypto-shredding: irreversible. Needs the tenant's slug typed back, a reason, and a person.</summary>
    Task<ServiceResult<ShredResult>> ShredAsync(string tenantId, string confirmSlug, string reason, Actor actor, CancellationToken ct = default);
    Task<IReadOnlyList<TenantKeyInfo>> ListKeysAsync(string tenantId, CancellationToken ct = default);
}

/// <summary>Seals and opens secrets in envelope form for a tenant. Stores call it; they never see a key.</summary>
public interface ISecretEnvelope
{
    /// <summary>The text written to the secret's file: <c>REOSENV1.</c> + base64url JSON.</summary>
    Task<string> SealAsync(string tenantId, string secretName, ReadOnlyMemory<byte> plaintext, CancellationToken ct = default);
    /// <summary>Throws <see cref="SecretTenantMismatchException"/>, <see cref="TenantKeyDestroyedException"/> or <see cref="SecretUnreadableException"/>. <paramref name="logRead"/> false for a call that does not hand the secret on (a kind listing).</summary>
    Task<byte[]> OpenAsync(string tenantId, string secretName, string envelope, bool logRead = true, CancellationToken ct = default);
    /// <summary>Appends one SecretAccessLog row (names only), for operations the stores perform themselves (Delete, Migrate).</summary>
    Task RecordAsync(string tenantId, string secretName, string operation, string outcome, CancellationToken ct = default);
}

/// <summary>The tenant secrets are kept for: <c>TenantScope.Current</c>, else the current workspace's tenant, else <c>default</c> (host-wide work).</summary>
public interface ISecretTenantResolver
{
    Task<string> ResolveAsync(CancellationToken ct = default);
}
