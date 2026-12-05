import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type Route } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'

// REOS-173: the Slack tab of Integrations. The e2e host has Slack switched off (Slack:Enabled is false) and no Slack app, so the /slack calls are answered by a recorded fake that keeps the state a real host would, and every write the screen
// makes is recorded. The spec proves what a person sees (Slack is opt-in and says so; a status is a word; the credentials are typed into password fields, sent once and never shown again), that nothing reaches Slack before its dialog is
// confirmed (Cancel sends nothing), that a post names the channel and is sent with the channel's id, that turning on, off and revoking ask first and send the connection's version, that a refusal is shown in words, and that the tab is axe-clean in light and dark.
// The real behaviour (signature and replay, de-duplication, the mapped person, separation of duties, the queue, the secret store) is SlackApiTests and SlackWebApiTests against a real host and database. No checkbox or switch anywhere.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

type Call = { method: string; path: string; ifMatch: string | null; body: Record<string, unknown> | null }
type Conn = Record<string, unknown> & { id: string; status: string; version: number }

const connection = (o: Partial<Conn> = {}): Conn => ({
  id: 'conn-0001', slackTeamId: 'T01ACME', slackTeamName: 'Acme', botUserId: 'U0BOT1', status: 'Disabled', announcementChannelId: 'C0ANN', announcementChannelName: 'announcements', statusChannelId: 'C0STAT', statusChannelName: 'release-status',
  credentialVersion: 1, credentialsSetAt: '2026-12-04T10:00:00Z', lastReceivedAt: null, lastSentAt: null, credentialsStored: true, version: 2, ...o,
}) as Conn

async function fakeSlack(page: Page, seed: 'none' | 'disabled' | 'active', o: { hostEnabled?: boolean; refuse?: { guard: string; message: string } } = {}) {
  const calls: Call[] = []
  let conn: Conn | null = seed === 'none' ? null : connection({ status: seed === 'active' ? 'Active' : 'Disabled' })
  const messages: Record<string, unknown>[] = seed === 'active' ? [{ id: 'm1', kind: 'Announcement', channelName: 'announcements', subjectType: null, subjectId: null, text: 'Release R26.10 goes live Friday', status: 'Sent', slackTs: '1733310000.000100', attemptCount: 1, lastError: null, createdByName: 'Rae T.', createdAt: '2026-12-04T09:00:00Z', sentAt: '2026-12-04T09:00:05Z', version: 2 }] : []
  const links: Record<string, unknown>[] = seed === 'active' ? [{ id: 'l1', slackUserId: 'U0RAE', userId: 'u1', userName: 'Rae T.', verifiedEmail: 'rae@example.com', status: 'Active', linkedAt: '2026-12-04T09:30:00Z', revokedAt: null, lastUsedAt: '2026-12-04T09:40:00Z', version: 1 }] : []
  const events: Record<string, unknown>[] = seed === 'active' ? [
    { id: 'e1', kind: 'Interaction', actionId: 'reos.approval.approve', slackUserId: 'U0RAE', status: 'Processed', outcome: 'Recorded: you approved the Release owner seat for R26.10 to Production. The approval is Pending.', refusalGuard: null, runAsName: 'Rae T.', receivedAt: '2026-12-04T09:40:00Z' },
    { id: 'e2', kind: 'Interaction', actionId: 'reos.approval.approve', slackUserId: 'U0MAL', status: 'Refused', outcome: 'No ReleaseOS member has the email mal@elsewhere.example, so nothing was changed.', refusalGuard: 'SlackUserNotMapped', runAsName: null, receivedAt: '2026-12-04T09:41:00Z' },
  ] : []
  const state = () => ({
    hostEnabled: o.hostEnabled ?? true, connection: conn, links, messages, events, scopes: ['chat:write', 'commands', 'users:read', 'users:read.email'], commandName: '/releaseos',
    requestUrls: conn ? { events: 'http://localhost/api/slack/v1/conn-0001/events', commands: 'http://localhost/api/slack/v1/conn-0001/commands', interactions: 'http://localhost/api/slack/v1/conn-0001/interactions' } : null,
  })
  await page.route('**/api/v1/slack**', async (route: Route) => {
    const req = route.request(); const url = new URL(req.url()); const m = req.method()
    if (m === 'GET') return route.fulfill({ json: state() })
    const body = req.postData() ? JSON.parse(req.postData()!) as Record<string, unknown> : null
    calls.push({ method: m, path: url.pathname, ifMatch: req.headers()['if-match'] ?? null, body })
    if (o.refuse && url.pathname.endsWith('/messages')) return route.fulfill({ status: 422, json: o.refuse })
    if (url.pathname.endsWith('/credentials')) { conn = connection({ id: 'conn-0001', status: 'Disabled', version: 1, announcementChannelId: null, announcementChannelName: null, statusChannelId: null, statusChannelName: null }); return route.fulfill({ json: conn }) }
    if (url.pathname.endsWith(':enable') && conn) { conn = { ...conn, status: 'Active', version: conn.version + 1 }; return route.fulfill({ json: conn }) }
    if (url.pathname.endsWith(':disable') && conn) { conn = { ...conn, status: 'Disabled', version: conn.version + 1 }; return route.fulfill({ json: conn }) }
    if (m === 'DELETE' && conn) { conn = { ...conn, status: 'Revoked', credentialsStored: false, version: conn.version + 1 }; return route.fulfill({ json: conn }) }
    if (url.pathname.endsWith('/messages')) { messages.unshift({ id: 'm2', kind: body?.kind, channelName: body?.kind === 'Status' ? 'release-status' : 'announcements', subjectType: null, subjectId: null, text: String(body?.text ?? 'Release status'), status: 'Queued', slackTs: null, attemptCount: 0, lastError: null, createdByName: 'Rae T.', createdAt: '2026-12-04T10:10:00Z', sentAt: null, version: 1 }); return route.fulfill({ status: 201, json: messages[0] }) }
    if (url.pathname.includes('/channels') && conn) { conn = { ...conn, ...body, version: conn.version + 1 }; return route.fulfill({ json: conn }) }
    return route.fulfill({ status: 404, json: {} })
  })
  return { calls }
}

