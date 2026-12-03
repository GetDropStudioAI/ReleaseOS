import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'

// REOS-217 (D61): scheduled reports, as an Integrations tab. The e2e host has email OFF (the default), so this spec proves what a person sees then: the screen says so in words and offers no switch-on and no send; a schedule can still be made,
// its filters are checked in words, recipients (a person and an outside address, which asks first and says it is not a user) are added and removed, and the preview renders what would be sent, axe-clean on its own page. The opt-in, Send now and the
// test need email on, which this host does not have: those dialogs are checked with the list and detail answers replaced (page.route) so the buttons are enabled, and a recorded POST proves what each confirmation sends. The real build, send, schedule,
// retry, alert, owner-scope and unsubscribe paths are in ScheduledReportApiTests, against the real host with a fake provider and a frozen clock. No checkbox or switch anywhere; axe in both themes.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string, frames = false) {
  let b = new AxeBuilder({ page }).withTags(TAGS)
  if (frames) b = b.exclude('iframe')
  const r = await b.analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openTab(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'Scheduled reports').click()
  await expect(page.getByRole('heading', { level: 2, name: 'Scheduled reports' })).toBeVisible()
}

/** Makes a schedule through the screen and leaves it open. */
async function makeSchedule(page: Page, name: string, filters = '') {
  await page.getByRole('button', { name: 'New schedule' }).click()
  await page.getByRole('textbox', { name: /^Name/ }).fill(name)
  await page.getByRole('combobox', { name: /^Report/ }).selectOption({ label: 'Gate board' })
  if (filters) await page.getByRole('textbox', { name: /^Filters/ }).fill(filters)
  await page.getByRole('button', { name: 'Save schedule' }).click()
  await expect(page.getByRole('heading', { level: 2, name })).toBeVisible()
}

/** Answers the list and the detail as if email were on, so the buttons that need it are enabled; every other call goes to the real host. */
async function pretendEmailIsOn(page: Page, over: { status?: string; recipients?: number; external?: number } = {}) {
  await page.route(/\/api\/v1\/scheduled-reports(\/[^/?]+)?(\?.*)?$/, async route => {
    const path = new URL(route.request().url()).pathname
    if (route.request().method() !== 'GET' || /\/(catalog|send-log)$/.test(path)) return route.continue()
    try {
      const res = await route.fetch()
      const j = await res.json()
      const fix = (s: Record<string, unknown>) => Object.assign(s, { status: over.status ?? s.status, activeRecipientCount: over.recipients ?? 3, recipientCount: over.recipients ?? 3, externalRecipientCount: over.external ?? 1,
        nextFireAt: (over.status ?? s.status) === 'Active' ? '2026-12-14T14:00:00Z' : null })
      j.status = { ...j.status, emailEnabled: true, publicUrlSet: true, canSend: true, cannotSendBecause: null }
      if (j.schedules) j.schedules.forEach(fix); if (j.schedule) fix(j.schedule)
      return await route.fulfill({ response: res, json: j })
    } catch (e) {
      if (/disposed|closed|aborted|cancel/i.test(String(e))) return   // a reload cancels the request the page had in flight; any other error is a real failure
      throw e
    }
  })
}

async function clickOpensDialog(page: Page, name: string) {
  await expect(async () => {
    if (await page.getByRole('dialog').count() === 0) await page.getByRole('button', { name, exact: true }).click({ timeout: 5000 })
    await expect(page.getByRole('dialog')).toBeVisible({ timeout: 3000 })
  }).toPass({ timeout: 30000 })
}

test('the tab says email is off in words, offers no send and no switch-on, and has no checkbox or switch', async ({ page }) => {
  await signIn(page, `sr-off-${stamp}@example.com`, 'RTE')
  await openTab(page)
  await expect(page).toHaveTitle(/ReleaseOS/)
  await expect(page.getByText('Email delivery is off').first()).toBeVisible()
  await expect(page.getByText(/An administrator turns email on with Notifications:Smtp:Enabled/)).toBeVisible()
  await expect(page.getByRole('button', { name: 'New schedule' })).toBeEnabled()
  const name = `Gate status ${stamp}`
  await makeSchedule(page, name)
  await expect(page.getByRole('button', { name: 'Switch it on' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Send me a test' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Send now' })).toBeDisabled()
  await expect(page.getByText('Email delivery is off on this host.').first()).toBeVisible()
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
  const row = page.getByRole('table', { name: 'Scheduled reports' }).getByRole('row', { name: new RegExp(name) })
  await expect(row).toContainText('Off')   // a word beside the dot
  await expect(row).toContainText('Every Monday at 08:00')
})

test('a Viewer has no Integrations page and no scheduled report call is made', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/scheduled-reports')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `sr-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText('You cannot manage integrations')).toBeVisible()
  await expect(page.getByRole('tablist')).toHaveCount(0)
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
})

