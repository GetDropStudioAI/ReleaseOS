import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Browser, type Page } from '@playwright/test'
import { openPage, primaryNav, signIn, closeStrayContexts } from './support'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-182 (D56, D63): the QA of the CAB module as a whole, on top of the per-story specs (cab, cab-conflicts, cab-scheduling, cab-workbench, cab-minutes-metrics).
//   A. states      every CAB screen in loading, error (with a working Retry), empty and populated, and with its confirmation dialog open: axe in light and dark
//   B. keyboard    Tab order, a visible focus ring, Escape closes each dialog and focus returns to the control that opened it, focus stays inside an open dialog
//   C. end to end  raise a change, schedule a CAB, invite and respond, decide, complete, download the minutes PDF, then switch the module off and on and watch the screens go and come back
// The shared demo database must end with the CAB module off: later specs run with the modules off.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

interface Reply { status: number; json: any }
/** One API call through the signed-in page's own session. */
async function api(page: Page, method: string, url: string, body?: unknown, ifMatch?: number): Promise<Reply> {
  return page.evaluate(async ([m, u, b, v]) => {
    const headers: Record<string, string> = {}
    if (b !== undefined) headers['Content-Type'] = 'application/json'
    if (v !== undefined) headers['If-Match'] = `"${v}"`
    const r = await fetch(u as string, { method: m as string, headers, body: b === undefined ? undefined : JSON.stringify(b) })
    const text = await r.text()
    let json: unknown = null
    try { json = JSON.parse(text) } catch { json = text }
    return { status: r.status, json }
  }, [method, url, body, ifMatch] as const)
}
const ok = async (p: Promise<Reply>) => { const r = await p; expect(r.status, JSON.stringify(r.json)).toBeLessThan(300); return r.json }

async function setModule(page: Page, on: boolean) {
  const list = (await ok(api(page, 'GET', '/api/v1/modules'))) as { key: string; enabled: boolean; version: number }[]
  const cab = list.find(m => m.key === 'cab')!
  if (cab.enabled !== on) await ok(api(page, 'POST', `/api/v1/modules/cab:${on ? 'enable' : 'disable'}`, {}, cab.version))
}

const W1 = '2033-06-07T02:00:00Z', W2 = '2033-06-07T04:00:00Z'
let n = 0
const unique = (what: string) => `${what} ${Date.now().toString(36)}${++n}`
const cabEntry = (page: Page) => primaryNav(page).getByRole('link', { name: 'Change advisory board' })

// Whatever a test did or failed to do, the next spec starts with the module off: a separate session switches it off.
test.afterEach(async ({ browser }) => {
  const ctx = await browser.newContext()
  try {
    const page = await ctx.newPage()
    await signIn(page, 'cabqa-cleanup-rte@example.com', 'RTE')
    await setModule(page, false)
  } finally { await ctx.close() }
})

/** A person in a context of their own (the shared demo database has one fixed user per email). */
async function person(browser: Browser, email: string, role: string) {
  const ctx = await browser.newContext()
  const page = await ctx.newPage()
  // The live connection is ready when a ServerTime frame has arrived over it (the test host pushes one every second): the socket is open, the group is joined and a push
  // can reach this page. A push sent before that is lost, so a test that sends one from another session waits for this first.
  const live = { ready: false }
  // Only the NEWEST socket counts: a page load opens a new one, and the old socket's frame must not say the new connection has joined its group (seen on Windows CI: openPage after sign-in reloaded the page, the wait passed on the old socket, and the push went to a group the new socket had not joined yet).
  let current: unknown = null
  page.on('websocket', ws => {
    current = ws; live.ready = false
    ws.on('framereceived', f => { if (current === ws && typeof f.payload === 'string' && f.payload.includes('ServerTime')) live.ready = true })
    ws.on('close', () => { if (current === ws) live.ready = false })
  })
  await signIn(page, email, role)
  const me = (await ok(api(page, 'GET', '/api/v1/me'))) as { id: string; name: string }
  return { ctx, page, id: me.id, name: me.name, live }
}

