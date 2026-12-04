using System.Security.Cryptography;
using System.Text;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Infrastructure.Secrets;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>An in-memory stand-in for a cloud KMS with real AES-GCM and the semantics the providers rely on (an AAD or encryption context that must match, a key that can be pending deletion, a failure queue). Everything a client was asked is recorded.</summary>
internal sealed class FakeKms
{
    public const string ProviderMessage = "PROVIDER-ERROR-TEXT-do-not-copy";
    public List<string> Calls { get; } = [];
    public List<string> Contexts { get; } = [];
    public Queue<CloudKmsFailure> Fail { get; } = new();
    private readonly Dictionary<string, byte[]> _keys = [];
    private readonly HashSet<string> _dead = [];
    private int _version = 1;

    public string Create(string id) { lock (_keys) { Calls.Add("Create " + id); _keys.TryAdd(id, RandomNumberGenerator.GetBytes(32)); return id; } }

    private byte[] Key(string id)
    {
        if (Fail.TryDequeue(out var f)) throw new CloudKmsClientException(f, ProviderMessage);
        if (_dead.Contains(id)) throw new CloudKmsClientException(CloudKmsFailure.KeyPendingDeletion, ProviderMessage);
        return _keys.TryGetValue(id, out var k) ? k : throw new CloudKmsClientException(CloudKmsFailure.NotFound, ProviderMessage);
    }

    public byte[] Encrypt(string id, byte[] pt, byte[] aad)
    {
        lock (_keys)
        {
            Calls.Add("Encrypt " + id); Contexts.Add(Encoding.UTF8.GetString(aad));
            var nonce = RandomNumberGenerator.GetBytes(12); var ct = new byte[pt.Length]; var tag = new byte[16];
            using (var g = new AesGcm(Key(id), 16)) g.Encrypt(nonce, pt, ct, tag, aad);
            return [.. nonce, .. ct, .. tag];
        }
    }

    public byte[] Decrypt(string id, byte[] blob, byte[] aad)
    {
        lock (_keys)
        {
            Calls.Add("Decrypt " + id); Contexts.Add(Encoding.UTF8.GetString(aad));
            var pt = new byte[blob.Length - 28];
            try { using var g = new AesGcm(Key(id), 16); g.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(12, pt.Length), blob.AsSpan(blob.Length - 16), pt, aad); }
            catch (CryptographicException) { throw new CloudKmsClientException(CloudKmsFailure.ContextMismatch, ProviderMessage); }
            return pt;
        }
    }

    public int Rotate(string id) { lock (_keys) { Calls.Add("Rotate " + id); Key(id); return ++_version; } }
    public void Destroy(string id) { lock (_keys) { Calls.Add("Destroy " + id); if (Fail.TryDequeue(out var f)) throw new CloudKmsClientException(f, ProviderMessage); _dead.Add(id); } }
}

internal sealed class FakeAws(FakeKms k) : IAwsKmsClient
{
    public Task<string> CreateKeyAsync(string alias, CancellationToken ct) => Task.FromResult(k.Create("arn:aws:kms:test:key/" + alias.Replace("alias/", "")));
    public Task<byte[]> EncryptAsync(string keyId, byte[] pt, IReadOnlyDictionary<string, string> c, CancellationToken ct) => Task.FromResult(k.Encrypt(keyId, pt, Encoding.UTF8.GetBytes(string.Join(",", c.OrderBy(x => x.Key).Select(x => x.Key + "=" + x.Value)))));
    public Task<byte[]> DecryptAsync(string keyId, byte[] ct_, IReadOnlyDictionary<string, string> c, CancellationToken ct) => Task.FromResult(k.Decrypt(keyId, ct_, Encoding.UTF8.GetBytes(string.Join(",", c.OrderBy(x => x.Key).Select(x => x.Key + "=" + x.Value)))));
    public Task<int> RotateKeyOnDemandAsync(string keyId, CancellationToken ct) => Task.FromResult(k.Rotate(keyId));
    public Task ScheduleKeyDeletionAsync(string keyId, int days, CancellationToken ct) { k.Destroy(keyId); return Task.CompletedTask; }
}

