using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using ReleaseMgmt.Infrastructure.Sso;

namespace ReleaseMgmt.Api.Tests.Sso;

/// <summary>A recorded fake SAML identity provider (REOS-200): never a live one. It owns an RSA key and a self-signed certificate, and builds signed SAML responses, well-formed or broken in exactly one way a test names.</summary>
public sealed class FakeSamlIdp : IDisposable
{
    public const string Ns = "urn:oasis:names:tc:SAML:2.0:assertion", NsP = "urn:oasis:names:tc:SAML:2.0:protocol";
    public string EntityId { get; init; } = "https://idp.fake.example/entity";
    public string SsoUrl { get; init; } = "https://idp.fake.example/sso";
    public RSA Key { get; } = RSA.Create(2048);
    public X509Certificate2 Certificate { get; }

    public FakeSamlIdp(string commonName = "Fake IdP")
    {
        var req = new CertificateRequest($"CN={commonName}", Key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Certificate = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
    }

    public string CertificatePem => SamlProtocol.Pem(X509CertificateLoader.LoadCertificate(Certificate.RawData));   // public part only

    public string MetadataXml() =>
        $"""<md:EntityDescriptor xmlns:md="{SamlProtocol.NsMetadata}" xmlns:ds="{SignedXml.XmlDsigNamespaceUrl}" entityID="{EntityId}"><md:IDPSSODescriptor protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol"><md:KeyDescriptor use="signing"><ds:KeyInfo><ds:X509Data><ds:X509Certificate>{Convert.ToBase64String(Certificate.RawData)}</ds:X509Certificate></ds:X509Data></ds:KeyInfo></md:KeyDescriptor><md:SingleSignOnService Binding="{SamlProtocol.RedirectBinding}" Location="{SsoUrl}"/></md:IDPSSODescriptor></md:EntityDescriptor>""";

    public sealed record Options
    {
        public string SpEntityId { get; init; } = "";
        public string AcsUrl { get; init; } = "";
        public string InResponseTo { get; init; } = "";
        public string Subject { get; init; } = "user-1";
        public string? Email { get; init; } = "ada@acme.example";
        public string? Name { get; init; } = "Ada Lovelace";
        public string[] Groups { get; init; } = [];
        public DateTime Now { get; init; } = DateTime.UtcNow;
        public TimeSpan NotBefore { get; init; } = TimeSpan.FromMinutes(-1);
        public TimeSpan NotOnOrAfter { get; init; } = TimeSpan.FromMinutes(5);
        public string? Audience { get; init; }
        public string? Recipient { get; init; }
        public string? Destination { get; init; }
        public string? IssuerOverride { get; init; }
        public string? InResponseToOverride { get; init; }
        public string? AssertionId { get; init; }
        public bool SignAssertion { get; init; } = true;
        public bool SignResponse { get; init; }
        public string SignatureMethod { get; init; } = SignedXml.XmlDsigRSASHA256Url;
        public string DigestMethod { get; init; } = SignedXml.XmlDsigSHA256Url;
        public RSA? SigningKey { get; init; }
        public string? NameIdFormat { get; init; }
        public string Status { get; init; } = "urn:oasis:names:tc:SAML:2.0:status:Success";
    }

    private static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>The Response document, signed as the options say, before any attack is applied.</summary>
    public XmlDocument Build(Options o)
    {
        var id = o.AssertionId ?? "_a" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(10));
        var attrs = new StringBuilder();
        if (o.Email is not null) attrs.Append($"""<saml:Attribute Name="email"><saml:AttributeValue>{o.Email}</saml:AttributeValue></saml:Attribute>""");
        if (o.Name is not null) attrs.Append($"""<saml:Attribute Name="displayName"><saml:AttributeValue>{o.Name}</saml:AttributeValue></saml:Attribute>""");
        if (o.Groups.Length > 0) attrs.Append("<saml:Attribute Name=\"groups\">" + string.Concat(o.Groups.Select(g => $"<saml:AttributeValue>{g}</saml:AttributeValue>")) + "</saml:Attribute>");
        var nameFormat = o.NameIdFormat is null ? "" : $" Format=\"{o.NameIdFormat}\"";
        var xml = $"""
<samlp:Response xmlns:samlp="{NsP}" xmlns:saml="{Ns}" ID="_r{id}" Version="2.0" IssueInstant="{Iso(o.Now)}" Destination="{o.Destination ?? o.AcsUrl}" InResponseTo="{o.InResponseToOverride ?? o.InResponseTo}"><saml:Issuer>{o.IssuerOverride ?? EntityId}</saml:Issuer><samlp:Status><samlp:StatusCode Value="{o.Status}"/></samlp:Status><saml:Assertion ID="{id}" Version="2.0" IssueInstant="{Iso(o.Now)}"><saml:Issuer>{o.IssuerOverride ?? EntityId}</saml:Issuer><saml:Subject><saml:NameID{nameFormat}>{o.Subject}</saml:NameID><saml:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer"><saml:SubjectConfirmationData InResponseTo="{o.InResponseTo}" Recipient="{o.Recipient ?? o.AcsUrl}" NotOnOrAfter="{Iso(o.Now + o.NotOnOrAfter)}"/></saml:SubjectConfirmation></saml:Subject><saml:Conditions NotBefore="{Iso(o.Now + o.NotBefore)}" NotOnOrAfter="{Iso(o.Now + o.NotOnOrAfter)}"><saml:AudienceRestriction><saml:Audience>{o.Audience ?? o.SpEntityId}</saml:Audience></saml:AudienceRestriction></saml:Conditions><saml:AuthnStatement AuthnInstant="{Iso(o.Now)}" SessionNotOnOrAfter="{Iso(o.Now + o.NotOnOrAfter)}"><saml:AuthnContext><saml:AuthnContextClassRef>urn:oasis:names:tc:SAML:2.0:ac:classes:PasswordProtectedTransport</saml:AuthnContextClassRef></saml:AuthnContext></saml:AuthnStatement><saml:AttributeStatement>{attrs}</saml:AttributeStatement></saml:Assertion></samlp:Response>
""";
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml.Trim());
        var response = doc.DocumentElement!;
        var assertion = (XmlElement)response.GetElementsByTagName("Assertion", Ns)[0]!;
        var key = o.SigningKey ?? Key;
        if (o.SignAssertion) Sign(doc, assertion, key, o);
        if (o.SignResponse) Sign(doc, response, key, o);
        return doc;
    }

    private static void Sign(XmlDocument doc, XmlElement element, RSA key, Options o)
    {
        var sx = new SignedXml(doc) { SigningKey = key };
        sx.SignedInfo!.SignatureMethod = o.SignatureMethod;
        var r = new Reference("#" + element.GetAttribute("ID")) { DigestMethod = o.DigestMethod };
        r.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        r.AddTransform(new XmlDsigExcC14NTransform());
        sx.AddReference(r);
        sx.ComputeSignature();
        var sig = doc.ImportNode(sx.GetXml(), true);
        var issuer = element.ChildNodes.OfType<XmlElement>().First(e => e.LocalName == "Issuer");
        element.InsertAfter(sig, issuer);
    }

    public static string Encode(XmlDocument doc) => Convert.ToBase64String(Encoding.UTF8.GetBytes(doc.OuterXml));
    public string Response(Options o) => Encode(Build(o));

    public void Dispose() { Key.Dispose(); Certificate.Dispose(); }
}

/// <summary>An in-memory replay store for the validator's own tests.</summary>
public sealed class MemoryReplayStore : IAssertionReplayStore
{
    private readonly HashSet<(string, string)> _seen = [];
    public Task<bool> TryRememberAsync(string tenantId, string assertionId, DateTime expiresAt, CancellationToken ct) => Task.FromResult(_seen.Add((tenantId, assertionId)));
}
