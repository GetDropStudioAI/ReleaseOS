import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { closeStrayContexts, openPage, openTab, signIn, trainByTitle } from './support'

// REOS-169 (D61, D64): ServiceNow write-back, as an Integrations tab, and the CAB approval as a gate input on the release page. The e2e host has no ServiceNow instance, so this spec proves what a person sees and is
// asked: write-back is off in words and offers nothing; the change type and model are explicit (a prompt, never a default; a typo is a sentence, not a request); switching on, asking for a change request, approving and
// removing the client each ask first and start nothing on Cancel; the secret is write-only; a release is asked for and waits for approval (nothing is approved here, so nothing is sent). The CAB approval on the release's
// Approvals tab is checked with the answer replaced (page.route): it says in words that it is an input and shows the gate beside it with the status a person gave it. The write path (create, update, close, replay,
// alerts) is in ServiceNowWritebackTests against a recorded fake of sn_chg_rest. No checkbox or switch anywhere; axe in both themes. The proof on a real developer instance is a human step.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000
const MODEL = 'ab12cd34'.repeat(4)

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openServiceNow(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'ServiceNow').click()
  await expect(page.getByRole('heading', { level: 2, name: 'Change model and approval' })).toBeVisible()
  await expect(page.getByRole('heading', { level: 2, name: 'Change requests' })).toBeVisible()
}
const dialog = (page: Page) => page.getByRole('dialog')
const model = (page: Page) => page.getByRole('textbox', { name: /^Change model/ })
const template = (page: Page) => page.getByRole('textbox', { name: /^Standard change template/ })
const changeType = (page: Page) => page.getByRole('combobox', { name: 'Change type' })

