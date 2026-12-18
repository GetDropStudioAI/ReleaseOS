import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { openPage, signIn } from './support'
import { sqliteOnly } from '../db-provider'

// REOS-227: every test in this file needs a SQLite-only feature; skipped on Postgres (E2E_DB=postgres), with the reason, never silently.
sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the Gates tab reads it)')

// REOS-215: the Gates tab of Analytics. The e2e app runs the demo seed, so this asserts SHAPES (the tab is core and always there, each metric prints its definition and the list it ties out to,
// a figure with too little data is a dash with its reason, the lists open their gate, the Export menu offers a CSV per metric plus PDF and HTML, axe clean in both themes); the exact figures are
// pinned by the API tests and the oracle (tests/reference/seed_and_query.py).
const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const METRICS = ['M29', 'M30', 'M31', 'M32', 'M33', 'M34', 'M35', 'M36']

async function scan(page: Page, where: string) {
  for (const scheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme: scheme })
    const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
    const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
    expect(bad, `axe violations on ${where} (${scheme}):\n${bad.map(v => `${v.id}: ${v.help} ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(' | ')}`).join('\n')}`).toEqual([])
  }
}

async function openGates(page: Page) {
  await openPage(page, '/analytics')
  await page.getByRole('tab', { name: 'Gates' }).click()
  await expect(page.getByRole('tab', { name: 'Gates' })).toHaveAttribute('aria-selected', 'true')
  await expect(page.locator('[data-testid=kpi]').first()).toBeVisible()
  await expect(page.locator('[data-testid=exec-panel][data-metric=M36]')).toBeVisible()
  await expect(page.getByText('Loading chart…')).toHaveCount(0)
}

test('the Gates tab is core: it is there with no module on, with the five headline figures and a panel for each metric', async ({ page }) => {
  await signIn(page, 'ga-core-rte@example.com', 'RTE')
  await openGates(page)
  expect(page.url()).toContain('view=gates')
  await expect(page.getByTestId('kpi').locator('.os-metric-label')).toHaveText(['Median cycle time', 'First-pass rate', 'Waivers granted', 'Overdue gates', 'Due in 7 days'])
  for (const m of METRICS) await expect(page.locator(`[data-testid=exec-panel][data-metric=${m}]`), m).toBeVisible()
})

test('every metric says what it counts and what it ties out to, in words on the screen', async ({ page }) => {
  await signIn(page, 'ga-defs-rte@example.com', 'RTE')
  await openGates(page)
  const defs = page.getByTestId('gate-definition')
  await expect(defs).toHaveCount(METRICS.length)
  for (const m of METRICS) {
    const t = await page.locator(`[data-testid=exec-panel][data-metric=${m}] [data-testid=gate-definition]`).innerText()
    expect(t, m).toContain('Definition.'); expect(t, m).toContain('Ties out to:')
  }
  await expect(page.locator('[data-testid=exec-panel][data-metric=M34] [data-testid=gate-definition]')).toContainText('business days')
  // every table is a real table with column headers; a chart, where there is one, has its numbers in the table beside it
  for (const m of METRICS) {
    const panel = page.locator(`[data-testid=exec-panel][data-metric=${m}]`)
    if (await panel.getByTestId('exec-table').count()) await expect(panel.getByTestId('exec-table').locator('thead th').first(), m).toBeVisible()
    else await expect(panel.getByTestId('chart-empty'), `${m}: a metric with no rows says so`).toBeVisible()
  }
})

test('a figure with too little data is a dash with its reason, never zero', async ({ page }) => {
  await signIn(page, 'ga-dash-rte@example.com', 'RTE')
  await openGates(page)
  // a one-day period holds fewer than three certified gates for any name or class: no median, no rate, and the reason is said
  const from = page.getByLabel('Period from'), to = page.getByLabel('to', { exact: true })
  await from.fill('2026-01-01'); await to.fill('2026-01-01')
  await page.getByRole('button', { name: 'Apply' }).click()
  const cycle = page.locator('[data-testid=kpi][data-kpi=cycle]')
  await expect(cycle).toContainText('—')
  await expect(cycle).toContainText(/No figure: (no gates in this period|only \d+ gates?, at least 3 are needed)/)
  await expect(cycle).not.toContainText(/^\s*0 h/)
  const first = page.locator('[data-testid=kpi][data-kpi=firstpass]')
  await expect(first).toContainText('—')
  await expect(first).toContainText(/No figure:/)
})

test('a gate in a list opens that gate on its release', async ({ page }) => {
  await signIn(page, 'ga-open-rte@example.com', 'RTE')
  await openGates(page)
  const link = page.locator('[data-testid=exec-panel][data-metric=M34] tbody a, [data-testid=exec-panel][data-metric=M36] tbody a').first()
  test.skip(await link.count() === 0, 'the demo seed has no overdue gate and none due in 14 days on this date')
  await expect(link).toHaveAttribute('href', /\/trains\/[^/]+\/gates\/[^/]+/)
  await link.click()
  await expect(page).toHaveURL(/\/trains\/[^/]+\/gates\/[^/]+/)
})

test('the Export menu offers a CSV per metric, one PDF and one HTML, and the tab is axe clean in both themes', async ({ page }) => {
  await signIn(page, 'ga-export-rte@example.com', 'RTE')
  await openGates(page)
  const button = page.getByRole('button', { name: 'Export the Gates analytics', exact: true })
  await expect(button).toBeVisible()
  await button.focus(); await page.keyboard.press('Enter')
  await expect(page.getByRole('menu', { name: 'Export the Gates analytics' })).toBeVisible()
  for (const m of METRICS) await expect(page.getByRole('menuitem', { name: new RegExp(`^CSV: ${m} `) }), m).toBeVisible()
  await expect(page.getByRole('menuitem', { name: 'PDF', exact: true })).toBeVisible()
  await expect(page.getByRole('menuitem', { name: /^HTML/ })).toBeVisible()
  await expect(page.getByRole('menuitem', { name: /^Workbook \(XLSX\)/ })).toBeVisible()
  const [d] = await Promise.all([page.waitForEvent('download'), page.getByRole('menuitem', { name: /^CSV: M29 /, exact: false }).click()])
  expect(d.suggestedFilename()).toMatch(/^analytics-gates-m29-.*\.csv$/)
  await scan(page, 'the Gates tab')
})
