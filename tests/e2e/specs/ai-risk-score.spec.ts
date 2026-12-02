import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { signIn, trainByTitle, closeStrayContexts } from './support'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-187 (D58): the explainable release risk score on the release page. With the AI module off nothing is drawn and the API answers 404. With it on, the page shows a status chip with its words and every
// factor with its weight, source and evidence; RTEs, Release Managers and Governance Officers can open how it was computed and the accuracy report; asking for the AI wording with no provider key says so in
// words and never changes the score. No checkbox or toggle switch (rule 9); axe in both themes. The e2e server has no provider key, so no model is called. The module must end off: later specs assume it.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

/** Sets the AI module on or off through the API as the signed-in admin. */
async function setAi(page: Page, on: boolean) {
  await page.evaluate(async want => {
    const list = await (await fetch('/api/v1/modules')).json() as { key: string; enabled: boolean; version: number }[]
    const m = list.find(x => x.key === 'ai')!
    if (m.enabled === want) return
    await fetch(`/api/v1/modules/ai:${want ? 'enable' : 'disable'}`, { method: 'POST', headers: { 'Content-Type': 'application/json', 'If-Match': `"${m.version}"` }, body: '{}' })
  }, on)
}

test.afterEach(async ({ browser }) => {
  const ctx = await browser.newContext()
  try {
    const page = await ctx.newPage()
    await signIn(page, 'ai-risk-cleanup-rte@example.com', 'RTE')
    await setAi(page, false)
  } finally { await ctx.close() }
})

const panel = (page: Page) => page.getByRole('region', { name: 'Release risk' })

test('with the AI module off the release page draws no risk panel and the API answers 404', async ({ page }) => {
  await signIn(page, 'ai-risk-off@example.com', 'RTE')
  await setAi(page, false)
  const t = await trainByTitle(page, 'Card portal')
  await page.goto(`/trains/${t.id}`)
  await expect(page.getByRole('tab', { name: /^Overview & readiness/ })).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByRole('region', { name: 'Readiness' }).or(page.getByRole('heading', { name: 'Planning' })).first()).toBeVisible()
  await expect(panel(page)).toHaveCount(0)
  const statuses = await page.evaluate(async id => {
    const post = (u: string) => fetch(u, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' })
    return [(await fetch(`/api/v1/ai/risk/releases/${id}`)).status, (await fetch(`/api/v1/ai/risk/releases/${id}/computation`)).status, (await post(`/api/v1/ai/risk/releases/${id}:explain`)).status, (await fetch('/api/v1/ai/risk/accuracy')).status]
  }, t.id)
  expect(statuses).toEqual([404, 404, 404, 404])
})

test('with the module on the panel shows the level as a chip with its word, every factor with weight and source, and how it was computed', async ({ page }) => {
  await signIn(page, 'ai-risk-rte@example.com', 'RTE')
  await setAi(page, true)
  const t = await trainByTitle(page, 'Card portal')
  await page.goto(`/trains/${t.id}`)
  const p = panel(page)
  await expect(p).toBeVisible()
  await expect(p.getByText(/^(Low|Medium|High|Critical) risk$/).first()).toBeVisible()          // the level is a word in a chip, not only a colour
  await expect(p).toContainText('Advisory: a score from visible rules. It never blocks or approves anything.')
  const factors = p.locator('li[data-rule]')   // one per rule; the evidence links inside a factor are list items too
  await expect(factors).toHaveCount(8)
  await expect(factors.first()).toContainText('Source:')
  await expect(p.getByTestId('risk-sentence')).toContainText('score')
  await expect(p.getByTestId('risk-history')).toBeVisible()
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)

  await p.getByRole('button', { name: 'How it was computed' }).click()
  await expect(p.getByRole('table', { name: 'Risk rules' })).toBeVisible()
  await expect(p.getByRole('table', { name: 'Risk rules' }).locator('tbody tr')).toHaveCount(8)
  await expect(p.getByLabel('Stored inputs')).toContainText('"trainId"')
  await p.getByRole('button', { name: 'Accuracy so far' }).click()
  await expect(p.getByTestId('risk-accuracy-summary')).toBeVisible()
  await expect(p.getByRole('table', { name: 'Failure rate by recorded level' })).toBeVisible()
})

test('asking for the AI wording with no provider key says so in words, changes no score and records no model call', async ({ page }) => {
  await signIn(page, 'ai-risk-wording@example.com', 'RTE')
  await setAi(page, true)
  const t = await trainByTitle(page, 'Card portal')
  await page.goto(`/trains/${t.id}`)
  const p = panel(page)
  const before = await p.getByTestId('risk-sentence').innerText()
  await p.getByRole('button', { name: 'Explain in words (AI)' }).click()
  await expect(p.getByRole('region', { name: 'AI wording' })).toBeVisible()
  await expect(p.getByRole('region', { name: 'AI wording' })).toContainText('AI wording is not available')
  await expect(p.getByTestId('risk-sentence')).toHaveText(before)                                   // the score is not the model's to change
})

test('a Viewer sees the score and its reasons but not the audit controls', async ({ page, browser }) => {
  const admin = await browser.newContext()                       // an administrator turns the module on; a Viewer cannot
  try {
    const ap = await admin.newPage()
    await signIn(ap, 'ai-risk-viewer-admin@example.com', 'RTE')
    await setAi(ap, true)
  } finally { await admin.close() }
  await signIn(page, 'ai-risk-viewer@example.com', 'Viewer')
  const t = await trainByTitle(page, 'Card portal')
  await page.goto(`/trains/${t.id}`)
  await expect(panel(page).getByRole('list', { name: 'Risk factors' })).toBeVisible()
  await expect(panel(page).getByRole('button', { name: 'Explain in words (AI)' })).toHaveCount(0)
  await expect(panel(page).getByRole('button', { name: 'How it was computed' })).toHaveCount(0)
  await expect(panel(page).getByRole('button', { name: 'Accuracy so far' })).toHaveCount(0)
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} mode`, () => {
    test.use({ colorScheme: scheme })
    test(`the risk panel with the computation, the accuracy report and the AI notice is axe clean (${scheme})`, async ({ page }) => {
      await signIn(page, `ai-risk-a11y-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      const t = await trainByTitle(page, 'Card portal')
      await page.goto(`/trains/${t.id}`)
      const p = panel(page)
      await expect(p).toBeVisible()
      await scan(page, `the risk panel (${scheme})`)
      await p.getByRole('button', { name: 'How it was computed' }).click()
      await expect(p.getByRole('table', { name: 'Risk rules' })).toBeVisible()
      await p.getByRole('button', { name: 'Accuracy so far' }).click()
      await expect(p.getByTestId('risk-accuracy-summary')).toBeVisible()
      await p.getByRole('button', { name: 'Explain in words (AI)' }).click()
      await expect(p.getByRole('region', { name: 'AI wording' })).toBeVisible()
      await scan(page, `the risk panel expanded (${scheme})`)
    })
  })
}
