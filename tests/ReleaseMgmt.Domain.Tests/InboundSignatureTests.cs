using System.Text;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-166: how a receiver verifies what a sender signed (constant-time compare, the replay window, every malformed shape refused without throwing).</summary>
public class InboundSignatureTests
{
    private const string Secret = "whsec_unit-test-secret";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"deployment\":{\"externalId\":\"x\"}}");
    private const long Now = 1_800_000_000;

    [Fact]
    public void GitHub_signature_matches_the_documented_format_and_only_the_exact_body()
    {
        var sig = InboundSignature.SignGitHub(Secret, Body);
        Assert.StartsWith("sha256=", sig);
        Assert.Equal(71, sig.Length);
        Assert.Equal(InboundSignatureResult.Ok, InboundSignature.VerifyGitHub(Secret, Body, sig));
        Assert.Equal(InboundSignatureResult.Ok, InboundSignature.VerifyGitHub(Secret, Body, sig.ToUpperInvariant().Replace("SHA256=", "sha256=")));
        Assert.Equal(InboundSignatureResult.Mismatch, InboundSignature.VerifyGitHub(Secret, Encoding.UTF8.GetBytes("{}"), sig));
        Assert.Equal(InboundSignatureResult.Mismatch, InboundSignature.VerifyGitHub("whsec_other", Body, sig));
        Assert.Equal(InboundSignatureResult.Missing, InboundSignature.VerifyGitHub(Secret, Body, null));
        Assert.Equal(InboundSignatureResult.Missing, InboundSignature.VerifyGitHub(Secret, Body, ""));
        foreach (var bad in new[] { "sha1=" + new string('a', 64), "sha256=" + new string('a', 63), "sha256=" + new string('z', 64), sig + "00", "nonsense" })
            Assert.Equal(InboundSignatureResult.Malformed, InboundSignature.VerifyGitHub(Secret, Body, bad));
    }

    [Fact]
    public void GitHub_known_answer_from_the_documentation_example()
    {
        // GitHub's own documented test vector: secret "It's a Secret to Everybody", payload "Hello, World!"
        Assert.Equal("sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17", InboundSignature.SignGitHub("It's a Secret to Everybody", Encoding.UTF8.GetBytes("Hello, World!")));
    }

    [Fact]
    public void Signed_scheme_is_the_outbound_scheme_and_checks_the_mac_before_the_window()
    {
        var (ts, sig) = InboundSignature.SignRequest(Secret, Now, "d-1", Encoding.UTF8.GetString(Body));
        Assert.Equal(InboundSignatureResult.Ok, InboundSignature.VerifySigned(Secret, ts, "d-1", Body, sig, Now));
        Assert.Equal(InboundSignatureResult.Ok, InboundSignature.VerifySigned(Secret, ts, "d-1", Body, sig, Now + ControlSignature.ToleranceSeconds));
        Assert.Equal(InboundSignatureResult.Ok, InboundSignature.VerifySigned(Secret, ts, "d-1", Body, sig, Now - ControlSignature.ToleranceSeconds));
        Assert.Equal(InboundSignatureResult.Stale, InboundSignature.VerifySigned(Secret, ts, "d-1", Body, sig, Now + ControlSignature.ToleranceSeconds + 1));
        Assert.Equal(InboundSignatureResult.Stale, InboundSignature.VerifySigned(Secret, ts, "d-1", Body, sig, Now - ControlSignature.ToleranceSeconds - 1));
        // a wrong secret on an old timestamp is a mismatch, never "stale": the window is only reported to a holder of the secret
        var (ts2, forged) = InboundSignature.SignRequest("whsec_other", Now, "d-1", Encoding.UTF8.GetString(Body));
        Assert.Equal(InboundSignatureResult.Mismatch, InboundSignature.VerifySigned(Secret, ts2, "d-1", Body, forged, Now + 100_000));
        // the delivery id and the timestamp are covered by the MAC
        Assert.Equal(InboundSignatureResult.Mismatch, InboundSignature.VerifySigned(Secret, ts, "d-2", Body, sig, Now));
        Assert.Equal(InboundSignatureResult.Mismatch, InboundSignature.VerifySigned(Secret, (Now + 1).ToString(), "d-1", Body, sig, Now));
        Assert.Equal(InboundSignatureResult.Mismatch, InboundSignature.VerifySigned(Secret, ts, "d-1", Encoding.UTF8.GetBytes("{}"), sig, Now));
    }

    [Fact]
    public void Signed_scheme_refuses_every_malformed_shape_without_throwing()
    {
        var (ts, sig) = InboundSignature.SignRequest(Secret, Now, "d-1", Encoding.UTF8.GetString(Body));
        Assert.Equal(InboundSignatureResult.Missing, InboundSignature.VerifySigned(Secret, null, "d-1", Body, sig, Now));
        Assert.Equal(InboundSignatureResult.Missing, InboundSignature.VerifySigned(Secret, ts, null, Body, sig, Now));
        Assert.Equal(InboundSignatureResult.Missing, InboundSignature.VerifySigned(Secret, ts, "d-1", Body, null, Now));
        foreach (var badTs in new[] { "abc", "-5", "1.5", "99999999999999999999", " 12" })
            Assert.Equal(InboundSignatureResult.Malformed, InboundSignature.VerifySigned(Secret, badTs, "d-1", Body, sig, Now));
        foreach (var badSig in new[] { "v2=" + new string('a', 64), "v1=" + new string('a', 10), "v1=" + new string('g', 64), sig[3..], "sha256=" + new string('a', 64) })
            Assert.Equal(InboundSignatureResult.Malformed, InboundSignature.VerifySigned(Secret, ts, "d-1", Body, badSig, Now));
        Assert.Equal(InboundSignatureResult.Malformed, InboundSignature.VerifySigned(Secret, ts, "d-1", [0xff, 0xfe, 0xfd], sig, Now));   // not UTF-8
    }
}
