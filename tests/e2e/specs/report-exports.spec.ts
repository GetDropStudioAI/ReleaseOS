import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Download, type Page } from '@playwright/test'
import { mkdtempSync, readFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { openPage, signIn, closeStrayContexts } from './support'
import { sqliteOnly } from '../db-provider'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-213: any report a person can see, they can take away by hand in CSV, PDF or one standalone HTML file, from one Export menu. The CSV holds the rows on screen, the HTML opens with no
// network and passes axe, the PDF carries the same totals (or says in words that the licence is not set), a Viewer exports only what they can read, and a module that is off has no menu.
// The shared demo database must end with the CAB module off.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const licensed = !!process.env.Pdf__QuestPdfLicense

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

async function api(page: Page, method: string, url: string, body?: unknown, ifMatch?: number) {
  return page.evaluate(async ([m, u, b, v]) => {
    const headers: Record<string, string> = {}
    if (b !== undefined) headers['Content-Type'] = 'application/json'
    if (v !== undefined) headers['If-Match'] = `"${v}"`
    const r = await fetch(u as string, { method: m as string, headers, body: b === undefined ? undefined : JSON.stringify(b) })
    const text = await r.text()
    let json: unknown = null
    try { json = JSON.parse(text) } catch { json = text }
    return { status: r.status, json: json as any }
  }, [method, url, body, ifMatch] as const)
}

async function setModule(page: Page, on: boolean) {
  const list = (await api(page, 'GET', '/api/v1/modules')).json as { key: string; enabled: boolean; version: number }[]
  const cab = list.find(m => m.key === 'cab')!
  if (cab.enabled !== on) expect((await api(page, 'POST', `/api/v1/modules/cab:${on ? 'enable' : 'disable'}`, {}, cab.version)).status).toBeLessThan(300)
}

test.afterEach(async ({ browser }) => {
  const ctx = await browser.newContext()
  try {
    const page = await ctx.newPage()
    await signIn(page, 'rx-cleanup-rte@example.com', 'RTE')
    await setModule(page, false)
  } finally { await ctx.close() }
})

const menuButton = (page: Page, what: string) => page.getByRole('button', { name: `Export ${what}`, exact: true })
const menuItem = (page: Page, name: string | RegExp) => page.getByRole('menuitem', { name, exact: typeof name === 'string' })

/** Opens the menu and chooses one entry; resolves with the download it starts. */
async function chooseDownload(page: Page, what: string, item: string | RegExp): Promise<Download> {
  await menuButton(page, what).click()
  const [d] = await Promise.all([page.waitForEvent('download'), menuItem(page, item).click()])
  return d
}

const read = async (d: Download) => readFileSync((await d.path())!)

/** The CSV as rows of cells (RFC 4180), BOM removed. */
function parseCsv(buf: Buffer): string[][] {
  const text = buf.toString('utf8').replace(/^﻿/, '')
  const rows: string[][] = []; let row: string[] = [], cell = '', q = false
  for (let i = 0; i < text.length; i++) {
    const c = text[i]
    if (q) { if (c === '"' && text[i + 1] === '"') { cell += '"'; i++ } else if (c === '"') q = false; else cell += c }
    else if (c === '"') q = true
    else if (c === ',') { row.push(cell); cell = '' }
    else if (c === '\n') { row.push(cell); rows.push(row); row = []; cell = '' }
    else if (c !== '\r') cell += c
  }
  if (cell || row.length) { row.push(cell); rows.push(row) }
  return rows
}

const rowsOf = (page: Page, name: string) => page.getByRole('table', { name }).locator('tbody tr:not(:has(.os-table-empty))')

test('Gate board: the CSV holds the rows on screen with the filters applied; the HTML opens with no network and passes axe in light and dark; the PDF downloads or says the licence is missing', async ({ page, browser }) => {
  await signIn(page, 'rx-gates-rte@example.com', 'RTE')
  await openPage(page, '/gates')
  await expect(page.getByRole('heading', { name: 'Gate board', level: 1 })).toBeVisible()
  await expect(rowsOf(page, 'Gates across releases').first()).toBeVisible()
  const total = await rowsOf(page, 'Gates across releases').count()
  expect(total).toBeGreaterThan(0)

  // the menu: CSV, PDF, HTML; opens with the keyboard, arrows move, Escape closes and returns focus
  const button = menuButton(page, 'the gate board')
  await button.focus(); await page.keyboard.press('ArrowDown')
  await expect(page.getByRole('menu', { name: 'Export the gate board' })).toBeVisible()
  await expect(menuItem(page, 'CSV')).toBeFocused()
  await page.keyboard.press('ArrowDown'); await expect(menuItem(page, 'PDF')).toBeFocused()
  await page.keyboard.press('End'); await expect(menuItem(page, /^HTML/)).toBeFocused()
  await scan(page, 'the Gate board with the Export menu open')
  await page.keyboard.press('Escape')
  await expect(page.getByRole('menu')).toHaveCount(0)
  await expect(button).toBeFocused()

  // CSV: every row on screen, UTF-8 BOM, header row, UTC label
  const csv = await chooseDownload(page, 'the gate board', 'CSV')
  expect(csv.suggestedFilename()).toMatch(/^gates-\d{8}-\d{6}\.csv$/)
  const buf = await read(csv)
  expect([...buf.subarray(0, 3)]).toEqual([0xef, 0xbb, 0xbf])
  const rows = parseCsv(buf)
  expect(rows[0]).toContain('Due (UTC day)')
  expect(rows.length - 1).toBe(total)

  // a filter on screen is a filter in the file
  await page.getByRole('combobox', { name: 'Overdue' }).selectOption('only')
  await expect(page.getByRole('heading', { name: 'Gate board', level: 1 })).toBeVisible()
  await expect.poll(() => rowsOf(page, 'Gates across releases').count()).toBeLessThanOrEqual(total)
  const shown = await rowsOf(page, 'Gates across releases').count()
  const emptyShown = await page.locator('.os-table-empty').count()
  const filtered = parseCsv(await read(await chooseDownload(page, 'the gate board', 'CSV')))
  expect(filtered.length - 1).toBe(emptyShown ? 0 : shown)

  // HTML: one standalone file; opened from disk with every request blocked (filters back to all, so there are rows to check)
  await page.getByRole('combobox', { name: 'Overdue' }).selectOption('')
  await expect(rowsOf(page, 'Gates across releases').first()).toBeVisible()
  const html = await chooseDownload(page, 'the gate board', /^HTML/)
  expect(html.suggestedFilename()).toMatch(/^gates-\d{8}-\d{6}\.html$/)
  const file = join(mkdtempSync(join(tmpdir(), 'reos-report-')), html.suggestedFilename())   // the download's own temp file has no extension, so the browser would show it as text
  await html.saveAs(file)
  const text = readFileSync(file, 'utf8')
  expect(text).not.toMatch(/<script|<link|<img|@import|url\(|src=|href=/i)
  const ctx = await browser.newContext({ colorScheme: 'light' })
  try {
    const p2 = await ctx.newPage()
    const seen: string[] = []
    await ctx.route(u => u.protocol !== 'file:', r => { seen.push(r.request().url()); return r.abort() })   // no network at all: anything the file asked for would be refused and listed
    p2.on('request', r => { if (!r.url().startsWith('file:')) seen.push(r.url()) })
    const errors: string[] = []
    p2.on('console', m => { if (m.type() === 'error') errors.push(m.text()) })
    await p2.goto(`file://${file}`)
    await expect(p2.getByRole('heading', { level: 1, name: 'Gate board' })).toBeVisible()
    await expect(p2.getByRole('table').first()).toBeVisible()
    await expect(p2.locator('svg[role="img"]').first()).toBeVisible()
    await scan(p2, 'the standalone HTML report (light)')
    await p2.emulateMedia({ colorScheme: 'dark' })
    await scan(p2, 'the standalone HTML report (dark)')
    await p2.emulateMedia({ media: 'print' })
    await expect(p2.getByRole('heading', { level: 1 })).toBeVisible()   // prints cleanly: the print stylesheet keeps the content
    expect(seen.filter(u => !u.startsWith('file:'))).toEqual([])
    expect(errors).toEqual([])
  } finally { await ctx.close() }

  // PDF
  await menuButton(page, 'the gate board').click()
  if (licensed) {
    const [d] = await Promise.all([page.waitForEvent('download'), menuItem(page, 'PDF').click()])
    expect((await read(d)).subarray(0, 4).toString('ascii')).toBe('%PDF')
  } else {
    await menuItem(page, 'PDF').click()
    await expect(page.getByRole('alert').filter({ hasText: 'PDF export failed' })).toContainText('Pdf:QuestPdfLicense')   // the existing readable licence problem, in words
    await scan(page, 'the Gate board with the licence message')
  }
})

test('every report screen has the Export menu: it opens with the keyboard, offers CSV, PDF and HTML, and is axe clean', async ({ page }) => {
  sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the Analytics screen and its Export menu)')   // REOS-227
  await signIn(page, 'rx-menus-rte@example.com', 'RTE')
  const trainId = (await api(page, 'GET', '/api/v1/trains')).json[0].id as string
  const screens: [string, string, string][] = [
    ['/calendar', 'the portfolio', 'Release portfolio'],
    [`/trains/${trainId}`, 'the release summary', ''],
    ['/analytics', 'the Operations analytics', 'Analytics'],
    ['/analytics?view=vp', 'the VP analytics', 'Analytics'],
    ['/analytics?view=director', 'the Director analytics', 'Analytics'],
    ['/approvals', 'the approval queue', 'Approvals'],
    ['/deployments', 'the deployments', 'Deployments'],
  ]
  for (const [url, what] of screens) {
    await openPage(page, url)
    const b = menuButton(page, what)
    await expect(b, `${url}: the Export menu`).toBeVisible()
    await b.focus(); await page.keyboard.press('Enter')
    await expect(page.getByRole('menu', { name: `Export ${what}` }), url).toBeVisible()
    await expect(page.getByRole('menuitem', { name: /CSV/ }).first(), url).toBeFocused()
    await expect(page.getByRole('menuitem', { name: 'PDF', exact: true }), url).toBeVisible()
    await expect(page.getByRole('menuitem', { name: /^HTML/ }), url).toBeVisible()
    await scan(page, `${url} with the Export menu open`)
    await page.keyboard.press('Escape')
    await expect(b).toBeFocused()
  }
  // the release page's Milestones panel has its own menu
  await openPage(page, `/trains/${trainId}`)
  await expect(menuButton(page, 'the milestones')).toBeVisible()
})

test('Analytics: a tab exports its metrics as CSV per metric, and the legacy workbook and portfolio PDF sit under the same menu', async ({ page }) => {
  sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the Analytics screen and its Export menu)')   // REOS-227
  await signIn(page, 'rx-analytics-rte@example.com', 'RTE')
  await openPage(page, '/analytics')
  await expect(page.getByRole('heading', { name: 'Analytics', level: 1 })).toBeVisible()
  await menuButton(page, 'the Operations analytics').click()
  const csvItems = page.getByRole('menuitem', { name: /^CSV: M\d+/ })
  expect(await csvItems.count()).toBe(15)   // M1 to M15
  await expect(menuItem(page, 'Workbook (XLSX), all metrics')).toBeVisible()
  const [d] = await Promise.all([page.waitForEvent('download'), page.getByRole('menuitem', { name: /^CSV: M3 / }).click()])
  expect(d.suggestedFilename()).toMatch(/^analytics-ops-m3-\d{8}-\d{6}\.csv$/)
  const rows = parseCsv(await read(d))
  expect(rows[0].length).toBeGreaterThan(1)
  // the workbook is still a real .xlsx
  const x = await chooseDownload(page, 'the Operations analytics', 'Workbook (XLSX), all metrics')
  expect(x.suggestedFilename()).toMatch(/\.xlsx$/)
  // the VP tab also keeps the portfolio report PDF
  await openPage(page, '/analytics?view=vp')
  await menuButton(page, 'the VP analytics').click()
  await expect(menuItem(page, 'Portfolio report (PDF)')).toBeVisible()
})

