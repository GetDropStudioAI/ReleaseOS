# Single sign-on and SCIM per tenant (REOS-200, upgrade 029)

A tenant (docs/TENANCY.md) brings its own identity provider: people sign in through it (OpenID Connect or SAML 2.0), it provisions and removes them over SCIM 2.0, and the tenant says which of its groups give which role. This is the SaaS edition's front door; a self-hosted install keeps `Auth:Oidc:*` and `Auth:RoleMap` exactly as they were (REOS-61 to 65) and can still use this too, for its one `default` tenant.

**Not verified against a real identity provider.** Everything below is proved against recorded fake providers (a fake OIDC provider and a fake SAML provider in `tests/ReleaseMgmt.Api.Tests/Sso/`), never a live one. A trial against Microsoft Entra ID and one of Okta or Keycloak is a human item: `docs/SSO_IDP_CHECKLIST.md`.

## The model (db/schema.sql, UPGRADE 029)

| Table | What it holds |
|---|---|
| `TenantIdentityProviders` | the tenant's one connection: protocol, issuer / entity ID, client id, single sign-on address, group claim, clock skew, `EnforceSso`, the workspace people join. `Status` is Draft, Active or Disabled. A CHECK refuses Active without what the protocol needs and `EnforceSso` without Active. |
| `TenantIdpCertificates` | the SAML signing certificates the tenant trusts (public only). Rotation = add the new one, retire the old one. A trigger refuses to retire the last trusted certificate of an active connection and refuses to activate a SAML connection with none. |
| `TenantGroupRoleMappings` | **the only way an identity gets a role**: a group (as the provider sends it) and one of the four roles. |
| `ScimTokens` | the bearer token the provider uses on `/scim/v2`. Only the SHA-256 is stored, like API tokens; the token is shown once. |
| `ScimUsers`, `ScimGroups`, `ScimGroupMembers` | what the provider pushed. `ScimUsers.Active` is the provider's word; the account's `IsActive` also needs a role. |
| `SsoAssertionReplays` | SAML assertion ids already accepted (per tenant, until they expire): replay protection that survives a restart and a race (the primary key). |

