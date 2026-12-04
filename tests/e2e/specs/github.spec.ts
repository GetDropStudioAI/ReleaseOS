import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type Route } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'

// REOS-170 (D61): the read-only GitHub App, as an Integrations tab. The e2e host has no GitHub (and no test may call the live API), so the /github calls are answered by a recorded fake in this file (page.route) that keeps
// the state a real host would, and every write the screen makes is recorded: the spec proves what a person sees (the App is read-only, said in words), that nothing that reaches GitHub or removes something happens before
// its dialog is confirmed (Cancel sends nothing), what each confirmation sends, that the private key is cleared from the page once stored and is never shown, and that the screen is axe-clean in both themes.
// The real paths (the REST client, rate limits, the manifest, the webhooks, the evidence pack) are in GitHubAppTests and GitHubApiTests against a recorded GitHub, never the live one.
// No checkbox or switch anywhere.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000
const PEM = '-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEAfake-key-for-the-spec-only\n-----END RSA PRIVATE KEY-----'

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

type Recorded = { method: string; path: string; body: unknown }
const SHA = (n: number) => n.toString(16).padStart(40, '0')

/** A fake of the /github endpoints with the shapes the API returns. `seeded` starts with a key, an installation, a repository and three tags. */
async function fakeGitHub(page: Page, seeded: boolean) {
  const calls: Recorded[] = []
  const state = {
    keyStored: seeded,
    installations: seeded ? [{ id: 'i1', installationId: 1001, appId: 55, accountLogin: 'acme', status: 'Active', permissions: { metadata: 'read', pull_requests: 'read', contents: 'read' }, readOnly: true, lastSyncedAt: '2026-12-03T12:00:00Z', version: 1 }] : [],
    repositories: seeded ? [{ id: 'r1', installationRowId: 'i1', fullName: 'acme/shop', status: 'Active', lastSyncedAt: '2026-12-03T12:00:00Z', tags: 3, pullRequests: 3, version: 1 }] : [],
  }
  const tags = [
    { name: 'v1.1.0', sha: SHA(7), commitAt: null, releaseName: 'Shop 1.1', releasePublishedAt: '2026-11-15T10:00:00Z', prerelease: false },
    { name: 'v1.0.0', sha: SHA(3), commitAt: null, releaseName: null, releasePublishedAt: null, prerelease: false },
    { name: 'v0.9.0', sha: SHA(1), commitAt: null, releaseName: null, releasePublishedAt: null, prerelease: false },
  ]
  const manifests: unknown[] = []
  const body = (route: Route) => { try { return route.request().postDataJSON() } catch { return null } }
  await page.route('**/api/v1/github**', async route => {
    const req = route.request(); const path = new URL(req.url()).pathname; const m = req.method()
    if (m !== 'GET') calls.push({ method: m, path, body: body(route) })
    if (m === 'GET' && path === '/api/v1/github') return route.fulfill({ json: state })
    if (m === 'GET' && path === '/api/v1/github/app-manifest') return route.fulfill({ json: { permissions: { contents: 'read', metadata: 'read', pull_requests: 'read' }, events: ['pull_request', 'push', 'release'], readOnly: true, manifestJson: '{\n  "name": "ReleaseOS release manifest",\n  "public": false\n}' } })
    if (m === 'GET' && path.endsWith('/tags')) return route.fulfill({ json: tags })
    if (m === 'PUT' && path === '/api/v1/github/app-key') { state.keyStored = true; return route.fulfill({ json: true }) }
    if (m === 'DELETE' && path === '/api/v1/github/app-key') { state.keyStored = false; return route.fulfill({ json: true }) }
    if (m === 'POST' && path === '/api/v1/github/installations') {
      const row = { id: 'i2', installationId: (body(route) as { installationId: number }).installationId, appId: 55, accountLogin: 'acme', status: 'Active', permissions: { metadata: 'read', pull_requests: 'read' }, readOnly: true, lastSyncedAt: null, version: 1 }
      state.installations.push(row as never)
      return route.fulfill({ json: row })
    }
    if (m === 'DELETE' && path.startsWith('/api/v1/github/installations/')) { state.installations = state.installations.filter(i => i.id !== path.split('/').pop()); return route.fulfill({ json: true }) }
    if (m === 'DELETE' && path.startsWith('/api/v1/github/repositories/')) { state.repositories = state.repositories.filter(r => r.id !== path.split('/').pop()); return route.fulfill({ json: true }) }
    if (m === 'POST' && path.endsWith(':sync')) return route.fulfill({ json: { repository: 'acme/shop', tags: 3, tagsAdded: 0, releases: 2 } })
    return route.continue()
  })
  await page.route('**/api/v1/releases/*/github-manifests', async route => {
    const req = route.request(); const path = new URL(req.url()).pathname; const m = req.method()
    if (m === 'GET') return route.fulfill({ json: manifests })
    const b = body(route) as { repositoryId: string; fromTag: string; toTag: string }
    calls.push({ method: m, path, body: b })
    const made = {
      id: 'm1', trainId: path.split('/')[4], repository: 'acme/shop', fromTag: b.fromTag, toTag: b.toTag, fromSha: SHA(3), toSha: SHA(7), commitCount: 4, pullRequestCount: 3, builtBy: 'Rae T.', builtAt: '2026-12-03T13:00:00Z',
      items: [
        { number: 2, title: 'Add cart', author: 'bob', mergedAt: '2026-11-10T09:00:00Z', mergeCommitSha: SHA(4) },
        { number: 4, title: 'Fix rounding', author: 'bob', mergedAt: '2026-11-12T09:00:00Z', mergeCommitSha: SHA(6) },
        { number: 5, title: 'Checkout flow', author: 'ann', mergedAt: '2026-11-14T09:00:00Z', mergeCommitSha: SHA(7) },
      ],
    }
    manifests.unshift(made)
    return route.fulfill({ json: made })
  })
  return { calls, state }
}

