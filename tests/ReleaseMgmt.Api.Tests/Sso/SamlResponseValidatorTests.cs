using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Xml;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Infrastructure.Sso;

namespace ReleaseMgmt.Api.Tests.Sso;

/// <summary>
/// REOS-200 acceptance, SAML: "a forged assertion is refused", with a negative test for every check the validator makes (assertion without signature, wrong audience, replayed assertion id, expired, XML signature wrapping, a wrong
/// or weak signature, a wrong recipient, destination, issuer or request id, clock skew in both directions), against a recorded fake identity provider and never a live one. Each refusal names the check that refused (<see cref="SsoFailure"/>).
/// </summary>
public sealed class SamlResponseValidatorTests : IDisposable
{
    private const string Sp = "https://app.example/sso/acme/saml/metadata", Acs = "https://app.example/sso/acme/saml/acs", Req = "_req-1";
    private readonly FakeSamlIdp _idp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly MemoryReplayStore _replay = new();
    private SamlResponseValidator V => new(_time);
    private SamlSettings Settings(params X509Certificate2[] certs) => new(_idp.EntityId, Sp, Acs, certs.Length > 0 ? certs : [_idp.Certificate], TimeSpan.FromSeconds(120), "groups");
    private FakeSamlIdp.Options Opts(Func<FakeSamlIdp.Options, FakeSamlIdp.Options>? f = null) => (f ?? (o => o))(new FakeSamlIdp.Options { SpEntityId = Sp, AcsUrl = Acs, InResponseTo = Req, Now = _time.GetUtcNow().UtcDateTime, Groups = ["release-managers"] });
    private Task<ExternalIdentity> Validate(string response, SamlSettings? s = null, string tenant = "acme") => V.ValidateAsync(tenant, response, Req, s ?? Settings(), _replay);
    private async Task<SsoFailure> Refused(string response, SamlSettings? s = null) => (await Assert.ThrowsAsync<SsoException>(() => Validate(response, s))).Failure;

    public void Dispose() => _idp.Dispose();

    [Fact]
    public async Task A_correct_signed_assertion_gives_the_identity_with_its_groups()
    {
        var id = await Validate(_idp.Response(Opts()));
        Assert.Equal(_idp.EntityId, id.Issuer);
        Assert.Equal("user-1", id.Subject);
        Assert.Equal("ada@acme.example", id.Email);
        Assert.Equal("Ada Lovelace", id.Name);
        Assert.Equal(["release-managers"], id.Groups);
    }

    [Fact]
    public async Task A_response_signed_as_a_whole_is_accepted_too()
    {
        Assert.Equal("user-1", (await Validate(_idp.Response(Opts(o => o with { SignAssertion = false, SignResponse = true })))).Subject);
        Assert.Equal("user-1", (await Validate(_idp.Response(Opts(o => o with { SignAssertion = true, SignResponse = true })))).Subject);
    }

    // ---- the negative tests: each one is a forged or broken assertion, refused by the named check -----------------------------------------

    [Fact] public async Task An_assertion_without_a_signature_is_refused() =>
        Assert.Equal(SsoFailure.Unsigned, await Refused(_idp.Response(Opts(o => o with { SignAssertion = false }))));

    [Fact] public async Task A_wrong_audience_is_refused() =>
        Assert.Equal(SsoFailure.Audience, await Refused(_idp.Response(Opts(o => o with { Audience = "https://another-service.example" }))));

    [Fact]
    public async Task A_replayed_assertion_id_is_refused_the_second_time_and_only_the_second_time()
    {
        var response = _idp.Response(Opts(o => o with { AssertionId = "_once" }));
        await Validate(response);
        Assert.Equal(SsoFailure.Replay, await Refused(response));
        Assert.Equal("user-1", (await V.ValidateAsync("globex", response, Req, Settings(), _replay)).Subject);   // the id is per tenant (a different tenant's own check would refuse it for its own reasons)
    }

    [Fact]
    public async Task A_refused_response_is_not_remembered_so_it_cannot_fill_the_replay_cache()
    {
        await Refused(_idp.Response(Opts(o => o with { AssertionId = "_forged", Audience = "https://nope.example" })));
        Assert.True(await _replay.TryRememberAsync("acme", "_forged", DateTime.UtcNow, default));
    }

