import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'

// REOS-172 (D61): Microsoft 365 (Outlook calendar events and Teams posts), as an Integrations tab. The e2e host has no Microsoft 365 tenant, so this spec proves what a person sees and is asked: write-back is off in words and offers
// nothing; the app's ids are checked and the client secret is write-only; connecting asks first, lists the three delegated permissions and goes to Microsoft's sign-in with exactly those scopes; the return from the consent page is finished
// (or refused in a sentence); and, with the API's answers replaced (page.route), that every outward-facing action (switching on, approving, announcing) asks first, says who gets it (the calendar's and the channel's own names) and sends
// nothing on Cancel, that a withdrawn consent is a red notice that disables the pass, and that no state is colour alone. The write path (create, update, replay, throttling, revoked consent) is in Microsoft365Tests against a recorded fake
// Graph. No checkbox or switch anywhere; axe in both themes. The proof against a real tenant is a human step (docs/MICROSOFT365.md).

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000
const G1 = '11111111-2222-4333-8444-555555555555', G2 = '66666666-7777-4888-8999-000000000000', CH = '19:abc123@thread.tacv2'

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openMicrosoft(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'Microsoft 365').click()
  await expect(page.getByRole('heading', { level: 2, name: 'Entra app registration' })).toBeVisible()
  await expect(page.getByRole('heading', { level: 2, name: 'Calendar events and posts' })).toBeVisible()
}
const dialog = (page: Page) => page.getByRole('dialog')

const SETTINGS = {
  writeEnabled: true, requireApproval: true, outlookEnabled: true, teamsEnabled: true, entraTenantId: G1, clientId: G2, calendarId: null, calendarLabel: 'Release calendar', teamId: G1, channelId: CH, channelLabel: 'Release management / General',
  consentStatus: 'Granted', consentedAt: '2026-12-04T10:00:00Z', consentedByUserId: 'u1', enabledAt: '2026-12-04T10:00:00Z', enabledByUserId: 'u1', version: 3,
}
const APP = { permissionType: 'delegated', delegatedScopes: ['offline_access', 'Calendars.ReadWrite', 'ChannelMessage.Send'], applicationPermissions: [], readsMail: false }
const item = (o: Record<string, unknown>) => ({ id: 'i1', target: 'OutlookEvent', subjectType: 'DeploymentWindow', subjectId: 'dw1', trainId: 't1', releaseKey: 'RLS-4', summary: 'RLS-4 R26.10: deployment window', operation: 'Create', status: 'Pending', upToDate: false,
  approvedAt: null, approvedByUserId: null, attemptCount: 0, nextAttemptAt: null, lastError: null, appliedAt: null, closedAt: null, audience: 'Everyone who can see the calendar “Release calendar”. No invitation is sent: the event has no attendees.', version: 1, ...o })
const ITEMS = [
  item({}), item({ id: 'i2', subjectType: 'FreezeWindow', subjectId: 'fz1', trainId: null, releaseKey: null, summary: 'Freeze: Year end' }),
  item({ id: 'i3', target: 'TeamsPost', subjectType: 'ReleaseAnnouncement', summary: 'R26.10 moves', audience: 'Everyone in the Teams channel “Release management / General”.' }),
  item({ id: 'i4', subjectType: 'CabMeeting', subjectId: 'cm1', trainId: null, releaseKey: null, summary: 'CAB meeting: Weekly CAB', status: 'Failed', lastError: 'Microsoft 365 answered with HTTP 400', version: 4 }),
]

/** The API's answers replaced: write-back on and connected (or, with consent, withdrawn). Writes are recorded and answered. */
async function mock(page: Page, consent: 'Granted' | 'Revoked', posts: string[]) {
  await page.route('**/api/v1/connectors/Microsoft365/writeback', r => r.request().method() === 'GET'
    ? r.fulfill({ json: { settings: { ...SETTINGS, consentStatus: consent }, hostEnabled: true, hasClientSecret: true, hasSignIn: true, app: APP } }) : r.continue())
  await page.route('**/api/v1/microsoft365-items', r => r.fulfill({ json: ITEMS }))
  await page.route('**/api/v1/microsoft365-items:*', r => { posts.push(new URL(r.request().url()).pathname); return r.fulfill({ json: 3 }) })
  await page.route('**/api/v1/connectors/Microsoft365/writeback:run', r => { posts.push('run'); return r.fulfill({ json: {} }) })
}