const raise = async (page: Page, title: string, submit = true, requestedByUserId?: string) => {
  const c = await ok(api(page, 'POST', '/api/v1/cab/changes', { title, changeType: 'Normal', rollbackNote: 'Redeploy the previous build', plannedStartAt: W1, plannedEndAt: W2, requestedByUserId }))
  return (submit ? await ok(api(page, 'POST', `/api/v1/cab/changes/${c.id}:submit`, {}, c.version)) : c) as { id: string; key: string; title: string; version: number }
}

// ============================================================ A. states, light and dark ============================================================

interface Screen {
  name: string
  path: string
  /** Visible once the screen has loaded its data. */
  ready: (p: Page) => ReturnType<Page['locator']>
  /** The GET (path under /api/v1/cab, or /api/v1/users) that feeds it, so a state can be forced. */
  feed: RegExp
  /** What the screen says when its list is empty, when it has an empty state. */
  empty?: string
  /** The words of the error state. */
  errorWord: RegExp
  /** Opens the confirmation dialog of the screen, when it has one: [opener name, dialog name]. */
  dialog?: [string, string]
}

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`A. states (${scheme})`, () => {
    test.use({ colorScheme: scheme })

    test('every CAB screen: loading and error are in words with a working Retry, empty and populated are clean, and each dialog is clean when open', async ({ page }) => {
      test.setTimeout(300_000)
      await signIn(page, `cabqa-states-${scheme}@example.com`, 'RTE')
      await setModule(page, true)
      const change = await raise(page, unique('QA states change'))
      const me = (await ok(api(page, 'GET', '/api/v1/me'))) as { id: string }
      let meeting = await ok(api(page, 'POST', '/api/v1/cab/meetings', { title: unique('QA states CAB'), startsAt: W1, endsAt: W2, chairUserId: me.id, location: 'Room 4' }))
      meeting = await ok(api(page, 'POST', `/api/v1/cab/meetings/${meeting.id}/agenda`, { changeRequestId: change.id }, meeting.version))
      meeting = await ok(api(page, 'POST', `/api/v1/cab/meetings/${meeting.id}:start`, {}, meeting.version))

      const screens: Screen[] = [
        { name: 'Change list', path: '/cab', ready: p => p.getByRole('table', { name: 'Change requests' }), feed: /^\/api\/v1\/cab\/changes$/, empty: 'No change requests yet', errorWord: /change requests/i },
        { name: 'Change detail', path: `/cab/${change.id}`, ready: p => p.getByRole('heading', { name: 'Why this risk level' }), feed: new RegExp(`^/api/v1/cab/changes/${change.id}$`), errorWord: /change request/i, dialog: ['Cancel change', 'Cancel this change request?'] },
        { name: 'Meetings list', path: '/cab/meetings', ready: p => p.getByRole('table', { name: 'CAB meetings' }), feed: /^\/api\/v1\/cab\/meetings$/, empty: 'No CAB meetings yet', errorWord: /meetings/i },
        { name: 'Meeting workbench', path: `/cab/meetings/${meeting.id}`, ready: p => p.getByRole('heading', { name: meeting.title, level: 1 }), feed: new RegExp(`^/api/v1/cab/meetings/${meeting.id}$`), errorWord: /meeting/i, dialog: ['Complete meeting', 'Complete this meeting?'] },
        { name: 'Schedule a meeting', path: '/cab/meetings/new', ready: p => p.getByRole('heading', { name: 'Schedule a meeting', level: 1 }), feed: /^\/api\/v1\/users$/, errorWord: /people/i },
        { name: 'New change request', path: '/cab/new', ready: p => p.getByRole('heading', { name: 'Change details' }), feed: /^\/api\/v1\/cab\/risk-rules$/, errorWord: /./ },
      ]

      const mode = { v: 'ok' as 'ok' | 'slow' | 'fail' | 'empty' }
      let current: Screen | undefined   // a state is forced only on the screen under test (the other screens' feeds, such as the risk rules beside the list, stay up)
      await page.route('**/api/v1/**', async route => {
        const req = route.request()
        const path = new URL(req.url()).pathname
        const feed = current && current.feed.test(path) ? current : undefined
        if (mode.v === 'ok' || req.method() !== 'GET' || !feed || path === '/api/v1/me') return route.continue()
        if (mode.v === 'slow') { await new Promise(r => setTimeout(r, 2500)); return route.continue() }
        if (mode.v === 'empty') return feed.empty ? route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }) : route.continue()
        return route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ title: 'QA forced failure', detail: 'QA forced failure' }) })
      })

      const report: string[] = []
      for (const s of screens) {
        current = s
        // loading: a polite status with words (the schedule and new-change forms read their lists beside a form that is usable, so only the lists that block a screen are checked)
        let loading = 'n/a'
        if (s.empty || s.dialog) {
          mode.v = 'slow'
          await page.goto(s.path)
          const busy = page.locator('main [role="status"][aria-busy="true"]').first()
          const seen = await busy.waitFor({ timeout: 2000 }).then(() => true, () => false)
          expect(seen, `${s.name}: no loading state was shown`).toBe(true)
          expect((await busy.innerText()).trim().length, `${s.name}: the loading state says something`).toBeGreaterThan(3)
          await scan(page, `${s.name} loading (${scheme})`)
          loading = 'shown'
          mode.v = 'ok'
          await expect(s.ready(page)).toBeVisible({ timeout: 15_000 })
        }
        // error, then Retry
        mode.v = 'fail'
        await page.goto(s.path)
        const alert = page.locator('main [role="alert"], main .os-notice.danger').first()   // ErrorState is a danger Notice announced as a polite status (Q-182a), so both forms count
        await expect(alert, `${s.name}: no error alert`).toBeVisible({ timeout: 8000 })
        expect((await alert.innerText()).trim().length, `${s.name}: the error says something`).toBeGreaterThan(10)
        await expect(page.locator('main').getByRole('button', { name: /retry/i }).first(), `${s.name}: no Retry button`).toBeVisible()
        await scan(page, `${s.name} error (${scheme})`)
        mode.v = 'ok'
        await page.locator('main').getByRole('button', { name: /retry/i }).first().click({ timeout: 10_000 })
        await expect(page.locator('main [role="alert"], main .os-notice.danger'), `${s.name}: Retry did not clear the error`).toHaveCount(0, { timeout: 10_000 })
        await expect(s.ready(page)).toBeVisible()
        // empty
        let empty = 'n/a'
        if (s.empty) {
          mode.v = 'empty'
          await page.goto(s.path)
          await expect(page.getByText(s.empty).first()).toBeVisible()
          await expect(page.locator('main [role="alert"], main .os-notice.danger')).toHaveCount(0)
          await scan(page, `${s.name} empty (${scheme})`)
          empty = 'words'
          mode.v = 'ok'
        }
        // populated
        await page.goto(s.path)
        await expect(s.ready(page)).toBeVisible()
        await scan(page, `${s.name} populated (${scheme})`)
        // dialog open
        let dialog = 'n/a'
        if (s.dialog) {
          await page.getByRole('button', { name: s.dialog[0], exact: true }).click()
          await expect(page.getByRole('dialog', { name: s.dialog[1] })).toBeVisible()
          await scan(page, `${s.name} dialog open (${scheme})`)
          await page.getByRole('dialog', { name: s.dialog[1] }).getByRole('button', { name: 'Cancel' }).first().click().catch(() => page.keyboard.press('Escape'))
          dialog = 'clean'
        }
        report.push(`PASS ${s.name}: loading ${loading}, error+Retry ok, empty ${empty}, populated clean, dialog ${dialog}`)
      }
      test.info().annotations.push({ type: 'states', description: report.join('\n') })
      console.log(`CAB STATES ${scheme}\n` + report.join('\n'))
    })
  })
}

