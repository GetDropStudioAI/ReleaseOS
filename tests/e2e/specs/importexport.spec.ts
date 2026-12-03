import AxeBuilder from '@axe-core/playwright'
import { readFile } from 'node:fs/promises'
import { expect, test, type Page } from '@playwright/test'
import { pressTab, signIn } from './support'

// REOS-48/49: the Imports & exports screen. A file with one bad row shows row + column and cannot be committed; a good file commits; the export list serves CSV and XLSX.
const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  const detail = bad.map(v => `${v.id} (${v.impact}): ${v.help}\n   ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join('\n   ')}`).join('\n')
  expect(bad, `axe violations on ${where}:\n${detail}`).toEqual([])
}

// A year no other import in this server's life has used: the holidays calendar is shared by every test, and a random year collided on the WebKit macOS run 46304715678
// (the notice said "0 new, 2 updated" because the rows were already there). Seconds since the epoch, folded into 3000..9998: tests are seconds apart, and the wrap is about 2 hours.
const uniqueYear = () => 3000 + (Math.floor(Date.now() / 1000) % 6999)
const csv = (rows: string[][]) => Buffer.from(rows.map(r => r.join(',')).join('\r\n') + '\r\n')

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('a bad row shows its row and column and blocks the commit; a good file commits; every grid has CSV and XLSX', async ({ page }) => {
      await signIn(page, `importexport-${scheme}@example.com`, 'RTE')
      await page.locator('nav[aria-label=Primary] a', { hasText: 'Imports & exports' }).click()
      await expect(page).toHaveURL(/\/importexport$/)
      await expect(page.locator('h1')).toHaveText('Imports & exports')

      // days nobody else uses: the demo database is shared by every spec
      const year = uniqueYear()
      const day = (n: number) => `${year}-01-${String(n).padStart(2, '0')}`
      const stamp = `${scheme}-${Date.now()}`

      // choose the kind, then a file whose second row is not a date
      await page.locator('[role=group][aria-label="Import kind"] button', { hasText: /^Holidays$/ }).click()
      await expect(page.locator('[role=group][aria-label="Import kind"] button', { hasText: /^Holidays$/ })).toHaveAttribute('aria-pressed', 'true')
      await page.locator('input[type=file]').setInputFiles({ name: 'holidays-bad.csv', mimeType: 'text/csv', buffer: csv([['Day', 'Name'], [day(1), `Good ${stamp}`], ['not-a-date', 'Bad row']]) })

      const errors = page.locator('section[aria-label=Errors]')
      await expect(errors).toBeVisible()
      await expect(errors.locator('tbody tr')).toHaveCount(1)
      await expect(errors.locator('tbody tr').first().locator('td').nth(0)).toHaveText('2')          // the row
      await expect(errors.locator('tbody tr').first().locator('td').nth(1)).toHaveText('Day')        // the column
      await expect(errors.locator('tbody tr').first()).toContainText('yyyy-MM-dd')
      await expect(page.locator('.import-bar .counts')).toContainText('1 error')
      await expect(page.locator('.import-bar .counts')).toContainText('1 new')

      // the commit is off, with its reason in words
      const commit = page.getByRole('button', { name: /^Commit/ })
      await expect(commit).toBeDisabled()
      await expect(page.locator('#commit-why')).toContainText('Commit is off while the file has errors')
      await expect(page.locator('section[aria-label=Preview] tbody tr')).toHaveCount(2)
      await expect(page.locator('section[aria-label=Preview] tbody tr').nth(1)).toContainText('error')   // glyph plus word

      // no checkboxes, switches, or modals; mode is a pair of text buttons with aria-pressed
      await expect(page.locator('input[type=checkbox], [role=switch], [role=dialog]')).toHaveCount(0)
      const mode = page.locator('[role=group][aria-label="Import mode"]')
      await expect(mode.locator('button', { hasText: 'Upsert' })).toHaveAttribute('aria-pressed', 'true')
      await mode.locator('button', { hasText: 'Append' }).click()
      await expect(mode.locator('button', { hasText: 'Append' })).toHaveAttribute('aria-pressed', 'true')

      await scan(page, `imports with an error preview (${scheme})`)

      // nothing was written
      const before = await page.evaluate(async d => (await (await fetch('/api/v1/holidays')).json() as { day: string }[]).some(h => h.day === d), day(1))
      expect(before).toBe(false)

      // a good file: two new rows, commit them
      await page.locator('input[type=file]').setInputFiles({ name: 'holidays-good.csv', mimeType: 'text/csv', buffer: csv([['Day', 'Name'], [day(1), `Good ${stamp}`], [day(2), `Also good ${stamp}`]]) })
      await expect(page.locator('.import-bar .counts')).toContainText('2 new')
      await expect(page.locator('.import-bar .counts')).toContainText('0 errors')
      await expect(page.locator('section[aria-label=Errors]')).toHaveCount(0)
      const go = page.getByRole('button', { name: 'Commit 2 rows' })
      await expect(go).toBeEnabled()
      await go.click()
      await expect(page.locator('.os-notice', { hasText: 'Committed Holidays: 2 new' })).toBeVisible()
      await expect(page.getByTestId('announcer')).toContainText('Committed Holidays: 2 new')   // spoken through the app's one live region

      const names = await page.evaluate(async () => (await (await fetch('/api/v1/holidays')).json() as { day: string; name: string }[]).map(h => `${h.day} ${h.name}`))
      expect(names).toContain(`${day(1)} Good ${stamp}`)
      expect(names).toContain(`${day(2)} Also good ${stamp}`)

      // history shows it, with words beside the glyph
      const history = page.locator('section[aria-label="Recent imports"]')
      await expect(history.locator('tbody tr').first()).toContainText('Committed')
      await expect(history.locator('tbody tr').first()).toContainText('holidays-good.csv')

      // the same rows again in Append mode are errors: the keys exist now
      await page.locator('input[type=file]').setInputFiles({ name: 'holidays-again.csv', mimeType: 'text/csv', buffer: csv([['Day', 'Name'], [day(1), `Good ${stamp}`]]) })
      await expect(page.locator('section[aria-label=Errors] tbody tr').first()).toContainText('already exists')

      // exports: every grid has CSV and XLSX links, and they serve real files
      const links = page.locator('aside[aria-label=Exports] section[aria-label="Grid catalogue"] tbody tr')
      expect(await links.count()).toBeGreaterThanOrEqual(15)
      await expect(page.locator('aside[aria-label=Exports]').getByRole('button', { name: 'Export Users', exact: true })).toBeVisible()   // REOS-213: each grid's CSV and XLSX are entries of its Export menu
      const csvRes = await page.request.get('/api/v1/exports/holidays.csv')
      expect(csvRes.status()).toBe(200)
      expect(csvRes.headers()['content-disposition']).toContain('attachment')
      expect((await csvRes.text()).replace(/^﻿/, '')).toContain('Day,Name,#Version')
      const xlsxRes = await page.request.get('/api/v1/exports/holidays.xlsx')
      expect(xlsxRes.status()).toBe(200)
      expect((await xlsxRes.body()).subarray(0, 2).toString()).toBe('PK')

      await scan(page, `imports and exports with history and the export list (${scheme})`)
    })

    test('the preview marks each row with a symbol and a word, and a changed cell shows its old and new value', async ({ page }) => {
      await signIn(page, `importexport-diff-${scheme}@example.com`, 'RTE')
      await page.locator('nav[aria-label=Primary] a', { hasText: 'Imports & exports' }).click()
      const year = uniqueYear()
      const day = (n: number) => `${year}-02-${String(n).padStart(2, '0')}`
      const stamp = `${scheme}-${Date.now()}`
      await page.locator('[role=group][aria-label="Import kind"] button', { hasText: /^Holidays$/ }).click()
      await page.locator('input[type=file]').setInputFiles({ name: 'seed.csv', mimeType: 'text/csv', buffer: csv([['Day', 'Name'], [day(1), `Old ${stamp}`], [day(2), `Same ${stamp}`]]) })
      await page.getByRole('button', { name: 'Commit 2 rows' }).click()
      await expect(page.locator('.os-notice', { hasText: 'Committed Holidays: 2 new' })).toBeVisible()

      await page.locator('input[type=file]').setInputFiles({ name: 'diff.csv', mimeType: 'text/csv', buffer: csv([['Day', 'Name'], [day(1), `New ${stamp}`], [day(2), `Same ${stamp}`], [day(3), `Added ${stamp}`]]) })
      const rows = page.locator('section[aria-label=Preview] tbody tr')
      await expect(rows).toHaveCount(3)
      await expect(rows.nth(0)).toContainText('~ updated')
      await expect(rows.nth(0).locator('del')).toContainText(`Old ${stamp}`)
      await expect(rows.nth(0).locator('ins')).toContainText(`New ${stamp}`)
      await expect(rows.nth(1)).toContainText('= unchanged')
      await expect(rows.nth(2)).toContainText('+ new')
      await scan(page, `imports with diff markers (${scheme})`)
    })

    test('the import can be driven from the keyboard', async ({ page }) => {
      await signIn(page, `importexport-keys-${scheme}@example.com`, 'RTE')
      await page.locator('nav[aria-label=Primary] a', { hasText: 'Imports & exports' }).click()
      const holidays = page.locator('[role=group][aria-label="Import kind"] button', { hasText: /^Holidays$/ })
      await holidays.focus()
      await page.keyboard.press('Enter')
      await expect(holidays).toHaveAttribute('aria-pressed', 'true')
      const chooser = page.getByRole('button', { name: 'Choose CSV file…' })
      for (let i = 0; i < 20 && !(await chooser.evaluate(el => el === document.activeElement)); i++) await pressTab(page)
      await expect(chooser).toBeFocused()
    })

    test('the grid catalogue downloads real CSV and XLSX files, and the recent export jobs are listed', async ({ page }) => {
      await signIn(page, `importexport-files-${scheme}@example.com`, 'RTE')
      await page.locator('nav[aria-label=Primary] a', { hasText: 'Imports & exports' }).click()
      const catalogue = page.locator('section[aria-label="Grid catalogue"]')
      await catalogue.getByRole('button', { name: 'Export Users', exact: true }).click()
      const [csvDl] = await Promise.all([page.waitForEvent('download'), page.getByRole('menuitem', { name: 'CSV', exact: true }).click()])
      expect(csvDl.suggestedFilename()).toMatch(/users.*\.csv$/i)
      expect((await readFile(await csvDl.path())).toString().replace(/^﻿/, '')).toContain('#Version')
      await catalogue.getByRole('button', { name: 'Export Users', exact: true }).click()
      const [xlsxDl] = await Promise.all([page.waitForEvent('download'), page.getByRole('menuitem', { name: 'XLSX', exact: true }).click()])
      expect(xlsxDl.suggestedFilename()).toMatch(/users.*\.xlsx$/i)
      expect((await readFile(await xlsxDl.path())).subarray(0, 2).toString()).toBe('PK')

      const jobs = page.locator('section[aria-label="Recent export jobs"]')
      await expect(jobs).toBeVisible()
      await expect(jobs.locator('table')).toBeVisible()   // rows, or the empty line when no document has been generated yet
      await scan(page, `export catalogue and recent export jobs (${scheme})`)
    })

    test('a viewer sees the export list but no import controls', async ({ page }) => {
      await signIn(page, `importexport-viewer-${scheme}@example.com`, 'Viewer')
      await page.locator('nav[aria-label=Primary] a', { hasText: 'Imports & exports' }).click()
      await expect(page.locator('h1')).toHaveText('Imports & exports')
      await expect(page.locator('[role=group][aria-label="Import kind"]')).toHaveCount(0)
      await expect(page.locator('aside[aria-label=Exports]').getByRole('button', { name: 'Export Trains', exact: true })).toBeVisible()
      await expect(page.locator('aside[aria-label=Exports]').getByRole('button', { name: 'Export Audit log', exact: true })).toHaveCount(0)   // AuditRead only
      await scan(page, `imports and exports as a viewer (${scheme})`)
    })
  })
}
