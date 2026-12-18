import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'
import { sqliteOnly } from '../db-provider'

// REOS-214 (D61): the executive weekly digest, as an Integrations tab. The e2e host has email OFF (the default), so this spec proves what a person sees then: the screen says so in words and offers no send; settings,
// recipients (a person and an outside address) and the preview work; the preview renders what would be sent, and is axe-clean on its own; Remove asks first and starts on Cancel. The two sends and the opt-in need
// email on, which this host does not have: those dialogs are checked with the overview answer replaced (page.route) so the buttons are enabled, and a recorded POST proves what each confirmation sends. The real
// build, send, schedule, retry, alert and unsubscribe paths are in ExecDigestApiTests, against the real host with a fake provider and a frozen clock. No checkbox or switch anywhere; axe in both themes.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

/** The screen is scanned without the preview's frame (its own document is the mail, scanned on its own in the preview test); the frame itself is checked by name. */
async function scan(page: Page, where: string, frames = false) {
  let b = new AxeBuilder({ page }).withTags(TAGS)
  if (frames) b = b.exclude('iframe')
  const r = await b.analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

const zoneField = (page: Page) => page.getByRole('combobox', { name: /^Time zone/ })
const timeField = (page: Page) => page.locator('input[type=time]')
const subjectField = (page: Page) => page.getByRole('textbox', { name: /^Subject/ })
const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openDigest(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'Executive digest').click()
  await expect(page.getByRole('heading', { level: 2, name: 'Schedule and scope' })).toBeVisible()
  await expect(page.getByRole('heading', { level: 2, name: 'Preview' })).toBeVisible()
}

/** Answers GET /exec-digest as if email were on and the digest were set up with `recipients` people, so the buttons that need it are enabled; every other call goes to the real host. */
async function pretendEmailIsOn(page: Page, over: { enabled?: boolean } = {}) {
  await page.route('**/api/v1/exec-digest', async route => {
    if (route.request().method() !== 'GET') return route.continue()
    try {
      const res = await route.fetch()
      const j = await res.json()
      j.status = { ...j.status, emailEnabled: true, publicUrlSet: true, canSend: true, cannotSendBecause: null, activeRecipientCount: 3, recipientCount: 3 }
      j.settings = { ...j.settings, configured: true, enabled: over.enabled ?? false, version: j.settings.version ?? 1, nextFireAt: over.enabled ? '2026-12-14T14:00:00Z' : null }
      return await route.fulfill({ response: res, json: j })
    } catch (e) {
      // A reload or a navigation cancels the request the page had in flight, and Playwright then disposes the response this handler was reading ("Response has been
      // disposed", seen once in the full regression). There is nobody left to answer; any other error is a real failure and is rethrown.
      if (/disposed|closed|aborted|cancel/i.test(String(e))) return
      throw e
    }
  })
}

