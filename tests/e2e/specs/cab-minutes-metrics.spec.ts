import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { openPage, signIn, closeStrayContexts } from './support'
import { sqliteOnly } from '../db-provider'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-181 (D56, D63): CAB output you can audit and measure. The meeting screen offers the minutes as a PDF; the Analytics screen gets a "Change advisory" tab with the four CAB metrics (change lead time,
// approval time, emergency share, change failure rate by type) and their CSV and XLSX exports. Both exist only while the CAB module is on: module off, the tab is absent and the API answers 404.
// The shared demo database must end with the CAB module off. The minutes need a PDF licence (Pdf__QuestPdfLicense); without one the screen says so in words and that is what is asserted.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const licensed = !!process.env.Pdf__QuestPdfLicense

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

interface Reply { status: number; json: any }
async function api(page: Page, method: string, url: string, body?: unknown, ifMatch?: number): Promise<Reply> {
  return page.evaluate(async ([m, u, b, v]) => {
    const headers: Record<string, string> = {}
    if (b !== undefined) headers['Content-Type'] = 'application/json'
    if (v !== undefined) headers['If-Match'] = `"${v}"`
    const r = await fetch(u as string, { method: m as string, headers, body: b === undefined ? undefined : JSON.stringify(b) })
    const text = await r.text()
    let json: unknown = null
    try { json = JSON.parse(text) } catch { json = text }
    return { status: r.status, json }
  }, [method, url, body, ifMatch] as const)
}
const ok = async (p: Promise<Reply>) => { const r = await p; expect(r.status, JSON.stringify(r.json)).toBeLessThan(300); return r.json }

async function setModule(page: Page, on: boolean) {
  const list = (await ok(api(page, 'GET', '/api/v1/modules'))) as { key: string; enabled: boolean; version: number }[]
  const cab = list.find(m => m.key === 'cab')!
  if (cab.enabled !== on) await ok(api(page, 'POST', `/api/v1/modules/cab:${on ? 'enable' : 'disable'}`, {}, cab.version))
}

const W1 = '2034-05-02T02:00:00Z', W2 = '2034-05-02T04:00:00Z'
const cabTab = (page: Page) => page.getByRole('tab', { name: 'Change advisory' })

// Whatever a test did or failed to do, the next spec starts with the module off: a separate session switches it off.
test.afterEach(async ({ browser }) => {
  const ctx = await browser.newContext()
  try {
    const page = await ctx.newPage()
    await signIn(page, 'cm-cleanup-rte@example.com', 'RTE')
    await setModule(page, false)
  } finally { await ctx.close() }
})

test('module off: no Change advisory tab on Analytics, the CAB metrics and the minutes answer 404, the core metrics are untouched', async ({ page }) => {
  sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the CAB metrics and the core metrics both answer 501)')   // REOS-227
  await signIn(page, 'cm-off-rte@example.com', 'RTE')
  await setModule(page, false)
  await openPage(page, '/analytics')
  await expect(page.getByRole('tab', { name: 'Operations' })).toBeVisible()
  await expect(cabTab(page)).toHaveCount(0)
  await openPage(page, '/analytics?view=cab')   // a stale link falls back to the Operations view
  await expect(page.getByRole('tab', { name: 'Operations' })).toHaveAttribute('aria-selected', 'true')
  const index = (await ok(api(page, 'GET', '/api/v1/analytics'))) as { id: string }[]
  expect(index.map(m => m.id)).toEqual([...Array.from({ length: 24 }, (_, i) => `M${i + 1}`), ...Array.from({ length: 8 }, (_, i) => `M${i + 29}`)])   // core M1..M24 and the gate analytics M29..M36 (REOS-215, module-free); M25..M28 are the CAB module's
  for (const url of ['/api/v1/analytics/M25', '/api/v1/analytics/M28/xlsx', '/api/v1/analytics/M27/csv', '/api/v1/cab/meetings/x/minutes.pdf'])
    expect((await api(page, 'GET', url)).status, url).toBe(404)
  expect((await api(page, 'GET', '/api/v1/analytics/M1')).status).toBe(200)
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(scheme, () => {
    test.use({ colorScheme: scheme })

    test(`module on: the Change advisory tab shows four headline figures and four metric panels with exports, axe clean (${scheme})`, async ({ page }) => {
      await signIn(page, `cm-on-${scheme}-rte@example.com`, 'RTE')
      await setModule(page, true)
      await openPage(page, '/analytics')
      await expect(cabTab(page)).toBeVisible()
      await cabTab(page).click()
      await expect(cabTab(page)).toHaveAttribute('aria-selected', 'true')
      const panels = page.getByTestId('exec-panel')
      await expect(panels).toHaveCount(4)
      for (const id of ['M25', 'M26', 'M27', 'M28']) await expect(page.locator(`[data-testid=exec-panel][data-metric=${id}]`)).toBeVisible()
      await expect(page.getByTestId('kpi')).toHaveCount(4)
      await expect(page.getByTestId('kpi').filter({ hasText: 'Emergency share' })).toBeVisible()
      await expect(page.getByTestId('kpi').filter({ hasText: 'Change failure rate' })).toBeVisible()
      // the index lists them, and each says which module they belong to
      const index = (await ok(api(page, 'GET', '/api/v1/analytics'))) as { id: string; module: string | null }[]
      expect(index.filter(m => m.module === 'cab').map(m => m.id)).toEqual(['M25', 'M26', 'M27', 'M28'])
      await scan(page, `Analytics, Change advisory tab (${scheme})`)
    })
  })
}

test('module on: the metrics and their CSV and XLSX exports answer for real changes, and the meeting minutes download as a PDF (or say the licence is missing)', async ({ browser }) => {
  sqliteOnly(test, 'Analytics (db/analytics.sql) is SQLite SQL: on Postgres the API answers 501 NotSupportedOnProvider (REOS-198) (the CAB metrics and the core metrics both answer 501)')   // REOS-227
  const ctx = await browser.newContext()
  try {
    const page = await ctx.newPage()
    await signIn(page, 'cm-run-rte@example.com', 'RTE')
    const rteId = ((await ok(api(page, 'GET', '/api/v1/me'))) as { id: string }).id
    await setModule(page, true)
    const raised = await ok(api(page, 'POST', '/api/v1/cab/changes', { title: `Minutes ${Date.now().toString(36)}`, changeType: 'Emergency', rollbackNote: 'Redeploy', plannedStartAt: W1, plannedEndAt: W2 }))
    await ok(api(page, 'POST', `/api/v1/cab/changes/${raised.id}:submit`, {}, raised.version))

    const m = await ok(api(page, 'GET', '/api/v1/analytics/M27'))
    expect(m.rows[0].emergency).toBeGreaterThanOrEqual(1)
    const csv = await page.evaluate(async () => { const r = await fetch('/api/v1/analytics/M27/csv'); return { status: r.status, type: r.headers.get('content-type'), text: await r.text() } })
    expect(csv.status).toBe(200)
    expect(csv.type).toContain('text/csv')
    expect(csv.text.replace(/^﻿/, '').split('\r\n')[0]).toBe('changes (changes),standard (changes),normal (changes),emergency (changes),emergency_pct (%)')
    const xlsx = await page.evaluate(async () => { const r = await fetch('/api/v1/analytics/M27/xlsx'); return { status: r.status, size: (await r.arrayBuffer()).byteLength } })
    expect(xlsx.status).toBe(200); expect(xlsx.size).toBeGreaterThan(1000)

    let meeting = await ok(api(page, 'POST', '/api/v1/cab/meetings', { title: `E2E minutes ${Date.now().toString(36)}`, startsAt: W1, endsAt: W2, chairUserId: rteId, location: 'Room 4' }))
    meeting = await ok(api(page, 'POST', `/api/v1/cab/meetings/${meeting.id}/agenda`, { changeRequestId: raised.id, notes: 'Check the rollback' }, meeting.version))
    await openPage(page, `/cab/meetings/${meeting.id}`)
    await expect(page.getByRole('heading', { name: meeting.title, level: 1 })).toBeVisible()
    const button = page.getByRole('button', { name: `Export the minutes of ${meeting.title}`, exact: true })   // REOS-213: the minutes are an entry of the shared Export menu
    await expect(button).toBeVisible()
    const minutesItem = page.getByRole('menuitem', { name: 'Minutes (PDF)', exact: true })
    await button.click()
    if (licensed) {
      const [download] = await Promise.all([page.waitForEvent('download'), minutesItem.click()])
      expect(download.suggestedFilename()).toMatch(/^cab-minutes-2034-05-02\.pdf$/)
      const path = await download.path()
      const bytes = (await import('node:fs')).readFileSync(path!)
      expect(bytes.subarray(0, 5).toString('ascii')).toBe('%PDF-')
    } else {
      await minutesItem.click()
      await expect(page.getByRole('alert').filter({ hasText: 'Minutes could not be downloaded' })).toContainText('Pdf:QuestPdfLicense')
    }
    await scan(page, 'the meeting screen with the minutes button')
  } finally { await ctx.close() }
})
