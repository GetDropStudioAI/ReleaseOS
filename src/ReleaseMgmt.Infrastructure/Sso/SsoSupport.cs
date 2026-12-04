using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Sso;

/// <summary>The fixed reason codes the sign-in page understands for SSO (<c>src/ReleaseMgmt.Web/src/signinReason.ts</c>); the OIDC ones live in <c>OidcSignIn.Reasons</c> and the two lists agree.</summary>
public static class SsoReasons
{
    public const string NoRole = "no-role", EmailUnverified = "email-unverified", NoEmail = "no-email", IdentityConflict = "identity-conflict", Deactivated = "deactivated",
        SsoRequired = "sso-required", Unavailable = "sso-unavailable", Failed = "failed", Expired = "expired";
}

/// <summary>Guard names answered by the SSO administration and SCIM services.</summary>
public static class SsoGuards
{
    public const string Invalid = "SsoInvalid", NotConfigured = "SsoNotConfigured", WrongState = "SsoWrongState", IssuerTaken = "SsoIssuerTaken", LockoutRisk = "SsoLockoutRisk",
        DiscoveryFailed = "SsoDiscoveryFailed", NoCertificate = "SsoNoCertificate", Scim = "ScimError";
}

/// <summary>The role a person gets from groups: only a group listed in <c>TenantGroupRoleMappings</c> gives one, and none gives nothing (never a default). Several roles: the first in <see cref="Roles.All"/>, the same rule as <c>Auth:RoleMap</c>.</summary>
public static class TenantRoles
{
    public static string? Resolve(IEnumerable<string> keys, IReadOnlyDictionary<string, string> map) =>
        keys.Where(map.ContainsKey).Select(k => map[k]).Where(r => Roles.All.Contains(r)).Distinct().OrderBy(r => Array.IndexOf(Roles.All, r)).FirstOrDefault();

    public static async Task<Dictionary<string, string>> MapAsync(ReleaseDbContext db, string tenantId, CancellationToken ct) =>
        await db.Set<TenantGroupRoleMappings>().AsNoTracking().Where(m => m.TenantId == tenantId).ToDictionaryAsync(m => m.ExternalGroup, m => m.Role, StringComparer.Ordinal, ct);
}

/// <summary>Where a tenant's audit rows and alerts are filed (a tenant has no workspace of its own): the connection's workspace, else the tenant's oldest active one.</summary>
public static class SsoTenants
{
    public static string Current => TenantScope.Current ?? throw new InvalidOperationException("No tenant is entered");

    public static async Task<string?> WorkspaceAsync(ReleaseDbContext db, string tenantId, string? preferred, CancellationToken ct) =>
        preferred ?? await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.TenantId == tenantId && w.ArchivedAt == null).OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Select(w => w.Id).FirstOrDefaultAsync(ct);

    public static async Task<(string TenantId, string Slug, string Status)?> BySlugAsync(IDbContextFactory<ReleaseDbContext> dbf, string slug, CancellationToken ct)
    {
        using var _ = TenantScope.HostWide();
        using var __ = WorkspaceScope.HostWide();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var t = await db.Set<Tenants>().AsNoTracking().Where(x => x.Slug == slug).Select(x => new { x.Id, x.Slug, x.Status }).SingleOrDefaultAsync(ct);   // Slug is COLLATE NOCASE
        return t is null ? null : (t.Id, t.Slug, t.Status);
    }
}

/// <summary>Replay protection (UPGRADE 029, SsoAssertionReplays): the assertion id is the primary key with the tenant, so a second insert is refused by the database even when two sign-ins race.</summary>
public sealed class DbAssertionReplayStore(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time) : IAssertionReplayStore
{
    public async Task<bool> TryRememberAsync(string tenantId, string assertionId, DateTime expiresAt, CancellationToken ct)
    {
        using var _ = TenantScope.Enter(tenantId);
        var now = Whole(time.GetUtcNow().UtcDateTime);
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.Set<SsoAssertionReplays>().Where(r => r.TenantId == tenantId && r.ExpiresAt < now).ExecuteDeleteAsync(ct);
        db.Set<SsoAssertionReplays>().Add(new SsoAssertionReplays { TenantId = tenantId, AssertionId = assertionId, SeenAt = now, ExpiresAt = Whole(expiresAt) });
        try { await db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 }) { return false; }   // the primary key: seen before
    }

    private static DateTime Whole(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
}

