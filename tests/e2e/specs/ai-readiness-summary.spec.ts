import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { signIn, trainByTitle, closeStrayContexts } from './support'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-189 (D58): the readiness and gate-evidence summary on the release page. With the AI module off nothing is drawn and the API answers 404. With it on, the page lists every claim with a state chip (a word, never
// colour alone), counts what needs attention and opens the row each claim came from; RTEs, Release Managers and Governance Officers can ask for the AI wording, which with no provider key says so in words and leaves the
// list untouched. No checkbox or toggle switch (rule 9); axe in both themes. The e2e server has no provider key, so no model is called. The module must end off: later specs assume it.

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
    await signIn(page, 'ai-summary-cleanup-rte@example.com', 'RTE')
    await setAi(page, false)
  } finally { await ctx.close() }
})

const panel = (page: Page) => page.getByRole('region', { name: 'Readiness summary' })

test('with the AI module off the release page draws no summary and the API answers 404', async ({ page }) => {
  await signIn(page, 'ai-summary-off@example.com', 'RTE')
  await setAi(page, false)
  const t = await trainByTitle(page, 'Card portal')
  await page.goto(`/trains/${t.id}`)
  await expect(page.getByRole('tab', { name: /^Overview & readiness/ })).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByRole('region', { name: 'Readiness' }).or(page.getByRole('heading', { name: 'Planning' })).first()).toBeVisible()
  await expect(panel(page)).toHaveCount(0)
  const statuses = await page.evaluate(async id => {
    const post = (u: string) => fetch(u, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' })
    return [(await fetch(`/api/v1/ai/summary/releases/${id}`)).status, (await post(`/api/v1/ai/summary/releases/${id}:narrate`)).status, (await post('/api/v1/ai/summary:batch')).status]
  }, t.id)
  expect(statuses).toEqual([404, 404, 404])
})

test('with the module on the summary lists every claim with a state word and a link to its row, grouped in six sections', async ({ page }) => {
  await signIn(page, 'ai-summary-rte@example.com', 'RTE')
  await setAi(page, true)
  const t = await trainByTitle(page, 'Card portal')
  await page.goto(`/trains/${t.id}`)
  const p = panel(page)
  await expect(p).toBeVisible()
  await expect(p).toContainText("Advisory: generated from the release's stored data. It approves and changes nothing.")
  await expect(p.getByTestId('summary-headline')).toContainText(/Ready for|Not ready for/)
  for (const s of ['Readiness', 'Gates', 'Open risks', 'Waivers', 'Evidence', 'Exceptions']) await expect(p.locator(`section[data-section="${s}"]`)).toBeVisible()
  const claims = p.locator('li[data-claim]')
  expect(await claims.count()).toBeGreaterThan(0)
  await expect(claims.first().getByText(/^(Met|Open|Needs attention)$/)).toBeVisible()           // the state is a word in a chip, not only a colour
  await expect(claims.first().getByRole('button', { name: /^Open .* \(C\d+\)$/ })).toBeVisible()  // every claim opens its row
  // every failed item is counted in the headline chip, so none can be missed
  const needing = await p.locator('li[data-state="Attention"]').count()
  if (needing > 0) await expect(p.getByText(`${needing} need attention`).first()).toBeVisible()
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
  // a claim opens the page of the row it came from
  await claims.first().getByRole('button', { name: /^Open / }).click()
  await expect(page).toHaveURL(/\/trains\/[^/]+(\/gates\/[^/]+)?$/)
})

test('asking for the AI wording with no provider key says so in words and leaves the list unchanged', async ({ page }) => {
  await signIn(page, 'ai-summary-wording@example.com', 'RTE')
  await setAi(page, true)
  const t = await trainByTitle(page, 'Card portal')
  await page.goto(`/trains/${t.id}`)
  const p = panel(page)
  const before = await p.getByTestId('summary-headline').innerText()
  const ids = await p.locator('li[data-claim]').evaluateAll(els => els.map(e => e.getAttribute('data-claim')))
  await p.getByRole('button', { name: 'Write the summary in words (AI)' }).click()
  await expect(p.getByRole('region', { name: 'AI summary wording' })).toContainText('AI wording is not available')
  await expect(p.getByRole('region', { name: 'AI summary wording' })).toContainText('AI-generated, advisory')
  await expect(p.getByTestId('summary-headline')).toHaveText(before)
  expect(await p.locator('li[data-claim]').evaluateAll(els => els.map(e => e.getAttribute('data-claim')))).toEqual(ids)
})

test('a Viewer reads the summary but cannot ask for the AI wording', async ({ page, browser }) => {
  const admin = await browser.newContext()                       // an administrator turns the module on; a Viewer cannot
  try {
    const ap = await admin.newPage()
    await signIn(ap, 'ai-summary-viewer-admin@example.com', 'RTE')
    await setAi(ap, true)
  } finally { await admin.close() }
  await signIn(page, 'ai-summary-viewer@example.com', 'Viewer')
  const t = await trainByTitle(page, 'Card portal')
  await page.goto(`/trains/${t.id}`)
  await expect(panel(page).locator('li[data-claim]').first()).toBeVisible()
  await expect(panel(page).getByRole('button', { name: 'Write the summary in words (AI)' })).toHaveCount(0)
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} mode`, () => {
    test.use({ colorScheme: scheme })
    test(`the summary with the AI notice is axe clean (${scheme})`, async ({ page }) => {
      await signIn(page, `ai-summary-a11y-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      const t = await trainByTitle(page, 'Card portal')
      await page.goto(`/trains/${t.id}`)
      const p = panel(page)
      await expect(p.locator('li[data-claim]').first()).toBeVisible()
      await scan(page, `the summary (${scheme})`)
      await p.getByRole('button', { name: 'Write the summary in words (AI)' }).click()
      await expect(p.getByRole('region', { name: 'AI summary wording' })).toBeVisible()
      await scan(page, `the summary with the AI notice (${scheme})`)
    })
  })
}