Every table carries `TenantId` (no `WorkspaceId`: the connection is the tenant's, above its workspaces) and a row never changes tenant (trigger). Triggers also refuse: a certificate on another tenant's provider, a provisioned person or group member of another tenant, a "join" workspace of another tenant, and **a `Users` row bound to an identity whose issuer belongs to another tenant's connection** (`trg_Sso_Identity_Tenant*`). An issuer is unique across tenants (`UX_TenantIdp_Issuer`).

Secrets are never rows (CLAUDE.md rule 11): the OIDC client secret is an ASP.NET Data Protection file `{secrets}/tenant-sso/{tenant}/oidc.secret` (the purpose names the tenant, so a copy in another tenant's folder cannot be read); SAML needs no secret of ours (we do not sign requests or accept encrypted assertions, and our metadata says so); SCIM tokens are hashed.

## Signing in

Addresses (shown on the screen, Admin > Integrations > Single sign-on, with the tenant's short name `acme`):

- `GET /sso/acme/login` starts the sign-in (the sign-in page has an "Organisation" field that goes here).
- OIDC: redirect address `/sso/acme/oidc/callback`.
- SAML: entity ID and metadata `/sso/acme/saml/metadata`, assertion consumer (HTTP-POST) `/sso/acme/saml/acs`. IdP-initiated sign-in is not accepted.
- `Sso:PublicBaseUrl` names the public address when a proxy rewrites the host; otherwise the request's own address is used.

**The tenant is the address's, never the identity's.** An assertion or token is checked against that tenant's certificates, issuer and client; the account it lands on is that tenant's. An email that belongs to an account of another tenant is refused with the same answer whoever holds it (`identity-conflict`).

### OpenID Connect

Authorization code flow with `state` (single use, ten minutes, held in memory, bound to the browser by a cookie), `nonce` (compared to the ID token's), PKCE S256 (the verifier goes only to the token endpoint) and the client secret (post or basic, as discovery says; a public client works with PKCE alone). The ID token is accepted only when: its signature verifies against the provider's published keys (RS/PS/ES algorithms only: no `none`, no HMAC keyed with the public key); `iss` is exactly the configured issuer (discovery must report the same issuer, so providers cannot be swapped); the audience is our client id (and `azp` is ours when there are several); it has not expired (clock skew from the connection, our clock); the nonce matches; it has a subject. Every endpoint discovery names must be https. Keys are cached an hour and fetched again once when a token names an unknown key (rotation). All provider calls go through the SSRF-guarded connector client (no private addresses, no redirects, bounded time and size).

### SAML 2.0

`SamlResponseValidator` (security-critical; `SamlResponseValidatorTests` has a negative test for each check): DTDs refused; exactly one `Assertion`, a direct child of the Response; every `ID` unique; a `Signature` only as a direct child of the Response or the Assertion (these three stop XML signature wrapping); at least one of the two signed, every signature present must verify; a signature is an enveloped signature whose single reference is the element it sits in, RSA-SHA256 or stronger, only enveloped + exc-c14n transforms, verified against a **stored** certificate (key info inside the response is never trusted); then, from the covered assertion only: Status success, Issuer of both = the configured entity ID, Destination and every Recipient = our consumer address, `InResponseTo` = the request this browser's session started (single-use `RelayState`, and over https a `SameSite=None; Secure` binding cookie), audience = our entity ID, `NotBefore` / `NotOnOrAfter` with the connection's clock skew, a persistent / email / unspecified NameID (transient refused). Replay is checked **last**, so a forged response cannot fill the cache. A SHA-1 signature is refused.

## Roles: only through the table

A person's role = the first of Viewer, Release Manager, Release Train Engineer, Governance Officer (the same rule as `Auth:RoleMap`) among the roles their groups map to, where their groups are those the provider sent at sign-in plus those it pushed over SCIM. **No mapped group, no role, no sign-in (`no-role`), and no account is created.** There is no default role and an app role spelled in a claim is just a value to look up. The person joins the tenant's sign-in workspace (the connection's choice, else the tenant's oldest) with that role; `WorkspaceResolution` then reads it as for everyone.

## SCIM

`/scim/v2` (RFC 7643/7644): `ServiceProviderConfig`, `ResourceTypes`, `Schemas`, `Users` and `Groups` (list with `attr eq "value"` filters and paging, get, create, replace, patch, delete). Bearer token only; the token's tenant is the whole world of the request, so another tenant's id answers 404 as if absent. A person created over SCIM is **inactive until a mapped group gives a role**; linking an existing account of the tenant makes it follow the table too (so map the groups first, then provision the administrators). Attributes ReleaseOS does not store are accepted and ignored (identity providers require that). A revoked or expired token raises a SyncAlerts row (the provider is probably still using it).

### Deprovisioning: how fast access ends (measured by `ScimTests`)

When the provider sets `active:false` or deletes a person (or removes their last mapped group, or an administrator removes a mapping):

1. `Users.IsActive` becomes 0 in the same transaction as the audit row.
2. In the process that handled the request, the session check is dropped and the person's live SignalR connections close **at once**; their next request is refused 401 (`ScimTests.A_removed_person_loses_access_at_once...`: patch, put and delete).
3. Another process holding the session refuses it at its next check, **at most `Auth:SessionRecheckSeconds` (default 10) seconds later** (`...within_the_documented_recheck_time`: still served at 5 s, refused at 11 s).
4. API tokens, calendar feeds and sign-in all check the account's activity, so they stop too; sign-in is refused (`deactivated`) and never reactivates the account.

A person removed only at the provider, with no SCIM, loses access when their session reaches `Auth:Session:AbsoluteHours` (default 12). The screen says all of this in words.

## Enforcing single sign-on

`EnforceSso` closes every other way in for the tenant's people: the development sign-in and the host's shared OIDC refuse them (`sso-required`). It is refused until the administrator has themselves signed in through the connection (lockout guard) and is turned off with the connection.

## Audit, versions, alerts

Every administrator change and every SCIM change writes one `AuditEvents` row in the same transaction, stamped with the tenant and filed in the tenant's sign-in workspace (actor: the administrator, or null for the provider), and bumps `Version` (administrator calls take `If-Match`). A failure never stays silent: a refused signature, token or discovery raises one SyncAlerts row (source SyncEngine, deduplicated per tenant and class) with the live push; an unreadable SCIM body or an unexpected SCIM failure the same.

## Configuration

| Key | Default | Meaning |
|---|---|---|
| `Sso:PublicBaseUrl` | the request's address | the address a tenant registers at its identity provider, when a proxy hides it |
| `Auth:SessionRecheckSeconds` | 10 | how long a process trusts "this person is active" (the deprovisioning bound above) |
| `Auth:Session:AbsoluteHours` | 12 | the longest a session lives |
| `Sync:Credentials:Directory` | `secrets` beside the database | where the Data Protection files live; back it up with the key ring |

## Where it is tested

`SamlResponseValidatorTests` (every SAML check), `TenantOidcSignInTests` (OIDC checks, role mapping, tenant isolation, enforcement, secrets), `TenantSamlSignInTests` (SAML at the edge, rotation, cross-tenant), `ScimTests` (tokens, tenant isolation, roles, deprovisioning, protocol), the schema oracle on SQLite and Postgres, `EndpointRoleMatrixTests`, `sso.spec.ts` (screens, axe in both themes).
