import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type Route } from '@playwright/test'
import { closeStrayContexts, openPage, primaryNav, signIn } from './support'

// REOS-205: Offboarding (Management): export the organisation's data, work the checklist, RECORD a deletion request, read the certificate. The e2e host runs with Offboarding:Enabled off (the default) and its only
// tenant is the default one, which can never be offboarded, so (like billing.spec.ts) the /api/v1/offboarding calls of the signed-in screen are answered by a recorded, stateful fake that follows the real service's
// rules (the checklist, the typed confirmation, If-Match, the refusal). The spec proves what a person sees and what the screen sends: a Viewer has no entry and no call is made; the deletion dialog keeps its button off until
// the organisation's short name is typed, states what is deleted and when and that it can be cancelled, and sends the typed name with the version; a status is a word beside a dot; times are UTC with the local time beside;
// tables sit in a scroll region; no checkbox and no switch anywhere; axe clean in light and dark. The real behaviour (the guards, the retention period, the legal hold, the purge, the certificate) is the backend's
// OffboardingTests and OffboardingApiTests. There is no button that deletes.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

type Json = Record<string, unknown>
type Call = { method: string; path: string; ifMatch: string | null; body: Json | null }
type Stage = 'none' | 'open' | 'exported' | 'requested' | 'deleted'

const T = '2026-12-14T10:00:00Z'
const H = 'a'.repeat(64)