test('a Viewer exports only what they can read: the approval queue is theirs alone, and it is empty', async ({ page }) => {
  await signIn(page, 'rx-viewer@example.com', 'Viewer')
  await openPage(page, '/approvals')
  await expect(menuButton(page, 'the approval queue')).toBeVisible()
  const rows = parseCsv(await read(await chooseDownload(page, 'the approval queue', 'CSV')))
  expect(rows.length).toBe(1)   // the header row: nothing waits for a Viewer
  expect(rows[0]).toContain('Decision')
  await openPage(page, '/gates')
  await expect(rowsOf(page, 'Gates across releases').first()).toBeVisible()
  const gates = parseCsv(await read(await chooseDownload(page, 'the gate board', 'CSV')))
  expect(gates.length - 1).toBe(await rowsOf(page, 'Gates across releases').count())   // they read the Gate board, so they may take it away
})

test('module off: no CAB export entry anywhere and the endpoints answer 404; module on: the change requests export matches the list', async ({ page }) => {
  sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the Analytics screen and its Export menu)')   // REOS-227
  await signIn(page, 'rx-cab-rte@example.com', 'RTE')
  await setModule(page, false)
  const off = (await api(page, 'GET', '/api/v1/reports')).json as { key: string }[]
  expect(off.map(r => r.key)).not.toContain('cab-changes')
  expect(off.map(r => r.key)).not.toContain('analytics-cab')
  for (const k of ['cab-changes.csv', 'cab-changes.pdf', 'cab-changes.html', 'analytics-cab.csv']) expect((await api(page, 'GET', `/api/v1/reports/${k}`)).status, k).toBe(404)
  await openPage(page, '/analytics')
  await expect(page.getByRole('tab', { name: 'Change advisory' })).toHaveCount(0)
  await expect(menuButton(page, 'the Operations analytics')).toBeVisible()

  await setModule(page, true)
  const raised = await api(page, 'POST', '/api/v1/cab/changes', { title: `Export check ${Date.now().toString(36)}`, changeType: 'Normal', rollbackNote: 'Redeploy', plannedStartAt: '2034-06-02T02:00:00Z', plannedEndAt: '2034-06-02T04:00:00Z' })
  expect(raised.status, JSON.stringify(raised.json)).toBeLessThan(300)
  await openPage(page, '/cab')
  await expect(menuButton(page, 'the change requests')).toBeVisible()
  await expect(rowsOf(page, 'Change requests').first()).toBeVisible()
  const listed = await rowsOf(page, 'Change requests').count()
  const rows = parseCsv(await read(await chooseDownload(page, 'the change requests', 'CSV')))
  expect(rows.length - 1).toBe(listed)
  await scan(page, 'the CAB change list with the Export menu')
})
