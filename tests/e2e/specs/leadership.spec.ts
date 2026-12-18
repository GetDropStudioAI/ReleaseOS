import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'
import { sqliteOnly } from '../db-provider'

// REOS-227: every test in this file needs a SQLite-only feature; skipped on Postgres (E2E_DB=postgres), with the reason, never silently.
sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the Leadership page reads it through the executive dashboard)')

// REOS-219: the read-only Leadership page (the weekly digest's figures, live). Proves: every role opens it and reads the digest's own figures; there is no write control anywhere
// (no checkbox, switch or form field except the Scope select, and the only buttons are Export and Refresh); every non-GET call from a Viewer is refused; health is a word plus a shape;
// the Export menu offers CSV, PDF and HTML; it reads at phone width without sideways scrolling; it prints without the shell; a dropped live connection shows the stale banner; axe in both themes.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

async function open(page: Page) {
  await openPage(page, '/leadership')
  await expect(page.getByRole('heading', { level: 1, name: 'Leadership' })).toBeVisible()
  await expect(page.getByRole('heading', { level: 2, name: 'Delivery health' })).toBeVisible()   // loaded, not the loading state
}

for (const role of ['Viewer', 'GovernanceOfficer', 'RTE', 'ReleaseManager'] as const) {
  test(`${role} opens the page, sees the digest figures and has no way to change anything`, async ({ page }) => {
    await signIn(page, `lead-${role}-${stamp}@example.com`, role)
    await page.getByRole('navigation', { name: 'Primary' }).getByRole('link', { name: 'Leadership', exact: true }).click()
    await expect(page.getByRole('heading', { level: 1, name: 'Leadership' })).toBeVisible()
    await expect(page.getByRole('heading', { level: 2, name: 'Decisions needed' })).toBeVisible()
    for (const name of ['Releases in flight', 'On track', 'At risk', 'Off track']) await expect(page.getByRole('group', { name, exact: true })).toBeVisible()
    await expect(page.getByText('This page only shows figures.')).toBeVisible()
    await expect(page.getByText(/^Read at /)).toContainText('UTC')

    // read only: no checkbox, switch, text field or form; the buttons are Export (and Refresh when the page is stale), and the select is the scope
    await expect(page.locator('main input, main textarea, main form, [role=switch], [role=checkbox]')).toHaveCount(0)
    const buttons = await page.locator('main button:visible').allInnerTexts()
    expect(buttons.map(b => b.trim()).filter(b => !/^Export/.test(b) && b !== 'Refresh'), `unexpected buttons: ${buttons.join(' | ')}`).toEqual([])
    await expect(page.getByRole('button', { name: 'Export Leadership' })).toBeVisible()
    await expect(page.getByLabel('Scope')).toBeVisible()
  })
}

test('a Viewer: every call that is not a GET is refused by the server, and nothing changes', async ({ page }) => {
  await signIn(page, `lead-write-${stamp}@example.com`, 'Viewer')
  await open(page)
  const codes = await page.evaluate(async () => {
    const out: Record<string, number> = {}
    for (const m of ['POST', 'PUT', 'PATCH', 'DELETE']) for (const u of ['/api/v1/leadership', '/api/v1/leadership/releases']) out[`${m} ${u}`] = (await fetch(u, { method: m, headers: { 'Content-Type': 'application/json' }, body: '{}' })).status
    return out
  })
  for (const [call, status] of Object.entries(codes)) expect(status, call).toBe(403)
  const get = await page.evaluate(async () => (await fetch('/api/v1/leadership')).status)
  expect(get).toBe(200)
})

test('the page makes only GET calls to read itself', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/leadership')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `lead-gets-${stamp}@example.com`, 'Viewer')
  await open(page)
  expect(calls.length).toBeGreaterThan(0)
  expect(calls.filter(c => !c.startsWith('GET '))).toEqual([])
})

