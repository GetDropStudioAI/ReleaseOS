using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReleaseMgmt.Domain.Secrets;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>
/// The file format of a secret: <c>REOSENV1.</c> + base64url(JSON {v:1, tenant, keyVersion, nonce, ct, tag}). AES-256-GCM with the tenant's data key; the AAD is
/// <c>tenantId|secretName</c>, so a file copied to another tenant or another secret fails authentication even if its header is rewritten.
/// </summary>
public static class EnvelopeFormat
{
    public const string Prefix = "REOSENV1.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);   // {v, tenant, keyVersion, nonce, ct, tag}
    private sealed record Doc(int V, string Tenant, int KeyVersion, string Nonce, string Ct, string Tag);

    public sealed record Header(string Tenant, int KeyVersion, byte[] Nonce, byte[] Ciphertext, byte[] Tag);

    public static bool IsEnvelope(string text) => text.AsSpan().TrimStart().StartsWith(Prefix, StringComparison.Ordinal);

    public static byte[] Aad(string tenantId, string secretName) => Encoding.UTF8.GetBytes(tenantId + "|" + secretName);

    public static string Seal(string tenantId, int keyVersion, byte[] dataKey, string secretName, ReadOnlySpan<byte> plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ct = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(dataKey, 16)) gcm.Encrypt(nonce, plaintext, ct, tag, Aad(tenantId, secretName));
        var json = JsonSerializer.SerializeToUtf8Bytes(new Doc(1, tenantId, keyVersion, B64(nonce), B64(ct), B64(tag)), Json);
        return Prefix + B64(json);
    }

    /// <summary>Null when the text is not a well-formed v1 envelope.</summary>
    public static Header? TryParse(string text)
    {
        try
        {
            var t = text.Trim();
            if (!t.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            var d = JsonSerializer.Deserialize<Doc>(FromB64(t[Prefix.Length..]), Json);
            if (d is not { V: 1, KeyVersion: >= 1 } || string.IsNullOrEmpty(d.Tenant)) return null;
            var nonce = FromB64(d.Nonce); var tag = FromB64(d.Tag);
            return nonce.Length == 12 && tag.Length == 16 ? new Header(d.Tenant, d.KeyVersion, nonce, FromB64(d.Ct), tag) : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException) { return null; }
    }

    /// <summary>Throws <see cref="CryptographicException"/> when authentication fails (wrong key, tenant, name, or an altered file).</summary>
    public static byte[] Open(Header h, byte[] dataKey, string tenantId, string secretName)
    {
        var pt = new byte[h.Ciphertext.Length];
        using var gcm = new AesGcm(dataKey, 16);
        gcm.Decrypt(h.Nonce, h.Ciphertext, h.Tag, pt, Aad(tenantId, secretName));
        return pt;
    }

    public static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromB64(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='));
    }
}