    [Fact] public async Task An_expired_assertion_is_refused() =>
        Assert.Equal(SsoFailure.Expired, await Refused(_idp.Response(Opts(o => o with { Now = _time.GetUtcNow().UtcDateTime.AddHours(-1), NotBefore = TimeSpan.FromMinutes(-1), NotOnOrAfter = TimeSpan.FromMinutes(5) }))));

    [Fact] public async Task An_assertion_not_valid_yet_is_refused() =>
        Assert.Equal(SsoFailure.NotYetValid, await Refused(_idp.Response(Opts(o => o with { NotBefore = TimeSpan.FromMinutes(30), NotOnOrAfter = TimeSpan.FromMinutes(40) }))));

    [Fact]
    public async Task Clock_skew_is_tolerated_up_to_the_connections_limit_and_no_further()
    {
        // 90 s before it starts: inside the 120 s skew
        Assert.Equal("user-1", (await Validate(_idp.Response(Opts(o => o with { NotBefore = TimeSpan.FromSeconds(90), NotOnOrAfter = TimeSpan.FromMinutes(5) })))).Subject);
        // expired 90 s ago: inside the skew
        Assert.Equal("user-1", (await Validate(_idp.Response(Opts(o => o with { Now = _time.GetUtcNow().UtcDateTime.AddMinutes(-6).AddSeconds(-30), NotBefore = TimeSpan.Zero, NotOnOrAfter = TimeSpan.FromMinutes(5) })))).Subject);
        // 5 minutes before it starts, and 5 minutes after it ended: outside
        Assert.Equal(SsoFailure.NotYetValid, await Refused(_idp.Response(Opts(o => o with { NotBefore = TimeSpan.FromMinutes(5), NotOnOrAfter = TimeSpan.FromMinutes(10) }))));
        Assert.Equal(SsoFailure.Expired, await Refused(_idp.Response(Opts(o => o with { Now = _time.GetUtcNow().UtcDateTime.AddMinutes(-10), NotBefore = TimeSpan.Zero, NotOnOrAfter = TimeSpan.FromMinutes(5) }))));
    }

    [Fact]
    public async Task The_time_the_validator_uses_is_the_injected_clock()
    {
        var response = _idp.Response(Opts(o => o with { NotOnOrAfter = TimeSpan.FromMinutes(1) }));
        _time.Advance(TimeSpan.FromMinutes(10));   // past the validity and the skew
        Assert.Equal(SsoFailure.Expired, await Refused(response));
    }

    [Fact] public async Task A_wrong_recipient_is_refused() =>
        Assert.Equal(SsoFailure.Recipient, await Refused(_idp.Response(Opts(o => o with { Recipient = "https://app.example/sso/globex/saml/acs" }))));

    [Fact] public async Task A_wrong_destination_is_refused() =>
        Assert.Equal(SsoFailure.Destination, await Refused(_idp.Response(Opts(o => o with { Destination = "https://app.example/sso/globex/saml/acs" }))));

    [Fact] public async Task A_wrong_issuer_is_refused() =>
        Assert.Equal(SsoFailure.Issuer, await Refused(_idp.Response(Opts(o => o with { IssuerOverride = "https://evil.example/entity" }))));

    [Fact] public async Task A_response_to_another_request_is_refused() =>
        Assert.Equal(SsoFailure.InResponseTo, await Refused(_idp.Response(Opts(o => o with { InResponseTo = "_some-other-request" }))));

    [Fact] public async Task A_failure_status_is_refused() =>
        Assert.Equal(SsoFailure.Status, await Refused(_idp.Response(Opts(o => o with { Status = "urn:oasis:names:tc:SAML:2.0:status:Responder" }))));

    [Fact] public async Task A_transient_name_identifier_cannot_identify_a_person() =>
        Assert.Equal(SsoFailure.NoSubject, await Refused(_idp.Response(Opts(o => o with { NameIdFormat = "urn:oasis:names:tc:SAML:2.0:nameid-format:transient" }))));

    // ---- signatures -----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_signature_by_a_key_the_tenant_does_not_trust_is_refused()
    {
        using var attacker = RSA.Create(2048);
        Assert.Equal(SsoFailure.BadSignature, await Refused(_idp.Response(Opts(o => o with { SigningKey = attacker }))));
    }