// ============================================================ B. the keyboard ============================================================

interface Focused { tag: string; name: string; visible: boolean; ring: boolean; pos: number; inside: boolean }
const focused = (page: Page, within?: string) => page.evaluate((sel): Focused => {
  const e = document.activeElement as HTMLElement | null
  if (!e || e === document.body) return { tag: 'BODY', name: '', visible: false, ring: false, pos: -1, inside: false }
  const r = e.getBoundingClientRect()
  const cs = getComputedStyle(e)
  const ring = (cs.outlineStyle !== 'none' && parseFloat(cs.outlineWidth) > 0) || (cs.boxShadow !== 'none' && cs.boxShadow !== '')
  const name = (e.getAttribute('aria-label') ?? e.textContent ?? '').trim().replace(/\s+/g, ' ').slice(0, 60)
  return { tag: e.tagName, name, visible: r.width > 0 && r.height > 0, ring, pos: [...document.querySelectorAll('a[href], button, input, select, textarea, summary, [tabindex]')].indexOf(e), inside: sel ? !!e.closest(sel) : true }
}, within)

/** In a native modal dialog Tab may pass through the browser's own controls (activeElement is then the body) but never lands on the page behind it. */
const trapped = async (page: Page) => { const f = await focused(page, '[role="dialog"], dialog'); return f.inside || f.tag === 'BODY' }