const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openSlack(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'Slack').click()
  await expect(page.getByRole('heading', { level: 2, name: /Connection|Connect your Slack app/ })).toBeVisible()
}

test('a Viewer has no Integrations page and no Slack call is made', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/slack')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `slack-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText('You cannot manage integrations')).toBeVisible()
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
})

test('before anything is connected the tab says Slack is opt-in and off, and only offers to connect; no checkbox, radio or switch', async ({ page }) => {
  await fakeSlack(page, 'none', { hostEnabled: false })
  await signIn(page, `slack-none-${stamp}@example.com`, 'RTE')
  await openSlack(page)
  await expect(page.getByText('Slack is not switched on for this host', { exact: true })).toBeVisible()
  await expect(page.getByText('A button in Slack is not a status change.', { exact: false })).toBeVisible()
  await expect(page.getByText('Gates are certified in ReleaseOS only.', { exact: false })).toBeVisible()
  await expect(page.getByLabel('Bot token')).toHaveAttribute('type', 'password')
  await expect(page.getByLabel('Signing secret')).toHaveAttribute('type', 'password')
  await expect(page.getByRole('button', { name: 'Connect and check with Slack' })).toBeDisabled()
  await expect(page.getByRole('button', { name: /Turn Slack on|Post to Slack/ })).toHaveCount(0)
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('connecting sends the credentials once, empties the fields, shows no secret, and leaves Slack Disabled until it is turned on', async ({ page }) => {
  const s = await fakeSlack(page, 'none')
  await signIn(page, `slack-connect-${stamp}@example.com`, 'RTE')
  await openSlack(page)
  await page.getByLabel('Bot token').fill('xoxb-1111-2222-CANARYtoken')
  await page.getByLabel('Signing secret').fill('CANARYsigningsecret0123456789ab')
  await page.getByRole('button', { name: 'Connect and check with Slack' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Disabled')
  expect(s.calls.map(c => `${c.method} ${c.path}`)).toEqual(['PUT /api/v1/slack/credentials'])
  expect(s.calls[0].body).toEqual({ botToken: 'xoxb-1111-2222-CANARYtoken', signingSecret: 'CANARYsigningsecret0123456789ab' })
  await expect(page.getByText('connected to Slack', { exact: false }).or(page.getByRole('button', { name: 'Turn Slack on' }))).toBeVisible()
  expect(await page.locator('body').innerText()).not.toContain('CANARY')   // never shown again
  await expect(page.getByLabel('Bot token')).toHaveCount(0)
  await expect(page.getByText('Disabled', { exact: false }).first()).toBeVisible()
  await expect(page.getByText('sending nothing and answering nothing', { exact: false }).first()).toBeVisible()
})

test('turning Slack on asks first, says what changes, sends nothing on Cancel, and sends the connection’s version when confirmed', async ({ page }) => {
  const s = await fakeSlack(page, 'disabled')
  await signIn(page, `slack-enable-${stamp}@example.com`, 'RTE')
  await openSlack(page)
  await page.getByRole('button', { name: 'Turn Slack on' }).click()
  const dialog = page.getByRole('dialog', { name: 'Turn Slack on?' })
  await expect(dialog).toContainText('Acme')
  await expect(dialog).toContainText('asks Slack whether the stored token still works')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(s.calls).toEqual([])
  await page.getByRole('button', { name: 'Turn Slack on' }).click()
  await page.getByRole('dialog', { name: 'Turn Slack on?' }).getByRole('button', { name: 'Turn Slack on' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
  expect(s.calls).toEqual([{ method: 'POST', path: '/api/v1/slack/connections/conn-0001:enable', ifMatch: '2', body: {} }])
  await page.getByRole('button', { name: 'Turn Slack off' }).click()
  await page.getByRole('dialog', { name: 'Turn Slack off?' }).getByRole('button', { name: 'Turn Slack off' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Disabled')
  expect(s.calls.at(-1)).toMatchObject({ path: '/api/v1/slack/connections/conn-0001:disable', ifMatch: '3' })
})

test('a Disabled connection cannot post, and says why; an Active one asks first and names the channel, then sends the channel id and the text', async ({ page }) => {
  const s = await fakeSlack(page, 'disabled')
  await signIn(page, `slack-post-${stamp}@example.com`, 'RTE')
  await openSlack(page)
  await page.getByRole('textbox', { name: /^Announcement Plain text/ }).fill('R26.10 goes live Friday')
  const post = page.getByRole('button', { name: 'Post to Slack' })
  await expect(post).toBeDisabled()
  await expect(page.getByText('Turn Slack on first: a Disabled connection sends nothing.')).toBeVisible()
  await page.getByRole('button', { name: 'Turn Slack on' }).click()
  await page.getByRole('dialog', { name: 'Turn Slack on?' }).getByRole('button', { name: 'Turn Slack on' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
  s.calls.length = 0
  await page.getByRole('button', { name: 'Post to Slack' }).click()
  const dialog = page.getByRole('dialog', { name: 'Post to #announcements?' })
  await expect(dialog).toContainText('#announcements in the Slack workspace Acme')
  await expect(dialog).toContainText('R26.10 goes live Friday')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(s.calls).toEqual([])                                          // Cancel sends nothing
  await page.getByRole('button', { name: 'Post to Slack' }).click()
  await page.getByRole('dialog', { name: 'Post to #announcements?' }).getByRole('button', { name: 'Post to Slack' }).click()
  await expect(page.getByRole('table', { name: 'Slack messages' })).toContainText('Queued')
  expect(s.calls).toEqual([{ method: 'POST', path: '/api/v1/slack/messages', ifMatch: null, body: { kind: 'Announcement', text: 'R26.10 goes live Friday', confirmChannelId: 'C0ANN' } }])
})

test('when the server asks for the channel again, or refuses, the screen says so in words', async ({ page }) => {
  await fakeSlack(page, 'active', { refuse: { guard: 'SlackConfirmationRequired', message: 'This will post to #announcements in the Slack workspace Acme. Confirm the channel to send it.' } })
  await signIn(page, `slack-refuse-${stamp}@example.com`, 'RTE')
  await openSlack(page)
  await page.getByRole('textbox', { name: /^Announcement Plain text/ }).fill('Hello')
  await page.getByRole('button', { name: 'Post to Slack' }).click()
  await page.getByRole('dialog', { name: 'Post to #announcements?' }).getByRole('button', { name: 'Post to Slack' }).click()
  await expect(page.getByRole('alert')).toContainText('Confirm the channel to send it.')
})

test('the active tab shows messages, linked people and every request from Slack as words, a refusal with its reason', async ({ page }) => {
  await fakeSlack(page, 'active')
  await signIn(page, `slack-active-${stamp}@example.com`, 'RTE')
  await openSlack(page)
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
  await expect(page.getByRole('group', { name: 'Linked people' })).toContainText('1')
  const messages = page.getByRole('table', { name: 'Slack messages' })
  await expect(messages).toContainText('Sent')
  await expect(messages).toContainText('Release R26.10 goes live Friday')
  const links = page.getByRole('table', { name: 'Linked Slack users' })
  await expect(links).toContainText('rae@example.com')
  const events = page.getByRole('table', { name: 'Requests from Slack' })
  await expect(events).toContainText('Approve (approval)')
  await expect(events).toContainText('Done')
  await expect(events).toContainText('Refused')
  await expect(events).toContainText('No ReleaseOS member has the email mal@elsewhere.example, so nothing was changed.')
  await expect(page.getByText('Events:', { exact: false })).toContainText('/api/slack/v1/conn-0001/events')
  await expect(page.getByText('chat:write, commands, users:read, users:read.email')).toBeVisible()
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('revoking a link and revoking the connection are destructive: each asks first, sends nothing on Cancel, and sends the row’s version', async ({ page }) => {
  const s = await fakeSlack(page, 'active')
  await signIn(page, `slack-revoke-${stamp}@example.com`, 'RTE')
  await openSlack(page)
  await page.getByRole('button', { name: 'Revoke link' }).click()
  const d1 = page.getByRole('dialog', { name: 'Revoke the link of Rae T.?' })
  await expect(d1).toContainText('will no longer be recognised')
  await d1.getByRole('button', { name: 'Cancel' }).click()
  await page.getByRole('button', { name: 'Revoke the connection' }).click()
  const d2 = page.getByRole('dialog', { name: 'Revoke the Slack connection?' })
  await expect(d2).toContainText('for good')
  await expect(d2).toContainText('cannot be undone')
  await d2.getByRole('button', { name: 'Cancel' }).click()
  expect(s.calls).toEqual([])
  await page.getByRole('button', { name: 'Revoke the connection' }).click()
  await page.getByRole('dialog', { name: 'Revoke the Slack connection?' }).getByRole('button', { name: 'Revoke the connection' }).click()
  await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Revoked')
  expect(s.calls).toEqual([{ method: 'DELETE', path: '/api/v1/slack/connections/conn-0001', ifMatch: '2', body: null }])
})

for (const scheme of ['light', 'dark'] as const) {
  test(`the Slack tab is axe-clean in ${scheme} mode: connect form, active connection, and an open confirmation`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme })
    await fakeSlack(page, 'none')
    await signIn(page, `slack-axe-none-${scheme}-${stamp}@example.com`, 'RTE')
    await openSlack(page)
    await scan(page, `Slack, not connected, ${scheme}`)
    await page.unroute('**/api/v1/slack**')
    await fakeSlack(page, 'active')
    await page.reload()
    await tab(page, 'Slack').click()
    await expect(page.getByRole('group', { name: 'Connection' })).toContainText('Active')
    await scan(page, `Slack, active, ${scheme}`)
    await page.getByRole('textbox', { name: /^Announcement Plain text/ }).fill('Hello')
    await page.getByRole('button', { name: 'Post to Slack' }).click()
    await expect(page.getByRole('dialog', { name: 'Post to #announcements?' })).toBeVisible()
    await scan(page, `Slack, post dialog, ${scheme}`)
  })
}