async function fakeOffboarding(page: Page, o: { enabled?: boolean; stage?: Stage; isDefaultTenant?: boolean; hold?: boolean } = {}) {
  const calls: Call[] = []
  let stage: Stage = o.stage ?? 'none'
  let stepsDone = new Set<string>(stage === 'exported' || stage === 'requested' || stage === 'deleted' ? ['export-complete', 'export-verified'] : [])
  const exported = () => stage === 'exported' || stage === 'requested' || stage === 'deleted'
  const step = (key: string, title: string, mode: string, done: boolean, detail: string | null = null, status = done ? 'Done' : 'Pending') =>
    ({ key, title, mode, status, detail, completedAt: done ? T : null, completedBy: null, version: 1 })
  const summary = (): Json => {
    const live = stage !== 'none'
    const checklist = live ? [
      step('export-complete', 'A full export of your data is complete', 'Automatic', stepsDone.has('export-complete')),
      step('export-verified', 'The export was checked: an import into a clean instance reproduced the data', 'Automatic', stepsDone.has('export-verified')),
      step('integrations-disconnected', 'Integrations are disconnected (Jira, ServiceNow, GitHub, Slack, Microsoft 365, single sign-on)', 'Manual', stepsDone.has('integrations-disconnected')),
      step('billing-settled', 'Billing is settled and the subscription is canceled', 'Manual', stepsDone.has('billing-settled')),
      step('retention-elapsed', 'The retention period after the deletion request has passed', 'Computed', stage === 'deleted', stage === 'requested' ? 'Earliest deletion 2027-01-13T10:00:00Z UTC' : null),
      step('legal-hold-clear', 'No legal hold applies', 'Computed', !o.hold, o.hold ? 'A legal hold applies: deletion waits until the operator releases it' : null, o.hold ? 'Blocked' : 'Done'),
      step('data-deleted', 'Live data is deleted', 'Automatic', stage === 'deleted'), step('certificate-issued', 'The deletion certificate is issued', 'Automatic', stage === 'deleted'),
      step('backups-expired', 'Backups made before the deletion have aged out', 'Automatic', false),
    ] : []
    const blockers: string[] = []
    if (stage === 'open') {
      for (const k of ['integrations-disconnected', 'billing-settled']) if (!stepsDone.has(k)) blockers.push(`Confirm: ${checklist.find(c => c.key === k)!.title}`)
      if (!exported()) blockers.push('Take a full export and let it be checked, or choose to continue without one')
    }
    return {
      enabled: o.enabled ?? true, tenantId: 'tn-acme', tenantName: 'Acme', tenantSlug: 'acme', region: 'eu', settings: { retentionDays: 30, backupWindowDays: 35, exportDownloadDays: 30, auditRetentionYears: 7 },
      isDefaultTenant: o.isDefaultTenant ?? false, now: T,
      current: live ? { id: 'o1', status: { open: 'Open', exported: 'Open', requested: 'DeletionRequested', deleted: 'Deleted' }[stage as 'open'], reason: null, region: 'eu', retentionDays: 30, backupWindowDays: 35, auditRetentionYears: 7, exportWaived: false,
        requestedAt: T, deletionRequestedAt: stage === 'requested' || stage === 'deleted' ? T : null, deleteNotBefore: stage === 'requested' ? '2027-01-13T10:00:00Z' : null, deletedAt: stage === 'deleted' ? T : null,
        backupsExpireAt: stage === 'deleted' ? '2027-02-17T10:00:00Z' : null, auditRetainUntil: stage === 'deleted' ? '2033-12-14T10:00:00Z' : null, auditPurgedAt: null, canceledAt: null, version: 1 + calls.filter(c => c.method === 'POST').length,
        checklist, canRequestDeletion: stage === 'open' && blockers.length === 0, blockers } : null,
      exports: exported() ? [{ id: 'x1', offboardingId: 'o1', status: stage === 'deleted' ? 'Expired' : 'Done', region: 'eu', requestedAt: T, completedAt: T, expiresAt: '2027-01-13T10:00:00Z', fileName: 'acme-export.zip', archiveBytes: 2_097_152, archiveSha256: H,
        manifestSha256: H, dataSha256: H, tables: 90, rows: 4821, files: 12, error: null, verifiedAt: T, verifyOutcome: 'Import into a clean instance reproduced 4821 rows in 90 tables; data checksum aaaaaaaaaaaa matches', downloadable: stage !== 'deleted', version: 2 }] : [],
      holds: o.hold ? [{ id: 'h1', scope: 'All', status: 'Active', placedAt: T, releasedAt: null, reference: null, reason: null, version: 1 }] : [],
      certificate: stage === 'deleted' ? { id: 'k1', tenantSlug: 'acme', tenantName: 'Acme', region: 'eu', deletionRequestedAt: T, deleteNotBefore: '2027-01-13T10:00:00Z', deletedAt: T, tablesPurged: 61, rowsPurged: 4511, filesPurged: 12, rowsRetained: 310, retainedSummary: '[]',
        exportId: 'x1', exportManifestSha256: H, backupsExpireAt: '2027-02-17T10:00:00Z', auditRetainUntil: '2033-12-14T10:00:00Z', contentSha256: 'd'.repeat(64), issuedAt: T } : null,
    }
  }
  await page.route('**/api/v1/offboarding**', async (route: Route) => {
    const req = route.request(); const m = req.method(); const path = new URL(req.url()).pathname
    if (m === 'GET') return route.fulfill({ json: summary() })
    const body = req.postDataJSON() as Json | null
    calls.push({ method: m, path, ifMatch: req.headers()['if-match'] ?? null, body })
    const refuse = (status: number, j: Json) => route.fulfill({ status, json: j })
    if (path === '/api/v1/offboarding') stage = 'open'
    else if (path === '/api/v1/offboarding/exports') { stage = stage === 'none' ? 'none' : 'exported'; stepsDone = new Set([...stepsDone, 'export-complete', 'export-verified']); return route.fulfill({ status: 202, json: { id: 'x1' } }) }
    else if (path.endsWith(':complete')) stepsDone.add(decodeURIComponent(path.split('/steps/')[1].replace(':complete', '')))
    else if (path.endsWith('/deletion-request')) {
      if (String(body?.confirmation).toLowerCase() !== 'acme') return refuse(422, { guard: 'OffboardingConfirmation', message: 'Type the organisation’s short name (acme) exactly to confirm' })
      stage = 'requested'
    } else if (path.endsWith(':cancel')) stage = 'none'
    return route.fulfill({ json: summary() })
  })
  return { calls, setStage: (s: Stage) => { stage = s } }
}

const heading = (page: Page) => page.getByRole('heading', { level: 1, name: 'Offboarding' })
async function openOffboarding(page: Page) {
  await openPage(page, '/offboarding')
  await expect(heading(page)).toBeVisible()
}

test('a Viewer has no Offboarding entry and no offboarding call is made; an RTE sees it in Management', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/offboarding')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `off-viewer-${stamp}@example.com`, 'Viewer')
  await expect(primaryNav(page).getByRole('link', { name: 'Offboarding' })).toHaveCount(0)
  await page.goto('/offboarding')
  await expect(page.getByText('You cannot offboard the organisation')).toBeVisible()
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
  await page.evaluate(() => fetch('/auth/logout', { method: 'POST' }))
  await signIn(page, `off-rte-nav-${stamp}@example.com`, 'RTE')
  await expect(primaryNav(page).getByRole('link', { name: 'Offboarding' })).toBeVisible()
})

