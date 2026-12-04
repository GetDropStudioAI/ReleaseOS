using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Secrets;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>The data key of a tenant as the envelope needs it. Material is the plaintext key: it leaves this process never and is not printed (<c>ToString</c>).</summary>
public sealed record DataKey(string KeyId, int KeyVersion, byte[] Material)
{
    public override string ToString() => $"DataKey {{ KeyId = {KeyId}, KeyVersion = {KeyVersion}, Material = *** }}";
}

/// <summary>Where the envelope gets key material (implemented by <see cref="TenantKeyService"/>); not part of the API's surface.</summary>
public interface ITenantDataKeys
{
    /// <summary>The Active key, created on first use. Throws <see cref="TenantKeyDestroyedException"/> when the tenant was shredded.</summary>
    Task<DataKey> GetActiveAsync(string tenantId, CancellationToken ct = default);
    /// <summary>Any non-destroyed version (Retired keys still decrypt). Throws <see cref="SecretTenantMismatchException"/> for a version this tenant does not have, <see cref="TenantKeyDestroyedException"/>, <see cref="SecretUnreadableException"/>.</summary>
    Task<DataKey> GetAsync(string tenantId, int keyVersion, CancellationToken ct = default);
}

public sealed class SecretEnvelope(ITenantDataKeys keys, SecretAccessRecorder recorder, ILogger<SecretEnvelope> log) : ISecretEnvelope
{
    public async Task<string> SealAsync(string tenantId, string secretName, ReadOnlyMemory<byte> plaintext, CancellationToken ct = default)
    {
        await RefuseForeignAsync(tenantId, secretName, SecretOperations.Write, ct);
        DataKey? key = null;
        try
        {
            key = await keys.GetActiveAsync(tenantId, ct);
            var text = EnvelopeFormat.Seal(tenantId, key.KeyVersion, key.Material, secretName, plaintext.Span);
            await recorder.RecordAsync(tenantId, key.KeyId, secretName, SecretOperations.Write, SecretOutcomes.Ok, ct: ct);
            return text;
        }
        catch (Exception ex) when (ex is TenantKeyDestroyedException or SecretUnreadableException or SecretTenantMismatchException)
        {
            await recorder.RecordAsync(tenantId, key?.KeyId, secretName, SecretOperations.Write, ex is SecretTenantMismatchException ? SecretOutcomes.Denied : SecretOutcomes.Failed, ct: ct);
            throw;
        }
    }

    public async Task<byte[]> OpenAsync(string tenantId, string secretName, string envelope, bool logRead = true, CancellationToken ct = default)
    {
        var header = EnvelopeFormat.TryParse(envelope);
        if (header is null)
        {
            await recorder.RecordAsync(tenantId, null, secretName, SecretOperations.Read, SecretOutcomes.Failed, ct: ct);
            throw new SecretUnreadableException(SecretUnreadableReason.Corrupt, $"The stored {secretName} secret is not in a readable format; enter it again");
        }
        // 1. the header names the tenant the file was written for
        if (header.Tenant != tenantId) await DenyAsync(tenantId, null, secretName, $"The stored {secretName} secret was written for another tenant and is refused here", ct);
        // 2. the key lookup runs under the tenant's own scope: a request inside another tenant cannot reach this tenant's keys
        await RefuseForeignAsync(tenantId, secretName, SecretOperations.Read, ct);
        DataKey key;
        try { key = await keys.GetAsync(tenantId, header.KeyVersion, ct); }
        catch (Exception ex) when (ex is TenantKeyDestroyedException or SecretUnreadableException or SecretTenantMismatchException)
        {
            await recorder.RecordAsync(tenantId, null, secretName, SecretOperations.Read, ex is SecretTenantMismatchException ? SecretOutcomes.Denied : SecretOutcomes.Failed, ct: ct);
            throw;
        }
        // 3. the AAD (tenant|secretName) is part of the authentication tag: a file copied to another tenant or secret fails, whatever its header says
        byte[] plain;
        try { plain = EnvelopeFormat.Open(header, key.Material, tenantId, secretName); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return await DenyAsync(tenantId, key.KeyId, secretName, $"The stored {secretName} secret failed authentication (it belongs to another tenant or secret, or was altered) and is refused", ct);
        }
        if (logRead) await recorder.RecordAsync(tenantId, key.KeyId, secretName, SecretOperations.Read, SecretOutcomes.Ok, ct: ct);
        return plain;
    }

    public Task RecordAsync(string tenantId, string secretName, string operation, string outcome, CancellationToken ct = default) =>
        recorder.RecordAsync(tenantId, null, secretName, operation, outcome, ct: ct);

    private async Task RefuseForeignAsync(string tenantId, string secretName, string operation, CancellationToken ct)
    {
        if (SecretScope.Foreign(tenantId) is { } ambient)
        {
            await recorder.RecordAsync(ambient, null, secretName, operation, SecretOutcomes.Denied, ct: ct);   // filed under the requester's tenant: it is the requester who crossed
            log.LogWarning("A request inside tenant {Ambient} asked for secret {Secret} of tenant {Tenant}; refused", ambient, secretName, tenantId);
            throw new SecretTenantMismatchException($"The {secretName} secret belongs to another tenant and is refused here");
        }
    }

    private async Task<byte[]> DenyAsync(string tenantId, string? keyId, string secretName, string message, CancellationToken ct)
    {
        await recorder.RecordAsync(tenantId, keyId, secretName, SecretOperations.Read, SecretOutcomes.Denied, ct: ct);
        throw new SecretTenantMismatchException(message);
    }
}