test('B. keyboard tour: Tab order is the reading order with a visible ring and a name on every stop; each dialog traps focus, closes on Escape and gives focus back', async ({ page }) => {
  test.setTimeout(180_000)
  await signIn(page, 'cabqa-keys-rte@example.com', 'RTE')
  await setModule(page, true)
  const change = await raise(page, unique('QA keys change'))
  const me = (await ok(api(page, 'GET', '/api/v1/me'))) as { id: string }
  let meeting = await ok(api(page, 'POST', '/api/v1/cab/meetings', { title: unique('QA keys CAB'), startsAt: W1, endsAt: W2, chairUserId: me.id }))
  meeting = await ok(api(page, 'POST', `/api/v1/cab/meetings/${meeting.id}/agenda`, { changeRequestId: change.id }, meeting.version))
  meeting = await ok(api(page, 'POST', `/api/v1/cab/meetings/${meeting.id}:start`, {}, meeting.version))
  const report: string[] = []

  // 1. the change list: Tab through main; every stop is visible, named and rings; the order follows the page top to bottom (rows may share a line)
  await openPage(page, '/cab')
  await expect(page.getByRole('table', { name: 'Change requests' })).toBeVisible()
  await page.locator('main h1').click()   // the click sets where sequential focus navigation starts: the next Tab lands after the heading
  const stops: Focused[] = []
  let left = false   // the last Tab left main (focus moved on, past the end of the page)
  for (let i = 0; i < 14; i++) {
    await page.keyboard.press('Tab')
    const f = await focused(page, 'main')
    if (!f.inside) { left = true; break }
    stops.push(f)
  }
  expect(stops.length, 'Tab found controls in the change list').toBeGreaterThan(3)
  for (const s of stops) {
    expect(s.visible, `a focus stop is hidden: ${s.tag} ${s.name}`).toBe(true)
    expect(s.name.length, `a ${s.tag} stop has no name`).toBeGreaterThan(0)
    expect(s.ring, `no focus ring on ${s.tag} "${s.name}"`).toBe(true)
  }
  // Tab order is the document order: no stop comes before the one before it, and no control forces its place with a positive tabindex
  expect(stops.map(s => s.pos).every((p, i, a) => p >= 0 && (i === 0 || p > a[i - 1])), `Tab order is not the document order: ${stops.map(s => `${s.name}#${s.pos}`).join(' > ')}`).toBe(true)
  expect(await page.locator('main [tabindex]:not([tabindex="0"]):not([tabindex="-1"])').count(), 'a positive tabindex reorders Tab').toBe(0)
  report.push(`Change list: ${stops.length} stops, in reading order, each named, visible and ringed`)
  // Shift+Tab goes back to where it came from
  await page.keyboard.press('Shift+Tab')
  const back = await focused(page)
  expect(back.name, 'Shift+Tab went somewhere Tab had not been').toBe(stops[left ? stops.length - 1 : stops.length - 2].name)

  // 2. Enter on a primary control navigates; the heading follows
  await page.getByRole('button', { name: 'New change request' }).first().focus()
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { level: 1, name: 'New change request' })).toBeVisible()
  report.push('Enter on "New change request" opens the form')

  // 3. each confirmation dialog: opener by keyboard, focus inside, Tab and Shift+Tab stay inside, Escape closes, focus is back on the opener
  const dialogs: { name: string; path: string; opener: string; dialog: string }[] = [
    { name: 'Change detail', path: `/cab/${change.id}`, opener: 'Cancel change', dialog: 'Cancel this change request?' },
    { name: 'Meeting workbench', path: `/cab/meetings/${meeting.id}`, opener: 'Complete meeting', dialog: 'Complete this meeting?' },
  ]
  for (const d of dialogs) {
    await openPage(page, d.path)
    const opener = page.getByRole('button', { name: d.opener, exact: true })
    await expect(opener).toBeVisible()
    await opener.focus()
    await page.keyboard.press('Enter')
    const dialog = page.getByRole('dialog', { name: d.dialog })
    await expect(dialog).toBeVisible()
    expect((await focused(page, '[role="dialog"], dialog')).inside, `${d.name}: focus did not move into the dialog`).toBe(true)
    for (let i = 0; i < 6; i++) { await page.keyboard.press('Tab'); expect(await trapped(page), `${d.name}: Tab reached the page behind the dialog (stop ${i + 1})`).toBe(true) }
    for (let i = 0; i < 6; i++) { await page.keyboard.press('Shift+Tab'); expect(await trapped(page), `${d.name}: Shift+Tab reached the page behind the dialog`).toBe(true) }
    await page.keyboard.press('Escape')
    await expect(dialog).toBeHidden()
    const returned = await focused(page)
    expect(returned.name, `${d.name}: focus did not return to "${d.opener}" (it is on ${returned.tag} "${returned.name}")`).toBe(d.opener)
    report.push(`${d.name}: "${d.opener}" dialog traps focus, Escape closes it, focus returns to the opener`)
  }

  // 4. the module's own Enable and Disable dialogs (the module is on now: switch off through the API, then use the keyboard)
  await setModule(page, false)
  await openPage(page, '/admin?tab=modules')
  const enable = page.getByRole('button', { name: 'Enable CAB module' })
  await expect(enable).toBeVisible()
  await enable.focus()
  await page.keyboard.press('Enter')
  const enableDialog = page.getByRole('dialog', { name: 'Enable CAB module?' })
  await expect(enableDialog).toBeVisible()
  for (let i = 0; i < 6; i++) { await page.keyboard.press('Tab'); expect(await trapped(page), 'Enable dialog: Tab reached the page behind the dialog').toBe(true) }
  await page.keyboard.press('Escape')
  await expect(enableDialog).toBeHidden()
  expect((await focused(page)).name).toBe('Enable CAB module')
  await expect(cabEntry(page)).toHaveCount(0)   // Escape changed nothing
  report.push('Enable CAB module dialog: traps focus, Escape closes it without enabling, focus returns')
  test.info().annotations.push({ type: 'keyboard', description: report.join('\n') })
  console.log('CAB KEYBOARD\n' + report.join('\n'))
})