test('write-back is off in words, offers nothing, the app ids are checked, the permissions are listed; no checkbox or switch', async ({ page }) => {
  await signIn(page, `m3-off-${stamp}@example.com`, 'RTE')
  await openMicrosoft(page)
  await expect(page.getByText('Write-back is off', { exact: true }).first()).toBeVisible()
  await expect(page.getByText(/Nothing is sent to Microsoft 365 until an administrator connects the Entra app/)).toBeVisible()
  await expect(page.getByText('Not connected', { exact: true }).first()).toBeVisible()
  await expect(page.getByRole('button', { name: 'Switch write-back on' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Post an announcement' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Run a pass now' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Connect Microsoft 365' })).toBeDisabled()   // no app saved yet
  const scopes = page.getByRole('list', { name: 'Permissions the app asks for' })
  await expect(scopes.getByRole('listitem')).toHaveCount(3)
  for (const s of ['offline_access', 'Calendars.ReadWrite', 'ChannelMessage.Send']) await expect(scopes).toContainText(s)
  await expect(page.getByText(/Permission type: delegated\. Application permissions: none\. Mail: never read\./)).toBeVisible()
  await expect(page.locator('input[type=checkbox], [role=switch], [role=checkbox]')).toHaveCount(0)
  await page.getByRole('textbox', { name: /^Directory \(tenant\) id/ }).fill('not-a-guid')
  await expect(page.getByRole('alert').filter({ hasText: /directory \(tenant\) id is the GUID/ })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Save settings' })).toBeDisabled()
})

test('saving the app, storing the secret (write-only) and connecting ask first and go to Microsoft with exactly the three scopes', async ({ page }) => {
  const puts: string[] = []
  page.on('request', r => { if (r.method() === 'PUT' && new URL(r.url()).pathname === '/api/v1/connectors/Microsoft365/writeback') puts.push(r.postData() ?? '') })
  let landed: URL | null = null
  await page.route('https://login.microsoftonline.com/**', r => { landed = new URL(r.request().url()); return r.fulfill({ contentType: 'text/html', body: '<title>Sign in</title><p>Microsoft sign-in (fake)</p>' }) })
  await signIn(page, `m3-flow-${stamp}@example.com`, 'RTE')
  await openMicrosoft(page)
  await page.getByRole('textbox', { name: /^Directory \(tenant\) id/ }).fill(G1.toUpperCase())
  await page.getByRole('textbox', { name: /^Application \(client\) id/ }).fill(G2)
  await page.getByRole('textbox', { name: /^Calendar label/ }).fill('Release calendar')
  await page.getByRole('button', { name: 'Save settings' }).click()
  await expect(page.getByRole('textbox', { name: /^Directory \(tenant\) id/ })).toHaveValue(G1)   // the server keeps ids in lower case
  expect(puts.at(-1)).toContain('"requireApproval":true')   // approval is required unless a person says otherwise
  expect(puts.at(-1)).not.toContain('"writeEnabled"')       // saving the settings never switches it on

  await page.getByLabel('Client secret').fill('s3cret-e2e-never-shown')
  await page.getByRole('button', { name: 'Save client secret' }).click()
  await expect(page.getByText('A secret is stored.')).toBeVisible()
  await expect(page.getByLabel('Client secret')).toHaveValue('')
  await expect(page.locator('body')).not.toContainText('s3cret-e2e-never-shown')
  const overview = await page.evaluate(async () => (await fetch('/api/v1/connectors/Microsoft365/writeback')).text())
  expect(overview).not.toContain('s3cret')

  await page.getByRole('button', { name: 'Connect Microsoft 365' }).click()
  await expect(dialog(page)).toContainText('Calendars.ReadWrite, ChannelMessage.Send, offline_access')
  await expect(dialog(page)).toContainText('Nothing is written to your calendar or channel by connecting')
  await dialog(page).getByRole('button', { name: 'Cancel' }).click()
  expect(landed).toBeNull()   // Cancel goes nowhere
  await page.getByRole('button', { name: 'Connect Microsoft 365' }).click()
  await dialog(page).getByRole('button', { name: 'Go to Microsoft' }).click()
  await expect.poll(() => landed).not.toBeNull()
  expect(landed!.pathname).toBe(`/${G1}/oauth2/v2.0/authorize`)
  expect(landed!.searchParams.get('scope')).toBe('offline_access Calendars.ReadWrite ChannelMessage.Send')
  expect(landed!.searchParams.get('client_id')).toBe(G2)
  expect(landed!.searchParams.get('redirect_uri')).toMatch(/\/integrations$/)
  expect(landed!.toString()).not.toContain('s3cret')
})

test('the return from the consent page opens the tab and a state that is not ours is refused in a sentence', async ({ page }) => {
  await signIn(page, `m3-return-${stamp}@example.com`, 'RTE')
  await openPage(page, '/integrations?code=abc&state=not-ours')
  await expect(page.getByRole('heading', { level: 2, name: 'Entra app registration' })).toBeVisible()   // it opened on the Microsoft 365 tab by itself
  await expect(page.getByRole('alert').filter({ hasText: /consent state is invalid or expired|Save the directory id/ })).toBeVisible()
  expect(page.url()).not.toContain('code=')   // the code is not left in the address
  await openPage(page, '/integrations?error=access_denied&error_description=The+admin+said+no&state=x')
  await expect(page.getByRole('alert').filter({ hasText: /Microsoft did not complete the consent: The admin said no/ })).toBeVisible()
})

test('switching on, approving and announcing each ask first, say who gets it and send nothing on Cancel', async ({ page }) => {
  const posts: string[] = []
  await mock(page, 'Granted', posts)
  await signIn(page, `m3-ask-${stamp}@example.com`, 'RTE')
  await openMicrosoft(page)
  await expect(page.getByText('Connected', { exact: true }).first()).toBeVisible()
  const table = page.getByRole('table', { name: 'Microsoft 365 calendar events and posts' })
  await expect(table.getByText('Waiting for approval')).toHaveCount(3)
  await expect(table.getByText('Failed', { exact: true })).toBeVisible()
  await expect(table.getByText('Microsoft 365 answered with HTTP 400')).toBeVisible()
  await expect(table).toContainText('Everyone in the Teams channel “Release management / General”')

  // approving: asks first and says who gets what
  await page.getByRole('button', { name: 'Approve 3 waiting writes' }).click()
  await expect(dialog(page)).toContainText('2 calendar changes for everyone who can see the calendar “Release calendar” (no invitation is sent')
  await expect(dialog(page)).toContainText('1 post for everyone in the Teams channel “Release management / General”')
  await expect(dialog(page)).toContainText('A post cannot be recalled from ReleaseOS')
  await dialog(page).getByRole('button', { name: 'Cancel' }).click()
  expect(posts).toEqual([])
  await page.getByRole('button', { name: 'Approve 3 waiting writes' }).click()
  await dialog(page).getByRole('button', { name: 'Approve 3' }).click()
  await expect.poll(() => posts).toEqual(['/api/v1/microsoft365-items:approve'])
  // The approval closes its dialog and reloads the screen after its request settles; on a slow runner (macOS CI) the next step must wait for that, not race it.
  await expect(page.getByRole('dialog')).toHaveCount(0, { timeout: 30000 })
  await expect(page.getByRole('button', { name: 'Approve 3 waiting writes' })).toBeEnabled({ timeout: 30000 })

  // announcing: asks first and names the channel
  await expect(async () => {
    await page.getByRole('textbox', { name: 'Title' }).fill('Code freeze starts Friday')
    await page.getByRole('textbox', { name: /^Text/ }).fill('Please merge before Thursday evening.')
    await expect(page.getByRole('button', { name: 'Post an announcement' })).toBeEnabled({ timeout: 3000 })
  }).toPass({ timeout: 60000 })
  await page.getByRole('button', { name: 'Post an announcement' }).click()
  await expect(dialog(page)).toContainText('“Code freeze starts Friday” will be posted for everyone in the Teams channel “Release management / General”')
  await expect(dialog(page)).toContainText('It waits for a person to approve before anything is posted')
  await dialog(page).getByRole('button', { name: 'Cancel' }).click()
  expect(posts).toEqual(['/api/v1/microsoft365-items:approve'])

  // switching off asks first; a pass asks first
  await page.getByRole('button', { name: 'Switch write-back off' }).click()
  await expect(dialog(page)).toContainText('Events and posts already made stay as they are')
  await dialog(page).getByRole('button', { name: 'Cancel' }).click()
  await page.getByRole('button', { name: 'Run a pass now' }).click()
  await expect(dialog(page)).toContainText('contacts Microsoft 365 now')
  await dialog(page).getByRole('button', { name: 'Cancel' }).click()
  expect(posts).toEqual(['/api/v1/microsoft365-items:approve'])
  await expect(page.locator('input[type=checkbox], [role=switch], [role=checkbox]')).toHaveCount(0)
})

test('a withdrawn consent is a notice in words, offers to connect again and disables the pass', async ({ page }) => {
  await mock(page, 'Revoked', [])
  await signIn(page, `m3-revoked-${stamp}@example.com`, 'RTE')
  await openMicrosoft(page)
  await expect(page.getByText('Microsoft withdrew the consent', { exact: true })).toBeVisible()
  await expect(page.getByText(/Queued writes keep their place/)).toBeVisible()
  await expect(page.getByText('Consent withdrawn', { exact: true }).first()).toBeVisible()
  await expect(page.getByRole('button', { name: 'Connect again' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Run a pass now' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Post an announcement' })).toBeDisabled()
})

test('a viewer cannot use the tab: Integrations is for planners and no API is called', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { if (r.url().includes('/connectors/Microsoft365') || r.url().includes('/microsoft365-items')) calls.push(r.url()) })
  await signIn(page, `m3-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText(/Release Train Engineers and Release Managers/).first()).toBeVisible()
  expect(calls).toEqual([])
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`axe, ${scheme} theme`, () => {
    test.use({ colorScheme: scheme })
    test(`the Microsoft 365 tab, its states and its dialogs have no serious or critical violation (${scheme})`, async ({ page }) => {
      const posts: string[] = []
      await signIn(page, `m3-axe-${scheme}-${stamp}@example.com`, 'RTE')
      await openMicrosoft(page)
      await scan(page, `Integrations, Microsoft 365, as it starts (${scheme})`)
      await page.getByRole('textbox', { name: /^Directory \(tenant\) id/ }).fill('bad')
      await scan(page, `Integrations, Microsoft 365, with a problem shown (${scheme})`)
      await mock(page, 'Granted', posts)
      await openMicrosoft(page)
      await scan(page, `Integrations, Microsoft 365, on with a queue (${scheme})`)
      await page.getByRole('button', { name: 'Approve 3 waiting writes' }).click()
      await expect(dialog(page)).toBeVisible()
      await scan(page, `Integrations, Microsoft 365, approve dialog (${scheme})`)
      await dialog(page).getByRole('button', { name: 'Cancel' }).click()
      await page.getByRole('button', { name: 'Switch write-back off' }).click()
      await scan(page, `Integrations, Microsoft 365, switch-off dialog (${scheme})`)
      await dialog(page).getByRole('button', { name: 'Cancel' }).click()
      await page.unroute('**/api/v1/connectors/Microsoft365/writeback')
      await mock(page, 'Revoked', posts)
      await openMicrosoft(page)
      await scan(page, `Integrations, Microsoft 365, consent withdrawn (${scheme})`)
    })
  })
}
