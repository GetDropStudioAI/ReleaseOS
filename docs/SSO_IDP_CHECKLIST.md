# Real identity provider trial (REOS-200): a human item

Nothing in this repository has been run against a live identity provider. Do this once against Microsoft Entra ID and once against Okta or Keycloak, then tick the story's "tested against a real identity provider" line and the handoff's "never tested against a real IdP" gap. Use a test tenant of the product and a test directory; never a production one. Record the date, the provider and what differed.

## Before you start

- [ ] A tenant exists with an administrator who can sign in (development sign-in or the host's OIDC), and a workspace.
- [ ] The app is reachable over **https** at its public address (`Sso:PublicBaseUrl` set if a proxy hides it).
- [ ] Two test people in the directory: one in a group you will map (`release-managers`), one in none.

## OpenID Connect (Entra ID, then Okta or Keycloak)

1. Register an application; redirect address = the one on the screen (`/sso/<tenant>/oidc/callback`); create a client secret.
2. Admin > Integrations > Single sign-on: protocol OpenID Connect, issuer (Entra: `https://login.microsoftonline.com/<tenant-id>/v2.0`), client id; store the secret; add a mapping for the group (Entra: the group's **object id**, with the `groups` claim enabled in the token configuration; Okta: a `groups` claim filter).
3. Turn on. Expect: success if the issuer answers; a readable failure if not.
4. Sign out, open the sign-in page, enter the organisation name. Expect: the provider's login, then back signed in with the mapped role; the second person is refused with "no role".
5. Look for: an Entra "groups overage" (a person in more than 200 groups gets no `groups` claim: they are refused `no-role`; use app roles or filter groups), the `email` claim missing (refused `no-email`), `email_verified` absent (fine for new accounts; an existing unbound account is adopted only when it is true).

## SAML 2.0 (Entra ID, then Okta or Keycloak)

1. Create the enterprise application; entity ID and assertion consumer address = the ones on the screen (or import our metadata); name ID = email or persistent; add a group attribute (Entra: "groups"; map by object id).
2. Admin: protocol SAML, **Import metadata** (paste the provider's federation metadata XML); check the certificate is listed as Trusted with its expiry; add the group mapping.
3. Turn on. Sign in as in the OIDC steps. Expect the mapped role.
4. **Rotate**: have the provider add a second signing certificate, add it in the screen (or re-import metadata), switch the provider to sign with it, sign in, then retire the old one. Expect no failed sign-in in between.
5. Check: signed assertion or signed response (both accepted), SHA-256 or stronger (SHA-1 is refused), clock skew inside 120 s.

## SCIM (Entra provisioning, Okta SCIM app, or a Keycloak SCIM plugin)

1. Create a SCIM token on the screen; give the provider the address and the token (bearer).
2. Run the provider's "test connection". Expect success.
3. Map the groups **first**, then assign a test person and the group to the app. Expect: the person appears in the app active with the mapped role within one provisioning cycle; a person with no mapped group is created inactive.
4. **Removal time**: unassign or disable the person at the provider; note the time the provider sent the request (its provisioning log) and the time the person's next request is refused. On the same host it is immediate; the documented bound is `Auth:SessionRecheckSeconds` seconds across processes. Record the real figure here: ______
5. Look for: the provider's behaviour on `PATCH` (`Replace active "False"`), on group member removal, and on a 409 for a person that exists.

## Results

| Provider | Date | OIDC | SAML | SCIM | Removal time | Notes |
|---|---|---|---|---|---|---|
| Entra ID | | | | | | |
| Okta or Keycloak | | | | | | |
