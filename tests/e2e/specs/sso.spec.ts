import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type Route } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'

// REOS-200: a tenant's single sign-on and SCIM settings, as an Integrations tab. The e2e host has no identity provider (and no test may call a live one), so the /sso calls are answered by a recorded fake in this file
// (page.route) that keeps the state a real host would, and every write the screen makes is recorded: the spec proves what a person sees (the rules in words: no group, no role), that nothing that changes who can sign in happens
// before its dialog is confirmed (Cancel sends nothing), that enforcing is refused until the administrator has signed in through the connection, that a secret is cleared from the page once sent and is never shown, that a SCIM
// token is shown once, and that the screen is axe-clean in both themes. The real paths (SAML signature checks, OIDC state/nonce/PKCE, SCIM, tenant isolation, deprovisioning time) are TenantOidcSignInTests, TenantSamlSignInTests,
// SamlResponseValidatorTests and ScimTests against recorded fake providers, never a live one. No checkbox or switch anywhere.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000
const SECRET = 'oidc-secret-for-the-spec-only'

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

type Recorded = { method: string; path: string; body: unknown; ifMatch: string | null }
type Seed = 'empty' | 'oidc' | 'saml'
const ROLES = ['Viewer', 'ReleaseManager', 'RTE', 'GovernanceOfficer']
const THUMB = 'a'.repeat(64)

