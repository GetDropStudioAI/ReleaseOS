using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;

namespace ReleaseMgmt.Infrastructure.Sso;

/// <summary>What a tenant's SAML connection expects of a response: who sent it, who it is for, where it must have been delivered, and which signing certificates the tenant trusts.</summary>
public sealed record SamlSettings(string IdpEntityId, string SpEntityId, string AcsUrl, IReadOnlyList<X509Certificate2> Certificates, TimeSpan ClockSkew, string GroupAttribute);

/// <summary>
/// Validates a SAML 2.0 Response for the Web Browser SSO profile, bearer subject confirmation (REOS-200). SECURITY-CRITICAL. Everything is checked, in this order, and any failure refuses the sign-in
/// with a <see cref="SsoException"/> naming the check:
/// <list type="number">
/// <item><b>Parsing</b>: DTDs and external entities are refused, the size is bounded; encrypted assertions are refused (not supported, and an unreadable assertion cannot be validated).</item>
/// <item><b>Exactly one Assertion</b>, a direct child of the Response; every <c>ID</c> in the document is unique; a <c>Signature</c> may only be a direct child of the Response or of the Assertion. These three rules are what
/// stop XML signature wrapping: there is no second assertion to smuggle, no duplicate id to make the signature reference one element and the code read another, no signature hidden elsewhere.</item>
/// <item><b>Signature</b>: at least one of Response and Assertion is signed, and every signature present must verify. A signature is accepted only when it is an enveloped signature whose single reference is the
/// element it sits in (<c>#ID</c> equal to the parent's own ID), uses RSA with SHA-256 or stronger and exc-c14n, and verifies against a certificate the tenant has stored. The key info a response carries is never trusted.
/// The assertion read afterwards is the one the signature covers (the signed Assertion, or the child of the signed Response).</item>
/// <item><b>Content</b>, from the covered assertion only: Status Success; the Issuer of Response and Assertion is the configured entityID; Destination and every Recipient are our assertion consumer address;
/// InResponseTo is the request id this browser session started (so an IdP-initiated or unsolicited response is refused); the audience is our entityID; NotBefore and NotOnOrAfter hold, with the connection's clock skew;
/// a subject with a persistent, email or unspecified NameID (a transient NameID cannot identify a person).</item>
/// <item><b>Replay</b>, last (so a forged response cannot fill the cache): the assertion id is accepted once per tenant until it has expired.</item>
/// </list>
/// Time comes from the injected <see cref="TimeProvider"/>.
/// </summary>
public sealed class SamlResponseValidator(TimeProvider time)
{
    public const string NsProtocol = "urn:oasis:names:tc:SAML:2.0:protocol", NsAssertion = "urn:oasis:names:tc:SAML:2.0:assertion", NsDsig = SignedXml.XmlDsigNamespaceUrl;
    private const int MaxBytes = 1_000_000;
    private const string Success = "urn:oasis:names:tc:SAML:2.0:status:Success", Bearer = "urn:oasis:names:tc:SAML:2.0:cm:bearer", Transient = "urn:oasis:names:tc:SAML:2.0:nameid-format:transient";
    private static readonly HashSet<string> AllowedSignatureMethods = [SignedXml.XmlDsigRSASHA256Url, "http://www.w3.org/2001/04/xmldsig-more#rsa-sha384", "http://www.w3.org/2001/04/xmldsig-more#rsa-sha512"];
    private static readonly HashSet<string> AllowedDigestMethods = [SignedXml.XmlDsigSHA256Url, "http://www.w3.org/2001/04/xmldsig-more#sha384", "http://www.w3.org/2001/04/xmlenc#sha512"];
    private static readonly string[] EmailAttributes = ["email", "mail", "emailaddress", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress", "urn:oid:0.9.2342.19200300.100.1.3"];
    private static readonly string[] NameAttributes = ["displayname", "name", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name", "http://schemas.microsoft.com/identity/claims/displayname", "urn:oid:2.16.840.1.113730.3.1.241"];
    private const string EntraGroups = "http://schemas.microsoft.com/ws/2008/06/identity/claims/groups";

    public async Task<ExternalIdentity> ValidateAsync(string tenantId, string? samlResponseBase64, string expectedInResponseTo, SamlSettings s, IAssertionReplayStore replay, CancellationToken ct = default)
    {
        var doc = Load(samlResponseBase64);
        var root = doc.DocumentElement!;
        if (root.LocalName != "Response" || root.NamespaceURI != NsProtocol) throw new SsoException(SsoFailure.Malformed, "The document is not a SAML Response");
        if (doc.GetElementsByTagName("EncryptedAssertion", NsAssertion).Count > 0) throw new SsoException(SsoFailure.Encrypted, "Encrypted assertions are not supported");

        var assertions = doc.GetElementsByTagName("Assertion", NsAssertion).Cast<XmlElement>().ToList();
        if (assertions.Count != 1) throw new SsoException(SsoFailure.MultipleAssertions, $"A response carries exactly one assertion (found {assertions.Count})");
        var assertion = assertions[0];
        if (assertion.ParentNode != root) throw new SsoException(SsoFailure.Wrapping, "The assertion is not a direct child of the response");
        RequireUniqueIds(doc);

        var covered = VerifySignatures(doc, root, assertion, s);
        if (!covered) throw new SsoException(SsoFailure.Unsigned, "Neither the response nor the assertion is signed");

        var now = time.GetUtcNow().UtcDateTime;
        var skew = s.ClockSkew;

        // ---- Response level
        var status = ChildPath(root, ("Status", NsProtocol), ("StatusCode", NsProtocol))?.GetAttribute("Value");
        if (status != Success) throw new SsoException(SsoFailure.Status, "The identity provider did not report success");
        if (Child(root, "Issuer", NsAssertion) is { } ri && ri.InnerText.Trim() != s.IdpEntityId) throw new SsoException(SsoFailure.Issuer, "The response was issued by another entity");
        if (root.HasAttribute("Destination") && root.GetAttribute("Destination") != s.AcsUrl) throw new SsoException(SsoFailure.Destination, "The response was addressed to another address");
        if (root.HasAttribute("InResponseTo") && root.GetAttribute("InResponseTo") != expectedInResponseTo) throw new SsoException(SsoFailure.InResponseTo, "The response answers another request");

        // ---- Assertion level (the covered one)
        if (Child(assertion, "Issuer", NsAssertion)?.InnerText.Trim() != s.IdpEntityId) throw new SsoException(SsoFailure.Issuer, "The assertion was issued by another entity");
        var id = assertion.GetAttribute("ID");
        if (string.IsNullOrEmpty(id) || id.Length > 300) throw new SsoException(SsoFailure.Malformed, "The assertion has no usable id");

        var subject = Child(assertion, "Subject", NsAssertion) ?? throw new SsoException(SsoFailure.NoSubject, "The assertion has no subject");
        var nameId = Child(subject, "NameID", NsAssertion);
        var subjectValue = nameId?.InnerText.Trim();
        if (string.IsNullOrEmpty(subjectValue)) throw new SsoException(SsoFailure.NoSubject, "The assertion names nobody");
        if (nameId!.GetAttribute("Format") == Transient) throw new SsoException(SsoFailure.NoSubject, "A transient name identifier cannot identify a person");

        DateTime? confirmationEnds = null;
        var bearerOk = false;
        foreach (var sc in Children(subject, "SubjectConfirmation", NsAssertion).Where(c => c.GetAttribute("Method") == Bearer))
        {
            var data = Child(sc, "SubjectConfirmationData", NsAssertion);
            if (data is null) continue;
            if (data.GetAttribute("Recipient") != s.AcsUrl) throw new SsoException(SsoFailure.Recipient, "The assertion was issued for another recipient");
            if (data.GetAttribute("InResponseTo") != expectedInResponseTo) throw new SsoException(SsoFailure.InResponseTo, "The assertion answers another request");
            if (!TryTime(data, "NotOnOrAfter", out var after) || after is null) throw new SsoException(SsoFailure.Malformed, "The subject confirmation has no expiry");
            if (now >= after.Value + skew) throw new SsoException(SsoFailure.Expired, "The subject confirmation has expired");
            if (TryTime(data, "NotBefore", out var before) && before is { } b && now < b - skew) throw new SsoException(SsoFailure.NotYetValid, "The subject confirmation is not valid yet");
            confirmationEnds = after; bearerOk = true;
        }
        if (!bearerOk) throw new SsoException(SsoFailure.Recipient, "The assertion has no bearer subject confirmation for this address");

        var conditions = Child(assertion, "Conditions", NsAssertion) ?? throw new SsoException(SsoFailure.Audience, "The assertion has no conditions, so no audience");
        if (!TryTime(conditions, "NotOnOrAfter", out var condAfter)) throw new SsoException(SsoFailure.Malformed, "The conditions carry an unreadable expiry");
        if (condAfter is { } ca && now >= ca + skew) throw new SsoException(SsoFailure.Expired, "The assertion has expired");
        if (!TryTime(conditions, "NotBefore", out var condBefore)) throw new SsoException(SsoFailure.Malformed, "The conditions carry an unreadable start");
        if (condBefore is { } cb && now < cb - skew) throw new SsoException(SsoFailure.NotYetValid, "The assertion is not valid yet");
        var restrictions = Children(conditions, "AudienceRestriction", NsAssertion).ToList();
        if (restrictions.Count == 0 || !restrictions.All(r => Children(r, "Audience", NsAssertion).Any(a => a.InnerText.Trim() == s.SpEntityId)))
            throw new SsoException(SsoFailure.Audience, "The assertion is not for this service");
        foreach (var authn in Children(assertion, "AuthnStatement", NsAssertion))
            if (TryTime(authn, "SessionNotOnOrAfter", out var sess) && sess is { } se && now >= se + skew) throw new SsoException(SsoFailure.Expired, "The identity provider's session has ended");

        // ---- Replay: last, so only a response that passed everything is remembered
        var ends = new[] { confirmationEnds, condAfter }.Where(t => t is not null).Select(t => t!.Value).DefaultIfEmpty(now).Min() + skew;
        if (!await replay.TryRememberAsync(tenantId, id, ends, ct)) throw new SsoException(SsoFailure.Replay, "This assertion has already been used");

        var attrs = Attributes(assertion);
        string? First(params string[] names) => names.Select(n => attrs.FirstOrDefault(a => a.Key == n.ToLowerInvariant()).Value?.FirstOrDefault(v => v.Length > 0)).FirstOrDefault(v => v is not null);
        var email = First(EmailAttributes) ?? (nameId.GetAttribute("Format").EndsWith("emailAddress", StringComparison.Ordinal) || subjectValue.Contains('@') ? subjectValue : null);
        var name = First(NameAttributes);
        var groups = attrs.Where(a => a.Key == s.GroupAttribute.ToLowerInvariant() || a.Key == EntraGroups.ToLowerInvariant()).SelectMany(a => a.Value).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return new ExternalIdentity(s.IdpEntityId, subjectValue, email, EmailVerified: true, name ?? email, groups);   // the tenant's own identity provider is the authority for its people's addresses
    }

    // ---- parsing ---------------------------------------------------------------------------------------------------------------------

    private static XmlDocument Load(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64) || base64.Length > MaxBytes * 4 / 3 + 8) throw new SsoException(SsoFailure.Malformed, "No response, or too large");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64.Trim()); }
        catch (FormatException ex) { throw new SsoException(SsoFailure.Malformed, "The response is not base64", ex); }
        if (bytes.Length > MaxBytes) throw new SsoException(SsoFailure.Malformed, "The response is too large");
        return ParseXml(Encoding.UTF8.GetString(bytes));
    }

    /// <summary>XML with no DTD and no resolver (no entity expansion, no external fetch), preserving whitespace (signatures depend on it).</summary>
    public static XmlDocument ParseXml(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes, MaxCharactersFromEntities = 0 };
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            doc.Load(reader);
            return doc;
        }
        catch (XmlException ex) { throw new SsoException(SsoFailure.Malformed, "The response is not well-formed XML", ex); }
    }

    private static void RequireUniqueIds(XmlDocument doc)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in doc.SelectNodes("//*[@ID or @Id or @id]")!.Cast<XmlElement>())
            foreach (var a in new[] { "ID", "Id", "id" })
                if (e.HasAttribute(a) && !seen.Add(e.GetAttribute(a))) throw new SsoException(SsoFailure.Wrapping, "An id appears twice in the response");
    }

    // ---- signatures ------------------------------------------------------------------------------------------------------------------

    /// <summary>True when the response or the assertion carries a signature; throws unless every signature present is valid and placed where it may be.</summary>
    private static bool VerifySignatures(XmlDocument doc, XmlElement response, XmlElement assertion, SamlSettings s)
    {
        var sigs = doc.GetElementsByTagName("Signature", NsDsig).Cast<XmlElement>().ToList();
        foreach (var sig in sigs)
            if (sig.ParentNode != response && sig.ParentNode != assertion) throw new SsoException(SsoFailure.Wrapping, "A signature is somewhere it cannot be");
        if (s.Certificates.Count == 0) throw new SsoException(SsoFailure.UntrustedSigner, "The tenant trusts no signing certificate");
        foreach (var sig in sigs) VerifyOne(doc, sig, (XmlElement)sig.ParentNode!, s.Certificates);
        return sigs.Count > 0;
    }

    private static void VerifyOne(XmlDocument doc, XmlElement sigElement, XmlElement signed, IReadOnlyList<X509Certificate2> certs)
    {
        var id = signed.GetAttribute("ID");
        if (string.IsNullOrEmpty(id)) throw new SsoException(SsoFailure.Wrapping, "The signed element has no ID");
        var sx = new SignedXml(doc);
        try { sx.LoadXml(sigElement); }
        catch (Exception ex) when (ex is CryptographicException or XmlException) { throw new SsoException(SsoFailure.BadSignature, "The signature is unreadable", ex); }
        if (sx.SignatureMethod is null || !AllowedSignatureMethods.Contains(sx.SignatureMethod)) throw new SsoException(SsoFailure.WeakAlgorithm, "The signature algorithm is not allowed");
        if (sx.SignedInfo!.References.Count != 1) throw new SsoException(SsoFailure.Wrapping, "A signature must reference exactly one element");
        var reference = (Reference)sx.SignedInfo.References[0]!;
        if (reference.Uri != "#" + id) throw new SsoException(SsoFailure.Wrapping, "The signature does not cover the element it sits in");
        if (reference.DigestMethod is null || !AllowedDigestMethods.Contains(reference.DigestMethod)) throw new SsoException(SsoFailure.WeakAlgorithm, "The digest algorithm is not allowed");
        for (var i = 0; i < reference.TransformChain.Count; i++)
            if (reference.TransformChain[i] is not (XmlDsigEnvelopedSignatureTransform or XmlDsigExcC14NTransform)) throw new SsoException(SsoFailure.Wrapping, "A transform that is not enveloped or exc-c14n is not allowed");

        foreach (var cert in certs)
        {
            using var rsa = cert.GetRSAPublicKey();
            if (rsa is null) continue;
            bool ok;
            try { ok = sx.CheckSignature(rsa); }
            catch (CryptographicException) { ok = false; }
            if (ok) return;
        }
        throw new SsoException(certs.Count > 0 ? SsoFailure.BadSignature : SsoFailure.UntrustedSigner, "The signature does not verify with any certificate the tenant trusts");
    }

    // ---- reading ---------------------------------------------------------------------------------------------------------------------

    private static IEnumerable<XmlElement> Children(XmlElement e, string local, string ns) => e.ChildNodes.OfType<XmlElement>().Where(c => c.LocalName == local && c.NamespaceURI == ns);
    private static XmlElement? Child(XmlElement e, string local, string ns) => Children(e, local, ns).FirstOrDefault();
    private static XmlElement? ChildPath(XmlElement e, params (string Local, string Ns)[] path)
    {
        XmlElement? cur = e;
        foreach (var (l, n) in path) { cur = cur is null ? null : Child(cur, l, n); }
        return cur;
    }

    private static bool TryTime(XmlElement e, string attribute, out DateTime? value)
    {
        value = null;
        if (!e.HasAttribute(attribute)) return true;
        if (!DateTime.TryParse(e.GetAttribute(attribute), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)) return false;
        value = t; return true;
    }

    private static Dictionary<string, List<string>> Attributes(XmlElement assertion)
    {
        var r = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var st in Children(assertion, "AttributeStatement", NsAssertion))
            foreach (var a in Children(st, "Attribute", NsAssertion))
            {
                var key = a.GetAttribute("Name").ToLowerInvariant();
                if (key.Length == 0) continue;
                if (!r.TryGetValue(key, out var list)) r[key] = list = [];
                list.AddRange(Children(a, "AttributeValue", NsAssertion).Select(v => v.InnerText.Trim()));
            }
        return r;
    }
}
