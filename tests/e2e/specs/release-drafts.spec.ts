import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { openPage, primaryNav, signIn, closeStrayContexts } from './support'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-188 (D58, D12): drafted release notes and stakeholder messages. With the AI module off there is no navigation entry, the page is Page not found and the API answers 404. With it on, a person reviews
// each sentence beside its cited source; flagged sentences say why in words and must be confirmed; the draft and the human edit stay on the audit trail; nothing is sent. The e2e server has no provider key, so
// asking for a draft is refused in words; the review is driven with the development-only /dev/drafts/seed, which records a draft exactly as the governed client does (the fake provider and the known-facts test set
// are proved in the API tests). The shared demo server must end with every module off: later specs assume it.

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
    await signIn(page, 'drafts-cleanup-rte@example.com', 'RTE')
    await setAi(page, false)
  } finally { await ctx.close() }
})

/** A draft for the first release, recorded as the signed-in person; returns its id. */
async function seedDraft(page: Page): Promise<string> {
  return page.evaluate(async () => {
    const trains = await (await fetch('/api/v1/trains')).json() as { id: string }[]
    const r = await fetch(`/api/v1/dev/drafts/seed?trainId=${trains[0].id}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' })
    if (!r.ok) throw new Error(`seed failed: ${r.status}`)
    return ((await r.json()) as { id: string }).id
  })
}

const entry = (page: Page) => primaryNav(page).getByRole('link', { name: 'Drafted notes and messages' })
const draftsTable = (page: Page) => page.getByRole('table', { name: 'Drafts' })
const panel = (page: Page) => page.getByRole('dialog').or(page.locator('aside[aria-label^="Release notes"]')).first()

async function openDrafts(page: Page) {
  await openPage(page, '/drafts')
  await expect(page.getByRole('heading', { level: 1, name: 'Drafted notes and messages' })).toBeVisible()
}

test('with the AI module off there is no entry, the page is not found and the API answers 404', async ({ page }) => {
  await signIn(page, 'drafts-off-rte@example.com', 'RTE')
  await setAi(page, false)
  await openPage(page, '/')
  await expect(entry(page)).toHaveCount(0)
  await page.goto('/drafts')
  await expect(page.getByRole('heading', { name: 'Page not found' })).toBeVisible()
  const statuses = await page.evaluate(async () => {
    const post = await fetch('/api/v1/drafts', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ trainId: 'x', kind: 'release-notes' }) })
    const get = await fetch('/api/v1/drafts?trainId=x')
    return [post.status, get.status]
  })
  expect(statuses).toEqual([404, 404])
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('the module on: the entry and page appear, a request without a provider key is refused in words, and the page is axe clean', async ({ page }) => {
      await signIn(page, `drafts-on-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      await openPage(page, '/')
      await expect(entry(page)).toBeVisible()
      await entry(page).click()
      await expect(page.getByRole('heading', { level: 1, name: 'Drafted notes and messages' })).toBeVisible()
      await expect(page).toHaveTitle('Drafted notes and messages · ReleaseOS')
      await expect(page.getByRole('checkbox')).toHaveCount(0)   // rule 9
      await expect(page.getByRole('switch')).toHaveCount(0)
      await scan(page, `/drafts (${scheme})`)
      await page.getByRole('button', { name: 'Draft with AI' }).click()
      await expect(page.getByRole('alert').filter({ hasText: /key/i })).toBeVisible()   // the refusal is in words; the sync banner is also a role=alert, so pick the refusal by its words (REOS-231)
      await scan(page, `/drafts refused (${scheme})`)
    })

    test('a person reviews flagged sentences beside their sources, must confirm them, and the draft and the edit stay on the AI trail', async ({ page }) => {
      await signIn(page, `drafts-review-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      await seedDraft(page)
      await openDrafts(page)
      await expect(draftsTable(page)).toBeVisible()
      await draftsTable(page).locator('tbody tr', { hasText: 'Awaiting review' }).first().click()
      const sentences = page.getByRole('list', { name: 'Draft sentences' })
      await expect(sentences).toBeVisible()
      await expect(sentences).toContainText('No source cited')            // flags are words, not colour
      await expect(sentences).toContainText('Unknown source')
      await expect(sentences).toContainText('All customers will see the change on Friday.')
      await expect(page.getByText(/2 flagged for review, 1 with no source cited/)).toBeVisible()
      await expect(page.getByRole('table', { name: 'Source records' })).toBeVisible()
      await scan(page, `a draft under review (${scheme})`)

      await page.getByRole('button', { name: 'Accept draft' }).click()
      const dialog = page.getByRole('dialog', { name: 'Some sentences are flagged' })
      await expect(dialog).toBeVisible()
      await expect(dialog).toContainText('All customers will see the change on Friday.')
      await scan(page, `the flags dialog (${scheme})`)
      await dialog.getByRole('button', { name: 'I reviewed them: accept' }).click()
      await expect(page.getByText('Accepted', { exact: true }).first()).toBeVisible()
      await expect(page.getByText(/Checks at decision: \d+ sentences, 2 flagged/)).toBeVisible()
      await expect(page.getByLabel('Approved text')).not.toContainText('[')   // citations are taken out of the text a person may use
      await expect(page.locator('p.mg-note', { hasText: 'The decision is final' })).toBeVisible()
      await expect(page.getByRole('button', { name: 'Accept draft' })).toHaveCount(0)
    })

    test('an edit is kept apart from the draft, and a rejection asks first', async ({ page }) => {
      await signIn(page, `drafts-edit-${scheme}@example.com`, 'RTE')
      await setAi(page, true)
      const id = await seedDraft(page)
      await openDrafts(page)
      await draftsTable(page).locator('tbody tr', { hasText: 'Awaiting review' }).first().click()
      await page.getByRole('button', { name: 'Edit and accept' }).click()
      const edit = page.getByRole('textbox', { name: 'Your edit' })
      const train = (await edit.inputValue()).match(/\[Train:[^\]]+\]/)![0]
      await edit.fill(`## Summary\n- The release is described by its release record. ${train}`)
      await page.getByRole('button', { name: 'Save edit and accept' }).click()   // a clean edit needs no confirmation
      await expect(page.getByLabel('Human edit')).toHaveValue(/described by its release record/)
      await expect(page.getByText('Edited and accepted').first()).toBeVisible()
      await expect(page.getByText('No sentence of the edit is flagged.')).toBeVisible()
      // the AI trail has the decision, and the Audit history carries both texts
      const rows = await page.evaluate(async actionId => (await (await fetch(`/api/v1/audit?entityType=AiAction&entityId=${actionId}`)).json()) as unknown, id)
      const text = JSON.stringify(rows)
      expect(text).toContain('All customers will see the change on Friday.')
      expect(text).toContain('Edited')

      const second = await seedDraft(page)
      expect(second).not.toBe(id)
      await openDrafts(page)
      await draftsTable(page).locator('tbody tr', { hasText: 'Awaiting review' }).first().click()
      await page.getByRole('button', { name: 'Reject draft' }).click()
      const dialog = page.getByRole('dialog', { name: 'Reject this draft?' })
      await expect(dialog).toBeVisible()
      await dialog.getByRole('button', { name: 'Reject draft' }).click()
      await expect(page.getByText('Rejected').first()).toBeVisible()
    })
  })
}

test('a Viewer can read drafts but cannot ask for one', async ({ page }) => {
  await signIn(page, 'drafts-viewer-rte@example.com', 'RTE')   // a Viewer cannot enable a module: an RTE does, then signs out
  await setAi(page, true)
  await page.goto('/')
  await page.getByRole('button', { name: /account and appearance/ }).click()
  await page.getByRole('button', { name: 'Sign out', exact: true }).click()
  await expect(page.locator('input[type=email]')).toBeVisible({ timeout: 30000 })   // the sign-out has finished before the next sign-in navigates
  await signIn(page, 'drafts-viewer2@example.com', 'Viewer')
  await openDrafts(page)
  await expect(page.getByRole('button', { name: 'Draft with AI' })).toBeDisabled()
  await expect(page.getByText('You can read drafts but not ask for one')).toBeVisible()
})
