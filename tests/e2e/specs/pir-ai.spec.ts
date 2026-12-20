import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { openPage, signIn, closeStrayContexts } from './support'

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-192 (D58): AI help with post-implementation reviews, inside the review on a release's Activity tab. With the AI module off nothing is drawn and the API answers 404. With it on: recurring causes are shown only
// with the reviews and words behind them; a drafted summary is labelled AI-generated, each sentence beside its source, flags in words and confirmed by a person, and its text goes into the summary box where the
// existing, audited edit saves it. The e2e server has no provider key, so asking is refused in words; the review is driven with the development-only /dev/drafts/seed (kind=pir), which records a draft exactly as the
// governed client does (the recorded model is proved in the API tests). The shared demo server must end with every module off: later specs assume it.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

async function setAi(page: Page, on: boolean) {
  await page.evaluate(async enable => {
    const list = await (await fetch('/api/v1/modules')).json() as { key: string; enabled: boolean; version: number }[]
    for (const m of list.filter(x => x.enabled && (!enable || x.key !== 'ai'))) await fetch(`/api/v1/modules/${m.key}:disable`, { method: 'POST', headers: { 'Content-Type': 'application/json', 'If-Match': `"${m.version}"` }, body: '{}' })
    if (enable) {
      const ai = (await (await fetch('/api/v1/modules')).json() as { key: string; enabled: boolean; version: number }[]).find(x => x.key === 'ai')!
      if (!ai.enabled) {
        const r = await fetch('/api/v1/modules/ai:enable', { method: 'POST', headers: { 'Content-Type': 'application/json', 'If-Match': `"${ai.version}"` }, body: '{}' })
        if (!r.ok) throw new Error(`enable ai failed: ${r.status}`)
      }
    }
  }, on)
}

test.afterEach(async ({ browser }) => {
  const ctx = await browser.newContext()
  try {
    const page = await ctx.newPage()
    await signIn(page, 'pir-ai-cleanup-rte@example.com', 'RTE')
    await setAi(page, false)
  } finally { await ctx.close() }
})

/** A release whose live run was rolled back (so the service creates its review), with a summary, held. Returns the release id. All through the real API. */
async function heldReview(page: Page, summary: string): Promise<string> {
  return page.evaluate(async text => {
    const call = async (method: string, url: string, body?: unknown, version?: number) => {
      const r = await fetch(url, { method, headers: { 'Content-Type': 'application/json', ...(version === undefined ? {} : { 'If-Match': `"${version}"` }) }, body: body === undefined ? undefined : JSON.stringify(body) })
      if (!r.ok) throw new Error(`${method} ${url}: ${r.status} ${await r.text()}`)
      return r.status === 204 ? null : r.json()
    }
    const d = await call('POST', '/api/v1/dev/live-drill', {}) as { trainId: string; runId: string; steps: Record<string, string> }
    type Detail = { version: number; steps: { stepCode: string; version: number }[] }
    const before = await call('GET', `/api/v1/runs/${d.runId}`) as Detail
    // the drill leaves R-002 running, and a run cannot end with a step running: fail it (a real failed step for the review)
    await call('POST', `/api/v1/runs/${d.runId}/steps/${d.steps['R-002']}:fail`, { note: 'Gateway health check timed out' }, before.steps.find(x => x.stepCode === 'R-002')!.version)
    const run = await call('GET', `/api/v1/runs/${d.runId}`) as Detail
    await call('POST', `/api/v1/runs/${d.runId}:end`, { outcome: 'RolledBack' }, run.version)
    let pir = (await call('GET', `/api/v1/trains/${d.trainId}/pir`) as { pir: { version: number } }).pir
    await call('PATCH', `/api/v1/trains/${d.trainId}/pir`, { summary: text }, pir.version)
    pir = (await call('GET', `/api/v1/trains/${d.trainId}/pir`) as { pir: { version: number } }).pir
    await call('POST', `/api/v1/trains/${d.trainId}/pir:hold`, {}, pir.version)
    return d.trainId
  }, summary)
}

async function openActivity(page: Page, trainId: string) {
  await openPage(page, `/trains/${trainId}`)
  await page.getByRole('tab', { name: /^Activity/ }).click()
  await expect(page.getByRole('heading', { name: 'Post-implementation review' })).toBeVisible()
}

const clustersPanel = (page: Page) => page.getByRole('heading', { name: 'Recurring causes across reviews' })

