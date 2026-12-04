using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Secrets;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>
/// Config: <c>Secrets:Kms:Provider</c> = Local (default) | Aws | Azure | Gcp; <c>Secrets:Kms:Local:Directory</c> (default <c>kek</c> inside the credentials directory, so backups of <c>secrets/</c> carry it);
/// <c>Secrets:Kms:KeyPrefix</c> (default <c>reos-tenant-</c>, the name of a tenant's KEK at a cloud KMS); <c>Secrets:DekCacheSeconds</c> (default 300, 0 = unwrap on every read).
/// </summary>
public sealed record SecretOptions(string Provider, string LocalDirectory, string KeyPrefix, TimeSpan DekCacheTtl)
{
    public static SecretOptions From(IConfiguration c)
    {
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(c["Db:Path"] ?? "data/releasemgmt.db"))!;
        var creds = c["Sync:Credentials:Directory"] ?? Path.Combine(dbDir, "secrets");
        var provider = c["Secrets:Kms:Provider"] ?? KmsKinds.Local;
        if (!KmsKinds.All.Contains(provider, StringComparer.Ordinal)) throw new InvalidOperationException($"Secrets:Kms:Provider is '{provider}'; it must be one of {string.Join(", ", KmsKinds.All)}");
        var ttl = double.TryParse(c["Secrets:DekCacheSeconds"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) && s >= 0 ? s : 300;
        return new SecretOptions(provider, c["Secrets:Kms:Local:Directory"] ?? Path.Combine(creds, "kek"), c["Secrets:Kms:KeyPrefix"] ?? "reos-tenant-", TimeSpan.FromSeconds(ttl));
    }

    /// <summary>A tenant id names a folder and an AAD: letters, digits and hyphens only ('default' or a UUID).</summary>
    public static bool IsSafeId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