internal sealed class FakeAzure(FakeKms k) : IAzureKeyVaultClient
{
    public Task<string> CreateKeyAsync(string name, CancellationToken ct) => Task.FromResult(k.Create("https://vault.test/keys/" + name));
    public Task<byte[]> WrapKeyAsync(string keyId, byte[] pt, CancellationToken ct) => Task.FromResult(k.Encrypt(keyId, pt, []));   // Key Vault has no context
    public Task<byte[]> UnwrapKeyAsync(string keyId, byte[] w, CancellationToken ct) => Task.FromResult(k.Decrypt(keyId, w, []));
    public Task<int> RotateKeyAsync(string keyId, CancellationToken ct) => Task.FromResult(k.Rotate(keyId));
    public Task DeleteKeyAsync(string keyId, CancellationToken ct) { k.Destroy(keyId); return Task.CompletedTask; }
}

internal sealed class FakeGcp(FakeKms k) : IGcpKmsClient
{
    public Task<string> CreateCryptoKeyAsync(string name, CancellationToken ct) => Task.FromResult(k.Create("projects/p/locations/l/keyRings/r/cryptoKeys/" + name));
    public Task<byte[]> EncryptAsync(string keyName, byte[] pt, byte[] aad, CancellationToken ct) => Task.FromResult(k.Encrypt(keyName, pt, aad));
    public Task<byte[]> DecryptAsync(string keyName, byte[] ct_, byte[] aad, CancellationToken ct) => Task.FromResult(k.Decrypt(keyName, ct_, aad));
    public Task<int> CreateKeyVersionAsync(string keyName, CancellationToken ct) => Task.FromResult(k.Rotate(keyName));
    public Task DestroyAllKeyVersionsAsync(string keyName, CancellationToken ct) { k.Destroy(keyName); return Task.CompletedTask; }
}

/// <summary>Contract tests for the three cloud providers against the recorded-style fakes: the same expectations hold for each (REOS-202, docs/TENANT_SECRETS_DESIGN.md).</summary>
public sealed class CloudKmsProviderTests
{
    private static readonly SecretOptions Opts = new("Local", "unused", "reos-tenant-", TimeSpan.Zero);

    private static (IKmsProvider P, FakeKms K) Make(string kind)
    {
        var k = new FakeKms();
        IKmsProvider p = kind switch { "Aws" => new AwsKmsProvider(new FakeAws(k), Opts), "Azure" => new AzureKeyVaultProvider(new FakeAzure(k), Opts), _ => new GcpKmsProvider(new FakeGcp(k), Opts) };
        return (p, k);
    }

    [Theory, InlineData("Aws"), InlineData("Azure"), InlineData("Gcp")]
    public async Task A_data_key_round_trips_and_the_tenant_travels_with_every_request(string kind)
    {
        var (p, k) = Make(kind);
        Assert.Equal(kind, p.Kind);
        var kek = await p.CreateKekAsync("t1");
        Assert.Contains("reos-tenant-t1", kek.KeyRef);
        var dek = RandomNumberGenerator.GetBytes(32);
        var w = await p.WrapAsync(kek.KeyRef, dek, new KmsContext("t1"));
        Assert.Equal(kek.KeyRef, w.KeyRef);
        Assert.DoesNotContain(dek[0], w.Wrapped.Skip(4).Take(0));   // (the wrapped bytes are the provider's ciphertext, not the key)
        Assert.False(w.Wrapped.AsSpan().IndexOf(dek) >= 0);
        Assert.Equal(dek, await p.UnwrapAsync(kek.KeyRef, w.Wrapped, new KmsContext("t1")));
        if (kind == "Azure") Assert.All(k.Contexts, c => Assert.Equal("", c));   // Key Vault has no context: the tenant is bound inside the payload (next test)
        else Assert.All(k.Contexts, c => Assert.Contains("t1", c));
        if (kind == "Aws") Assert.All(k.Contexts, c => Assert.Equal("tenant=t1", c));
        if (kind == "Gcp") Assert.All(k.Contexts, c => Assert.Equal("t1", c));
    }

    [Theory, InlineData("Aws"), InlineData("Azure"), InlineData("Gcp")]
    public async Task A_wrapped_key_is_refused_under_another_tenant(string kind)
    {
        var (p, _) = Make(kind);
        var kek = await p.CreateKekAsync("t1");
        var w = await p.WrapAsync(kek.KeyRef, RandomNumberGenerator.GetBytes(32), new KmsContext("t1"));
        var ex = await Assert.ThrowsAsync<KmsException>(() => p.UnwrapAsync(kek.KeyRef, w.Wrapped, new KmsContext("t2")));
        Assert.Equal(KmsErrorKind.Denied, ex.Kind);
    }

