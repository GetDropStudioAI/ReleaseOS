import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { openPage, primaryNav, signIn, trainByTitle } from './support'

// REOS-212: Runtime settings. An administrator (RTE or Release Manager) sets the PDF licence and the AI credential from the app, no config file, no restart. Admin only: everyone else gets 403 and no screen.
//  * The licence has NO default. With no licence set, an export is refused and says where to go (a link for an administrator); the screen offers three tiers in plain words, a link to QuestPDF's terms and a
//    confirmation dialog that says the person checked eligibility. When the deployment sets Pdf:QuestPdfLicense (CI does: Evaluation) that value wins and the screen is read-only, which is asserted instead.
//  * The AI key is write-only: after saving, the screen shows that one is saved, never the value; it can be replaced, tested and cleared (after a confirmation). The test connection is made against the built-in
//    test provider, which a Development host offers, so no network call leaves the run.
// The e2e database is shared and thrown away at the end of the run; the licence an unlicensed run chooses stays chosen for the rest of it (the specs that need no licence ran before this one), so the second
// theme's run only checks what the first chose.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000
const KEY = `e2e-not-a-real-key-${stamp}`

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

const heading = (page: Page) => page.getByRole('heading', { level: 1, name: 'Runtime settings' })
const pdfPanel = (page: Page) => page.getByRole('region', { name: 'PDF licence' })
const aiPanel = (page: Page) => page.getByRole('region', { name: 'AI credentials' })

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('an administrator picks the licence (or sees the deployment\'s), saves, tests and clears the AI key, and the key is never shown', async ({ page }) => {
      await signIn(page, `rs-rte-${scheme}-${stamp}@example.com`, 'RTE')

      // From the sidebar, under Teams & settings.
      await expect(primaryNav(page).getByRole('link', { name: 'Teams & settings' })).toBeVisible()
      await primaryNav(page).getByRole('link', { name: 'Runtime settings' }).click()
      await expect(heading(page)).toBeVisible()
      await expect(page).toHaveTitle('Runtime settings · ReleaseOS')
      await expect(page).toHaveURL(/\/runtime-settings$/)
      await expect(page.getByRole('navigation', { name: 'Breadcrumb' })).toContainText('Runtime settings')
      const pdf = pdfPanel(page)
      await expect(pdf.locator('.os-chip')).toBeVisible()   // the state is a dot and words
      const state = (await pdf.locator('.os-chip').first().textContent()) ?? ''

      if (state.includes('Set by the deployment')) {
        // Deployment configuration wins: read-only, and said so.
        await expect(pdf.getByText('That value wins, so it is read-only here.')).toBeVisible()
        await expect(pdf.getByRole('combobox')).toHaveCount(0)
        await expect(pdf.getByRole('button', { name: /Save licence/ })).toHaveCount(0)
      } else if (!state.includes('Not chosen')) {
        // The other theme's run already chose a tier on this shared database: the screen shows it, who confirmed and when, and nothing to re-confirm.
        await expect(pdf.locator('.os-chip')).toHaveText('Community chosen')
        await expect(pdf.getByText('Confirmed by')).toBeVisible()
        await scan(page, `runtime settings, licence chosen (${scheme})`)
      } else {
        // 1. Nothing chosen: an export is refused with a pointer for an administrator.
        await expect(pdf.locator('.os-chip')).toHaveText('Not chosen')
        const t = await trainByTitle(page, 'Reporting')
        await page.goto(`/trains/${t.id}`)
        await page.locator('[aria-label="Release actions"] button:text-is("Export")').click()
        const exports = page.locator('section[aria-label="Exports"]')
        await exports.locator('button:text-is("Generate release report")').click()
        const alert = exports.locator('[role=alert]')
        await expect(alert).toContainText('The QuestPDF licence is not configured')
        await alert.getByRole('link', { name: 'Open Runtime settings' }).click()
        await expect(heading(page)).toBeVisible()
        await expect(page).toHaveURL(/\/runtime-settings$/)

        // 2. The three tiers in words, the terms, no default, no checkbox or switch.
        await expect(pdf.getByText('PDF exports are refused until a licence is chosen')).toBeVisible()
        for (const tier of ['Community', 'Professional', 'Enterprise']) await expect(pdf.getByRole('term').filter({ hasText: tier })).toBeVisible()
        await expect(pdf.getByRole('link', { name: /QuestPDF's licence terms/ })).toHaveAttribute('href', 'https://www.questpdf.com/license/')
        const tier = pdf.getByRole('combobox', { name: /Licence tier/ })
        await expect(tier).toHaveValue('')
        await expect(tier.locator('option')).toHaveText(['Choose a licence tier…', 'Community', 'Professional', 'Enterprise'])
        const save = pdf.getByRole('button', { name: 'Save licence…' })
        await expect(save).toBeDisabled()
        await tier.selectOption('Community')
        await expect(save).toBeEnabled()
        await scan(page, `runtime settings, licence not chosen (${scheme})`)

        // 3. A confirmation says the person checked eligibility. Cancel changes nothing.
        await save.click()
        const dialog = page.getByRole('dialog', { name: 'Save the Community licence?' })
        await expect(dialog).toContainText('I have checked that my organisation is eligible for this licence tier')
        await expect(dialog).toContainText('audit history')
        await scan(page, `licence confirmation dialog (${scheme})`)
        await dialog.getByRole('button', { name: 'Cancel' }).click()
        await expect(dialog).toBeHidden()
        await expect(pdf.locator('.os-chip')).toHaveText('Not chosen')
        await save.click()
        await dialog.getByRole('button', { name: 'Confirm and save licence' }).click()
        await expect(pdf.locator('.os-chip')).toHaveText('Community chosen')
        await expect(pdf.getByText(`rs-rte-${scheme}-${stamp}`)).toBeVisible()   // who confirmed, by name
        await expect(pdf.getByText('Confirmed on').locator('..')).toContainText('UTC')   // when, in UTC with the person's own time

        // 4. The same export is accepted now, with no restart.
        await page.goto(`/trains/${t.id}`)
        await page.locator('[aria-label="Release actions"] button:text-is("Export")').click()
        await exports.locator('button:text-is("Generate release report")').click()
        await expect(exports.locator('tr', { hasText: 'Release report' }).first()).toContainText(/Queued|Running|Done/)
        await page.goto('/runtime-settings')
        await expect(heading(page)).toBeVisible()
      }

      // AI credentials: the key is write-only.
      const ai = aiPanel(page)
      await expect(ai.getByText('None saved')).toBeVisible()
      await expect(ai.getByRole('combobox', { name: /Provider/ })).toBeVisible()
      const keyField = ai.getByLabel('API key')
      await expect(keyField).toHaveAttribute('type', 'password')
      await expect(page.locator('input[type=checkbox], [role=switch]')).toHaveCount(0)
      await keyField.fill(KEY)
      await ai.getByRole('button', { name: 'Save key' }).click()
      await expect(ai.getByText('Saved. It is never shown again.')).toBeVisible()
      await expect(ai.locator('.os-chip').first()).toHaveText('A key is saved')
      await expect(ai.getByLabel('New API key')).toHaveValue('')   // the field is emptied, the value is not on the page anywhere
      expect(await page.content()).not.toContain(KEY)
      await expect(ai.getByText('Last changed by')).toBeVisible()
      await expect(ai.getByText('Last changed on').locator('..')).toContainText('UTC')
      await scan(page, `runtime settings with a key saved (${scheme})`)
      await page.reload()
      await expect(ai.getByText('Saved. It is never shown again.')).toBeVisible()
      expect(await page.content()).not.toContain(KEY)

      // The provider choice applies at once; the built-in test provider makes the connection test answer without a network.
      const provider = ai.getByRole('combobox', { name: /Provider/ })
      await provider.selectOption('fake')
      await ai.getByRole('button', { name: 'Save provider' }).click()
      await expect(ai.getByText('This provider needs no key.')).toBeVisible()
      await ai.getByRole('button', { name: 'Test connection' }).click()
      await expect(ai.getByRole('status').filter({ hasText: 'Works' })).toBeVisible()
      await expect(ai.getByRole('status')).toContainText('needs no key')
      await provider.selectOption('anthropic')
      await ai.getByRole('button', { name: 'Save provider' }).click()
      await expect(ai.getByText('Saved. It is never shown again.')).toBeVisible()

      // Clearing asks first.
      await ai.getByRole('button', { name: 'Clear key…' }).click()
      const clear = page.getByRole('dialog', { name: 'Clear the AI key?' })
      await expect(clear).toBeVisible()
      await clear.getByRole('button', { name: 'Cancel' }).click()
      await expect(ai.getByText('Saved. It is never shown again.')).toBeVisible()
      await ai.getByRole('button', { name: 'Clear key…' }).click()
      await clear.getByRole('button', { name: 'Clear key' }).click()
      await expect(ai.getByText('None saved')).toBeVisible()
      await ai.getByRole('button', { name: 'Test connection' }).click()
      await expect(ai.getByRole('status').filter({ hasText: 'No key' })).toBeVisible()
      await scan(page, `runtime settings, key cleared and tested (${scheme})`)
    })
  })
}