test('write-back is off in words, offers nothing, the change type is a prompt and the model is checked; no checkbox or switch', async ({ page }) => {
  await signIn(page, `sn-off-${stamp}@example.com`, 'RTE')
  await openServiceNow(page)
  await expect(page.getByText('Write-back is off', { exact: true }).first()).toBeVisible()
  await expect(page.getByText(/Nothing is sent to ServiceNow and nothing is read from it until an administrator switches it on/)).toBeVisible()
  await expect(page.getByRole('button', { name: 'Ask for a change request' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Switch write-back on' })).toBeDisabled()   // no change model yet: it never picks one
  await expect(changeType(page)).toHaveValue('')
  await expect(model(page)).toHaveValue('')
  await expect(page.getByText('input to a gate').first()).toBeVisible()
  await expect(page.getByText(/never certifies, waives or fails a gate/).first()).toBeVisible()
  await expect(page.locator('input[type=checkbox], [role=switch], [role=checkbox]')).toHaveCount(0)

  await changeType(page).selectOption('normal')
  await model(page).fill('not-a-sys-id')
  await expect(page.getByRole('alert').filter({ hasText: /32-character sys_id/ })).toBeVisible()
  await changeType(page).selectOption('standard')
  await expect(template(page)).toBeVisible()   // a standard change needs its template
  await changeType(page).selectOption('normal')
  await expect(template(page)).toHaveCount(0)
})

test('switching on, storing the client, asking for a change request and approving each ask first; the secret is write-only; a release waits for approval', async ({ page }) => {
  const puts: string[] = [], posts: string[] = []
  page.on('request', r => {
    const u = new URL(r.url())
    if (r.method() === 'PUT' && u.pathname === '/api/v1/connectors/ServiceNow/writeback') puts.push(r.postData() ?? '')
    if (r.method() === 'POST' && u.pathname.startsWith('/api/v1/servicenow-changes')) posts.push(u.pathname)
  })
  await signIn(page, `sn-flow-${stamp}@example.com`, 'RTE')
  await openServiceNow(page)

  await changeType(page).selectOption('normal')
  await model(page).fill(MODEL.toUpperCase())
  await page.getByRole('textbox', { name: /^CAB gate/ }).fill('Compliance Sign-off')
  await page.getByRole('button', { name: 'Save settings' }).click()
  await expect(model(page)).toHaveValue(MODEL)   // the server keeps it lower case
  expect(puts.at(-1)).toContain('"changeType":"normal"')
  expect(puts.at(-1)).toContain('"requireApproval":true')   // approval is required unless a person says otherwise

  // switching on asks first and says what it allows
  const putsBefore = puts.length
  await page.getByRole('button', { name: 'Switch write-back on' }).click()
  await expect(dialog(page)).toContainText('Every write waits for a person to approve it')
  await expect(dialog(page)).toContainText('Nothing is sent to ServiceNow until a release is asked for')
  await dialog(page).getByRole('button', { name: 'Cancel' }).click()
  expect(puts.length).toBe(putsBefore)
  await page.getByRole('button', { name: 'Switch write-back on' }).click()
  await dialog(page).getByRole('button', { name: 'Switch on' }).click()
  await expect(page.getByRole('button', { name: 'Switch write-back off' })).toBeVisible()
  await expect(page.getByText('No OAuth client is stored').first()).toBeVisible()
  await expect(page.getByRole('button', { name: 'Ask for a change request' })).toBeDisabled()   // no client yet

  // the client: write-only
  await page.getByLabel('Client id').fill('rte-e2e-client')
  await page.getByLabel('Client secret').fill('s3cret-e2e-never-shown')
  await page.getByRole('button', { name: 'Save client' }).click()
  await expect(page.getByText('Client stored')).toBeVisible()
  await expect(page.getByLabel('Client secret')).toHaveValue('')
  await expect(page.locator('body')).not.toContainText('s3cret-e2e-never-shown')
  const overview = await page.evaluate(async () => (await fetch('/api/v1/connectors/ServiceNow/writeback')).text())
  expect(overview).not.toContain('s3cret'); expect(overview).not.toContain('rte-e2e-client')

  // ask for a change request: it asks first, Cancel sends nothing, and the row waits for approval
  const release = page.getByRole('combobox', { name: 'Release', exact: true })
  await release.selectOption({ index: 1 })
  await page.getByRole('button', { name: 'Ask for a change request' }).click()
  await expect(dialog(page)).toContainText('waits for a person to approve before anything is sent')
  await dialog(page).getByRole('button', { name: 'Cancel' }).click()
  expect(posts).toEqual([])
  await page.getByRole('button', { name: 'Ask for a change request' }).click()
  await dialog(page).getByRole('button', { name: 'Ask for it' }).click()
  const table = page.getByRole('table', { name: 'ServiceNow change requests' })
  await expect(table.getByText('Waiting for approval')).toBeVisible()
  await expect(table.getByText('Not created yet')).toBeVisible()
  expect(posts).toEqual(['/api/v1/servicenow-changes:request'])

  // approving asks first and says what it does; this spec does not approve (there is no ServiceNow here to send to)
  await page.getByRole('button', { name: 'Approve 1 waiting write' }).click()
  await expect(dialog(page)).toContainText('go to ServiceNow on the next pass')
  await dialog(page).getByRole('button', { name: 'Cancel' }).click()
  expect(posts).toEqual(['/api/v1/servicenow-changes:request'])
  await expect(table.getByText('Waiting for approval')).toBeVisible()

  // switching off asks first and the client can be removed (a destructive dialog)
  await page.getByRole('button', { name: 'Switch write-back off' }).click()
  await dialog(page).getByRole('button', { name: 'Switch off' }).click()
  await expect(page.getByRole('button', { name: 'Switch write-back on' })).toBeVisible()
  await page.getByRole('button', { name: 'Remove client' }).click()
  await expect(dialog(page)).toContainText('Nothing more can be written to ServiceNow')
  await dialog(page).getByRole('button', { name: 'Remove client' }).click()
  await expect(page.getByText('No client', { exact: true })).toBeVisible()
})

test('a viewer cannot use the tab: Integrations is for planners and no API is called', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { if (r.url().includes('/connectors/ServiceNow/writeback') || r.url().includes('/servicenow-changes')) calls.push(r.url()) })
  await signIn(page, `sn-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText(/Release Train Engineers and Release Managers/).first()).toBeVisible()
  expect(calls).toEqual([])
})

test('the CAB approval is shown on the release as an input beside its gate and says it never certifies; the gate keeps the status a person gave it', async ({ page }) => {
  await signIn(page, `sn-cab-${stamp}@example.com`, 'RTE')
  const t = await trainByTitle(page, 'Card portal')
  const gate = t.gates[0]
  const hash = 'c'.repeat(64)
  await page.route(`**/api/v1/trains/${t.id}/servicenow`, route => route.fulfill({
    json: {
      writebackOn: true,
      change: { id: 'c1', trainId: t.id, releaseKey: null, title: 'Card portal', changeType: 'normal', operation: 'Update', changeNumber: 'CHG0030001', status: 'Applied', upToDate: true, approvedAt: null, approvedByUserId: null, attemptCount: 0, nextAttemptAt: null, lastError: null, appliedAt: '2026-12-03T10:00:00Z', closedAt: null, version: 3 },
      observations: [
        { id: 'o2', changeNumber: 'CHG0030001', approval: 'Approved', rawApproval: 'approved', changeState: 'Scheduled', evidenceHash: hash, observedAt: '2026-12-03T10:10:00Z', gateId: gate.id, gateName: gate.name },
        { id: 'o1', changeNumber: 'CHG0030001', approval: 'Requested', rawApproval: 'requested', changeState: 'Authorize', evidenceHash: 'd'.repeat(64), observedAt: '2026-12-03T09:50:00Z', gateId: gate.id, gateName: gate.name },
      ],
      gateInput: { gateId: gate.id, gateName: gate.name, gateStatus: gate.status, approval: 'Approved', observedAt: '2026-12-03T10:10:00Z', changeNumber: 'CHG0030001', evidenceHash: hash },
    },
  }))
  await page.goto(`/trains/${t.id}`)
  await openTab(page, 'Approvals')
  await expect(page.getByRole('heading', { name: 'CAB approval in ServiceNow' })).toBeVisible()
  await expect(page.getByText('CAB approved').first()).toBeVisible()
  await expect(page.getByText(/never certifies, waives or fails a gate/).first()).toBeVisible()
  await expect(page.getByText('CHG0030001').first()).toBeVisible()
  await expect(page.getByText(hash)).toBeVisible()
  await expect(page.getByText('History (2 readings)')).toBeVisible()
  await expect(page.getByText(new RegExp(gate.name)).first()).toBeVisible()
  // the gate is exactly as it was: reading an approval changed nothing
  const after = await trainByTitle(page, 'Card portal')
  expect(after.gates[0].status).toBe(gate.status)
  await scan(page, 'the release Approvals tab with the CAB input')
})

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`axe, ${scheme} theme`, () => {
    test.use({ colorScheme: scheme })
    test(`the ServiceNow tab and its dialogs have no serious or critical violation (${scheme})`, async ({ page }) => {
      await signIn(page, `sn-axe-${scheme}-${stamp}@example.com`, 'RTE')
      await openServiceNow(page)
      await scan(page, `Integrations, ServiceNow (${scheme})`)
      await changeType(page).selectOption('standard')
      await model(page).fill('bad')
      await scan(page, `Integrations, ServiceNow with a problem shown (${scheme})`)
      await changeType(page).selectOption('normal')
      await model(page).fill(MODEL)
      const save = page.getByRole('button', { name: 'Save settings' })
      if (await save.isEnabled()) await save.click()   // already saved by the flow test when this runs after it
      await page.getByRole('button', { name: 'Switch write-back on' }).click()
      await expect(dialog(page)).toBeVisible()
      await scan(page, `Integrations, ServiceNow, switch-on dialog (${scheme})`)
      await dialog(page).getByRole('button', { name: 'Cancel' }).click()
    })
  })
}
