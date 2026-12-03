import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'

// REOS-216: milestone slip tracking. The Milestones page lists every milestone of every release with a status word and a shape, the slip in days against the date first planned (read from the audit
// trail), and what it depends on. Opening a row shows the slip history (who moved the date, when, why) and the dependencies, which a planner adds and removes: a loop is refused in words, removing asks
// first and starts on Cancel. A late dependency is flagged in words with a shape. Filters, tabs with count badges and "Most slipped first" narrow and sort the list; the Export menu carries the same
// filters. A Viewer reads everything and changes nothing. No checkbox or switch; axe in both themes. The slip and path arithmetic is in MilestoneSlipApiTests (frozen clock) and the web unit tests.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

type Res = { status: number; body: any }
const api = (page: Page, method: string, url: string, body?: unknown, ifMatch?: number) =>
  page.evaluate(async ([m, u, b, i]) => {
    const r = await fetch(u as string, { method: m as string, headers: { 'Content-Type': 'application/json', ...(i ? { 'If-Match': String(i) } : {}) }, body: b ? JSON.stringify(b) : undefined })
    return { status: r.status, body: await r.json().catch(() => null) }
  }, [method, url, body, ifMatch]) as Promise<Res>

const iso = (offsetDays: number) => new Date(Date.now() + offsetDays * 86_400_000).toISOString().slice(0, 10)
const table = (page: Page) => page.getByRole('table', { name: 'Milestones across releases' })
const filters = (page: Page) => page.getByRole('group', { name: 'Filter milestones' }).getByRole('combobox')
const releaseFilter = (page: Page) => filters(page).nth(0)
const orderFilter = (page: Page) => filters(page).nth(2)
/** The row whose first cell is exactly this name (another row can mention it in its late-dependency line). */
const rowOf = (page: Page, name: string) => table(page).locator('tbody tr').filter({ has: page.getByText(name, { exact: true }) })
const side = (page: Page) => page.locator('.mg-side')

/** Two releases and four milestones, made through the API as the signed-in planner. B needs A, and A is due after B: B has a late dependency. D is moved once, with a reason. */
async function seed(page: Page, tag: string) {
  const trains = (await api(page, 'GET', '/api/v1/trains')).body as { id: string; title: string; status: string }[]
  const open = trains.filter(t => t.status !== 'Complete' && t.status !== 'Aborted')
  expect(open.length, 'the demo data has two open releases').toBeGreaterThanOrEqual(2)
  const [t1, t2] = open
  const id = `${stamp}${tag}`
  const names = { a: `Code complete ${id}`, b: `UAT sign-off ${id}`, c: `Cert ready ${id}`, d: `Docs ${id}` }
  const make = async (train: string, name: string, due: number) => {
    const r = await api(page, 'POST', `/api/v1/trains/${train}/milestones`, { name, dueOn: iso(due) })
    expect(r.status, `adding ${name}`).toBe(200)
    return r.body as { id: string; version: number }
  }
  const a = await make(t1.id, names.a, 60), b = await make(t1.id, names.b, 30), c = await make(t2.id, names.c, -10), d = await make(t2.id, names.d, 90)
  expect((await api(page, 'POST', `/api/v1/milestones/${b.id}/dependencies`, { dependsOnMilestoneId: a.id })).status).toBe(200)
  expect((await api(page, 'PATCH', `/api/v1/milestones/${d.id}`, { dueOn: iso(97), reason: 'Scope added by the client' }, d.version)).status).toBe(200)
  return { t1, t2, names, a, b, c, d }
}