    [Fact]
    public async Task A_certificate_carried_inside_the_response_is_never_trusted()
    {
        // an attacker signs with their own key and puts their own certificate in KeyInfo: only the tenant's stored certificates count
        using var attacker = new FakeSamlIdp("Attacker");
        var doc = attacker.Build(Opts());   // issuer is the attacker's entity id? no: the response is built to claim the tenant's issuer
        Assert.Equal(SsoFailure.BadSignature, await Refused(FakeSamlIdp.Encode(doc)));
    }

    [Fact]
    public async Task Content_changed_after_signing_is_refused()
    {
        var doc = _idp.Build(Opts());
        var nameId = doc.GetElementsByTagName("NameID", FakeSamlIdp.Ns)[0]!;
        nameId.InnerText = "someone-else";
        Assert.Equal(SsoFailure.BadSignature, await Refused(FakeSamlIdp.Encode(doc)));
    }

    [Fact]
    public async Task A_group_added_after_signing_is_refused()
    {
        var doc = _idp.Build(Opts());
        var value = doc.GetElementsByTagName("AttributeValue", FakeSamlIdp.Ns).Cast<XmlElement>().Last();
        value.InnerText = "governance-officers";
        Assert.Equal(SsoFailure.BadSignature, await Refused(FakeSamlIdp.Encode(doc)));
    }

    [Fact] public async Task A_sha1_signature_is_refused() =>
        Assert.Equal(SsoFailure.WeakAlgorithm, await Refused(_idp.Response(Opts(o => o with { SignatureMethod = SignedXml.XmlDsigRSASHA1Url, DigestMethod = SignedXml.XmlDsigSHA1Url }))));

    [Fact]
    public async Task Rotation_either_certificate_verifies_while_both_are_trusted_and_the_retired_one_does_not()
    {
        using var next = new FakeSamlIdp();
        var signedByNext = next.Response(Opts(o => o with { SigningKey = next.Key }));
        Assert.Equal(SsoFailure.BadSignature, await Refused(signedByNext));   // only the old certificate is trusted
        Assert.Equal("user-1", (await Validate(signedByNext, Settings(_idp.Certificate, next.Certificate))).Subject);   // overlap
        var again = _idp.Response(Opts());
        Assert.Equal(SsoFailure.BadSignature, await Refused(again, Settings(next.Certificate)));   // the old one retired
    }

    // ---- XML signature wrapping -----------------------------------------------------------------------------------------------------------

    private XmlDocument Signed(Func<FakeSamlIdp.Options, FakeSamlIdp.Options>? f = null) => _idp.Build(Opts(f));
    private static XmlElement Assertion(XmlDocument d) => (XmlElement)d.GetElementsByTagName("Assertion", FakeSamlIdp.Ns)[0]!;
    private static XmlElement EvilCopy(XmlDocument d, string subject)
    {
        var evil = (XmlElement)d.DocumentElement!.OwnerDocument.ImportNode(Assertion(d), true);
        foreach (var s in evil.GetElementsByTagName("Signature", SignedXml_Ns).Cast<XmlElement>().ToList()) s.ParentNode!.RemoveChild(s);
        evil.SetAttribute("ID", "_evil");
        evil.GetElementsByTagName("NameID", FakeSamlIdp.Ns)[0]!.InnerText = subject;
        return evil;
    }
    private const string SignedXml_Ns = "http://www.w3.org/2000/09/xmldsig#";

    [Fact]
    public async Task Wrapping_an_unsigned_evil_assertion_beside_the_signed_one_is_refused()
    {
        var d = Signed();
        d.DocumentElement!.InsertBefore(EvilCopy(d, "admin@acme.example"), Assertion(d));   // evil first, so a naive reader takes it
        Assert.Equal(SsoFailure.MultipleAssertions, await Refused(FakeSamlIdp.Encode(d)));
    }