/** A fake of the /sso endpoints with the shapes the API returns. */
async function fakeSso(page: Page, seed: Seed, o: { bound?: number } = {}) {
  const calls: Recorded[] = []
  const state = {
    provider: seed === 'empty' ? null as null | Record<string, unknown> : {
      id: 'p1', protocol: seed === 'saml' ? 'Saml' : 'Oidc', status: 'Draft', displayName: seed === 'saml' ? 'Acme SAML' : 'Acme Entra', issuer: seed === 'saml' ? 'https://idp.acme.example/entity' : 'https://login.acme.example/v2.0',
      clientId: seed === 'saml' ? null : 'client-1', ssoUrl: seed === 'saml' ? 'https://idp.acme.example/sso' : null, groupClaim: 'groups', enforceSso: false, clockSkewSeconds: 120, defaultWorkspaceId: null, secretSet: seed === 'oidc', secretSetAt: null, version: 1,
    },
    certificates: seed === 'saml' ? [{ id: 'c1', thumbprint: THUMB, subject: 'CN=Acme IdP', notBeforeAt: '2026-01-01T00:00:00Z', notAfterAt: '2029-01-01T00:00:00Z', status: 'Active', addedAt: '2026-12-01T00:00:00Z', retiredAt: null, expired: false, version: 1 }] as Record<string, unknown>[] : [],
    mappings: seed === 'empty' ? [] as Record<string, unknown>[] : [{ id: 'm1', externalGroup: 'release-managers', role: 'ReleaseManager', version: 1 }],
    scimTokens: [] as Record<string, unknown>[],
    tenantId: 'tn-acme', tenantSlug: 'acme', workspaces: [{ id: 'w1', name: 'Acme prod', slug: 'acme-prod' }], scimUsers: 0, scimGroups: 0, boundPeople: o.bound ?? 0, roles: ROLES,
    urls: { login: 'https://app.example/sso/acme/login', acs: 'https://app.example/sso/acme/saml/acs', metadata: 'https://app.example/sso/acme/saml/metadata', oidcRedirect: 'https://app.example/sso/acme/oidc/callback', entityId: 'https://app.example/sso/acme/saml/metadata', scim: 'https://app.example/scim/v2' },
    deprovisioning: { sessionRecheckSeconds: 10, absoluteSessionHours: 12 },
  }
  const body = (route: Route) => { try { return route.request().postDataJSON() } catch { return null } }
  const provider = () => state.provider as Record<string, unknown>
  const bump = () => { provider().version = (provider().version as number) + 1; return provider() }
  await page.route('**/api/v1/sso**', async route => {
    const req = route.request(); const path = new URL(req.url()).pathname; const m = req.method()
    if (m !== 'GET') calls.push({ method: m, path, body: body(route), ifMatch: req.headers()['if-match'] ?? null })
    if (m === 'GET' && path === '/api/v1/sso') return route.fulfill({ json: state })
    if (m === 'PUT' && path === '/api/v1/sso/provider') { const b = body(route) as Record<string, unknown>; state.provider = { id: 'p1', status: 'Draft', enforceSso: false, secretSet: false, secretSetAt: null, version: 1, ...(state.provider ?? {}), ...b }; return route.fulfill({ json: state.provider }) }
    if (m === 'PUT' && path === '/api/v1/sso/oidc-secret') { provider().secretSet = true; return route.fulfill({ json: bump() }) }
    if (m === 'DELETE' && path === '/api/v1/sso/oidc-secret') { provider().secretSet = false; return route.fulfill({ json: bump() }) }
    if (m === 'POST' && path === '/api/v1/sso/provider:import-metadata') {
      state.provider = { id: 'p1', protocol: 'Saml', status: 'Draft', displayName: 'SAML identity provider', issuer: 'https://idp.acme.example/entity', clientId: null, ssoUrl: 'https://idp.acme.example/sso', groupClaim: 'groups', enforceSso: false, clockSkewSeconds: 120, defaultWorkspaceId: null, secretSet: false, secretSetAt: null, version: 1 }
      state.certificates = [{ id: 'c1', thumbprint: THUMB, subject: 'CN=Acme IdP', notBeforeAt: '2026-01-01T00:00:00Z', notAfterAt: '2029-01-01T00:00:00Z', status: 'Active', addedAt: '2026-12-01T00:00:00Z', retiredAt: null, expired: false, version: 1 }]
      return route.fulfill({ json: state.provider })
    }
    if (m === 'POST' && path === '/api/v1/sso/provider:activate') { provider().status = 'Active'; return route.fulfill({ json: bump() }) }
    if (m === 'POST' && path === '/api/v1/sso/provider:disable') { provider().status = 'Disabled'; provider().enforceSso = false; return route.fulfill({ json: bump() }) }
    if (m === 'POST' && path === '/api/v1/sso/provider:enforce') { provider().enforceSso = true; return route.fulfill({ json: bump() }) }
    if (m === 'POST' && path === '/api/v1/sso/provider:unenforce') { provider().enforceSso = false; return route.fulfill({ json: bump() }) }
    if (m === 'POST' && path === '/api/v1/sso/certificates') { const c = { id: 'c2', thumbprint: 'b'.repeat(64), subject: 'CN=Rotated IdP', notBeforeAt: '2026-12-01T00:00:00Z', notAfterAt: '2030-01-01T00:00:00Z', status: 'Active', addedAt: '2026-12-04T00:00:00Z', retiredAt: null, expired: false, version: 1 }; state.certificates.push(c); return route.fulfill({ json: c }) }
    if (m === 'POST' && path.endsWith(':retire')) { const c = state.certificates.find(x => x.id === path.split('/')[5].split(':')[0])!; c.status = 'Retired'; c.retiredAt = '2026-12-04T00:00:00Z'; return route.fulfill({ json: c }) }
    if (m === 'PUT' && path === '/api/v1/sso/mappings') {
      const b = body(route) as { group: string; role: string }; const ex = state.mappings.find(x => x.externalGroup === b.group)
      if (ex) ex.role = b.role; else state.mappings.push({ id: 'm' + (state.mappings.length + 1), externalGroup: b.group, role: b.role, version: 1 })
      return route.fulfill({ json: state.mappings.at(-1) })
    }
    if (m === 'DELETE' && path.startsWith('/api/v1/sso/mappings/')) { state.mappings = state.mappings.filter(x => x.id !== path.split('/').pop()); return route.fulfill({ json: true }) }
    if (m === 'POST' && path === '/api/v1/sso/scim-tokens') {
      const t = { id: 't1', name: (body(route) as { name: string }).name, prefix: 'scim_Ab3', expiresAt: null, state: 'Active', createdAt: '2026-12-04T00:00:00Z', lastUsedAt: null, revokedAt: null, version: 1 }
      state.scimTokens.push(t); return route.fulfill({ json: { token: t, secret: 'scim_Ab3-the-only-time-this-is-shown-1234567890' } })
    }
    if (m === 'DELETE' && path.startsWith('/api/v1/sso/scim-tokens/')) { const t = state.scimTokens[0]; t.state = 'Revoked'; return route.fulfill({ json: t }) }
    return route.continue()
  })
  return { calls, state }
}

const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openSso(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'Single sign-on').click()
  await expect(page.getByRole('heading', { level: 2, name: 'Connection' })).toBeVisible()
}

test('a Viewer has no Integrations page and no SSO call is made', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/sso')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `sso-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText('You cannot manage integrations')).toBeVisible()
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
})

