namespace ReleaseMgmt.Infrastructure.Sso;

/// <summary>
/// An identity an identity provider has vouched for, after every protocol check (REOS-200). <see cref="Issuer"/> is the connection's issuer (OIDC <c>iss</c>, SAML entityID) and, with
/// <see cref="Subject"/>, is who the person is (<c>Users.IdpIssuer</c> + <c>Users.IdpSubject</c>); email is contact data that follows the provider. <see cref="Groups"/> are the values the provider sent
/// (group claim or attribute, and OIDC roles): they give a role only through <c>TenantGroupRoleMappings</c>.
/// </summary>
public sealed record ExternalIdentity(string Issuer, string Subject, string? Email, bool EmailVerified, string? Name, IReadOnlyList<string> Groups);

/// <summary>Why a sign-in protocol check refused (kept for logs and tests; only <see cref="SsoException.Code"/> ever reaches a browser).</summary>
public enum SsoFailure
{
    Malformed, Unsigned, BadSignature, UntrustedSigner, WeakAlgorithm, Wrapping, Encrypted, MultipleAssertions, Status, Issuer, Audience, Destination, Recipient, InResponseTo,
    Expired, NotYetValid, Replay, NoSubject, State, Nonce, Token, Discovery, Exchange, NoKeys,
}

/// <summary>A sign-in the protocol checks refused. <see cref="Code"/> is the fixed reason code for the sign-in page (<c>OidcSignIn.Reasons</c>); the message is for the log, never for the browser.</summary>
public sealed class SsoException(SsoFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public SsoFailure Failure { get; } = failure;
    public string Code => Failure is SsoFailure.Replay or SsoFailure.State or SsoFailure.Expired ? "expired" : "failed";
}

/// <summary>Store of the SAML assertion ids already accepted: an id is accepted once per tenant until it (plus the clock skew) has expired.</summary>
public interface IAssertionReplayStore
{
    /// <summary>True when the id was new and is now remembered; false when it has been seen (a replay).</summary>
    Task<bool> TryRememberAsync(string tenantId, string assertionId, DateTime expiresAt, CancellationToken ct);
}
