import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type Route } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'

// REOS-171: the Deployment gate tab of Integrations. The tab belongs to the deployment-gate module: with the module off (the real host's default) there is no tab and no call to the API. With the module on the e2e host has no GitHub App,
// so the /github-protection calls are answered by a recorded fake that keeps the state a real host would, and every write the screen makes is recorded. The spec proves what a person sees (the gate is opt-in, read-only on gates and says
// GitHub's limits; a state is a word; the App's key and secret are typed into masked fields, sent once and never shown again), that nothing is sent before its dialog is confirmed (Cancel sends nothing), that turning on, off, adding and
// removing a rule and revoking ask first and send the right version, that decisions are words with their reasons and times in UTC with the local time beside them, and that the tab is axe-clean in light and dark.
// The real behaviour (signature, de-duplication, held until Certified, rejected with a reason, audit, the secret store, module off is 404) is GitHubProtectionApiTests against a real host and database. No checkbox or switch anywhere.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

type Call = { method: string; path: string; ifMatch: string | null; body: Record<string, unknown> | null }
type App = Record<string, unknown> & { id: string; status: string; version: number }

const LIMITS = [
  'Custom deployment protection rules are in public preview on GitHub: the feature, its events and its address can change.',
  'Public repositories can use them on every GitHub plan; private and internal repositories need GitHub Enterprise.',
  'A GitHub environment accepts at most 6 custom deployment protection rules, counting every App; ReleaseOS\'s rule is one of them.',
  'GitHub waits for an answer for at most 30 days, then fails the deployment; a held deployment that GitHub gave up on is recorded as Expired.',
]

const app = (o: Partial<App> = {}): App => ({ id: 'app-0001', appId: 777, status: 'Disabled', credentialVersion: 1, credentialsSetAt: '2026-12-05T10:00:00Z', lastReceivedAt: null, lastDecidedAt: null, credentialsStored: true, version: 2, ...o }) as App

const decision = (o: Record<string, unknown>) => ({
  id: 'd1', repository: 'acme/shop', environmentName: 'production', ref: 'v4.5.0', sha: 'a'.repeat(40), releaseTrainId: 't1', releaseTitle: 'R26.10', gateName: 'Code Freeze', gateStatusSeen: 'Pending', state: 'Held',
  reason: 'Waiting for gate "Code Freeze" of release R26.10: it is pending.', comment: null, callbackStatus: 'None', callbackAttempts: 0, lastError: null, duplicateCount: 0, receivedAt: '2026-12-05T10:00:00Z', lastCheckedAt: null, decidedAt: null, callbackAt: null, version: 1, ...o,
})

/** The modules answer is the host's own with the deployment gate switched on, so every other module keeps its real state. */
async function moduleOn(page: Page) {
  await page.route('**/api/v1/modules', async (route: Route) => {
    if (route.request().method() !== 'GET') return route.continue()
    const res = await route.fetch()
    const rows = await res.json() as { key: string; enabled: boolean }[]
    await route.fulfill({ response: res, json: rows.map(r => r.key === 'deployment-gate' ? { ...r, enabled: true, entitled: true } : r) })
  })
}