test('with the AI module off nothing is drawn in the review and the API answers 404', async ({ page }) => {
  await signIn(page, 'pir-ai-off-rte@example.com', 'RTE')
  await setAi(page, true)
  const id = await heldReview(page, 'Off-module review summary.')
  await setAi(page, false)
  await openActivity(page, id)
  await expect(page.getByRole('heading', { name: 'AI help with this review' })).toHaveCount(0)
  await expect(clustersPanel(page)).toHaveCount(0)
  const statuses = await page.evaluate(async () => [(await fetch('/api/v1/ai/pir/clusters')).status, (await fetch('/api/v1/ai/pir/drafts?trainId=x')).status])
  expect(statuses).toEqual([404, 404])
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('recurring causes show the reviews and words behind them, a request without a key is refused in words, and the panel is axe clean', async ({ page }) => {
      await signIn(page, `pir-ai-clusters-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      const word = `ledger${Date.now().toString(36)}${scheme}`
      let last = ''
      for (let i = 0; i < 3; i++) last = await heldReview(page, `${word}.`)   // only the unique word is shared, so no other run's reviews join the group
      await openActivity(page, last)
      await expect(page.getByRole('heading', { name: 'AI help with this review' })).toBeVisible()
      await expect(clustersPanel(page)).toBeVisible()
      await expect(page.getByRole('checkbox')).toHaveCount(0)   // rule 9
      await expect(page.getByRole('switch')).toHaveCount(0)
      const group = page.getByRole('list', { name: 'Recurring causes' }).getByRole('listitem').filter({ hasText: word }).first()
      await expect(group).toContainText(/Supported by 3 of \d+ reviews/)
      await expect(group).toContainText(`"${word}"`)
      await expect(group.getByRole('list', { name: /^Reviews behind/ }).getByRole('link')).toHaveCount(3)
      await expect(group).toContainText('Review summary')
      await expect(group).toContainText('Review held')                   // a status is a word
      await expect(page.getByText(/found in \d+ reviews, each shared by at least 3|recurring cause/)).toBeVisible()
      await scan(page, `the review with recurring causes (${scheme})`)
      await page.getByRole('button', { name: 'Draft summary with AI' }).click()
      await expect(page.getByRole('alert').filter({ hasText: /key/i })).toBeVisible()        // the refusal is in words; the sync banner is also a role=alert, so pick the refusal by its words (REOS-231)
      await scan(page, `a refused draft (${scheme})`)
    })

    test('a draft is labelled AI-generated, flagged sentences are confirmed, and its text goes into the summary box and is saved through the review', async ({ page }) => {
      await signIn(page, `pir-ai-review-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      const id = await heldReview(page, 'First summary, written by hand.')
      // a review that is Held is not Closed, so a draft can still be used; seed one as the signed-in person
      await page.evaluate(async trainId => { const r = await fetch(`/api/v1/dev/drafts/seed?trainId=${trainId}&kind=pir`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' }); if (!r.ok) throw new Error(`seed failed: ${r.status}`) }, id)
      await openActivity(page, id)
      const table = page.getByRole('table', { name: 'Review drafts' })
      await expect(table).toBeVisible()
      await table.locator('tbody tr', { hasText: 'Awaiting review' }).first().click()
      await expect(page.getByTestId('ai-label')).toContainText('AI-generated draft')
      await expect(page.getByTestId('ai-label')).toContainText('Advisory only')
      const sentences = page.getByRole('list', { name: 'Draft sentences' })
      await expect(sentences).toContainText('No source cited')
      await expect(sentences).toContainText('Unknown source')
      await scan(page, `a review draft under review (${scheme})`)
      await page.getByRole('button', { name: 'Accept draft' }).click()
      const dialog = page.getByRole('dialog', { name: 'Some sentences are flagged' })
      await expect(dialog).toBeVisible()
      await scan(page, `the flags dialog (${scheme})`)
      await dialog.getByRole('button', { name: 'I reviewed them: accept' }).click()
      await expect(page.getByText('Accepted', { exact: true }).first()).toBeVisible()
      await expect(page.getByLabel('Approved text')).not.toContainText('[')
      // accepting wrote nothing to the review
      await expect(page.getByText('First summary, written by hand.')).toBeVisible()
      // the person moves the text into the summary box, edits, and saves it through the review's own edit
      await page.getByRole('button', { name: 'Use as review summary' }).click()
      const box = page.getByRole('textbox', { name: 'Summary' })
      await expect(box).toHaveValue(/described by its release record/)
      await box.fill((await box.inputValue()) + '\nChecked against the run by the review owner.')
      await page.getByRole('button', { name: 'Save summary' }).click()
      await expect(page.locator('p', { hasText: 'Checked against the run by the review owner.' }).first()).toBeVisible()   // the review's own summary (the same words also show as evidence in the causes panel)
      // the decision is on the AI trail
      const actions = await page.evaluate(async () => JSON.stringify(await (await fetch('/api/v1/ai/actions?feature=pir-draft')).json()))
      expect(actions).toContain('Accepted')
    })

    test('a Viewer reads the recurring causes but cannot draft', async ({ page }) => {
      await signIn(page, `pir-ai-viewer-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      const id = await heldReview(page, 'Viewer check summary.')
      await page.context().clearCookies()
      await signIn(page, `pir-ai-viewer2-${scheme}@example.com`, 'Viewer')
      await openActivity(page, id)
      await expect(clustersPanel(page)).toBeVisible()
      await expect(page.getByText('You can read this review but not draft it')).toBeVisible()
      await expect(page.getByRole('button', { name: 'Draft summary with AI' })).toHaveCount(0)
      await scan(page, `the review as a Viewer (${scheme})`)
    })
  })
}