test('the tab starts empty, says the rules in words, and offers nothing it cannot do; no checkbox, radio or switch', async ({ page }) => {
  await fakeSso(page, 'empty')
  await signIn(page, `sso-empty-${stamp}@example.com`, 'RTE')
  await openSso(page)
  await expect(page.getByText(/there is no default role/)).toBeVisible()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Not set up')
  await expect(page.getByText('No mapping yet')).toBeVisible()
  await expect(page.getByText(/nobody gets a role, and nobody can sign in/)).toBeVisible()
  await expect(page.getByRole('button', { name: 'Turn on' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Enforce single sign-on' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Add mapping' })).toBeDisabled()
  await expect(page.getByText(/removes someone \(SCIM\)|When someone is removed/).first()).toBeVisible()
  await expect(page.getByText(/within 10 seconds/)).toBeVisible()
  await expect(page.getByText(/12 hours/)).toBeVisible()
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('saving an OpenID Connect connection sends what was typed, and the secret is sent once, cleared from the page and never shown', async ({ page }) => {
  const s = await fakeSso(page, 'empty')
  await signIn(page, `sso-save-${stamp}@example.com`, 'RTE')
  await openSso(page)
  await page.getByRole('textbox', { name: /^Name Shown/ }).fill('Acme Entra ID')
  await page.getByRole('textbox', { name: /^Issuer/ }).fill('http://insecure.example')
  await page.getByRole('button', { name: 'Save connection' }).click()
  await expect(page.getByRole('alert')).toContainText('https')   // the server's rule, in words, before any call
  expect(s.calls).toEqual([])
  await page.getByRole('textbox', { name: /^Issuer/ }).fill('https://login.acme.example/v2.0')
  await page.getByRole('textbox', { name: /^Client id/ }).fill('client-1')
  await page.getByRole('button', { name: 'Save connection' }).click()
  await expect(page.getByRole('button', { name: 'Save changes' })).toBeVisible()
  expect(s.calls).toHaveLength(1)
  expect(s.calls[0]).toMatchObject({ method: 'PUT', path: '/api/v1/sso/provider', body: { protocol: 'Oidc', displayName: 'Acme Entra ID', issuer: 'https://login.acme.example/v2.0', clientId: 'client-1', groupClaim: 'groups', clockSkewSeconds: 120 } })
  await page.locator('input[type=password]').fill(SECRET)
  await page.getByRole('button', { name: 'Store the secret' }).click()
  await expect(page.getByRole('group', { name: 'Client secret' })).toContainText('Stored')
  await expect(page.locator('input[type=password]')).toHaveValue('')
  expect(s.calls.at(-1)).toMatchObject({ method: 'PUT', path: '/api/v1/sso/oidc-secret', body: { secret: SECRET } })
  expect(await page.content()).not.toContain(SECRET)
})

test('turning on and enforcing each ask first, say what they do, and Cancel sends nothing; enforcing is refused until someone has signed in through the connection', async ({ page }) => {
  const s = await fakeSso(page, 'oidc')
  await signIn(page, `sso-on-${stamp}@example.com`, 'RTE')
  await openSso(page)
  await expect(page.getByRole('button', { name: 'Enforce single sign-on' })).toBeDisabled()
  await page.getByRole('button', { name: 'Turn on' }).click()
  const on = page.getByRole('dialog', { name: 'Turn the connection on?' })
  await expect(on).toContainText('discovery document')
  await expect(on.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await on.getByRole('button', { name: 'Cancel' }).click()
  expect(s.calls).toEqual([])
  await page.getByRole('button', { name: 'Turn on' }).click()
  await page.getByRole('dialog', { name: 'Turn the connection on?' }).getByRole('button', { name: 'Turn on' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
  expect(s.calls.map(c => `${c.method} ${c.path} ${c.ifMatch}`)).toEqual(['POST /api/v1/sso/provider:activate 1'])

  await expect(page.getByRole('button', { name: 'Enforce single sign-on' })).toBeDisabled()   // nobody has signed in through it yet: the reason is on the page
  s.state.boundPeople = 1
  await page.reload()
  await tab(page, 'Single sign-on').click()
  await page.getByRole('button', { name: 'Enforce single sign-on' }).click()
  const enf = page.getByRole('dialog', { name: 'Enforce single sign-on?' })
  await expect(enf).toContainText('only through this connection')
  await enf.getByRole('button', { name: 'Cancel' }).click()
  expect(s.calls).toHaveLength(1)
  await page.getByRole('button', { name: 'Enforce single sign-on' }).click()
  await page.getByRole('dialog', { name: 'Enforce single sign-on?' }).getByRole('button', { name: 'Enforce' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active, enforced')
  await expect(page.getByRole('button', { name: 'Stop enforcing' })).toBeVisible()
  expect(s.calls.at(-1)).toMatchObject({ method: 'POST', path: '/api/v1/sso/provider:enforce' })
})

test('group-to-role mappings: add, change (asks first), remove (asks first and says who loses access)', async ({ page }) => {
  const s = await fakeSso(page, 'oidc')
  await signIn(page, `sso-map-${stamp}@example.com`, 'RTE')
  await openSso(page)
  await page.getByRole('textbox', { name: /^Group Exactly/ }).fill('viewers')
  await page.getByRole('combobox', { name: /^Role/ }).selectOption('Viewer')
  await page.getByRole('button', { name: 'Add mapping' }).click()
  await expect(page.getByRole('table', { name: 'Group-to-role mappings' })).toContainText('viewers')
  expect(s.calls.at(-1)).toMatchObject({ method: 'PUT', path: '/api/v1/sso/mappings', body: { group: 'viewers', role: 'Viewer' } })
  const before = s.calls.length
  await page.getByRole('textbox', { name: /^Group Exactly/ }).fill('viewers')
  await page.getByRole('combobox', { name: /^Role/ }).selectOption('RTE')
  await page.getByRole('button', { name: 'Add mapping' }).click()
  const change = page.getByRole('dialog', { name: 'Change this mapping?' })
  await expect(change).toContainText('Release Train Engineer')
  await change.getByRole('button', { name: 'Cancel' }).click()
  expect(s.calls).toHaveLength(before)
  const table = page.getByRole('table', { name: 'Group-to-role mappings' })
  await table.getByRole('row', { name: /release-managers/ }).getByRole('button', { name: 'Remove' }).click()
  const rm = page.getByRole('dialog', { name: 'Remove this mapping?' })
  await expect(rm).toContainText('lose it, and lose access')
  await rm.getByRole('button', { name: 'Cancel' }).click()
  await expect(table).toContainText('release-managers')
  await table.getByRole('row', { name: /release-managers/ }).getByRole('button', { name: 'Remove' }).click()
  await page.getByRole('dialog', { name: 'Remove this mapping?' }).getByRole('button', { name: 'Remove mapping' }).click()
  await expect(table).not.toContainText('release-managers')
  expect(s.calls.at(-1)).toMatchObject({ method: 'DELETE', path: '/api/v1/sso/mappings/m1', ifMatch: '1' })
})

test('SAML: metadata is pasted, certificates show their status in words, rotation adds first and retires second', async ({ page }) => {
  const s = await fakeSso(page, 'empty')
  await signIn(page, `sso-saml-${stamp}@example.com`, 'RTE')
  await openSso(page)
  await page.getByLabel(/^Identity provider metadata/).fill('<EntityDescriptor entityID="https://idp.acme.example/entity"/>')
  await page.getByRole('button', { name: 'Import metadata' }).click()
  const certs = page.getByRole('table', { name: 'Signing certificates' })
  await expect(certs).toContainText('CN=Acme IdP')
  await expect(certs).toContainText('Trusted')
  expect(s.calls[0]).toMatchObject({ method: 'POST', path: '/api/v1/sso/provider:import-metadata' })
  await expect(page.getByLabel(/^Add a signing certificate/)).toBeVisible()
  await page.getByLabel(/^Add a signing certificate/).fill('-----BEGIN CERTIFICATE-----\nMIIBfake\n-----END CERTIFICATE-----')
  await page.getByRole('button', { name: 'Add certificate' }).click()
  await expect(certs).toContainText('CN=Rotated IdP')
  await expect(page.getByLabel(/^Add a signing certificate/)).toHaveValue('')
  await certs.getByRole('row', { name: /Acme IdP/ }).getByRole('button', { name: 'Retire' }).click()
  const retire = page.getByRole('dialog', { name: 'Retire this certificate?' })
  await expect(retire).toContainText('refused from now on')
  await retire.getByRole('button', { name: 'Cancel' }).click()
  await expect(certs).not.toContainText('Retired')
  await certs.getByRole('row', { name: /Acme IdP/ }).getByRole('button', { name: 'Retire' }).click()
  await page.getByRole('dialog', { name: 'Retire this certificate?' }).getByRole('button', { name: 'Retire certificate' }).click()
  await expect(certs).toContainText('Retired')
  await expect(page.getByText('https://app.example/sso/acme/saml/acs')).toBeVisible()   // what to give the identity provider
})

test('a SCIM token is shown once, with a warning, and never again; revoking asks first', async ({ page }) => {
  const s = await fakeSso(page, 'oidc')
  await signIn(page, `sso-scim-${stamp}@example.com`, 'RTE')
  await openSso(page)
  await page.getByRole('textbox', { name: /^Token name/ }).fill('Entra provisioning')
  await page.getByRole('button', { name: 'Create token' }).click()
  await expect(page.getByLabel('New SCIM token')).toContainText('scim_Ab3-the-only-time-this-is-shown-1234567890')
  await expect(page.getByText('Copy the token Entra provisioning now')).toBeVisible()
  await expect(page.getByText('It will not be shown again')).toBeVisible()
  expect(s.calls[0]).toMatchObject({ method: 'POST', path: '/api/v1/sso/scim-tokens', body: { name: 'Entra provisioning', expiresAt: null } })
  await page.getByRole('button', { name: 'I have copied it' }).click()
  expect(await page.content()).not.toContain('the-only-time-this-is-shown')
  const tokens = page.getByRole('table', { name: 'SCIM tokens' })
  await expect(tokens).toContainText('scim_Ab3')
  await expect(tokens).toContainText('Active')
  await tokens.getByRole('button', { name: 'Revoke' }).click()
  const d = page.getByRole('dialog', { name: 'Revoke this token?' })
  await expect(d).toContainText(/refused with the token.*at once/)
  await d.getByRole('button', { name: 'Cancel' }).click()
  expect(s.calls).toHaveLength(1)
  await tokens.getByRole('button', { name: 'Revoke' }).click()
  await page.getByRole('dialog', { name: 'Revoke this token?' }).getByRole('button', { name: 'Revoke token' }).click()
  await expect(tokens).toContainText('Revoked')
  expect(s.calls.at(-1)).toMatchObject({ method: 'DELETE', path: '/api/v1/sso/scim-tokens/t1', ifMatch: '1' })
})

test('the sign-in page offers the organisation’s own single sign-on and goes to its address', async ({ page }) => {
  let went = ''
  await page.route('**/sso/acme/login', async route => { went = new URL(route.request().url()).pathname; await route.fulfill({ status: 200, contentType: 'text/html', body: '<html><body>identity provider</body></html>' }) })
  await page.goto('/')
  await page.getByRole('textbox', { name: 'Organisation' }).fill('not valid!')
  await page.getByRole('button', { name: 'Sign in through your organisation' }).click()
  await expect(page.getByText('letters, digits and hyphens')).toBeVisible()
  await page.getByRole('textbox', { name: 'Organisation' }).fill('Acme')
  await page.getByRole('button', { name: 'Sign in through your organisation' }).click()
  await expect.poll(() => went).toBe('/sso/acme/login')
})

test('a refused single sign-on comes back to the sign-in page with words, never a code', async ({ page }) => {
  await page.goto('/?signin=sso-required')
  await expect(page.getByText(/requires you to sign in through its own single sign-on/)).toBeVisible()
  await page.goto('/?signin=deactivated')
  await expect(page.getByText(/removed or deactivated/)).toBeVisible()
  await expect(page).not.toHaveURL(/signin=/)
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`axe, ${scheme} theme`, () => {
    test.use({ colorScheme: scheme })
    test(`the Single sign-on tab, empty and configured, with a dialog and a one-time token, has no serious or critical violation (${scheme})`, async ({ page }) => {
      await fakeSso(page, 'saml', { bound: 1 })
      await signIn(page, `sso-axe-${scheme}-${stamp}@example.com`, 'RTE')
      await openSso(page)
      await scan(page, `the Single sign-on tab (${scheme})`)
      await page.getByRole('button', { name: 'Turn on' }).click()
      await expect(page.getByRole('dialog', { name: 'Turn the connection on?' })).toBeVisible()
      await scan(page, `the turn-on dialog (${scheme})`)
      await page.getByRole('dialog', { name: 'Turn the connection on?' }).getByRole('button', { name: 'Turn on' }).click()
      await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
      await page.getByRole('textbox', { name: /^Token name/ }).fill('Entra provisioning')
      await page.getByRole('button', { name: 'Create token' }).click()
      await expect(page.getByLabel('New SCIM token')).toBeVisible()
      await scan(page, `the one-time token (${scheme})`)
      await page.getByRole('button', { name: 'Enforce single sign-on' }).click()
      await expect(page.getByRole('dialog', { name: 'Enforce single sign-on?' })).toBeVisible()
      await scan(page, `the enforce dialog (${scheme})`)
    })
    test(`the sign-in page with the organisation field has no serious or critical violation (${scheme})`, async ({ page }) => {
      await page.goto('/')
      await expect(page.getByRole('textbox', { name: 'Organisation' })).toBeVisible()
      await scan(page, `the sign-in page (${scheme})`)
    })
  })
}