test('health is a word plus a shape, and a figure that cannot be worked out is a dash with its reason', async ({ page }) => {
  await signIn(page, `lead-words-${stamp}@example.com`, 'Viewer')
  await open(page)
  const releases = page.getByRole('list', { name: 'Releases in the next 30 days' })
  if (await releases.count()) {
    const healths = await releases.locator('.ld-health').allInnerTexts()
    for (const h of healths) expect(h.replace(/\s+/g, ' ').trim()).toMatch(/^(●|▲|■) (On track|At risk|Off track)$/)
  }
  // the digest's own rule for the words is on the page
  await expect(page.getByText('Health comes from the release risk score')).toBeVisible()
  // every dash has its reason beside it (the data quality panel lists them all)
  const dashes = await page.getByRole('table', { name: /Delivery health/ }).locator('[aria-label="not available"]').count()
  const gaps = await page.getByRole('list', { name: 'Figures that could not be worked out' }).locator('li').count()
  if (dashes > 0) expect(gaps).toBeGreaterThanOrEqual(1)
})

test('the Export menu offers CSV tables, PDF and HTML, and the HTML file downloads', async ({ page }) => {
  await signIn(page, `lead-export-${stamp}@example.com`, 'Viewer')
  await open(page)
  await page.getByRole('button', { name: 'Export Leadership' }).click()
  const menu = page.getByRole('menu', { name: 'Export Leadership' })
  await expect(menu.getByRole('menuitem', { name: 'PDF' })).toBeVisible()
  await expect(menu.getByRole('menuitem', { name: /^CSV: / }).first()).toBeVisible()
  const download = page.waitForEvent('download')
  await menu.getByRole('menuitem', { name: /^HTML/ }).click()
  expect((await download).suggestedFilename()).toMatch(/^leadership-.*\.html$/)
})

test('at phone width it reads without sideways scrolling and keeps every figure', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 })
  await signIn(page, `lead-phone-${stamp}@example.com`, 'Viewer')
  await open(page)
  const over = await page.evaluate(() => ({ doc: document.documentElement.scrollWidth - document.documentElement.clientWidth, main: (document.querySelector('main') as HTMLElement).scrollWidth - (document.querySelector('main') as HTMLElement).clientWidth }))
  expect(over.doc, 'the document scrolls sideways').toBeLessThanOrEqual(1)
  expect(over.main, 'the page area scrolls sideways').toBeLessThanOrEqual(1)
  for (const name of ['Releases in flight', 'On track', 'At risk', 'Off track']) await expect(page.getByRole('group', { name, exact: true })).toBeVisible()
  await page.screenshot({ path: 'test-results/leadership-phone.png', fullPage: true })
  await scan(page, 'Leadership at phone width')
})

test('printing drops the shell and keeps the figures', async ({ page }) => {
  await signIn(page, `lead-print-${stamp}@example.com`, 'Viewer')
  await open(page)
  await page.emulateMedia({ media: 'print' })
  await expect(page.locator('.os-sidebar')).toBeHidden()
  await expect(page.locator('.os-utility')).toBeHidden()
  await expect(page.getByRole('heading', { level: 1, name: 'Leadership' })).toBeVisible()
  await expect(page.getByRole('group', { name: 'Releases in flight', exact: true })).toBeVisible()
})

test('when the live connection is down the page says so and offers Refresh', async ({ page }) => {
  await page.route('**/hub/**', r => r.abort())
  await signIn(page, `lead-stale-${stamp}@example.com`, 'Viewer')
  await open(page)
  await expect(page.locator('.os-notice-title', { hasText: 'Live updates are offline' })).toBeVisible({ timeout: 30_000 })
  await expect(page.getByRole('button', { name: 'Refresh' })).toBeVisible()
  await page.getByRole('button', { name: 'Refresh' }).click()
  await expect(page.getByRole('heading', { level: 2, name: 'Delivery health' })).toBeVisible()
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })
    test(`axe is clean on the page (${scheme}), with the Export menu open and in the every-workspace scope`, async ({ page }) => {
      await signIn(page, `lead-axe-${scheme}-${stamp}@example.com`, 'Viewer')
      await open(page)
      await scan(page, `Leadership (${scheme})`)
      await page.getByLabel('Scope').selectOption('AllReadable')
      await expect(page.getByRole('heading', { level: 2, name: 'Delivery health' })).toBeVisible()
      await page.getByRole('button', { name: 'Export Leadership' }).click()
      await expect(page.getByRole('menu', { name: 'Export Leadership' })).toBeVisible()
      await scan(page, `Leadership with the Export menu open (${scheme})`)
    })
  })
}
