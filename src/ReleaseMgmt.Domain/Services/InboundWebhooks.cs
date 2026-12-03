using System.Security.Cryptography;
using System.Text;

namespace ReleaseMgmt.Domain.Services;

/// <summary>Guard names of the inbound webhooks (REOS-166). They are the <c>guard</c> member of the answer's body.</summary>
public static class InboundGuards
{
    public const string Invalid = "InboundInvalid";                         // name or source refused (admin), or a missing/odd header (receiver)
    public const string DuplicateName = "InboundDuplicateName";             // the name is already an endpoint of this workspace
    public const string TooMany = "InboundTooMany";                         // the workspace has the most endpoints it may have
    public const string NotReplayable = "InboundNotReplayable";             // only a dead letter can be replayed
    public const string UnknownEndpoint = "InboundUnknownEndpoint";         // 404: no such receiver (the same answer for a malformed id)
    public const string Paused = "InboundPaused";                           // 423: the receiver is paused
    public const string SignatureInvalid = "InboundSignatureInvalid";       // 401: missing, malformed or wrong signature (one answer for all, so the caller learns nothing)
    public const string Replayed = "InboundTimestampOutsideWindow";         // 401: a genuine signature on a request older (or newer) than the replay window
    public const string DeliveryConflict = "InboundDeliveryConflict";       // 409: a delivery id seen before with a different body
    public const string PayloadInvalid = "InboundPayloadInvalid";           // 422: verified, but the body is not an event the source's mapper understands
    public const string Throttled = "InboundThrottled";                     // 429
    public const string SecretUnavailable = "InboundSecretUnavailable";     // 503: the endpoint's secret cannot be read (the key ring changed); rotate it
}

/// <summary>The sources a receiver is made for. The source picks the signature scheme and the mapper; the receiver never trusts a header to choose either.</summary>
public static class InboundSources
{
    public const string GitHub = "GitHub", Jenkins = "Jenkins", ArgoCD = "ArgoCD", Generic = "Generic", Jira = "Jira";
    public static readonly string[] All = [GitHub, Jenkins, ArgoCD, Generic, Jira];
    public static bool IsValid(string? s) => s is not null && All.Contains(s, StringComparer.Ordinal);
    /// <summary>GitHub signs the raw body with <c>X-Hub-Signature-256</c> and identifies a delivery with <c>X-GitHub-Delivery</c>; every other source signs the X-ReleaseOS-* scheme (<see cref="ControlSignature"/>).</summary>
    public static bool UsesGitHubScheme(string source) => source == GitHub;
    /// <summary>REOS-168: Jira Cloud signs the raw body with <c>X-Hub-Signature: sha256=hex</c> (the same MAC as GitHub's, another header) and names a delivery with <c>X-Atlassian-Webhook-Identifier</c>. Like GitHub it sends no signed timestamp, so replay protection is the delivery id and the body hash.</summary>
    public static bool UsesHubScheme(string source) => source is GitHub or Jira;
}

public enum InboundSignatureResult { Ok, Missing, Malformed, Mismatch, Stale }

/// <summary>
/// Verifies what a sender signed. Never throws for bad input and never compares secrets or MACs with <c>==</c>: every comparison is <see cref="CryptographicOperations.FixedTimeEquals"/>.
/// <b>GitHub</b>: <c>X-Hub-Signature-256: sha256=hex(HMAC-SHA256(secret, rawBody))</c>. GitHub sends no timestamp, so the replay protection of that source is the delivery id (kept, see
/// <c>Webhooks:In:RetentionDays</c>), not a window. <b>Signed</b> (Jenkins, Argo CD, generic): the scheme the outbound webhooks use, <c>X-ReleaseOS-Timestamp</c> (Unix seconds),
/// <c>X-ReleaseOS-Delivery</c> and <c>X-ReleaseOS-Signature: v1=hex(HMAC-SHA256(secret, "{timestamp}.{deliveryId}.{body}"))</c>, with a timestamp more than
/// <see cref="ControlSignature.ToleranceSeconds"/> from the receiver's clock refused. The MAC is checked before the timestamp, so "too old" is only ever said to a caller who holds the secret.
/// </summary>
public static class InboundSignature
{
    public const string GitHubSignatureHeader = "X-Hub-Signature-256", GitHubDeliveryHeader = "X-GitHub-Delivery", GitHubEventHeader = "X-GitHub-Event",
        JiraSignatureHeader = "X-Hub-Signature", JiraDeliveryHeader = "X-Atlassian-Webhook-Identifier";
    public const string EventHeader = "X-ReleaseOS-Event";
    private const string GitHubPrefix = "sha256=";

    public static string SignGitHub(string secret, ReadOnlySpan<byte> body) =>
        GitHubPrefix + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    public static InboundSignatureResult VerifyGitHub(string secret, ReadOnlySpan<byte> body, string? header)
    {
        if (string.IsNullOrEmpty(header)) return InboundSignatureResult.Missing;
        if (header.Length != GitHubPrefix.Length + 64 || !header.StartsWith(GitHubPrefix, StringComparison.Ordinal) || !IsHex(header.AsSpan(GitHubPrefix.Length))) return InboundSignatureResult.Malformed;
        var expected = Encoding.ASCII.GetBytes(SignGitHub(secret, body));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(header.ToLowerInvariant())) ? InboundSignatureResult.Ok : InboundSignatureResult.Mismatch;
    }

    /// <param name="body">The raw request body; it must be valid UTF-8 (otherwise <see cref="InboundSignatureResult.Malformed"/>).</param>
    public static InboundSignatureResult VerifySigned(string secret, string? timestampHeader, string? deliveryId, ReadOnlySpan<byte> body, string? signatureHeader, long nowUnixSeconds, int toleranceSeconds = ControlSignature.ToleranceSeconds)
    {
        if (string.IsNullOrEmpty(signatureHeader) || string.IsNullOrEmpty(timestampHeader) || string.IsNullOrEmpty(deliveryId)) return InboundSignatureResult.Missing;
        if (!long.TryParse(timestampHeader, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ts)) return InboundSignatureResult.Malformed;
        if (signatureHeader.Length != ControlSignature.Version.Length + 1 + 64 || !signatureHeader.StartsWith(ControlSignature.Version + "=", StringComparison.Ordinal)
            || !IsHex(signatureHeader.AsSpan(ControlSignature.Version.Length + 1))) return InboundSignatureResult.Malformed;
        string text;
        try { text = new UTF8Encoding(false, true).GetString(body); }
        catch (ArgumentException) { return InboundSignatureResult.Malformed; }
        var expected = Encoding.ASCII.GetBytes(ControlSignature.Sign(secret, ts, deliveryId, text));
        if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(signatureHeader.ToLowerInvariant()))) return InboundSignatureResult.Mismatch;
        return Math.Abs(nowUnixSeconds - ts) > toleranceSeconds ? InboundSignatureResult.Stale : InboundSignatureResult.Ok;
    }

    /// <summary>What a sender does (the tests and docs/DEVELOPERS.md use it): the three headers for a body.</summary>
    public static (string Timestamp, string Signature) SignRequest(string secret, long unixSeconds, string deliveryId, string body) =>
        (unixSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), ControlSignature.Sign(secret, unixSeconds, deliveryId, body));

    private static bool IsHex(ReadOnlySpan<char> s)
    {
        foreach (var c in s) if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }
}