async function fakeGate(page: Page, seed: 'none' | 'disabled' | 'active', o: { linkConfigured?: boolean; withRule?: boolean } = {}) {
  const calls: Call[] = []
  let current: App | null = seed === 'none' ? null : app({ status: seed === 'active' ? 'Active' : 'Disabled', lastReceivedAt: seed === 'active' ? '2026-12-05T10:00:00Z' : null, lastDecidedAt: seed === 'active' ? '2026-12-05T10:05:00Z' : null })
  const rules: Record<string, unknown>[] = o.withRule === false ? [] : seed === 'none' ? [] : [{ id: 'r1', repositoryId: 'gr1', repository: 'acme/shop', environmentName: 'production', gateName: 'Code Freeze', status: 'Active', createdAt: '2026-12-05T09:00:00Z', version: 1 }]
  const decisions: Record<string, unknown>[] = seed === 'active' ? [
    decision({ id: 'd1' }),
    decision({ id: 'd2', ref: 'v4.4.0', gateStatusSeen: 'Certified', state: 'Approved', reason: 'Gate "Code Freeze" of release R26.09 is Certified.', releaseTitle: 'R26.09', callbackStatus: 'Sent', decidedAt: '2026-12-05T10:05:00Z', callbackAt: '2026-12-05T10:05:01Z', comment: 'ReleaseOS approved this deployment.', receivedAt: '2026-12-05T10:04:00Z' }),
    decision({ id: 'd3', ref: 'v4.3.0', gateStatusSeen: 'Failed', state: 'Rejected', reason: 'Gate "Code Freeze" of release R26.08 Failed. Deployments wait for it to be Certified.', releaseTitle: 'R26.08', callbackStatus: 'Failed', callbackAttempts: 5, lastError: 'GitHub is no longer waiting for an answer to this deployment (HTTP 422)', decidedAt: '2026-12-05T09:05:00Z', comment: 'ReleaseOS rejected this deployment.', receivedAt: '2026-12-05T09:00:00Z' }),
    decision({ id: 'd4', ref: 'v9.9.9', releaseTrainId: null, releaseTitle: null, gateName: null, gateStatusSeen: null, state: 'Rejected', reason: 'No release in ReleaseOS is linked to the ref "v9.9.9". Build a release manifest that ends at this tag (Release, GitHub manifest), then run the deployment again.', callbackStatus: 'Sent', decidedAt: '2026-12-04T09:05:00Z', callbackAt: '2026-12-04T09:05:01Z', comment: 'ReleaseOS rejected this deployment.', receivedAt: '2026-12-04T09:00:00Z' }),
  ] : []
  const state = () => ({
    app: current, rules, decisions, repositories: [{ id: 'gr1', fullName: 'acme/shop' }, { id: 'gr2', fullName: 'acme/api' }], permissions: { metadata: 'read', deployments: 'write' }, event: 'deployment_protection_rule', limits: LIMITS,
    maxRulesPerEnvironment: 6, linkConfigured: o.linkConfigured ?? true, requestUrl: current ? 'http://localhost/api/github-protection/v1/app-0001' : null, appManifest: '{}',
  })
  await page.route('**/api/v1/github-protection**', async (route: Route) => {
    const req = route.request(); const url = new URL(req.url()); const m = req.method()
    if (m === 'GET') return route.fulfill({ json: state() })
    const body = req.postData() ? JSON.parse(req.postData()!) as Record<string, unknown> : null
    calls.push({ method: m, path: url.pathname, ifMatch: req.headers()['if-match'] ?? null, body })
    if (url.pathname.endsWith('/credentials')) { current = app({ id: 'app-0001', status: 'Disabled', version: 1 }); return route.fulfill({ json: current }) }
    if (url.pathname.endsWith(':enable') && current) { current = { ...current, status: 'Active', version: current.version + 1 }; return route.fulfill({ json: current }) }
    if (url.pathname.endsWith(':disable') && current) { current = { ...current, status: 'Disabled', version: current.version + 1 }; return route.fulfill({ json: current }) }
    if (url.pathname.endsWith(':check')) return route.fulfill({ json: { rechecked: 1, decided: 0, expired: 0, delivered: 0, deliveryFailed: 0 } })
    if (m === 'DELETE' && url.pathname.includes('/rules/')) { rules.splice(0, rules.length); return route.fulfill({ json: {} }) }
    if (m === 'DELETE' && current) { current = { ...current, status: 'Revoked', credentialsStored: false, version: current.version + 1 }; return route.fulfill({ json: current }) }
    if (url.pathname.endsWith('/rules')) { rules.push({ id: 'r2', repositoryId: body?.repositoryId, repository: 'acme/api', environmentName: body?.environmentName, gateName: body?.gateName, status: 'Active', createdAt: '2026-12-05T11:00:00Z', version: 1 }); return route.fulfill({ status: 201, json: rules.at(-1) }) }
    return route.fulfill({ status: 404, json: {} })
  })
  return { calls }
}

const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openGate(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'Deployment gate').click()
  await expect(page.getByRole('heading', { level: 2, name: /Connection|Connect a GitHub App/ })).toBeVisible()
}

test('with the module off there is no Deployment gate tab and no call to its API', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/github-protection')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `gate-off-${stamp}@example.com`, 'RTE')
  await openPage(page, '/integrations')
  await expect(tab(page, 'Slack')).toBeVisible()   // the tabs have loaded
  await expect(tab(page, 'Deployment gate')).toHaveCount(0)
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
})

test('a Viewer has no Integrations page and no call to the deployment gate API is made', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/github-protection')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `gate-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText('You cannot manage integrations')).toBeVisible()
  await page.waitForTimeout(300)
  expect(calls).toEqual([])
})