/** The four choices of the manifest panel, in order: release, repository, from tag, to tag. */
const choice = (page: Page, i: 0 | 1 | 2 | 3) => page.getByRole('region', { name: 'Release manifest' }).locator('select').nth(i)
const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openGitHub(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'GitHub').click()
  await expect(page.getByRole('heading', { level: 2, name: 'Installations' })).toBeVisible()
}

test('a Viewer has no Integrations page and no GitHub call is made', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/github')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `gh-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText('You cannot manage integrations')).toBeVisible()
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
})

test('the tab says the App is read-only in words, starts empty, and offers nothing it cannot do; no checkbox or switch', async ({ page }) => {
  await fakeGitHub(page, false)
  await signIn(page, `gh-empty-${stamp}@example.com`, 'RTE')
  await openGitHub(page)
  await expect(page.getByText(/read permissions only/)).toBeVisible()
  await expect(page.getByText(/never writes to a repository/).first()).toBeVisible()
  await expect(page.getByRole('group', { name: 'App key' })).toContainText('Not stored')
  await expect(page.getByRole('group', { name: 'Installations' })).toContainText('0')
  await expect(page.getByText('No installation yet')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Register installation' })).toBeDisabled()   // a key comes first, and the reason is on the page
  await expect(page.getByRole('button', { name: 'Store the key' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Build manifest' })).toBeDisabled()
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('the App manifest shows read permissions only and no write permission', async ({ page }) => {
  await fakeGitHub(page, false)
  await signIn(page, `gh-manifest-${stamp}@example.com`, 'RTE')
  await openGitHub(page)
  await page.getByRole('button', { name: 'Show the App manifest' }).click()
  await expect(page.getByText('contents: read, metadata: read, pull_requests: read')).toBeVisible()
  await expect(page.getByText('Write permissions')).toBeVisible()
  await expect(page.getByText('None', { exact: true })).toBeVisible()
  await expect(page.getByLabel('GitHub App manifest')).toContainText('"public": false')
})

test('the key is stored once, cleared from the page and never shown again', async ({ page }) => {
  const g = await fakeGitHub(page, false)
  await signIn(page, `gh-key-${stamp}@example.com`, 'RTE')
  await openGitHub(page)
  await page.getByLabel('App id').fill('55')
  await page.getByLabel('Private key').fill(PEM)
  await page.getByRole('button', { name: 'Store the key' }).click()
  await expect(page.getByRole('group', { name: 'App key' })).toContainText('Stored')
  await expect(page.getByLabel('Private key')).toHaveValue('')
  await expect(page.getByLabel('App id')).toHaveValue('')
  expect(g.calls).toEqual([{ method: 'PUT', path: '/api/v1/github/app-key', body: { appId: 55, privateKey: PEM } }])
  expect(await page.content()).not.toContain('fake-key-for-the-spec-only')
  await expect(page.getByRole('button', { name: 'Register installation' })).toBeDisabled()   // enabled once an id is typed
  await page.getByLabel('Installation id').fill('1001')
  await expect(page.getByRole('button', { name: 'Register installation' })).toBeEnabled()
})

test('registering asks first, says nothing is changed on GitHub, and Cancel sends nothing', async ({ page }) => {
  const g = await fakeGitHub(page, true)
  await signIn(page, `gh-register-${stamp}@example.com`, 'RTE')
  await openGitHub(page)
  await page.getByLabel('Installation id').fill('2002')
  await page.getByRole('button', { name: 'Register installation' }).click()
  const dialog = page.getByRole('dialog', { name: 'Register this installation?' })
  await expect(dialog).toContainText('Nothing is changed on GitHub')
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(g.calls).toEqual([])
  await page.getByRole('button', { name: 'Register installation' }).click()
  await page.getByRole('dialog', { name: 'Register this installation?' }).getByRole('button', { name: 'Register' }).click()
  await expect(page.getByRole('table', { name: 'GitHub installations' })).toContainText('installation 2002')
  expect(g.calls).toEqual([{ method: 'POST', path: '/api/v1/github/installations', body: { installationId: 2002 } }])
})

test('a seeded workspace shows the installation, its repository and its read; Remove asks first and Cancel keeps it', async ({ page }) => {
  const g = await fakeGitHub(page, true)
  await signIn(page, `gh-seeded-${stamp}@example.com`, 'RTE')
  await openGitHub(page)
  const inst = page.getByRole('table', { name: 'GitHub installations' })
  await expect(inst).toContainText('acme')
  await expect(inst).toContainText('Active')
  await expect(inst).toContainText('contents: read, metadata: read, pull_requests: read')
  await expect(page.getByRole('table', { name: 'Linked repositories' })).toContainText('acme/shop')
  await expect(page.getByRole('table', { name: 'Linked repositories' })).toContainText('3 tags, 3 merged pull requests')
  await inst.getByRole('button', { name: 'Remove' }).click()
  const dialog = page.getByRole('dialog', { name: 'Remove acme?' })
  await expect(dialog).toContainText('Its 1 linked repository is unlinked')
  await expect(dialog).toContainText('Manifests already built are kept as evidence')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(inst).toContainText('acme')
  expect(g.calls).toEqual([])
  await inst.getByRole('button', { name: 'Remove' }).click()
  await page.getByRole('dialog', { name: 'Remove acme?' }).getByRole('button', { name: 'Remove installation' }).click()
  await expect(page.getByText('No installation yet')).toBeVisible()
  expect(g.calls.map(c => `${c.method} ${c.path}`)).toEqual(['DELETE /api/v1/github/installations/i1'])
})

test('Read tags and Unlink ask first; a read says it only reads', async ({ page }) => {
  const g = await fakeGitHub(page, true)
  await signIn(page, `gh-repo-${stamp}@example.com`, 'RTE')
  await openGitHub(page)
  const repos = page.getByRole('table', { name: 'Linked repositories' })
  await repos.getByRole('button', { name: 'Read tags and releases' }).click()
  const read = page.getByRole('dialog', { name: 'Read acme/shop from GitHub?' })
  await expect(read).toContainText('Nothing is changed on GitHub')
  await read.getByRole('button', { name: 'Cancel' }).click()
  expect(g.calls).toEqual([])
  await repos.getByRole('button', { name: 'Read tags and releases' }).click()
  await page.getByRole('dialog', { name: 'Read acme/shop from GitHub?' }).getByRole('button', { name: 'Read from GitHub' }).click()
  await expect.poll(() => g.calls.map(c => `${c.method} ${c.path}`)).toEqual(['POST /api/v1/github/repositories/r1:sync'])
  await repos.getByRole('button', { name: 'Unlink' }).click()
  await page.getByRole('dialog', { name: 'Unlink acme/shop?' }).getByRole('button', { name: 'Cancel' }).click()
  await expect(repos).toContainText('acme/shop')
})

test('building a manifest: choices come in order, the dialog says what is stored, and the result lists the merged pull requests', async ({ page }) => {
  const g = await fakeGitHub(page, true)
  await signIn(page, `gh-build-${stamp}@example.com`, 'RTE')
  await openGitHub(page)
  const build = page.getByRole('button', { name: 'Build manifest' })
  await expect(build).toBeDisabled()
  await choice(page, 0).selectOption({ index: 1 })
  await choice(page, 1).selectOption('r1')
  await expect(choice(page, 2)).toContainText('v1.1.0 (release Shop 1.1)')
  await choice(page, 2).selectOption('v1.0.0')
  await choice(page, 3).selectOption('v1.0.0')
  await expect(build).toBeDisabled()   // the same tag twice
  await choice(page, 3).selectOption('v1.1.0')
  await expect(build).toBeEnabled()
  await build.click()
  const dialog = page.getByRole('dialog', { name: 'Build the manifest?' })
  await expect(dialog).toContainText('between v1.0.0 and v1.1.0')
  await expect(dialog).toContainText('next evidence pack')
  await expect(dialog).toContainText('Nothing is changed on GitHub')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(g.calls).toEqual([])
  await build.click()
  await page.getByRole('dialog', { name: 'Build the manifest?' }).getByRole('button', { name: 'Build manifest' }).click()
  const table = page.getByRole('table', { name: 'Pull requests merged between v1.0.0 and v1.1.0' })
  await expect(table).toBeVisible()
  await expect(table.locator('tbody tr')).toHaveCount(3)
  await expect(table).toContainText('#2'); await expect(table).toContainText('#4'); await expect(table).toContainText('#5')
  await expect(page.getByText('3 merged pull requests in 4 commits between v1.0.0 and v1.1.0')).toBeVisible()
  expect(g.calls).toHaveLength(1)
  expect(g.calls[0]).toMatchObject({ method: 'POST', body: { repositoryId: 'r1', fromTag: 'v1.0.0', toTag: 'v1.1.0' } })
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`axe, ${scheme} theme`, () => {
    test.use({ colorScheme: scheme })
    test(`the GitHub tab, empty and with a manifest, has no serious or critical violation (${scheme})`, async ({ page }) => {
      await fakeGitHub(page, true)
      await signIn(page, `gh-axe-${scheme}-${stamp}@example.com`, 'RTE')
      await openGitHub(page)
      await scan(page, `the GitHub tab (${scheme})`)
      await page.getByRole('button', { name: 'Show the App manifest' }).click()
      await choice(page, 0).selectOption({ index: 1 })
      await choice(page, 1).selectOption('r1')
      await choice(page, 2).selectOption('v1.0.0')
      await choice(page, 3).selectOption('v1.1.0')
      await page.getByRole('button', { name: 'Build manifest' }).click()
      await expect(page.getByRole('dialog', { name: 'Build the manifest?' })).toBeVisible()
      await scan(page, `the build dialog (${scheme})`)
      await page.getByRole('dialog', { name: 'Build the manifest?' }).getByRole('button', { name: 'Build manifest' }).click()
      await expect(page.getByRole('table', { name: /Pull requests merged between/ })).toBeVisible()
      await scan(page, `the manifest (${scheme})`)
    })
  })
}