/// <summary>Raises the SyncAlerts row (and its live push) for a sign-in or provisioning failure of a tenant, filed in that tenant's workspace (CLAUDE.md rule 8).</summary>
public sealed class SsoAlerts(IDbContextFactory<ReleaseDbContext> dbf, SyncAlertWriter alerts, ILogger<SsoAlerts> log)
{
    public async Task RaiseAsync(string tenantId, string kind, string key, string message, CancellationToken ct = default)
    {
        try
        {
            string? ws;
            using (TenantScope.HostWide())
            using (WorkspaceScope.HostWide())
            {
                await using var db = await dbf.CreateDbContextAsync(ct);
                var preferred = await db.Set<TenantIdentityProviders>().AsNoTracking().Where(p => p.TenantId == tenantId).Select(p => p.DefaultWorkspaceId).FirstOrDefaultAsync(ct);
                ws = await SsoTenants.WorkspaceAsync(db, tenantId, preferred, ct);
            }
            if (ws is null) { log.LogError("SSO alert for tenant {Tenant} could not be filed: it has no workspace ({Kind}: {Message})", tenantId, kind, message); return; }
            using var t = TenantScope.Enter(tenantId);
            using var w = WorkspaceScope.Enter(ws);
            await alerts.RaiseAsync("SyncEngine", kind, key, message, null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "SSO alert for tenant {Tenant} could not be saved ({Kind}: {Message})", tenantId, kind, message);   // nothing further can carry this: it is logged loudly
        }
    }
}

/// <summary>Closes a person's live sessions and connections at once (the cookie check would also end them within <c>Auth:SessionRecheckSeconds</c>). Implemented by the host.</summary>
public interface ISessionEvictor { void Evict(string userId, string reason); }

/// <summary>SAML plumbing that is not response validation: our metadata, the AuthnRequest we send, and reading an identity provider's metadata.</summary>
public static class SamlProtocol
{
    public const string NsMetadata = "urn:oasis:names:tc:SAML:2.0:metadata", RedirectBinding = "urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect", PostBinding = "urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST";

    public static string NewRequestId() => "_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));

    /// <summary>Our service provider metadata: the entityID and the one assertion consumer address (HTTP-POST). We do not sign requests and do not accept encrypted assertions, and the metadata says so.</summary>
    public static string ServiceProviderMetadata(string spEntityId, string acsUrl)
    {
        static string E(string s) => System.Security.SecurityElement.Escape(s)!;
        return $"""<?xml version="1.0" encoding="UTF-8"?><md:EntityDescriptor xmlns:md="{NsMetadata}" entityID="{E(spEntityId)}"><md:SPSSODescriptor AuthnRequestsSigned="false" WantAssertionsSigned="true" protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol"><md:NameIDFormat>urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress</md:NameIDFormat><md:AssertionConsumerService Binding="{PostBinding}" Location="{E(acsUrl)}" index="0" isDefault="true"/></md:SPSSODescriptor></md:EntityDescriptor>""";
    }

