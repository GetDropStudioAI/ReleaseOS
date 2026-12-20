import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { openPage, primaryNav, signIn, closeStrayContexts } from './support'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-191 (D58): drafted runbook and rollback plans. Off: the Drafts page is not found and the draft API answers 404 (the rehearsal read is run data and still answers). On: a draft is labelled "Draft (AI)", lists the
// state-changing steps with no undo path in words, must be accepted by a person (flagged steps confirmed) and then applied as a separate act; the runbook then says it is awaiting rehearsal and why a Live run is not allowed.
// The e2e server has no provider key, so the review is driven with the development-only /dev/runbook-drafts/seed (it records a draft exactly as the governed client does; the recorded fake model and the rules are
// proved in the API tests). The shared demo server must end with every module off: later specs assume it.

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
    await signIn(page, 'runbook-drafts-cleanup-rte@example.com', 'RTE')
    await setAi(page, false)
  } finally { await ctx.close() }
})

/** A new release with a deployment window and no runbook, and a recorded draft for it. Returns both ids. */
async function seedRelease(page: Page, tag: string): Promise<{ trainId: string; title: string }> {
  return page.evaluate(async label => {
    const json = { 'Content-Type': 'application/json' }
    const title = `E2E runbook ${label} ${Date.now()}`
    const types = await (await fetch('/api/v1/release-types')).json() as { id: string; name: string }[]
    const day = new Date(Date.now() + 40 * 86_400_000).toISOString().slice(0, 10)
    const made = await fetch('/api/v1/trains', { method: 'POST', headers: json, body: JSON.stringify({ title, targetReleaseDate: day, riskTier: 'Low', releaseTypeId: (types.find(t => t.name === 'Production') ?? types[0])?.id ?? null }) })
    if (!made.ok) throw new Error(`create release failed: ${made.status} ${await made.text()}`)
    const { id } = await made.json() as { id: string }
    const win = await fetch(`/api/v1/trains/${id}/window`, { method: 'PUT', headers: { ...json, 'If-Match': '0' }, body: JSON.stringify({ startsAt: `${day}T06:00:00Z`, endsAt: `${day}T10:00:00Z` }) })
    if (!win.ok) throw new Error(`window failed: ${win.status} ${await win.text()}`)
    const seed = await fetch(`/api/v1/dev/runbook-drafts/seed?trainId=${id}`, { method: 'POST', headers: json, body: '{}' })
    if (!seed.ok) throw new Error(`seed failed: ${seed.status}`)
    return { trainId: id, title }
  }, tag)
}

const entry = (page: Page) => primaryNav(page).getByRole('link', { name: 'Drafted notes and messages' })
const draftsTable = (page: Page) => page.getByRole('table', { name: 'Runbook drafts' })
const panel = (page: Page) => page.getByRole('region', { name: /^Runbook and rollback plan:/ })

async function openRunbookDrafts(page: Page, trainId: string) {
  await openPage(page, '/drafts')
  await expect(page.getByRole('heading', { level: 1, name: 'Drafted notes and messages' })).toBeVisible()
  // A label that wraps a select takes the options into its name, so the selects are found by what they offer.
  await page.locator('select', { has: page.locator('option[value="runbook"]') }).selectOption('runbook')
  await page.locator('select', { has: page.locator(`option[value="${trainId}"]`) }).selectOption(trainId)
}

