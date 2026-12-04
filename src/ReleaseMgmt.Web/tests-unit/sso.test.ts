import assert from 'node:assert/strict'
import test from 'node:test'
import {
  MAPPING_NOTE, SECRET_NOTE, activateBlocked, certState, connectionState, deprovisionNote, enforceBlocked, formOf, mappingError, organisationLoginPath, providerError, roleLabel, tokenState, validSlug,
  type Cert, type Idp, type SsoState,
} from '../src/sso/ssoLogic.ts'
import { TABS } from '../src/integrations/integrationsLogic.ts'
import { signInMessage } from '../src/signinReason.ts'

// REOS-200: the pure parts of the Single sign-on tab. Statuses are words with a tone, what is not allowed yet says why, and nothing here can hold a secret.

const idp = (o: Partial<Idp> = {}): Idp => ({ id: 'i1', protocol: 'Oidc', status: 'Draft', displayName: 'Acme Entra', issuer: 'https://login.example/acme/v2.0', clientId: 'c', ssoUrl: null, groupClaim: 'groups', enforceSso: false, clockSkewSeconds: 120, defaultWorkspaceId: null, secretSet: true, secretSetAt: null, version: 1, ...o })
const cert = (o: Partial<Cert> = {}): Cert => ({ id: 'c1', thumbprint: 'a'.repeat(64), subject: 'CN=Fake IdP', notBeforeAt: '2026-01-01T00:00:00Z', notAfterAt: '2028-01-01T00:00:00Z', status: 'Active', addedAt: '2026-12-01T00:00:00Z', retiredAt: null, expired: false, version: 1, ...o })
const state = (o: Partial<SsoState> = {}): SsoState => ({
  provider: idp(), certificates: [], mappings: [{ id: 'm1', externalGroup: 'rms', role: 'ReleaseManager', version: 1 }], scimTokens: [], tenantId: 't', tenantSlug: 'acme', workspaces: [], scimUsers: 0, scimGroups: 0, boundPeople: 0,
  roles: ['Viewer', 'ReleaseManager', 'RTE', 'GovernanceOfficer'], urls: { login: '', acs: '', metadata: '', oidcRedirect: '', entityId: '', scim: '' }, deprovisioning: { sessionRecheckSeconds: 10, absoluteSessionHours: 12 }, ...o,
})

test('every state of the connection is a word, never a colour alone', () => {
  assert.deepEqual([connectionState(null).word, connectionState(idp()).word, connectionState(idp({ status: 'Active' })).word, connectionState(idp({ status: 'Active', enforceSso: true })).word, connectionState(idp({ status: 'Disabled' })).word],
    ['Not set up', 'Draft', 'Active', 'Active, enforced', 'Off'])
  assert.equal(connectionState(idp({ status: 'Active' })).tone, 'success')
  assert.match(connectionState(idp({ status: 'Disabled', enforceSso: false })).detail, /enforcement is off/i)
})

test('a certificate is Trusted, Expires soon, Expired or Retired, with what to do about it', () => {
  const now = new Date('2026-12-04T00:00:00Z')
  assert.equal(certState(cert(), now).word, 'Trusted')
  const soon = certState(cert({ notAfterAt: '2026-12-20T00:00:00Z' }), now)
  assert.equal(soon.word, 'Expires soon'); assert.match(soon.detail, /16 days left/)
  assert.equal(certState(cert({ notAfterAt: '2026-12-01T00:00:00Z', expired: true }), now).word, 'Expired')
  assert.equal(certState(cert({ status: 'Retired' }), now).word, 'Retired')
  assert.equal(certState(cert({ notAfterAt: '2026-12-05T00:00:00Z' }), now).detail, '1 day left: add the new certificate before then.')
})

test('a SCIM token is Active, Expired or Revoked in words', () => {
  const t = { id: 't', name: 'Entra', prefix: 'scim_ab', expiresAt: null, createdAt: '', lastUsedAt: null, revokedAt: null, version: 1 }
  assert.equal(tokenState({ ...t, state: 'Active' }).detail, 'Not used yet.')
  assert.equal(tokenState({ ...t, state: 'Active', lastUsedAt: '2026-12-03T00:00:00Z' }).detail, 'In use.')
  assert.equal(tokenState({ ...t, state: 'Expired' }).word, 'Expired')
  assert.equal(tokenState({ ...t, state: 'Revoked' }).word, 'Revoked')
})

