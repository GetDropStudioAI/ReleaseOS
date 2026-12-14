import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Browser, type Page } from '@playwright/test'
import { openPage, signIn, closeStrayContexts } from './support'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-178: scheduling CAB meetings. An RTE schedules a weekly series over a holiday and sees the proposed dates with the moved meeting named in words, saves and lands in the workbench; an invited
// person (here a Viewer) answers for themselves, for one meeting and for the rest of the series; the calendar shows the meeting once. Module off: the schedule page is Page not found and the calendar
// has no CAB entries. The shared demo database must end with the CAB module off.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']

/** No violation of any impact: the new screens are held to the strictest reading. */
async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const detail = r.violations.map(v => `${v.id} (${v.impact}): ${v.help}\n   ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join('\n   ')}`).join('\n')
  expect(r.violations, `axe violations on ${where}:\n${detail}`).toEqual([])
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

/** A person in a context of their own (the shared demo database has one fixed user per email). */
async function person(browser: Browser, email: string, role: string) {
  const ctx = await browser.newContext()
  const page = await ctx.newPage()
  await signIn(page, email, role)
  const me = (await ok(api(page, 'GET', '/api/v1/me'))) as { id: string; name: string }
  return { ctx, page, id: me.id, name: me.name }
}

let n = 0
const unique = (what: string) => `${what} ${Date.now().toString(36)}${++n}`
const SERIES_DAY = '2026-12-18', HOLIDAY = '2026-12-25'

// Whatever a test did or failed to do, the next spec starts with the module off: a separate session switches it off.
test.afterEach(async ({ browser }) => {
  const ctx = await browser.newContext()
  try {
    const page = await ctx.newPage()
    await signIn(page, 'sched-cleanup-rte@example.com', 'RTE')
    await setModule(page, false)
  } finally { await ctx.close() }
})

test('module off: the schedule page is Page not found and the calendar has no CAB entries', async ({ page }) => {
  await signIn(page, 'sched-off-rte@example.com', 'RTE')
  await setModule(page, false)
  await page.goto('/cab/meetings/new')
  await expect(page.getByRole('heading', { name: 'Page not found' })).toBeVisible()
  await openPage(page, '/calendar')
  await expect(page.getByRole('heading', { name: 'Release portfolio', level: 1 })).toBeVisible()
  await expect(page.getByText('CAB meetings in this period')).toHaveCount(0)
  const day = new Date().toISOString().slice(0, 10)
  const cal = await ok(api(page, 'GET', `/api/v1/calendar?from=${day}&to=${day}`))
  expect(cal.meetings ?? null).toBeNull()
  expect((await api(page, 'GET', `/api/v1/cab/meetings/proposals?startsAt=${SERIES_DAY}T16:00:00Z&endsAt=${SERIES_DAY}T17:00:00Z`)).status).toBe(404)
})