test('the tab says email is off in words, offers no send, and the settings are ready to fill in; no checkbox or switch', async ({ page }) => {
  await signIn(page, `digest-off-${stamp}@example.com`, 'RTE')
  await openDigest(page)
  await expect(page).toHaveTitle(/ReleaseOS/)
  await expect(page.getByText('Email delivery is off').first()).toBeVisible()
  await expect(page.getByText(/An administrator turns email on with Notifications:Smtp:Enabled/)).toBeVisible()
  await expect(page.getByRole('button', { name: 'Send me a test' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Send now' })).toBeDisabled()
  await expect(page.getByText(/so nothing can be sent/).first()).toBeVisible()
  await expect(page.getByRole('group', { name: 'Weekly digest' })).toContainText('Off')
  await expect(page.getByLabel('Day of the week')).toHaveValue('1')   // Monday
  await expect(timeField(page)).toHaveValue('08:00')
  await expect(page.getByRole('group', { name: 'Recipients' })).toContainText('0')
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('a Viewer has no Integrations page and no digest call is made', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/exec-digest')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `digest-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText('You cannot manage integrations')).toBeVisible()
  await expect(page.getByRole('tablist')).toHaveCount(0)
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
})

test('save the schedule, add a person and an outside address, see them as subscribed, and remove one after a dialog that starts on Cancel', async ({ page }) => {
  const outside = `board-${stamp}@example.com`
  const me = `digest-rte-${stamp}@example.com`
  await signIn(page, me, 'RTE')
  await openDigest(page)
  // a bad zone is refused in words, the right one saves
  await zoneField(page).fill('Mars/Olympus')
  await page.getByRole('button', { name: /^Save (schedule|settings)$/ }).click()
  await expect(page.getByRole('alert').filter({ hasText: 'time zone is not one this host knows' })).toBeVisible()
  await zoneField(page).fill('Europe/London')
  await page.getByLabel('Day of the week').selectOption('5')
  await timeField(page).fill('17:30')
  await subjectField(page).fill(`Friday status ${stamp}`)
  await page.getByRole('button', { name: /^Save (schedule|settings)$/ }).click()
  await expect(page.getByRole('group', { name: 'Weekly digest' })).toContainText('Every Friday at 17:30 (Europe/London)')
  await page.reload()
  await tab(page, 'Executive digest').click()
  await expect(page.getByLabel('Day of the week')).toHaveValue('5')
  await expect(timeField(page)).toHaveValue('17:30')
  await expect(subjectField(page)).toHaveValue(`Friday status ${stamp}`)

  // recipients
  await page.getByRole('textbox', { name: /Add an outside address/ }).fill('not an address')
  await page.getByRole('button', { name: 'Add address' }).click()
  await expect(page.getByRole('alert').filter({ hasText: 'one plain email address' })).toBeVisible()
  await page.getByRole('textbox', { name: /Add an outside address/ }).fill(outside)
  await page.getByRole('button', { name: 'Add address' }).click()
  const table = page.getByRole('table', { name: 'Digest recipients' })
  const row = table.getByRole('row', { name: new RegExp(outside) })
  await expect(row).toContainText('Outside address')
  await expect(row).toContainText('Subscribed')   // a word beside the dot
  await page.getByRole('textbox', { name: /Add an outside address/ }).fill(outside)
  await page.getByRole('button', { name: 'Add address' }).click()
  await expect(page.getByRole('alert').filter({ hasText: 'already get the digest' })).toBeVisible()
  await page.getByLabel('Add a person of this workspace').selectOption({ index: 1 })
  await page.getByRole('button', { name: 'Add person' }).click()
  await expect(table.getByRole('row')).toHaveCount(3)   // the header, the person and the outside address

  // with email off it cannot be switched on, and says why
  await expect(page.getByRole('button', { name: 'Switch the digest on' })).toBeDisabled()
  await expect(page.getByText('Email delivery is off on this host.').first()).toBeVisible()

  // remove: the dialog starts on Cancel
  await page.getByRole('button', { name: `Remove ${outside}` }).click()
  const dialog = page.getByRole('dialog')
  await expect(dialog).toContainText(`Remove ${outside}?`)
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(row).toBeVisible()
  await page.getByRole('button', { name: `Remove ${outside}` }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Remove recipient' }).click()
  await expect(table.getByRole('row', { name: new RegExp(outside) })).toHaveCount(0)
  // leave the shared database as found: take the person out too
  const person = table.getByRole('row').nth(1)
  const name = (await person.getByRole('button', { name: /^Remove / }).getAttribute('aria-label')) ?? (await person.getByRole('button', { name: /^Remove / }).textContent()) ?? ''
  await person.getByRole('button', { name: /^Remove / }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Remove recipient' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  expect(name.length).toBeGreaterThan(0)
})

test('the preview renders what would be sent: the headline, a word and a shape for health, UTC with the zone named, the hash, the plain-text version; and the mail itself is axe-clean', async ({ page }) => {
  sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the digest is built from it)')   // REOS-227
  await signIn(page, `digest-preview-${stamp}@example.com`, 'RTE')
  await openDigest(page)
  const frame = page.frameLocator('iframe[title="Digest preview"]')
  await expect(frame.getByText('Weekly release status').first()).toBeVisible()
  await expect(frame.getByText(/releases? in flight|No releases are in flight/).first()).toBeVisible()
  await expect(frame.getByText('Week on week').first()).toBeVisible()
  await expect(frame.getByText('Delivery health').first()).toBeVisible()
  await expect(frame.getByText('Decisions needed').first()).toBeVisible()
  await expect(frame.getByText('All times are UTC.')).toBeVisible()
  await expect(frame.getByRole('link', { name: 'Unsubscribe' })).toBeVisible()
  // every status in it is a word beside a shape (never colour alone)
  const html = await page.evaluate(async () => (await (await fetch('/api/v1/exec-digest/preview')).json()).html as string)
  for (const m of html.matchAll(/([●▲■]) ([A-Za-z ]+)<\/td>/g)) expect(['On track', 'At risk', 'Off track']).toContain(m[2])
  expect(html).not.toMatch(/<style|<script|<img|<link|display:\s*(flex|grid)/i)
  await expect(page.getByText(/^[0-9a-f]{64}$/).first()).toBeVisible()
  await page.getByText('Plain-text version').click()
  await expect(page.locator('pre.mg-preview')).toContainText('WEEKLY RELEASE STATUS')
  await expect(page.locator('pre.mg-preview')).toContainText('Unsubscribe: ')
  await expect(page.getByRole('button', { name: 'Refresh preview' })).toBeEnabled()

  // the mail on its own page, as a mail client would show it: no serious or critical axe finding
  const mail = await page.context().newPage()
  await mail.setContent(html)
  await scan(mail, 'the digest mail')
  await mail.close()
})

// A click can land on a button that a live re-render is about to replace (seen once on WebKit/macOS CI: no dialog ever opened). Click again until the dialog is there.
async function clickOpensDialog(page: Page, name: string) {
  // The previous dialog closes after its own request settles: on a slow runner it can still be open here, and it would be taken for the one this click opens (seen on macOS CI).
  await expect(page.getByRole('dialog')).toHaveCount(0, { timeout: 20000 })
  await expect(async () => {
    if (await page.getByRole('dialog').count() === 0) await page.getByRole('button', { name, exact: true }).click({ timeout: 5000 })
    await expect(page.getByRole('dialog')).toBeVisible({ timeout: 3000 })
  }).toPass({ timeout: 30000 })
}

test('with email on: Send me a test and Send now each ask first and say who gets it; Cancel sends nothing; the switch-on dialog says what it does', async ({ page }) => {
  const posts: string[] = []
  await pretendEmailIsOn(page)
  await page.route('**/api/v1/exec-digest:*', async route => {
    posts.push(`${route.request().method()} ${new URL(route.request().url()).pathname}`)
    const kind = route.request().url().includes(':test') ? 'Test' : 'Manual'
    await route.fulfill({ json: { id: 'x', kind, status: 'Queued', scope: 'Workspace', workspaces: ['Default'], requestedBy: 'Me', recipientCount: 3, sent: 0, waiting: 3, bounced: 0, givenUp: 0, suppressed: 0, bodyHash: 'a'.repeat(64), attemptCount: 1,
      nextAttemptAt: null, lastError: null, createdAt: '2026-12-07T14:00:00Z', finishedAt: '2026-12-07T14:00:01Z', periodKey: 'manual:x', version: 2 } })
  })
  await signIn(page, `digest-send-${stamp}@example.com`, 'ReleaseManager')
  await openDigest(page)
  await expect(page.getByText('Email delivery is off')).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Send now' })).toBeEnabled()

  await clickOpensDialog(page, 'Send now')
  let dialog = page.getByRole('dialog')
  await expect(dialog).toContainText('Send the digest now to 3 recipients?')
  await expect(dialog).toContainText('The digest goes to 3 recipients now')
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  expect(posts).toEqual([])
  await clickOpensDialog(page, 'Send now')
  await page.getByRole('dialog').getByRole('button', { name: 'Send to 3' }).click()
  await expect.poll(() => posts).toEqual(['POST /api/v1/exec-digest:send'])

  await clickOpensDialog(page, 'Send me a test')
  dialog = page.getByRole('dialog')
  await expect(dialog).toContainText('Send yourself a test?')
  await expect(dialog).toContainText(`digest-send-${stamp}@example.com and nobody else`)
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(posts).toHaveLength(1)
  await clickOpensDialog(page, 'Send me a test')
  await page.getByRole('dialog').getByRole('button', { name: 'Send me a test' }).click()
  await expect.poll(() => posts).toEqual(['POST /api/v1/exec-digest:send', 'POST /api/v1/exec-digest:test'])
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('the opt-in is a button that asks first: the dialog states the schedule and the recipient count, and Cancel leaves it off', async ({ page }) => {
  const puts: string[] = []
  await pretendEmailIsOn(page)
  await page.route('**/api/v1/exec-digest/enabled', async route => { puts.push(await route.request().postData() ?? ''); await route.abort() })
  await signIn(page, `digest-optin-${stamp}@example.com`, 'RTE')
  await openDigest(page)
  const on = page.getByRole('button', { name: 'Switch the digest on' })
  await expect(on).toBeEnabled()
  await on.click()
  const dialog = page.getByRole('dialog')
  await expect(dialog).toContainText('Switch the weekly digest on?')
  await expect(dialog).toContainText('to 3 recipients')
  await expect(dialog).toContainText('You are named as the sender: it reads only what you can read.')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(puts).toEqual([])
  await on.click()
  await page.getByRole('dialog').getByRole('button', { name: 'Switch on' }).click()
  await expect.poll(() => puts).toEqual(['{"enabled":true}'])
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`axe, ${scheme} theme`, () => {
    test.use({ colorScheme: scheme })
    test(`the Executive digest tab and its dialogs have no serious or critical violation (${scheme})`, async ({ page }) => {
      sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the digest is built from it)')   // REOS-227
      await pretendEmailIsOn(page)
      await signIn(page, `digest-axe-${scheme}-${stamp}@example.com`, 'RTE')
      await openDigest(page)
      await expect(page.frameLocator('iframe[title="Digest preview"]').getByText('Weekly release status').first()).toBeVisible()
      await expect(page.locator('iframe[title="Digest preview"]')).toHaveCount(1)
      await scan(page, `Integrations, Executive digest (${scheme})`, true)
      await page.getByRole('button', { name: 'Send now' }).click()
      await expect(page.getByRole('dialog')).toBeVisible()
      await scan(page, `Integrations, Executive digest, Send now dialog (${scheme})`, true)
      await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
      await page.getByRole('button', { name: 'Switch the digest on' }).click()
      await expect(page.getByRole('dialog')).toBeVisible()
      await scan(page, `Integrations, Executive digest, switch-on dialog (${scheme})`, true)
      await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
    })
  })
}