test('with offboarding off the screen says so and nothing can be requested', async ({ page }) => {
  await fakeOffboarding(page, { enabled: false })
  await signIn(page, `off-off-${stamp}@example.com`, 'RTE')
  await openOffboarding(page)
  await expect(page.getByText('Tenant offboarding is switched off on this installation', { exact: true })).toBeVisible()
  await expect(page.getByRole('button', { name: /export|offboarding|deletion/i })).toHaveCount(0)
})

test('the installation’s own organisation can be exported but never offboarded', async ({ page }) => {
  await fakeOffboarding(page, { isDefaultTenant: true })
  await signIn(page, `off-default-${stamp}@example.com`, 'RTE')
  await openOffboarding(page)
  await expect(page.getByText('The installation’s own organisation', { exact: true })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Request a full export' })).toBeVisible()
  await expect(page.getByRole('button', { name: /Start offboarding|Request deletion/ })).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Legal holds (operator)' })).toBeVisible()   // the operator's holds are on the default tenant's page only
  await expect(page.getByRole('button', { name: 'Show holds' })).toBeDisabled()
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('start, export, confirm the checklist, record a deletion request with the typed name, and read what was sent', async ({ page }) => {
      const fake = await fakeOffboarding(page)
      await signIn(page, `off-flow-${scheme}-${stamp}@example.com`, 'RTE')
      await openOffboarding(page)
      await expect(page).toHaveTitle('Offboarding · ReleaseOS')
      await expect(page.getByRole('navigation', { name: 'Breadcrumb' })).toContainText('Offboarding')
      await expect(page.getByText('No offboarding in progress')).toBeVisible()
      await expect(page.getByRole('button', { name: /Request deletion/ })).toHaveCount(0)
      await scan(page, `offboarding, nothing started (${scheme})`)

      // start: states that nothing is deleted
      await page.getByRole('button', { name: 'Start offboarding' }).click()
      const start = page.getByRole('dialog', { name: 'Start offboarding?' })
      await expect(start).toContainText('This deletes nothing')
      await start.getByRole('button', { name: 'Start offboarding' }).click()
      await expect(page.getByRole('region', { name: 'Checklist' })).toBeVisible()
      await expect(page.locator('.os-chip', { hasText: 'In progress' })).toBeVisible()
      expect(fake.calls[0]).toMatchObject({ method: 'POST', path: '/api/v1/offboarding' })

      // the deletion cannot be requested yet: a disabled action with its reason, the blockers listed
      await expect(page.getByRole('region', { name: 'Delete all data' })).toContainText('Before you can request deletion')
      await expect(page.getByRole('button', { name: 'Request deletion…' })).toBeDisabled()
      await expect(page.getByText('Take a full export and let it be checked, or choose to continue without one')).toBeVisible()

      // an export: asks first; its result shows as a word, a checksum and the check
      await page.getByRole('button', { name: 'Request a full export' }).click()
      await page.getByRole('dialog', { name: 'Request a full export?' }).getByRole('button', { name: 'Request export' }).click()
      const exports = page.getByRole('table', { name: 'Exports' })
      await expect(exports.locator('tbody .os-chip', { hasText: 'Ready and checked' })).toBeVisible()
      await expect(exports).toContainText('Reproduced in a clean instance')
      await expect(exports.getByRole('link', { name: /Download the export/ })).toHaveAttribute('href', '/api/v1/offboarding/exports/x1/file')
      await expect(exports.locator('tbody td').first()).toContainText('UTC')   // UTC first, the local time beside it
      await expect(exports.locator('xpath=ancestor::*[contains(@class,"os-table-wrap")]').first()).toBeAttached()   // the table sits in a ScrollRegion (it takes its tab stop only while it overflows)

      // the two manual steps: each confirmed in a dialog, with the note sent
      for (const [name, key] of [['Integrations are disconnected', 'integrations-disconnected'], ['Billing is settled', 'billing-settled']] as const) {
        await page.getByRole('button', { name: new RegExp(`^Confirm: ${name}`) }).click()
        const d = page.getByRole('dialog', { name: new RegExp(`^Confirm: ${name}`) })
        await d.getByLabel('Note (optional)').fill('checked by the e2e spec')
        await d.getByRole('button', { name: 'Confirm', exact: true }).click()
        await expect(page.getByRole('dialog')).toHaveCount(0)
        expect(fake.calls.at(-1)).toMatchObject({ path: `/api/v1/offboarding/steps/${key}:complete`, body: { note: 'checked by the e2e spec' } })
      }
      await expect(page.getByRole('region', { name: 'Checklist' }).locator('.os-chip', { hasText: 'Done' })).toHaveCount(5)   // export, check, the two confirmations, and no legal hold
      await scan(page, `offboarding, checklist worked (${scheme})`)

      // the deletion request: the button stays off until the short name is typed; the text says what, when, and that it can be cancelled
      await page.getByRole('button', { name: 'Request deletion…' }).click()
      const del = page.getByRole('dialog', { name: 'Request deletion of all data?' })
      await expect(del).toContainText('permanently deleted after 30 days, and only then')
      await expect(del).toContainText('cancel the offboarding and nothing is lost')
      await expect(del).toContainText('Audit records are kept for 7 years')
      await expect(del).toContainText('A legal hold, if one is placed, stops the deletion')
      const confirmButton = del.getByRole('button', { name: 'Record the deletion request' })
      await expect(confirmButton).toBeDisabled()
      await del.getByLabel('Type acme to confirm').fill('acm')
      await expect(confirmButton).toBeDisabled()
      await del.getByLabel('Type acme to confirm').fill('ACME')
      await expect(confirmButton).toBeEnabled()
      await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
      await scan(page, `offboarding, deletion dialog (${scheme})`)
      await confirmButton.click()
      await expect(page.getByRole('dialog')).toHaveCount(0)
      const sent = fake.calls.at(-1)!
      expect(sent).toMatchObject({ path: '/api/v1/offboarding/deletion-request', body: { confirmation: 'ACME', continueWithoutExport: false } })
      expect(sent.ifMatch).toMatch(/^"?\d+"?$/)
      await expect(page.locator('.os-chip', { hasText: 'Deletion requested' })).toBeVisible()
      await expect(page.getByText('Deletion is requested and waiting')).toBeVisible()
      await expect(page.getByRole('region', { name: 'Offboarding' }).locator('dt', { hasText: 'Earliest deletion' })).toBeVisible()
      await expect(page.getByRole('button', { name: /Request deletion/ })).toHaveCount(0)   // it cannot be requested twice
      await scan(page, `offboarding, deletion requested (${scheme})`)

      // cancelling asks first, and says nothing is deleted
      await page.getByRole('button', { name: 'Cancel offboarding' }).first().click()
      const cancel = page.getByRole('dialog', { name: 'Cancel the offboarding?' })
      await expect(cancel).toContainText('withdrawn and nothing is deleted')
      await cancel.getByRole('button', { name: 'Cancel offboarding' }).click()
      await expect(page.getByText('No offboarding in progress')).toBeVisible()
      expect(fake.calls.at(-1)).toMatchObject({ path: '/api/v1/offboarding:cancel' })
    })

    test('a legal hold is a notice with a word and a blocked checklist step', async ({ page }) => {
      await fakeOffboarding(page, { stage: 'exported', hold: true })
      await signIn(page, `off-hold-${scheme}-${stamp}@example.com`, 'RTE')
      await openOffboarding(page)
      await expect(page.getByText('A legal hold applies', { exact: true }).first()).toBeVisible()
      await expect(page.getByRole('region', { name: 'Checklist' }).locator('.os-chip', { hasText: 'Blocked' })).toBeVisible()
      await expect(page.getByRole('region', { name: 'Checklist' })).toContainText('deletion waits until the operator releases it')
      await scan(page, `offboarding, legal hold (${scheme})`)
    })

    test('after the deletion the certificate states what was removed and kept, and downloads', async ({ page }) => {
      await fakeOffboarding(page, { stage: 'deleted' })
      await signIn(page, `off-cert-${scheme}-${stamp}@example.com`, 'RTE')
      await openOffboarding(page)
      await expect(page.locator('.os-chip', { hasText: 'Deleted' }).first()).toBeVisible()
      const cert = page.getByRole('region', { name: 'Deletion certificate' })
      await expect(cert).toContainText('4511 records in 61 tables, and 12 files')
      await expect(cert).toContainText('310 audit records, until 2033-12-14')
      await expect(cert).toContainText('UTC')
      await expect(page.getByRole('table', { name: 'Exports' }).locator('tbody .os-chip', { hasText: 'Expired' })).toBeVisible()
      const [download] = await Promise.all([page.waitForEvent('download'), cert.getByRole('button', { name: 'Download the certificate' }).click()])
      expect(download.suggestedFilename()).toBe('deletion-certificate-acme.json')
      await scan(page, `offboarding, certificate (${scheme})`)
    })
  })
}