test('an RTE schedules a weekly series over a holiday; the invitee answers for one meeting and for the series', async ({ browser }) => {
  test.setTimeout(180_000)
  const rte = await person(browser, 'sched-run-rte@example.com', 'RTE')
  const guest = await person(browser, 'sched-run-guest@example.com', 'Viewer')
  try {
    await setModule(rte.page, true)
    // the holiday calendar has the day (it is seeded; added here if this workspace lacks it)
    const holidays = (await ok(api(rte.page, 'GET', '/api/v1/holidays'))) as { day: string }[]
    if (!holidays.some(h => h.day === HOLIDAY)) await ok(api(rte.page, 'POST', '/api/v1/holidays', { day: HOLIDAY, name: 'Christmas Day' }))

    // the meetings list offers Schedule a meeting to a person who can plan, and the guest (a Viewer) does not get it
    await openPage(rte.page, '/cab/meetings')
    await openPage(guest.page, '/cab/meetings')
    await expect(guest.page.getByRole('button', { name: 'Schedule a meeting' })).toHaveCount(0)
    await rte.page.getByRole('button', { name: 'Schedule a meeting' }).first().click()
    await expect(rte.page.getByRole('heading', { name: 'Schedule a meeting', level: 1 })).toBeVisible()

    // the form: the repeat count shows only when repeating; attendees are added from a select and removed with a button
    const title = unique('E2E series')
    await rte.page.getByLabel('Title', { exact: true }).fill(title)
    await rte.page.getByLabel('Date', { exact: true }).fill(SERIES_DAY)
    await rte.page.getByLabel('Start time').fill('10:00')
    await expect(rte.page.getByText(/Starts .* UTC|UTC/).first()).toBeVisible()
    await expect(rte.page.getByLabel('Number of meetings')).toHaveCount(0)
    await rte.page.getByLabel('Add a person').selectOption({ label: guest.name })
    await rte.page.getByRole('button', { name: 'Add attendee' }).click()
    await expect(rte.page.getByTestId(`invitee-${guest.name}`)).toBeVisible()
    await rte.page.getByRole('button', { name: `Remove ${guest.name}` }).click()
    await expect(rte.page.getByTestId(`invitee-${guest.name}`)).toHaveCount(0)
    await rte.page.getByLabel('Add a person').selectOption({ label: guest.name })
    await rte.page.getByRole('button', { name: 'Add attendee' }).click()
    await rte.page.getByRole('combobox', { name: 'Repeat' }).selectOption('Weekly')
    await rte.page.getByLabel('Number of meetings').selectOption('4')

    // proposed dates: four, with the Christmas meeting moved off the holiday and said so in words
    const slots = rte.page.getByTestId('proposed-slot')
    await expect(slots).toHaveCount(4)
    await expect(rte.page.getByText(`Moved from ${HOLIDAY}: Christmas Day`)).toBeVisible()
    await expect(rte.page.getByRole('list', { name: 'Holidays in this range' })).toContainText('Christmas Day')
    await scan(rte.page, 'schedule screen')

    await rte.page.getByRole('button', { name: 'Schedule meeting' }).click()
    await expect(rte.page.getByRole('heading', { name: title, level: 1 })).toBeVisible()
    const meetingId = rte.page.url().split('/').pop()!
    await expect(rte.page.getByTestId('series-header')).toHaveText('Meeting 1 of 4 · Every week')
    await expect(rte.page.getByTestId('calendar-id')).toContainText('Calendar ID')
    await expect(rte.page.getByTestId('tally')).toContainText('no response')
    await expect(rte.page.getByTestId(`attendee-${guest.name}`)).toContainText('No response')
    await expect(rte.page.getByTestId(`attendee-${guest.name}`)).toContainText('invited')
    await expect(rte.page.getByRole('group', { name: 'Your response' })).toHaveCount(1)   // the chair is on the roll too

    // the meetings list says it repeats, and shows the guest's own answer
    await openPage(guest.page, '/cab/meetings')
    const row = guest.page.getByRole('table', { name: 'CAB meetings' }).getByRole('row', { name: new RegExp(title) }).filter({ hasText: '1 of 4' })
    await expect(row).toContainText('Every week · 1 of 4')
    await expect(row).toContainText('No response')

    // the invitee answers: Accept for this meeting (the answer is a pressed button with its text), then Decline for the series
    await openPage(guest.page, `/cab/meetings/${meetingId}`)
    await expect(guest.page.getByRole('heading', { name: title, level: 1 })).toBeVisible()
    const accept = guest.page.getByRole('button', { name: 'Accept', exact: true }), decline = guest.page.getByRole('button', { name: 'Decline', exact: true })
    await expect(accept).toHaveAttribute('aria-pressed', 'false')
    await scan(guest.page, 'workbench with the response panel')
    await accept.click()
    await expect(accept).toHaveAttribute('aria-pressed', 'true')
    await expect(guest.page.getByTestId('my-response')).toContainText('Accepted')
    await expect(rte.page.getByTestId(`attendee-${guest.name}`)).toContainText('Accepted')   // pushed to the chair's screen
    await expect(rte.page.getByTestId('tally')).toHaveText('2 accepted')   // the chair is on the roll and has accepted

    await guest.page.getByLabel('Applies to').selectOption('series')
    await decline.click()
    await expect(decline).toHaveAttribute('aria-pressed', 'true')
    await expect(accept).toHaveAttribute('aria-pressed', 'false')
    const all = (await ok(api(guest.page, 'GET', '/api/v1/cab/meetings'))) as { id: string; title: string; seriesIndex: number; attendees: { person: { id: string }; response: string }[] }[]
    const mine = all.filter(m => m.title === title)
    expect(mine).toHaveLength(4)
    for (const m of mine) expect(m.attendees.find(a => a.person.id === guest.id)?.response, `meeting ${m.seriesIndex}`).toBe('Declined')
    await expect(rte.page.getByTestId('tally')).toHaveText('1 accepted, 1 declined')
  } finally { await Promise.all([rte.ctx.close(), guest.ctx.close()]) }
})