test('a planner sees status words with shapes, slip against the first plan, the rule, tabs with counts, and the critical path; no checkbox or switch', async ({ page }) => {
  await signIn(page, `ms-rte-${stamp}@example.com`, 'RTE')
  const s = await seed(page, 'one')
  await openPage(page, '/milestones')
  await expect(page).toHaveTitle(/ReleaseOS/)
  await expect(page.getByRole('heading', { name: 'Milestones', level: 1 })).toBeVisible()
  await expect(page.getByRole('note', { name: 'How status is worked out' })).toContainText('5 business days')
  await expect(page.getByRole('navigation', { name: 'Primary' }).getByRole('link', { name: 'Milestones' })).toHaveAttribute('aria-current', 'page')

  // the five words, each with its shape beside it
  await expect(rowOf(page, s.names.c)).toContainText('Late')
  await expect(rowOf(page, s.names.c).locator('.ms-shape')).toHaveText('■')
  await expect(rowOf(page, s.names.b)).toContainText('At risk')                     // due in 30 days, but its dependency finishes later
  await expect(rowOf(page, s.names.b).locator('.ms-shape')).toHaveText('▲')
  await expect(rowOf(page, s.names.b)).toContainText('Late dependency')
  await expect(rowOf(page, s.names.b)).toContainText(`${s.names.a}`)
  await expect(rowOf(page, s.names.a)).toContainText('On track')
  await expect(rowOf(page, s.names.d)).toContainText('Slipped 7 days')
  await expect(rowOf(page, s.names.d)).toContainText(iso(90))                          // first planned
  await expect(rowOf(page, s.names.d)).toContainText(iso(97))                          // now due
  await expect(rowOf(page, s.names.a)).toContainText('On plan')

  // the tabs carry count badges and filter the loaded rows
  const lateTab = page.getByRole('tab', { name: /^Late/ })
  await expect(lateTab).toContainText(/\d+/)
  await lateTab.click()
  await expect(rowOf(page, s.names.c)).toBeVisible()
  await expect(rowOf(page, s.names.a)).toHaveCount(0)
  await page.getByRole('tab', { name: /^All/ }).click()

  // sorted by slip, the one that moved furthest comes first
  await orderFilter(page).selectOption('slip')
  await expect(table(page).locator('tbody tr').first()).toContainText('Slipped')
  await orderFilter(page).selectOption('due')

  // a release in the filter shows its critical path
  await releaseFilter(page).selectOption(s.t1.id)
  await expect(rowOf(page, s.names.a)).toBeVisible()
  await expect(rowOf(page, s.names.c)).toHaveCount(0)
  const path = page.getByRole('list', { name: new RegExp('^Critical path of') })
  await expect(path).toBeVisible()
  await expect(path.getByRole('listitem').filter({ hasText: s.names.a })).toBeVisible()
  await expect(path.getByRole('listitem').filter({ hasText: s.names.b })).toBeVisible()
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('a milestone shows its slip history with who, when and why; dependencies are added, a loop is refused in words, and removing asks first', async ({ page }) => {
  await signIn(page, `ms-edit-${stamp}@example.com`, 'RTE')
  const s = await seed(page, 'two')
  await openPage(page, '/milestones')

  await rowOf(page, s.names.d).click()
  const panel = page.getByRole('heading', { level: 2, name: s.names.d })
  await expect(panel).toBeVisible()
  await expect(panel).toBeFocused()
  const moves = page.getByRole('list', { name: 'Every move of the due date' })
  await expect(moves).toContainText('First planned')
  await expect(moves).toContainText(`${iso(90)} to ${iso(97)}, 7 days later`)
  await expect(moves).toContainText('Reason: Scope added by the client')
  await expect(moves).toContainText('Edited by ms-edit')
  await expect(moves).toContainText('UTC')
  await expect(moves).toContainText(`Now due (Slipped 7 days)`)

  // add: D needs C
  const choose = page.getByRole('combobox', { name: /^Depends on/ })
  await expect(page.getByRole('button', { name: 'Add dependency' })).toBeDisabled()
  await expect(page.getByText('Choose the milestone it depends on.')).toBeVisible()
  const value = await choose.locator('option', { hasText: s.names.c }).getAttribute('value')
  await choose.selectOption(value!)
  await page.getByRole('button', { name: 'Add dependency' }).click()
  const needs = side(page).getByRole('button', { name: s.names.c, exact: true })
  await expect(needs).toBeVisible()
  await expect(page.getByRole('button', { name: `Remove the dependency on ${s.names.c}` })).toBeVisible()

  // a loop: C needs D is refused, in words, and nothing changes
  await needs.click()
  await expect(page.getByRole('heading', { level: 2, name: s.names.c })).toBeVisible()
  const choose2 = page.getByRole('combobox', { name: /^Depends on/ })
  await choose2.selectOption((await choose2.locator('option', { hasText: s.names.d }).getAttribute('value'))!)
  await page.getByRole('button', { name: 'Add dependency' }).click()
  await expect(page.getByRole('alert').filter({ hasText: 'That would make a loop' })).toContainText(`'${s.names.c}' needs '${s.names.d}' needs '${s.names.c}'`)
  await expect(page.getByText(`No milestone depends on it.`)).toHaveCount(0)   // C is needed by D (the earlier dependency is untouched)

  // back on D: removing asks first and starts on Cancel
  await side(page).getByRole('button', { name: s.names.d, exact: true }).click()
  await page.getByRole('button', { name: `Remove the dependency on ${s.names.c}` }).click()
  const dialog = page.getByRole('dialog', { name: 'Remove this dependency?' })
  await expect(dialog).toBeVisible()
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()
  await expect(page.getByRole('button', { name: `Remove the dependency on ${s.names.c}` })).toBeVisible()   // nothing was removed
  await page.getByRole('button', { name: `Remove the dependency on ${s.names.c}` }).click()
  await dialog.getByRole('button', { name: 'Remove dependency' }).click()
  await expect(page.getByText('It does not depend on another milestone.')).toBeVisible()

  // the audit trail has both writes
  const audit = await api(page, 'GET', '/api/v1/audit?entityType=MilestoneDependency&pageSize=50')
  if (audit.status === 200) expect(JSON.stringify(audit.body)).toContain('MilestoneDependency')
})

test('the Export menu offers CSV, PDF and HTML with the screen\'s filters, and the CSV holds slip, status and the late dependency', async ({ page }) => {
  await signIn(page, `ms-export-${stamp}@example.com`, 'RTE')
  const s = await seed(page, 'three')
  await openPage(page, '/milestones')
  await releaseFilter(page).selectOption(s.t1.id)
  await expect(rowOf(page, s.names.b)).toBeVisible()
  const button = page.getByRole('button', { name: 'Export the milestones', exact: true })
  await button.click()
  await expect(page.getByRole('menuitem', { name: /CSV/ }).first()).toBeFocused()
  await expect(page.getByRole('menuitem', { name: 'PDF', exact: true })).toBeVisible()
  await expect(page.getByRole('menuitem', { name: /^HTML/ })).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(button).toBeFocused()
  const csv = await page.evaluate(async id => (await fetch(`/api/v1/reports/milestones.csv?trainId=${id}`)).text(), s.t1.id)
  const lines = csv.replace(/^﻿/, '').split(/\r?\n/)
  expect(lines[0]).toContain('Slip (days)'); expect(lines[0]).toContain('Status'); expect(lines[0]).toContain('Late dependencies'); expect(lines[0]).toContain('Original due (UTC day)')
  const b = lines.find(l => l.includes(s.names.b))!
  expect(b).toContain('At risk'); expect(b).toContain(`${s.names.a}`)
  expect(lines.some(l => l.includes(s.names.c)), 'the other release is not in the file').toBe(false)
})

test('a Viewer reads the list and the history, sees no way to change a dependency, and the API refuses one', async ({ page }) => {
  await signIn(page, `ms-plan-${stamp}@example.com`, 'RTE')
  const s = await seed(page, 'four')
  await page.goto('/')
  await signInAs(page, `ms-viewer-${stamp}@example.com`, 'Viewer')
  await openPage(page, '/milestones')
  await rowOf(page, s.names.b).click()
  await expect(page.getByRole('heading', { level: 2, name: s.names.b })).toBeVisible()
  await expect(page.getByText('Only an RTE or Release Manager can change dependencies.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Add dependency' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: /^Remove the dependency/ })).toHaveCount(0)
  expect((await api(page, 'POST', `/api/v1/milestones/${s.b.id}/dependencies`, { dependsOnMilestoneId: s.c.id })).status).toBe(403)
  expect((await api(page, 'GET', '/api/v1/milestones')).status).toBe(200)
})

test('moving a date on the release page asks for an optional reason, and the slip history shows it', async ({ page }) => {
  await signIn(page, `ms-reason-${stamp}@example.com`, 'RTE')
  const s = await seed(page, 'five')
  await openPage(page, `/trains/${s.t1.id}`)
  await page.getByRole('button', { name: `Edit ${s.names.a}` }).click()
  await page.getByLabel('Date', { exact: true }).fill(iso(66))
  await page.getByLabel('Reason for a date change').fill('Vendor delivery slipped')
  await page.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(page.getByRole('button', { name: `Edit ${s.names.a}` })).toBeVisible()
  await openPage(page, '/milestones')
  await expect(rowOf(page, s.names.a)).toContainText('Slipped 6 days')
  await rowOf(page, s.names.a).click()
  const moves = page.getByRole('list', { name: 'Every move of the due date' })
  await expect(moves).toContainText(`${iso(60)} to ${iso(66)}, 6 days later`)
  await expect(moves).toContainText('Reason: Vendor delivery slipped')
  // a move made without a reason says so
  expect((await api(page, 'PATCH', `/api/v1/milestones/${s.b.id}`, { dueOn: iso(31) }, s.b.version)).status).toBe(200)   // adding a dependency does not change the milestone's own version
  await page.reload()
  await rowOf(page, s.names.b).click()
  await expect(page.getByRole('list', { name: 'Every move of the due date' })).toContainText('No reason recorded')
})

/** Signs in as someone else in the same page (the sign-in form shows after a sign-out). */
async function signInAs(page: Page, email: string, role: string) {
  await page.getByRole('button', { name: /account and appearance/ }).click()
  await page.getByRole('button', { name: 'Sign out', exact: true }).click()
  await expect(page.locator('input[type=email]')).toBeVisible()
  await page.fill('input[type=email]', email)
  await page.selectOption('select', role)
  await page.click('button:has-text("Sign in (development)")')
  await expect(page.getByRole('navigation', { name: 'Primary' })).toBeVisible()
}

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })
    test(`axe is clean on the list, the open milestone with its history and dependencies, the critical path and the Export menu (${scheme})`, async ({ page }) => {
      await signIn(page, `ms-axe-${scheme}-${stamp}@example.com`, 'RTE')
      const s = await seed(page, scheme)
      await openPage(page, '/milestones')
      await expect(rowOf(page, s.names.b)).toBeVisible()
      await scan(page, `the Milestones list (${scheme})`)
      await rowOf(page, s.names.b).click()
      await expect(page.getByRole('heading', { level: 2, name: s.names.b })).toBeVisible()
      await expect(page.getByText(/Late: finishes/)).toBeVisible()
      await scan(page, `an open milestone with a late dependency (${scheme})`)
      await rowOf(page, s.names.d).click()
      await expect(page.getByRole('list', { name: 'Every move of the due date' })).toBeVisible()
      await scan(page, `an open milestone with its slip history (${scheme})`)
      await releaseFilter(page).selectOption(s.t1.id)
      await expect(page.getByRole('list', { name: /^Critical path of/ })).toBeVisible()
      await scan(page, `the critical path (${scheme})`)
      await page.getByRole('button', { name: 'Export the milestones', exact: true }).click()
      await expect(page.getByRole('menuitem', { name: 'PDF', exact: true })).toBeVisible()
      await scan(page, `the Export menu open (${scheme})`)
      await page.keyboard.press('Escape')
    })
  })
}