test('with the AI module off the draft API answers 404 and the page is not found, while the rehearsal read still answers', async ({ page }) => {
  await signIn(page, 'runbook-drafts-off-rte@example.com', 'RTE')
  await setAi(page, false)
  await openPage(page, '/')
  await expect(entry(page)).toHaveCount(0)
  await page.goto('/drafts')
  await expect(page.getByRole('heading', { name: 'Page not found' })).toBeVisible()
  const statuses = await page.evaluate(async () => {
    const trains = await (await fetch('/api/v1/trains')).json() as { id: string }[]
    const post = await fetch('/api/v1/runbook-drafts', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ trainId: 'x' }) })
    const get = await fetch('/api/v1/runbook-drafts?trainId=x')
    const rehearsal = await fetch(`/api/v1/trains/${trains[0].id}/runbook/rehearsal`)
    return [post.status, get.status, rehearsal.status]
  })
  expect(statuses).toEqual([404, 404, 200])
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('a person reviews a runbook draft: label, steps without an undo path, flags in words, confirm, accept, apply, then it awaits rehearsal', async ({ page }) => {
      await signIn(page, `runbook-drafts-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      const { trainId, title } = await seedRelease(page, scheme)
      await openRunbookDrafts(page, trainId)
      await expect(page.getByRole('checkbox')).toHaveCount(0)   // rule 9
      await expect(page.getByRole('switch')).toHaveCount(0)
      await expect(page.getByRole('button', { name: 'Draft runbook with AI' })).toBeEnabled()
      await expect(draftsTable(page)).toBeVisible()
      await expect(draftsTable(page)).toContainText('Draft (AI)')
      await scan(page, `the runbook drafts list (${scheme})`)

      await draftsTable(page).locator('tbody tr', { hasText: 'Awaiting review' }).first().click()
      const p = panel(page)
      await expect(p).toBeVisible()
      await expect(p.getByText('AI-generated and advisory')).toBeVisible()
      await expect(p.getByText('Draft (AI)').first()).toBeVisible()
      await expect(p.getByText('5 steps, 2 flagged for review. 1 state-changing step has no usable undo path: D2.')).toBeVisible()
      await expect(p.getByRole('list', { name: 'Steps without an undo path' })).toContainText('D2')
      const steps = p.getByRole('table', { name: 'Plan steps' })
      await expect(steps).toContainText('No undo path')     // flags are words, not colour
      await expect(steps).toContainText('Unknown source')
      await expect(p.getByRole('button', { name: 'Apply to runbook' })).toHaveCount(0)   // nobody has accepted it
      await scan(page, `a runbook draft under review (${scheme})`)

      await p.getByRole('button', { name: 'Accept plan' }).click()
      const flags = page.getByRole('dialog', { name: 'Some steps are flagged' })
      await expect(flags).toBeVisible()
      await expect(flags).toContainText('D2')
      await scan(page, `the flags dialog (${scheme})`)
      await flags.getByRole('button', { name: 'I reviewed them: accept' }).click()
      await expect(p.getByText('Accepted', { exact: true }).first()).toBeVisible()
      await expect(p.getByText(/Checks at decision: 5 steps, 2 flagged/)).toBeVisible()
      await expect(p.getByText(/without an undo path: D2/)).toBeVisible()
      await expect(p.getByRole('button', { name: 'Accept plan' })).toHaveCount(0)

      await p.getByRole('button', { name: 'Apply to runbook' }).click()
      const apply = page.getByRole('dialog', { name: 'Add these steps to the runbook?' })
      await expect(apply).toContainText('Live run needs a completed Rehearsal run first')
      await scan(page, `the apply dialog (${scheme})`)
      await apply.getByRole('button', { name: 'Add steps to runbook' }).click()
      await expect(p.getByText('Applied to the runbook')).toBeVisible()
      await expect(p.getByRole('button', { name: 'Apply to runbook' })).toHaveCount(0)

      // the rehearsal panel and the release's Runbook panel say what is missing
      const rehearsal = page.getByRole('region', { name: 'Rehearsal', exact: true })
      await expect(rehearsal).toContainText('Reviewed, awaiting rehearsal')
      await expect(rehearsal).toContainText('Never')
      await expect(rehearsal).toContainText('A Live run is not allowed yet')
      await scan(page, `the rehearsal panel (${scheme})`)
      await page.goto(`/trains/${trainId}`)
      const rb = page.locator('section[aria-label=Runbook]')
      await expect(rb.getByTestId('rehearsal-line')).toContainText('Reviewed, awaiting rehearsal')
      await expect(rb.getByTestId('rehearsal-line')).toContainText('Never rehearsed')
      await expect(rb.getByTestId('rehearsal-line')).toContainText('no Rehearsal run has completed')
      await expect(rb.locator('tr', { hasText: 'Run the data migration' })).toBeVisible()
      void title
    })

    test('a rejection asks first and is final, and a rejected plan can never be applied', async ({ page }) => {
      await signIn(page, `runbook-drafts-reject-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      const { trainId } = await seedRelease(page, `reject-${scheme}`)
      await openRunbookDrafts(page, trainId)
      await draftsTable(page).locator('tbody tr', { hasText: 'Awaiting review' }).first().click()
      await panel(page).getByRole('button', { name: 'Reject plan' }).click()
      const dialog = page.getByRole('dialog', { name: 'Reject this plan?' })
      await expect(dialog).toBeVisible()
      await scan(page, `the reject dialog (${scheme})`)
      await dialog.getByRole('button', { name: 'Reject plan' }).click()
      await expect(panel(page).getByText('Rejected').first()).toBeVisible()
      await expect(panel(page).getByRole('button', { name: 'Apply to runbook' })).toHaveCount(0)
      await expect(panel(page).getByRole('button', { name: 'Accept plan' })).toHaveCount(0)
      const status = await page.evaluate(async id => {
        const list = await (await fetch(`/api/v1/runbook-drafts?trainId=${id}`)).json() as { id: string }[]
        const draft = await (await fetch(`/api/v1/runbook-drafts/${list[0].id}`)).json() as { version: number }
        const r = await fetch(`/api/v1/runbook-drafts/${list[0].id}:apply`, { method: 'POST', headers: { 'Content-Type': 'application/json', 'If-Match': String(draft.version) }, body: '{}' })
        return [r.status, ((await r.json()) as { guard: string }).guard]
      }, trainId)
      expect(status).toEqual([422, 'RunbookDraftNotAccepted'])
    })
  })
}

test('a request without a provider key is refused in words and nothing is drafted', async ({ page }) => {
  await signIn(page, 'runbook-drafts-nokey@example.com', 'RTE')
  await setAi(page, true)
  const { trainId } = await seedRelease(page, 'nokey')
  await openRunbookDrafts(page, trainId)
  await page.getByRole('button', { name: 'Draft runbook with AI' }).click()
  await expect(page.getByRole('alert').filter({ hasText: /key/i })).toBeVisible()   // the sync banner is also a role=alert, so pick the refusal by its words (REOS-231)
})

test('a Viewer can read runbook drafts but cannot ask for one', async ({ page }) => {
  await signIn(page, 'runbook-drafts-viewer-rte@example.com', 'RTE')
  await setAi(page, true)
  const { trainId } = await seedRelease(page, 'viewer')
  await page.goto('/')
  await page.getByRole('button', { name: /account and appearance/ }).click()
  await page.getByRole('button', { name: 'Sign out', exact: true }).click()
  await expect(page.locator('input[type=email]')).toBeVisible({ timeout: 30000 })   // the sign-out has finished before the next sign-in navigates
  await signIn(page, 'runbook-drafts-viewer2@example.com', 'Viewer')
  await openRunbookDrafts(page, trainId)
  await expect(page.getByRole('button', { name: 'Draft runbook with AI' })).toBeDisabled()
  await expect(page.getByText('You can read drafts but not ask for one')).toBeVisible()
  await draftsTable(page).locator('tbody tr').first().click()
  await expect(panel(page).getByRole('button', { name: 'Accept plan' })).toHaveCount(0)   // the dev-seeded draft was asked for by another person
})