test('anyone but an administrator gets 403 from the API and no Runtime settings screen', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/runtime-settings')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `rs-gov-${stamp}@example.com`, 'GovernanceOfficer')
  await expect(primaryNav(page).getByRole('link', { name: 'Runtime settings' })).toHaveCount(0)
  await expect(primaryNav(page).getByRole('link', { name: 'Teams & settings' })).toHaveCount(0)
  await openPage(page, '/runtime-settings')
  await expect(page.getByRole('heading', { level: 1, name: 'Runtime settings' })).toBeVisible()
  await expect(page.getByText(/Release Train Engineers and Release Managers/).first()).toBeVisible()   // the no-permission page says who can
  await expect(page.getByRole('region', { name: 'PDF licence' })).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'AI credentials' })).toHaveCount(0)
  expect(calls).toEqual([])   // the screen asked for nothing
  for (const [method, url] of [['get', '/api/v1/runtime-settings'], ['put', '/api/v1/runtime-settings/pdf-licence'], ['put', '/api/v1/runtime-settings/ai-key'], ['delete', '/api/v1/runtime-settings/ai-key'], ['post', '/api/v1/runtime-settings/ai-key:test']] as const) {
    const r = await page.request.fetch(url, { method, data: method === 'put' ? { tier: 'Community', confirmedEligibility: true, key: 'x' } : undefined })
    expect(r.status(), `${method} ${url}`).toBe(403)
  }
})