test('before anything is connected the tab says the gate is opt-in, read-only on gates and limited by GitHub; it offers only to connect, with masked fields; no checkbox, radio or switch', async ({ page }) => {
  await moduleOn(page)
  await fakeGate(page, 'none', { linkConfigured: false })
  await signIn(page, `gate-none-${stamp}@example.com`, 'RTE')
  await openGate(page)
  await expect(page.getByText('Opt-in, and read-only on gates')).toBeVisible()
  await expect(page.getByText('never certifies a gate', { exact: false })).toBeVisible()
  const limits = page.getByRole('list', { name: 'Known limits' })
  await expect(limits).toContainText('public preview')
  await expect(limits).toContainText('GitHub Enterprise')
  await expect(limits).toContainText('at most 6 custom deployment protection rules')
  await expect(page.getByText('Comments cannot link back yet')).toBeVisible()
  await expect(page.getByLabel('Webhook secret')).toHaveAttribute('type', 'password')
  await expect(page.getByRole('button', { name: 'Connect and check with GitHub' })).toBeDisabled()
  await expect(page.getByRole('button', { name: /Turn the gate on|Add the rule/ })).toHaveCount(0)
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('connecting sends the App id, key and secret once, empties the fields, shows no secret, and leaves the gate Disabled until it is turned on', async ({ page }) => {
  await moduleOn(page)
  const g = await fakeGate(page, 'none')
  await signIn(page, `gate-connect-${stamp}@example.com`, 'RTE')
  await openGate(page)
  await page.getByLabel('GitHub App id').fill('777')
  await page.getByLabel('Webhook secret').fill('CANARYwebhooksecret0123456789')
  await page.getByLabel('Private key').fill('-----BEGIN RSA PRIVATE KEY-----\nCANARYkey\n-----END RSA PRIVATE KEY-----')
  await page.getByRole('button', { name: 'Connect and check with GitHub' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Disabled')
  expect(g.calls.map(c => `${c.method} ${c.path}`)).toEqual(['PUT /api/v1/github-protection/credentials'])
  expect(g.calls[0].body).toEqual({ appId: 777, privateKey: '-----BEGIN RSA PRIVATE KEY-----\nCANARYkey\n-----END RSA PRIVATE KEY-----', webhookSecret: 'CANARYwebhooksecret0123456789' })
  expect(await page.locator('body').innerText()).not.toContain('CANARY')   // never shown again
  await expect(page.getByLabel('Webhook secret')).toHaveCount(0)
  await expect(page.getByText('deciding nothing', { exact: false }).first()).toBeVisible()
  await expect(page.getByLabel('Webhook address', { exact: false }).or(page.getByText('/api/github-protection/v1/app-0001'))).toBeVisible()
})

test('turning the gate on asks first, says what changes, sends nothing on Cancel, and sends the App’s version when confirmed; turning it off asks too', async ({ page }) => {
  await moduleOn(page)
  const g = await fakeGate(page, 'disabled')
  await signIn(page, `gate-enable-${stamp}@example.com`, 'RTE')
  await openGate(page)
  await page.getByRole('button', { name: 'Turn the gate on' }).click()
  const dialog = page.getByRole('dialog', { name: 'Turn the deployment gate on?' })
  await expect(dialog).toContainText('waits until its release’s gate is Certified')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(g.calls).toEqual([])
  await page.getByRole('button', { name: 'Turn the gate on' }).click()
  await page.getByRole('dialog', { name: 'Turn the deployment gate on?' }).getByRole('button', { name: 'Turn the gate on' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
  expect(g.calls).toEqual([{ method: 'POST', path: '/api/v1/github-protection/apps/app-0001:enable', ifMatch: '2', body: {} }])
  await page.getByRole('button', { name: 'Turn the gate off' }).click()
  await expect(page.getByRole('dialog', { name: 'Turn the deployment gate off?' })).toContainText('keep waiting on GitHub')
  await page.getByRole('dialog', { name: 'Turn the deployment gate off?' }).getByRole('button', { name: 'Turn the gate off' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Disabled')
  expect(g.calls.at(-1)).toMatchObject({ path: '/api/v1/github-protection/apps/app-0001:disable', ifMatch: '3' })
})

test('a rule is added after a dialog that names the repository, environment and gate, and removing one is a destructive dialog; a duplicate environment cannot be added', async ({ page }) => {
  await moduleOn(page)
  const g = await fakeGate(page, 'active')
  await signIn(page, `gate-rules-${stamp}@example.com`, 'RTE')
  await openGate(page)
  const add = page.getByRole('button', { name: 'Add the rule' })
  await expect(add).toBeDisabled()
  await page.getByLabel('Repository', { exact: false }).selectOption({ label: 'acme/shop' })
  await page.getByLabel('GitHub environment', { exact: false }).fill('Production')
  await page.getByLabel('Gate that must be Certified', { exact: false }).fill('Code Freeze')
  await expect(page.getByText('That environment already has a rule: remove it first')).toBeVisible()
  await page.getByLabel('Repository', { exact: false }).selectOption({ label: 'acme/api' })
  await page.getByRole('button', { name: 'Add the rule' }).click()
  const dialog = page.getByRole('dialog', { name: 'Add this protection rule?' })
  await expect(dialog).toContainText('acme/api')
  await expect(dialog).toContainText('“Code Freeze”')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(g.calls).toEqual([])
  await page.getByRole('button', { name: 'Add the rule' }).click()
  await page.getByRole('dialog', { name: 'Add this protection rule?' }).getByRole('button', { name: 'Add the rule' }).click()
  await expect(page.getByRole('table', { name: 'Protection rules' })).toContainText('acme/api')
  expect(g.calls).toEqual([{ method: 'POST', path: '/api/v1/github-protection/rules', ifMatch: null, body: { repositoryId: 'gr2', environmentName: 'Production', gateName: 'Code Freeze' } }])
  await page.getByRole('button', { name: 'Remove rule' }).first().click()
  const rm = page.getByRole('dialog', { name: /Remove the rule for/ })
  await expect(rm).toContainText('rejected with “no active protection rule”')
  await rm.getByRole('button', { name: 'Cancel' }).click()
  expect(g.calls).toHaveLength(1)
})

test('the decisions are words with their reasons: Held, Approved, Rejected, what GitHub was told, and times in UTC with the local time beside them', async ({ page }) => {
  await moduleOn(page)
  await fakeGate(page, 'active')
  await signIn(page, `gate-decisions-${stamp}@example.com`, 'RTE')
  await openGate(page)
  const table = page.getByRole('table', { name: 'Deployment decisions' })
  await expect(table).toContainText('Held')
  await expect(table).toContainText('Approved')
  await expect(table).toContainText('Rejected')
  await expect(table).toContainText('Waiting for gate "Code Freeze" of release R26.10')
  await expect(table).toContainText('Nothing is sent to GitHub until the gate decides')
  await expect(table).toContainText('Sent to GitHub')
  await expect(table).toContainText('Not delivered')
  await expect(table).toContainText('no longer waiting for an answer')
  await expect(table).toContainText('No release found')
  await expect(table).toContainText('No release in ReleaseOS is linked to the ref "v9.9.9"')
  await expect(table.locator('time').first()).toHaveAttribute('datetime', /Z$/)
  await expect(table.locator('time').first()).toContainText('UTC')
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
  await expect(page.getByText('Not delivered').first()).toBeVisible()
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
  await page.getByRole('button', { name: 'Check held deployments now' }).click()
  await expect(page.getByRole('dialog', { name: 'Check held deployments now?' })).toContainText('only reads gates')
})

test('revoking asks first, is destructive, and sends the App’s version', async ({ page }) => {
  await moduleOn(page)
  const g = await fakeGate(page, 'disabled')
  await signIn(page, `gate-revoke-${stamp}@example.com`, 'RTE')
  await openGate(page)
  await page.getByRole('button', { name: 'Revoke the connection' }).click()
  const dialog = page.getByRole('dialog', { name: 'Revoke the GitHub App connection?' })
  await expect(dialog).toContainText('cannot be undone')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(g.calls).toEqual([])
  await page.getByRole('button', { name: 'Revoke the connection' }).click()
  await page.getByRole('dialog', { name: 'Revoke the GitHub App connection?' }).getByRole('button', { name: 'Revoke the connection' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Revoked')
  expect(g.calls).toEqual([{ method: 'DELETE', path: '/api/v1/github-protection/apps/app-0001', ifMatch: '2', body: null }])
})

for (const scheme of ['light', 'dark'] as const) {
  test(`the Deployment gate tab is axe-clean in ${scheme} mode: connect form, active gate with decisions, and an open confirmation`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme })
    await moduleOn(page)
    await fakeGate(page, 'none', { linkConfigured: false })
    await signIn(page, `gate-axe-${scheme}-${stamp}@example.com`, 'RTE')
    await openGate(page)
    await scan(page, `Deployment gate, not connected, ${scheme}`)
    await page.unroute('**/api/v1/github-protection**')
    await fakeGate(page, 'active')
    await page.reload()
    await tab(page, 'Deployment gate').click()
    await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
    await scan(page, `Deployment gate, active, ${scheme}`)
    await page.getByRole('button', { name: 'Turn the gate off' }).click()
    await expect(page.getByRole('dialog', { name: 'Turn the deployment gate off?' })).toBeVisible()
    await scan(page, `Deployment gate, turn-off dialog, ${scheme}`)
  })
}
