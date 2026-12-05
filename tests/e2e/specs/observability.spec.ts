import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { closeStrayContexts, openPage, primaryNav, signIn } from './support'

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-206: per-tenant observability. The Observability module is off by default (no navigation entry, a page that is not found, an API that answers 404); once an administrator enables it the
// page shows the tenant's own availability and latency against the targets, the error budget left, integration quota and alerts, every status a dot and words, times in UTC with local time.
// The public status page (/status) needs no sign-in, names no tenant and is clean for axe in both themes. The shared demo database must end with every module off.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

async function setModule(page: Page, on: boolean) {
  await page.evaluate(async enable => {
    const list = await (await fetch('/api/v1/modules')).json() as { key: string; enabled: boolean; version: number }[]
    const m = list.find(x => x.key === 'observability')!
    if (m.enabled === enable) return
    const r = await fetch(`/api/v1/modules/observability:${enable ? 'enable' : 'disable'}`, { method: 'POST', headers: { 'Content-Type': 'application/json', 'If-Match': `"${m.version}"` }, body: '{}' })
    if (!r.ok) throw new Error(`module change failed: ${r.status}`)
  }, on)
}

test.afterEach(async ({ browser }) => {
  const ctx = await browser.newContext()
  try {
    const page = await ctx.newPage()
    await signIn(page, 'obs-cleanup-rte@example.com', 'RTE')
    await setModule(page, false)
  } finally { await ctx.close() }
})

test('with the module off the screen is absent and the API answers 404', async ({ page }) => {
  await signIn(page, 'obs-off-rte@example.com', 'RTE')
  await expect(primaryNav(page).getByRole('link', { name: 'Approvals' })).toBeVisible()
  await expect(primaryNav(page).getByRole('link', { name: 'Observability' })).toHaveCount(0)
  await page.goto('/observability')
  await expect(page.getByRole('heading', { name: 'Page not found' })).toBeVisible()
  const api = await page.evaluate(async () => (await fetch('/api/v1/observability/tenant')).status)
  expect(api).toBe(404)
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('an administrator enables the module and reads the tenant\'s numbers, with no checkbox or switch', async ({ page }) => {
      await signIn(page, `obs-rte-${scheme}@example.com`, 'RTE')
      await setModule(page, true)
      await page.reload()
      await primaryNav(page).getByRole('link', { name: 'Observability' }).click()
      await expect(page.getByRole('heading', { level: 1, name: 'Observability' })).toBeVisible()
      await expect(page).toHaveURL(/\/observability$/)
      await expect(page.getByRole('group', { name: 'Availability' })).toBeVisible()
      await expect(page.getByRole('group', { name: 'Error budget left' })).toBeVisible()
      const slo = page.getByRole('region', { name: 'Service level objectives' })
      await expect(slo.getByRole('table', { name: 'Service level objectives' })).toBeVisible()
      await expect(slo.locator('.os-chip').first()).toBeVisible()   // a dot and a word, never colour alone
      await expect(slo.locator('.os-chip').first()).toHaveText(/Met|At risk|Breached|No data/)
      await expect(page.getByRole('region', { name: 'Integration quota' })).toBeVisible()
      await expect(page.getByRole('region', { name: 'Alerts for your tenant' })).toBeVisible()
      await expect(page.getByRole('button', { name: 'Download SLO report' })).toBeEnabled()
      expect(await page.getByRole('switch').count()).toBe(0)
      expect(await page.getByRole('checkbox').count()).toBe(0)
      await scan(page, `observability (${scheme})`)
    })

    test('the SLO report downloads as Markdown', async ({ page }) => {
      await signIn(page, `obs-report-${scheme}@example.com`, 'RTE')
      await setModule(page, true)
      await openPage(page, '/observability')
      const [download] = await Promise.all([page.waitForEvent('download'), page.getByRole('button', { name: 'Download SLO report' }).click()])
      expect(download.suggestedFilename()).toBe('slo-report.md')
    })

    test('a viewer gets no entry and no data', async ({ page }) => {
      await signIn(page, `obs-admin-${scheme}@example.com`, 'RTE')
      await setModule(page, true)
      const viewer = await page.context().browser()!.newContext({ colorScheme: scheme })
      try {
        const v = await viewer.newPage()
        await signIn(v, `obs-viewer-${scheme}@example.com`, 'Viewer')
        await expect(primaryNav(v).getByRole('link', { name: 'Observability' })).toHaveCount(0)
        expect(await v.evaluate(async () => (await fetch('/api/v1/observability/tenant')).status)).toBe(403)
      } finally { await viewer.close() }
    })

    test('the public status page needs no sign-in, names no tenant and is clean for axe', async ({ browser }) => {
      const ctx = await browser.newContext({ colorScheme: scheme })   // no cookies: nobody is signed in
      try {
        const page = await ctx.newPage()
        await page.goto('/status')
        await expect(page.getByRole('heading', { level: 1, name: 'Service status' })).toBeVisible()
        await expect(page).toHaveTitle('Service status')
        await expect(page.getByRole('heading', { level: 2, name: 'Components' })).toBeVisible()
        await expect(page.getByText(/All systems operational|Some systems are degraded|Some systems are down/)).toBeVisible()
        await expect(page.locator('.st-item .os-chip').first()).toHaveText(/Operational|Degraded|Outage/)   // words, not colour
        expect(await page.getByRole('checkbox').count()).toBe(0)
        const body = (await page.locator('main').innerText()).toLowerCase()
        expect(body).not.toContain('tn-')
        expect(body).not.toContain('@')
        await scan(page, `status page (${scheme})`)
      } finally { await ctx.close() }
    })
  })
}