test('turning on is refused, with the reason, until the connection can work', () => {
  assert.match(activateBlocked(state({ provider: null }))!, /Save the connection first/)
  assert.equal(activateBlocked(state()), null)
  assert.match(activateBlocked(state({ mappings: [] }))!, /group-to-role mapping/)
  const saml = state({ provider: idp({ protocol: 'Saml', issuer: 'e', ssoUrl: 'https://x/sso' }) })
  assert.match(activateBlocked(saml)!, /signing certificate/)
  assert.equal(activateBlocked({ ...saml, certificates: [cert()] }), null)
  assert.equal(activateBlocked({ ...saml, certificates: [cert({ status: 'Retired' })] }) !== null, true)   // a retired certificate is not trust
  assert.match(activateBlocked(state({ provider: idp({ status: 'Active' }) }))!, /already on/)
})

test('enforcing is refused until the connection is on and someone has signed in through it, so nobody is locked out', () => {
  assert.match(enforceBlocked(state())!, /Turn the connection on first/)
  assert.match(enforceBlocked(state({ provider: idp({ status: 'Active' }), boundPeople: 0 }))!, /Sign in once through the connection yourself/)
  assert.equal(enforceBlocked(state({ provider: idp({ status: 'Active' }), boundPeople: 1 })), null)
  assert.match(enforceBlocked(state({ provider: idp({ status: 'Active', enforceSso: true }), boundPeople: 1 }))!, /already enforced/)
})

test('the form checks what the server checks, in words', () => {
  const ok = formOf(idp())
  assert.equal(providerError(ok), null)
  assert.match(providerError({ ...ok, displayName: ' ' })!, /name/)
  assert.match(providerError({ ...ok, issuer: 'http://insecure' })!, /https/)
  assert.match(providerError({ ...ok, clientId: '' })!, /client id/)
  assert.match(providerError({ ...ok, clockSkewSeconds: 301 })!, /0 to 300/)
  const saml = { ...ok, protocol: 'Saml' as const, issuer: 'entity', ssoUrl: 'http://no' }
  assert.match(providerError(saml)!, /single sign-on address/)
  assert.equal(providerError({ ...saml, ssoUrl: 'https://idp/sso' }), null)
  assert.equal(formOf(null).groupClaim, 'groups'); assert.equal(formOf(null).clockSkewSeconds, 120)
})

test('a mapping needs a group and a real role', () => {
  const roles = ['Viewer', 'RTE']
  assert.equal(mappingError('release-managers', 'RTE', roles), null)
  assert.match(mappingError('  ', 'RTE', roles)!, /exactly as/)
  assert.match(mappingError('g', 'Admin', roles)!, /Choose a role/)
  assert.match(mappingError('x'.repeat(256), 'RTE', roles)!, /255/)
  assert.equal(roleLabel('GovernanceOfficer'), 'Governance Officer')
})

test('the words state the rules: no default role, secrets are write-only, and how fast a removed person loses access', () => {
  assert.match(MAPPING_NOTE, /only from a group listed here/)
  assert.match(MAPPING_NOTE, /cannot sign in/)
  assert.match(SECRET_NOTE, /never in the database/)
  const d = deprovisionNote({ sessionRecheckSeconds: 10, absoluteSessionHours: 12 })
  assert.match(d, /close at once/); assert.match(d, /within 10 seconds/); assert.match(d, /12 hours/)
})

test('the organisation a person types becomes a sign-in address, and nothing else does', () => {
  assert.equal(organisationLoginPath(' Acme '), '/sso/acme/login')
  assert.equal(validSlug('acme-corp'), true)
  for (const bad of ['', 'a b', 'a/b', '../x', 'acme?x=1', 'a'.repeat(41)]) assert.equal(validSlug(bad), false, bad)
  assert.equal(organisationLoginPath('a/b?c'), '/sso/a%2Fb%3Fc/login')   // never a path of its own
})

test('the Single sign-on tab is in Integrations, and the new refusal codes have words', () => {
  assert.ok(TABS.some(t => t.id === 'sso' && t.label === 'Single sign-on'))
  for (const code of ['deactivated', 'sso-required', 'sso-unavailable']) assert.doesNotMatch(signInMessage(`?signin=${code}`)!, /did not complete/, code)
  assert.match(signInMessage('?signin=sso-required')!, /own single sign-on/)
  assert.match(signInMessage('?signin=whatever-else')!, /did not complete/)   // an unknown code never shows as-is
})