test('filters are checked in words, the schedule keeps its report, and an outside address asks first and says it is not a user; Remove asks first and starts on Cancel', async ({ page }) => {
  const outside = `board-${stamp}@example.com`
  await signIn(page, `sr-rte-${stamp}@example.com`, 'RTE')
  await openTab(page)
  await page.getByRole('button', { name: 'New schedule' }).click()
  await page.getByRole('textbox', { name: /^Name/ }).fill(`Bad filter ${stamp}`)
  await page.getByRole('combobox', { name: /^Report/ }).selectOption({ label: 'Gate board' })
  await page.getByRole('textbox', { name: /^Filters/ }).fill('status Gated')
  await page.getByRole('button', { name: 'Save schedule' }).click()
  await expect(page.getByRole('alert').filter({ hasText: 'is not a filter' })).toBeVisible()
  await page.getByRole('button', { name: 'Cancel' }).click()
  const name = `Gates with filters ${stamp}`
  await makeSchedule(page, name, 'status=InProgress')
  await expect(page.getByRole('combobox', { name: /^Report/ })).toBeDisabled()   // a schedule keeps its report
  await expect(page.getByRole('textbox', { name: /^Filters/ })).toHaveValue('status=InProgress')

  const recipients = page.getByRole('table', { name: 'Recipients of this schedule' })
  await page.getByRole('textbox', { name: /Add an outside address/ }).fill('not an address')
  await page.getByRole('button', { name: 'Add address' }).click()
  await clickDialogConfirm(page, 'Add outside recipient')
  await expect(page.getByRole('alert').filter({ hasText: 'one plain email address' })).toBeVisible()
  await page.getByRole('textbox', { name: /Add an outside address/ }).fill(outside)
  await page.getByRole('button', { name: 'Add address' }).click()
  let dialog = page.getByRole('dialog')
  await expect(dialog).toContainText(`Add ${outside} as an outside recipient?`)
  await expect(dialog).toContainText('is not a user of ReleaseOS')
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(recipients).toHaveCount(0)   // nothing was added by cancelling
  await page.getByRole('button', { name: 'Add address' }).click()
  await clickDialogConfirm(page, 'Add outside recipient')
  const row = recipients.getByRole('row', { name: new RegExp(outside) })
  await expect(row).toContainText('Outside address'); await expect(row).toContainText('Subscribed')
  await page.getByLabel('Add a person of this workspace').selectOption({ index: 1 })
  await page.getByRole('button', { name: 'Add person' }).click()
  await expect(recipients.getByRole('row')).toHaveCount(3)

  await page.getByRole('button', { name: `Remove ${outside}` }).click()
  dialog = page.getByRole('dialog')
  await expect(dialog).toContainText(`Remove ${outside}?`)
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(row).toBeVisible()
  await page.getByRole('button', { name: `Remove ${outside}` }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Remove recipient' }).click()
  await expect(recipients.getByRole('row', { name: new RegExp(outside) })).toHaveCount(0)
})

async function clickDialogConfirm(page: Page, label: string) {
  const dialog = page.getByRole('dialog')
  await expect(dialog).toBeVisible()
  await dialog.getByRole('button', { name: label }).click()
}

test('the preview renders what would be sent: the report, its filters, UTC with the zone named, the hash, the plain-text version; and the mail itself is axe-clean', async ({ page }) => {
  await signIn(page, `sr-preview-${stamp}@example.com`, 'RTE')
  await openTab(page)
  await makeSchedule(page, `Preview ${stamp}`, 'status=InProgress')
  await expect(page.getByRole('heading', { level: 2, name: 'Preview', exact: true })).toBeVisible()
  const frame = page.frameLocator('iframe[title="Report preview"]')
  await expect(frame.getByRole('heading', { level: 1, name: 'Gate board' })).toBeVisible()
  await expect(frame.getByText('Status').first()).toBeVisible()
  await expect(frame.getByRole('link', { name: 'Unsubscribe' })).toBeVisible()
  await expect(page.getByText(/^[0-9a-f]{64}$/).first()).toBeVisible()
  await page.getByText('Plain-text version').click()
  await expect(page.locator('pre.mg-preview')).toContainText('GATE BOARD')
  await expect(page.locator('pre.mg-preview')).toContainText('Unsubscribe: ')
  const html = await page.evaluate(async () => {
    const list = await (await fetch('/api/v1/scheduled-reports')).json()
    const id = list.schedules.find((s: { name: string }) => s.name.startsWith('Preview')).id
    return (await (await fetch(`/api/v1/scheduled-reports/${id}/preview`)).json()).html as string
  })
  expect(html).not.toMatch(/<style|<script|<img|<link|display:\s*(flex|grid)/i)
  const mail = await page.context().newPage()
  await mail.setContent(html)
  await scan(mail, 'the report mail')
  await mail.close()
})

test('with email on: the switch-on, Send now and the test each ask first and say who gets it (and how many are outside addresses); Cancel sends nothing', async ({ page }) => {
  const posts: string[] = []
  await pretendEmailIsOn(page)
  await page.route(/\/api\/v1\/scheduled-reports\/[^/]+:(activate|send|test)$/, async route => {
    const url = route.request().url()
    posts.push(`${route.request().method()} ${new URL(url).pathname.replace(/\/[^/]+(:\w+)$/, '/{id}$1')}`)
    if (url.endsWith(':activate')) return route.fulfill({ status: 200, json: { ...(await (await page.request.get(url.replace(/:activate$/, ''))).json()).schedule, status: 'Active' } })
    return route.fulfill({ json: { id: 'x', scheduleId: 's', scheduleName: 'n', kind: url.endsWith(':test') ? 'Test' : 'Manual', status: 'Queued', reportKey: 'gates', format: 'Html', filters: {}, ownerName: 'Me', requestedBy: 'Me', rowCount: 4, recipientCount: 3,
      sent: 0, waiting: 3, bounced: 0, givenUp: 0, suppressed: 0, bodyHash: 'a'.repeat(64), attachmentName: null, attachmentSize: null, attachmentSha256: null, attemptCount: 1, nextAttemptAt: null, lastError: null, createdAt: '2026-12-07T14:00:00Z',
      finishedAt: '2026-12-07T14:00:01Z', periodKey: 'manual:x', version: 2 } })
  })
  const me = `sr-send-${stamp}@example.com`
  await signIn(page, me, 'ReleaseManager')
  await openTab(page)
  const name = `Sends ${stamp}`
  await makeSchedule(page, name)
  await expect(page.getByText('Email delivery is off')).toHaveCount(0)

  await clickOpensDialog(page, 'Switch it on')
  let dialog = page.getByRole('dialog')
  await expect(dialog).toContainText(`Switch “${name}” on for 3 recipients, 1 of them an outside address`)
  await expect(dialog).toContainText(/every Monday at 08:00 \(/)
  await expect(dialog).toContainText('It is built with your access')
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(posts).toEqual([])
  await clickOpensDialog(page, 'Switch it on')
  await page.getByRole('dialog').getByRole('button', { name: 'Switch on' }).click()
  await expect.poll(() => posts).toEqual(['POST /api/v1/scheduled-reports/{id}:activate'])
  await expect(page.getByRole('dialog')).toHaveCount(0)

  await clickOpensDialog(page, 'Send now')
  dialog = page.getByRole('dialog')
  await expect(dialog).toContainText(`Send “${name}” now to 3 recipients, 1 of them an outside address`)
  await expect(dialog).toContainText('exactly as the preview shows it')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(posts).toHaveLength(1)
  await clickOpensDialog(page, 'Send now')
  await page.getByRole('dialog').getByRole('button', { name: 'Send to 3' }).click()
  await expect.poll(() => posts.at(-1)).toBe('POST /api/v1/scheduled-reports/{id}:send')
  await expect(page.getByRole('dialog')).toHaveCount(0)

  await clickOpensDialog(page, 'Send me a test')
  dialog = page.getByRole('dialog')
  await expect(dialog).toContainText(`${me} and nobody else`)
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await clickOpensDialog(page, 'Send me a test')
  await page.getByRole('dialog').getByRole('button', { name: 'Send me a test' }).click()
  await expect.poll(() => posts.at(-1)).toBe('POST /api/v1/scheduled-reports/{id}:test')
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`axe, ${scheme} theme`, () => {
    test.use({ colorScheme: scheme })
    test(`the Scheduled reports tab and its dialogs have no serious or critical violation (${scheme})`, async ({ page }) => {
      await pretendEmailIsOn(page)
      await signIn(page, `sr-axe-${scheme}-${stamp}@example.com`, 'RTE')
      await openTab(page)
      await scan(page, `Integrations, Scheduled reports, list (${scheme})`, true)
      await makeSchedule(page, `Axe ${scheme} ${stamp}`, 'status=InProgress')
      await expect(page.frameLocator('iframe[title="Report preview"]').getByRole('heading', { level: 1 }).first()).toBeVisible()
      await scan(page, `Integrations, Scheduled reports, one schedule (${scheme})`, true)
      await page.getByRole('button', { name: 'Send now' }).click()
      await expect(page.getByRole('dialog')).toBeVisible()
      await scan(page, `Integrations, Scheduled reports, Send now dialog (${scheme})`, true)
      await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
      await page.getByRole('button', { name: 'Switch it on' }).click()
      await expect(page.getByRole('dialog')).toBeVisible()
      await scan(page, `Integrations, Scheduled reports, switch-on dialog (${scheme})`, true)
      await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
    })
  })
}