    /// <summary>The SAMLRequest query value (deflate, base64) for the HTTP-Redirect binding.</summary>
    public static string AuthnRequest(string requestId, string spEntityId, string acsUrl, string destination, DateTime now)
    {
        static string E(string s) => System.Security.SecurityElement.Escape(s)!;
        var xml = $"""<samlp:AuthnRequest xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="{requestId}" Version="2.0" IssueInstant="{now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}" Destination="{E(destination)}" AssertionConsumerServiceURL="{E(acsUrl)}" ProtocolBinding="{PostBinding}"><saml:Issuer>{E(spEntityId)}</saml:Issuer><samlp:NameIDPolicy AllowCreate="true"/></samlp:AuthnRequest>""";
        using var ms = new MemoryStream();
        using (var d = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) d.Write(Encoding.UTF8.GetBytes(xml));
        return Convert.ToBase64String(ms.ToArray());
    }

    public sealed record IdpMetadata(string EntityId, string? SsoUrl, IReadOnlyList<X509Certificate2> SigningCertificates);

    /// <summary>Reads an identity provider's metadata (pasted by the administrator; the app never fetches it). Throws <see cref="SsoException"/> for anything unreadable.</summary>
    public static IdpMetadata ReadIdpMetadata(string xml)
    {
        var doc = SamlResponseValidator.ParseXml(xml);
        var root = doc.DocumentElement!;
        if (root.LocalName != "EntityDescriptor" || root.NamespaceURI != NsMetadata) throw new SsoException(SsoFailure.Malformed, "This is not SAML metadata (an EntityDescriptor)");
        var entityId = root.GetAttribute("entityID");
        if (string.IsNullOrWhiteSpace(entityId) || entityId.Length > 500) throw new SsoException(SsoFailure.Malformed, "The metadata has no usable entityID");
        var idp = root.ChildNodes.OfType<XmlElement>().FirstOrDefault(e => e.LocalName == "IDPSSODescriptor" && e.NamespaceURI == NsMetadata)
            ?? throw new SsoException(SsoFailure.Malformed, "The metadata describes no identity provider (IDPSSODescriptor)");
        var sso = idp.ChildNodes.OfType<XmlElement>().Where(e => e.LocalName == "SingleSignOnService" && e.NamespaceURI == NsMetadata && e.GetAttribute("Binding") == RedirectBinding)
            .Select(e => e.GetAttribute("Location")).FirstOrDefault(l => l.StartsWith("https://", StringComparison.Ordinal));
        var certs = new List<X509Certificate2>();
        foreach (var kd in idp.ChildNodes.OfType<XmlElement>().Where(e => e.LocalName == "KeyDescriptor" && e.NamespaceURI == NsMetadata && (e.GetAttribute("use") is "" or "signing")))
            foreach (var c in kd.GetElementsByTagName("X509Certificate", SamlResponseValidator.NsDsig).Cast<XmlElement>())
                try { certs.Add(X509CertificateLoader.LoadCertificate(Convert.FromBase64String(string.Concat(c.InnerText.Where(ch => !char.IsWhiteSpace(ch)))))); }
                catch (Exception ex) when (ex is FormatException or CryptographicException) { throw new SsoException(SsoFailure.Malformed, "The metadata carries a certificate that cannot be read", ex); }
        return new(entityId.Trim(), sso, certs);
    }

    /// <summary>A public certificate from PEM (or bare base64). A private key is refused outright: it must never reach the database.</summary>
    public static X509Certificate2 ParseCertificate(string text)
    {
        if (text.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase)) throw new SsoException(SsoFailure.Malformed, "That contains a private key. Paste the public certificate only");
        var body = text.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal)
            ? string.Concat(text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("-----", StringComparison.Ordinal)))
            : string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        try { return X509CertificateLoader.LoadCertificate(Convert.FromBase64String(body)); }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { throw new SsoException(SsoFailure.Malformed, "That is not an X.509 certificate", ex); }
    }

    public static string Pem(X509Certificate2 c) => "-----BEGIN CERTIFICATE-----\n" + Convert.ToBase64String(c.RawData, Base64FormattingOptions.InsertLineBreaks) + "\n-----END CERTIFICATE-----";
    public static string Thumbprint(X509Certificate2 c) => Convert.ToHexStringLower(SHA256.HashData(c.RawData));
}