// ============================================================ C. end to end ============================================================

const licensed = !!process.env.Pdf__QuestPdfLicense

test('C. end to end: enable the module, raise a change, schedule a CAB, invite and respond, decide, complete, export the minutes PDF; then the screens vanish and return on disable and enable without a reload', async ({ browser }) => {
  test.setTimeout(300_000)
  const rte = await person(browser, 'cabqa-e2e-rte@example.com', 'RTE')
  const gov = await person(browser, 'cabqa-e2e-gov@example.com', 'GovernanceOfficer')
  const guest = await person(browser, 'cabqa-e2e-guest@example.com', 'Viewer')
  const steps: string[] = []
  try {
    await setModule(rte.page, false)
    await openPage(rte.page, '/admin?tab=modules')
    await openPage(gov.page, '/calendar')
    await expect.poll(() => gov.live.ready, { message: 'the second session has its live connection before the module is enabled', timeout: 30_000 }).toBe(true)
    await expect(cabEntry(gov.page)).toHaveCount(0)
    await rte.page.evaluate(() => { (window as unknown as { __noReload: string }).__noReload = 'same page' })

    // 1. enable by the button and the confirmation dialog: the entry appears, here and in another open session, with no reload
    await rte.page.getByRole('button', { name: 'Enable CAB module' }).click()
    await rte.page.getByRole('dialog', { name: 'Enable CAB module?' }).getByRole('button', { name: 'Enable CAB module' }).click()
    await expect(cabEntry(rte.page)).toBeVisible()
    await expect(cabEntry(gov.page)).toBeVisible()
    expect(await rte.page.evaluate(() => (window as unknown as { __noReload?: string }).__noReload)).toBe('same page')
    steps.push('enable: nav entry appears for two open sessions, no reload')

    // 2. raise a change through the form
    const title = unique('E2E QA hotfix')
    await cabEntry(rte.page).click()
    await rte.page.getByRole('button', { name: 'New change request' }).first().click()
    await rte.page.getByLabel('Title', { exact: true }).fill(title)
    await rte.page.getByLabel('Type').selectOption('Normal')
    await rte.page.getByLabel('Planned start').fill('2033-06-07T02:00')
    await rte.page.getByLabel('Planned end').fill('2033-06-07T04:00')
    await rte.page.getByLabel('Rollback note').fill('Redeploy the previous build')
    await rte.page.getByRole('button', { name: 'Raise change request' }).click()
    await expect(rte.page.getByRole('heading', { level: 1, name: title })).toBeVisible()
    await expect(rte.page.getByTestId('announcer')).toContainText('raised')   // the live region says so
    const changeId = rte.page.url().split('/').pop()!
    await rte.page.getByRole('button', { name: 'Submit to the CAB' }).click()
    await expect(rte.page.getByText('Submitted', { exact: true }).first()).toBeVisible()
    steps.push('change raised through the form, announced, submitted')

    // 3. schedule a CAB through the form, inviting two people
    const meetingTitle = unique('E2E QA CAB')
    await rte.page.goto('/cab/meetings/new')
    await expect(rte.page.getByRole('heading', { name: 'Schedule a meeting', level: 1 })).toBeVisible()
    await rte.page.getByLabel('Title', { exact: true }).fill(meetingTitle)
    await rte.page.getByLabel('Date', { exact: true }).fill('2033-06-07')
    await rte.page.getByLabel('Start time').fill('02:00')
    for (const p of [guest, gov]) {
      await rte.page.getByLabel('Add a person').selectOption({ label: p.name })
      await rte.page.getByRole('button', { name: 'Add attendee' }).click()
      await expect(rte.page.getByTestId(`invitee-${p.name}`)).toBeVisible()
    }
    await rte.page.getByRole('button', { name: 'Schedule meeting' }).click()
    await expect(rte.page.getByRole('heading', { name: meetingTitle, level: 1 })).toBeVisible()
    const meetingId = rte.page.url().split('/').pop()!
    steps.push('meeting scheduled through the form with two invitees')

    // the agenda is set through the API (the workbench has no add-to-agenda control in this release: Q-182a)
    const m0 = await ok(api(rte.page, 'GET', `/api/v1/cab/meetings/${meetingId}`))
    await ok(api(rte.page, 'POST', `/api/v1/cab/meetings/${meetingId}/agenda`, { changeRequestId: changeId, notes: 'Check the rollback' }, m0.version))

    // 4. the invitee answers on the workbench
    await openPage(guest.page, `/cab/meetings/${meetingId}`)
    await guest.page.getByRole('group', { name: 'Your response' }).getByRole('button', { name: 'Accept', exact: true }).click()
    await expect(guest.page.getByRole('group', { name: 'Your response' }).getByRole('button', { name: 'Accept', exact: true })).toHaveAttribute('aria-pressed', 'true')
    await expect(guest.page.getByTestId('announcer')).toContainText(/accepted/i)
    steps.push('invitee accepted on the workbench, announced')

    // 5. start, decide (a second person), complete
    await rte.page.reload()
    await expect(rte.page.getByRole('heading', { name: meetingTitle, level: 1 })).toBeVisible()
    await rte.page.getByRole('button', { name: 'Start meeting' }).click()
    await expect(rte.page.getByText('In progress', { exact: true }).first()).toBeVisible()

    await openPage(gov.page, `/cab/meetings/${meetingId}`)
    const key = (await ok(api(gov.page, 'GET', `/api/v1/cab/changes/${changeId}`))).key as string
    await gov.page.getByTestId(`agenda-${key}`).getByRole('button').first().click()
    await gov.page.getByLabel('Comment').fill('Rollback is rehearsed')
    await gov.page.getByRole('button', { name: 'Approve', exact: true }).click()
    await expect.poll(async () => (await ok(api(gov.page, 'GET', `/api/v1/cab/changes/${changeId}`))).status).toBe('Approved')
    steps.push('Governance Officer approved with a comment: the change is Approved')

    await rte.page.getByRole('button', { name: 'Complete meeting' }).click()
    await rte.page.getByRole('dialog', { name: 'Complete this meeting?' }).getByRole('button', { name: 'Complete meeting' }).click()
    await expect(rte.page.getByText('Meeting complete', { exact: true })).toBeVisible()
    steps.push('meeting completed through the confirmation dialog')

    // 6. the minutes PDF
    // REOS-213: the minutes PDF is the item "Minutes (PDF)" of the shared Export menu (the standalone download button was folded into it)
    const chooseMinutes = async () => {
      await rte.page.getByRole('button', { name: /^Export the minutes of/ }).click()
      await rte.page.getByRole('menuitem', { name: 'Minutes (PDF)' }).click()
    }
    if (licensed) {
      const [download] = await Promise.all([rte.page.waitForEvent('download'), chooseMinutes()])
      expect(download.suggestedFilename()).toMatch(/^cab-minutes-.*\.pdf$/)
      const bytes = (await import('node:fs')).readFileSync((await download.path())!)
      expect(bytes.subarray(0, 5).toString('ascii')).toBe('%PDF-')
      expect(bytes.length).toBeGreaterThan(2000)
      steps.push(`minutes PDF downloaded: ${download.suggestedFilename()}, ${bytes.length} bytes, %PDF header`)
    } else {
      await chooseMinutes()
      await expect(rte.page.getByRole('alert').filter({ hasText: 'Minutes could not be downloaded' })).toContainText('Pdf:QuestPdfLicense')
      steps.push('minutes PDF: the licence is not set in this run; the screen says so in words (rerun with Pdf__QuestPdfLicense=Evaluation)')
    }

    // 7. disable: here and in the other open session the screens vanish without a reload; enable: they return
    await openPage(rte.page, '/admin?tab=modules')
    await rte.page.evaluate(() => { (window as unknown as { __noReload: string }).__noReload = 'same page' })
    await rte.page.getByRole('button', { name: 'Disable CAB module' }).click()
    await expect(rte.page.getByRole('dialog', { name: 'Disable CAB module?' })).toContainText('data is kept')
    await rte.page.getByRole('dialog', { name: 'Disable CAB module?' }).getByRole('button', { name: 'Disable CAB module' }).click()
    await expect(cabEntry(rte.page)).toHaveCount(0)
    await expect(gov.page.getByRole('heading', { name: 'Page not found' })).toBeVisible()   // gov was on the workbench
    await expect(cabEntry(gov.page)).toHaveCount(0)
    expect((await api(gov.page, 'GET', `/api/v1/cab/meetings/${meetingId}`)).status).toBe(404)
    expect((await api(gov.page, 'GET', `/api/v1/cab/meetings/${meetingId}/minutes.pdf`)).status).toBe(404)
    steps.push('disable: nav entry and the open workbench vanish live; the API answers 404 (data kept)')

    await rte.page.getByRole('button', { name: 'Enable CAB module' }).click()
    await rte.page.getByRole('dialog', { name: 'Enable CAB module?' }).getByRole('button', { name: 'Enable CAB module' }).click()
    await expect(cabEntry(gov.page)).toBeVisible()
    await expect(gov.page.getByRole('heading', { name: meetingTitle, level: 1 })).toBeVisible({ timeout: 15_000 })   // the same page, back, with its data
    expect(await rte.page.evaluate(() => (window as unknown as { __noReload?: string }).__noReload)).toBe('same page')
    steps.push('enable again: the entry and the same workbench return live, with the data that was kept')
  } finally {
    test.info().annotations.push({ type: 'flow', description: steps.join('\n') })
    console.log('CAB FLOW\n' + steps.join('\n'))
    await rte.ctx.close(); await gov.ctx.close(); await guest.ctx.close()
  }
})
