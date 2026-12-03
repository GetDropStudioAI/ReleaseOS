import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { openPage, primaryNav, signIn } from './support'

// REOS-218: the Data quality panel. Read-only except mutes. An administrator sees the panel on the Overview and the full screen (findings under their rule, a plain-words explanation, the threshold, who can fix
// it, a link to the row), mutes one finding with a written reason from the keyboard, sees it counted under Muted, and ends the mute. A Viewer reads the screen and sees no mute button and no connector rule.
// The spec adds one catalogue service with no owner team, so there is always at least one finding to work with whatever the demo data holds.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

const heading = (page: Page) => page.getByRole('heading', { level: 1, name: 'Data quality' })
const metric = (page: Page, label: string) => page.getByRole('group', { name: label, exact: true })

async function addOrphanService(page: Page, key: string) {
  const status = await page.evaluate(async k => (await fetch('/api/v1/services', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ serviceKey: k, name: `Orphan ${k}` }) })).status, key)
  expect(status).toBe(200)
}

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('an administrator reads the panel and the screen, mutes a finding from the keyboard, sees it counted, and ends the mute', async ({ page }) => {
      await signIn(page, `dq-rte-${scheme}-${stamp}@example.com`, 'RTE')
      await addOrphanService(page, `dq-${scheme}-${stamp}`)

      // The Overview panel: counts as words in chips, and a way in
      await primaryNav(page).getByRole('link', { name: 'Overview' }).click()
      await expect(page.getByRole('heading', { level: 1, name: 'Overview' })).toBeVisible()
      await expect(page.getByRole('heading', { level: 2, name: 'Data quality' })).toBeVisible()
      await expect(page.getByText(/^Worth a look: \d+$/).first()).toBeVisible()
      await page.getByRole('button', { name: 'Open data quality' }).click()
      await expect(heading(page)).toBeVisible()
      await expect(page).toHaveURL(/\/data-quality$/)
      await expect(page).toHaveTitle('Data quality · ReleaseOS')

      // The navigation badge counts what needs action, in words for a screen reader, for a person who may act
      const summary = await page.evaluate(async () => (await fetch('/api/v1/data-quality/summary')).json() as Promise<{ needsAction: number }>)
      const link = primaryNav(page).getByRole('link', { name: /^Data quality/ })
      if (summary.needsAction > 0) await expect(link).toHaveAccessibleName(new RegExp(`^Data quality ${summary.needsAction} ${summary.needsAction === 1 ? 'finding needs' : 'findings need'} action$`))   // the badge's own label, said once

      // Findings sit under their rule with its explanation, threshold and who can fix it; the row is a link
      const ownerless = page.getByRole('region', { name: 'Catalogue service without an owner' })
      await expect(ownerless).toBeVisible()
      await expect(ownerless.getByText('Nobody is named as owning this service')).toBeVisible()
      await expect(ownerless.getByText(/^Rule: Active catalogue service with no owner team/)).toBeVisible()
      await expect(ownerless.getByRole('link', { name: new RegExp(`Orphan dq-${scheme}-${stamp}`) })).toHaveAttribute('href', '/services')
      await expect(ownerless.locator('.os-chip')).toHaveText('Worth a look')   // severity is a word on a chip
      await scan(page, `data quality findings (${scheme})`)

      // The shared Export menu offers the file
      await page.getByRole('button', { name: 'Export data quality findings' }).click()
      await expect(page.getByRole('menuitem', { name: /^CSV/ }).first()).toBeVisible()
      await expect(page.getByRole('menuitem', { name: 'PDF' })).toBeVisible()
      await expect(page.getByRole('menuitem', { name: /^HTML/ })).toBeVisible()
      const download = page.waitForEvent('download')
      await page.getByRole('menuitem', { name: /^CSV: Findings/ }).click()
      expect((await download).suggestedFilename()).toContain('data-quality')

      // Mute from the keyboard: Mute… opens a form that starts on the reason; a short reason is refused in words
      const mutedBefore = Number((await metric(page, 'Muted').locator('.os-metric-value').textContent()) ?? '0')
      const muteButton = ownerless.getByRole('button', { name: new RegExp(`^Mute: Orphan dq-${scheme}-${stamp}`) })
      await muteButton.focus()
      await page.keyboard.press('Enter')
      const reason = page.getByLabel('Reason')
      await expect(reason).toBeFocused()
      await page.keyboard.type('short')
      await page.keyboard.press('Enter')
      await expect(page.getByRole('alert').filter({ hasText: 'at least 10 characters' })).toBeVisible()
      await page.keyboard.type(' and then a proper reason')
      await scan(page, `data quality mute form (${scheme})`)
      await page.keyboard.press('Enter')
      await expect(metric(page, 'Muted').locator('.os-metric-value')).toHaveText(String(mutedBefore + 1))
      await expect(page.getByRole('region', { name: 'Catalogue service without an owner' }).getByRole('link', { name: new RegExp(`Orphan dq-${scheme}-${stamp}`) })).toHaveCount(0)   // off the list, still counted

      // Muted tab: the reason and the end date are shown, and the mute can be ended
      await page.getByRole('tab', { name: /^Muted/ }).click()
      const row = page.getByRole('row', { name: new RegExp(`Orphan dq-${scheme}-${stamp}`) })
      await expect(row).toContainText('short and then a proper reason')
      await scan(page, `data quality muted tab (${scheme})`)
      await row.getByRole('button', { name: /^End mute/ }).click()
      await expect(metric(page, 'Muted').locator('.os-metric-value')).toHaveText(String(mutedBefore))
      await page.getByRole('tab', { name: /^Findings/ }).click()
      await expect(page.getByRole('region', { name: 'Catalogue service without an owner' }).getByRole('link', { name: new RegExp(`Orphan dq-${scheme}-${stamp}`) })).toBeVisible()

      // Rules tab: every rule with its threshold
      await page.getByRole('tab', { name: /^Rules/ }).click()
      await expect(page.getByRole('table', { name: 'Rules' })).toContainText('Release past its target date and not closed')
      await expect(page.getByRole('table', { name: 'Rules' })).toContainText('Last successful sync older than')
      await scan(page, `data quality rules tab (${scheme})`)
    })

    test('a Viewer reads the screen but cannot mute and sees no connector rule or badge', async ({ page }) => {
      await signIn(page, `dq-viewer-${scheme}-${stamp}@example.com`, 'Viewer')
      await expect(primaryNav(page).getByRole('link', { name: /^Data quality$/ })).toBeVisible()   // no count: the badge is for people who may act
      await openPage(page, '/data-quality')
      await expect(heading(page)).toBeVisible()
      await expect(page.getByRole('button', { name: /^Mute/ })).toHaveCount(0)
      await page.getByRole('tab', { name: /^Rules/ }).click()
      await expect(page.getByRole('table', { name: 'Rules' })).not.toContainText('Connector not synced recently')
      await scan(page, `data quality as a viewer (${scheme})`)
    })
  })
}

test('the navigation badge says its count once, in words, for a person who may act', async ({ page }) => {
  // The demo data has nothing that needs action, so the answer is replaced to prove the wording (a recorded answer, no write).
  await page.route('**/api/v1/data-quality/summary', route => route.fulfill({ json: { asOf: '2026-12-03T12:00:00Z', needsAction: 3, worthALook: 1, muted: 0, notEvaluated: 0 } }))
  await signIn(page, `dq-badge-${stamp}@example.com`, 'RTE')
  await expect(primaryNav(page).getByRole('link', { name: /^Data quality/ })).toHaveAccessibleName('Data quality 3 findings need action')
  await page.route('**/api/v1/data-quality/summary', route => route.fulfill({ json: { asOf: '2026-12-03T12:00:00Z', needsAction: 1, worthALook: 0, muted: 0, notEvaluated: 0 } }))
  await page.reload()
  await expect(primaryNav(page).getByRole('link', { name: /^Data quality/ })).toHaveAccessibleName('Data quality 1 finding needs action')
})