    [Theory, InlineData("Aws"), InlineData("Azure"), InlineData("Gcp")]
    public async Task A_destroyed_key_is_refused_for_wrap_and_unwrap(string kind)
    {
        var (p, _) = Make(kind);
        var kek = await p.CreateKekAsync("t1");
        var w = await p.WrapAsync(kek.KeyRef, RandomNumberGenerator.GetBytes(32), new KmsContext("t1"));
        await p.DestroyKekAsync(kek.KeyRef);
        Assert.Equal(KmsErrorKind.KeyDestroyed, (await Assert.ThrowsAsync<KmsException>(() => p.UnwrapAsync(kek.KeyRef, w.Wrapped, new KmsContext("t1")))).Kind);
        Assert.Equal(KmsErrorKind.KeyDestroyed, (await Assert.ThrowsAsync<KmsException>(() => p.WrapAsync(kek.KeyRef, new byte[32], new KmsContext("t1")))).Kind);
    }

    [Theory]
    [InlineData("Aws", CloudKmsFailure.AccessDenied, KmsErrorKind.Denied)]
    [InlineData("Aws", CloudKmsFailure.Throttled, KmsErrorKind.Unavailable)]
    [InlineData("Azure", CloudKmsFailure.ContextMismatch, KmsErrorKind.Denied)]
    [InlineData("Azure", CloudKmsFailure.KeyDisabled, KmsErrorKind.KeyDestroyed)]
    [InlineData("Gcp", CloudKmsFailure.NotFound, KmsErrorKind.Unavailable)]
    [InlineData("Gcp", CloudKmsFailure.Unavailable, KmsErrorKind.Unavailable)]
    [InlineData("Gcp", CloudKmsFailure.KeyPendingDeletion, KmsErrorKind.KeyDestroyed)]
    public async Task Client_failures_are_mapped_and_no_provider_text_or_key_material_reaches_the_message(string kind, CloudKmsFailure failure, KmsErrorKind expected)
    {
        var (p, k) = Make(kind);
        var kek = await p.CreateKekAsync("t1");
        var dek = RandomNumberGenerator.GetBytes(32);
        var w = await p.WrapAsync(kek.KeyRef, dek, new KmsContext("t1"));
        foreach (var call in new Func<Task>[] { () => p.WrapAsync(kek.KeyRef, dek, new KmsContext("t1")), () => p.UnwrapAsync(kek.KeyRef, w.Wrapped, new KmsContext("t1")), () => p.RotateKekAsync(kek.KeyRef), () => p.DestroyKekAsync(kek.KeyRef) })
        {
            k.Fail.Enqueue(failure);
            var ex = await Assert.ThrowsAsync<KmsException>(call);
            Assert.Equal(expected, ex.Kind);
            foreach (var text in new[] { ex.Message, ex.ToString().Split("--->")[0] })
            {
                Assert.DoesNotContain(FakeKms.ProviderMessage, text);
                Assert.DoesNotContain(Convert.ToHexString(dek), text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(Convert.ToBase64String(dek), text);
            }
            Assert.IsType<CloudKmsClientException>(ex.InnerException);   // the cause is kept for the operator, outside the message
        }
    }

    [Theory, InlineData("Aws"), InlineData("Azure"), InlineData("Gcp")]
    public async Task After_a_KEK_rotation_older_wraps_still_unwrap_and_new_wraps_report_the_new_version(string kind)
    {
        var (p, _) = Make(kind);
        var kek = await p.CreateKekAsync("t1");
        var dek = RandomNumberGenerator.GetBytes(32);
        var before = await p.WrapAsync(kek.KeyRef, dek, new KmsContext("t1"));
        var v = await p.RotateKekAsync(kek.KeyRef);
        Assert.Equal(2, v);
        var after = await p.WrapAsync(kek.KeyRef, dek, new KmsContext("t1"));
        Assert.Equal((1, 2), (before.KekVersion, after.KekVersion));
        Assert.Equal(dek, await p.UnwrapAsync(kek.KeyRef, before.Wrapped, new KmsContext("t1")));
        Assert.Equal(dek, await p.UnwrapAsync(kek.KeyRef, after.Wrapped, new KmsContext("t1")));
    }
}