test('a single meeting on a holiday offers the next business day; a refusal shows the server message', async ({ browser }) => {
  const rte = await person(browser, 'sched-single-rte@example.com', 'RTE')
  try {
    await setModule(rte.page, true)
    const holidays = (await ok(api(rte.page, 'GET', '/api/v1/holidays'))) as { day: string }[]
    if (!holidays.some(h => h.day === HOLIDAY)) await ok(api(rte.page, 'POST', '/api/v1/holidays', { day: HOLIDAY, name: 'Christmas Day' }))
    await openPage(rte.page, '/cab/meetings/new')
    await rte.page.getByLabel('Title', { exact: true }).fill(unique('E2E single'))
    await rte.page.getByLabel('Date', { exact: true }).fill(HOLIDAY)
    await rte.page.getByLabel('Start time').fill('10:00')
    await expect(rte.page.getByText('is not a business day')).toBeVisible()
    await rte.page.getByRole('button', { name: /^Use 2026-\d\d-\d\d \d\d:\d\d UTC instead$/ }).click()
    await expect(rte.page.getByLabel('Date', { exact: true })).not.toHaveValue(HOLIDAY)
    await expect(rte.page.getByText('is not a business day')).toHaveCount(0)
    await expect(rte.page.getByTestId('proposed-slot')).toHaveCount(1)
    // the form says what is missing, next to the disabled button
    await rte.page.getByLabel('Title', { exact: true }).fill('')
    await expect(rte.page.getByText('Give the meeting a title.')).toBeVisible()
    await expect(rte.page.getByRole('button', { name: 'Schedule meeting' })).toBeDisabled()
    await rte.page.getByRole('button', { name: 'Cancel' }).click()
    await expect(rte.page.getByRole('heading', { name: 'CAB meetings', level: 1 })).toBeVisible()
  } finally { await rte.ctx.close() }
})

test('the calendar shows the meeting once, and opens it', async ({ browser }) => {
  const rte = await person(browser, 'sched-cal-rte@example.com', 'RTE')
  try {
    await setModule(rte.page, true)
    const today = new Date().toISOString().slice(0, 10)
    const title = unique('E2E calendar')
    const m = await ok(api(rte.page, 'POST', '/api/v1/cab/meetings', { title, startsAt: `${today}T22:00:00Z`, endsAt: `${today}T23:00:00Z`, chairUserId: rte.id, location: 'Room 4' }))
    await openPage(rte.page, '/calendar')
    const table = rte.page.getByRole('table', { name: 'CAB meetings in this period' })
    await expect(table.getByText(title)).toHaveCount(1)
    await expect(table.getByRole('row').filter({ hasText: title }).getByText('Planned', { exact: true })).toBeVisible()   // this meeting's own row: other meetings in the period are Planned too
    await expect(rte.page.getByText(title)).toHaveCount(1)
    await scan(rte.page, 'calendar with a meeting')
    await table.getByText(title).click()
    await expect(rte.page.getByRole('heading', { name: title, level: 1 })).toBeVisible()
    expect(rte.page.url()).toContain(`/cab/meetings/${m.id}`)
  } finally { await rte.ctx.close() }
})