    [Fact]
    public async Task Hiding_the_signed_assertion_in_extensions_and_putting_an_evil_one_in_its_place_is_refused()
    {
        var d = Signed();
        var signed = Assertion(d);
        var ext = d.CreateElement("samlp", "Extensions", FakeSamlIdp.NsP);
        d.DocumentElement!.InsertBefore(ext, signed);
        ext.AppendChild(signed);
        d.DocumentElement.AppendChild(EvilCopy(d, "admin@acme.example"));
        Assert.Equal(SsoFailure.MultipleAssertions, await Refused(FakeSamlIdp.Encode(d)));
    }

    [Fact]
    public async Task Moving_a_valid_signature_onto_an_unsigned_assertion_with_another_id_is_refused()
    {
        var d = Signed();
        var legit = Assertion(d);
        var sig = legit.GetElementsByTagName("Signature", SignedXml_Ns)[0]!;
        legit.RemoveChild(sig);
        legit.SetAttribute("ID", "_other");   // the signature still points at the original id
        legit.InsertAfter(sig, legit.ChildNodes.OfType<XmlElement>().First(e => e.LocalName == "Issuer"));
        Assert.Equal(SsoFailure.Wrapping, await Refused(FakeSamlIdp.Encode(d)));
    }

    [Fact]
    public async Task A_signature_hidden_inside_another_element_is_refused()
    {
        var d = Signed();
        var legit = Assertion(d);
        var sig = legit.GetElementsByTagName("Signature", SignedXml_Ns)[0]!;
        legit.RemoveChild(sig);
        var holder = d.CreateElement("samlp", "Extensions", FakeSamlIdp.NsP);
        holder.AppendChild(sig);
        d.DocumentElement!.InsertBefore(holder, legit);
        Assert.Equal(SsoFailure.Wrapping, await Refused(FakeSamlIdp.Encode(d)));
    }

    [Fact]
    public async Task A_duplicate_id_that_would_let_the_signature_cover_one_element_and_the_code_read_another_is_refused()
    {
        var d = Signed();
        var ext = d.CreateElement("samlp", "Extensions", FakeSamlIdp.NsP);
        var decoy = d.CreateElement("decoy");
        decoy.SetAttribute("ID", Assertion(d).GetAttribute("ID"));
        ext.AppendChild(decoy);
        d.DocumentElement!.InsertBefore(ext, Assertion(d));
        Assert.Equal(SsoFailure.Wrapping, await Refused(FakeSamlIdp.Encode(d)));
    }

    [Fact]
    public async Task A_signature_with_a_transform_that_is_not_enveloped_or_exc_c14n_is_refused()
    {
        var d = Signed();
        var t = d.GetElementsByTagName("Transform", SignedXml_Ns).Cast<XmlElement>().Single(e => e.GetAttribute("Algorithm").Contains("exc-c14n"));
        t.SetAttribute("Algorithm", "http://www.w3.org/TR/1999/REC-xpath-19991116");
        var failure = await Refused(FakeSamlIdp.Encode(d));   // refused as an unreadable signature or as a forbidden transform, depending on where the framework stops first
        Assert.True(failure is SsoFailure.Wrapping or SsoFailure.BadSignature, failure.ToString());
    }

    // ---- parsing ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_document_with_a_doctype_is_refused_before_anything_is_expanded()
    {
        var xml = "<?xml version=\"1.0\"?><!DOCTYPE r [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><samlp:Response xmlns:samlp=\"" + FakeSamlIdp.NsP + "\">&x;</samlp:Response>";
        Assert.Equal(SsoFailure.Malformed, await Refused(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(xml))));
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("not base64 !!")]
    public async Task Garbage_is_refused_not_a_500(string? garbage) => Assert.Equal(SsoFailure.Malformed, await Refused(garbage!));

    [Fact]
    public async Task An_encrypted_assertion_is_refused_because_it_cannot_be_validated()
    {
        var d = Signed();
        var enc = d.CreateElement("saml", "EncryptedAssertion", FakeSamlIdp.Ns);
        d.DocumentElement!.AppendChild(enc);
        Assert.Equal(SsoFailure.Encrypted, await Refused(FakeSamlIdp.Encode(d)));
    }

    [Fact]
    public async Task A_tenant_that_trusts_no_certificate_accepts_nothing() =>
        Assert.Equal(SsoFailure.UntrustedSigner, await Refused(_idp.Response(Opts()), new SamlSettings(_idp.EntityId, Sp, Acs, [], TimeSpan.FromSeconds(120), "groups")));
}
