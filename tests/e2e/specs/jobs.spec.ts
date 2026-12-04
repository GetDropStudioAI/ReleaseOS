import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type Route } from '@playwright/test'
import { closeStrayContexts, openPage, signIn } from './support'

// REOS-201: the durable job queue's operations screen, a Background jobs tab of Integrations. The e2e host runs no queue worker (every Jobs:Queue:* key is off), so the /jobs calls are answered by a recorded fake (page.route)
// that keeps the state a real host would, and every write the screen makes is recorded: the spec proves what a person sees (depth by state, a state is a word, a dead letter says why), that nothing that changes a job is
// sent before its dialog is confirmed (Cancel sends nothing), that requeue and discard send the job's version, that a stale version is reported in words and reloads, and that the screen is axe-clean in both themes.
// The real behaviour (lease, retry, dead letter, fairness, exactly-once schedules, tenant boundary) is JobQueueTests, ExportOnQueueTests, EmailOnQueueTests and JobEndpointsTests against a real database and a frozen clock.
// No checkbox or switch anywhere.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

type Recorded = { method: string; path: string; ifMatch: string | null }
type Job = Record<string, unknown> & { id: string; type: string; status: string; version: number }

const job = (o: Partial<Job> & { id: string; type: string; status: string }): Job => ({
  priority: 0, runAt: '2026-12-04T10:00:00Z', attemptCount: 0, maxAttempts: 5, leaseOwner: null, leaseExpiresAt: null, startedAt: null, finishedAt: null, lastError: null, createdAt: '2026-12-04T09:00:00Z', version: 1, tenantId: 'default', idempotencyKey: null, ...o,
}) as Job

async function fakeJobs(page: Page, seed: 'busy' | 'empty', o: { staleOnce?: boolean } = {}) {
  const calls: Recorded[] = []
  let stale = o.staleOnce ?? false
  let jobs: Job[] = seed === 'empty' ? [] : [
    job({ id: 'job-dead-0001', type: 'email.pass', status: 'DeadLetter', attemptCount: 5, finishedAt: '2026-12-04T10:05:00Z', startedAt: '2026-12-04T10:04:00Z', lastError: 'Provider refused: 421 Service not available', version: 3 }),
    job({ id: 'job-retry-002', type: 'export.render', status: 'Retrying', attemptCount: 1, maxAttempts: 2, runAt: '2026-12-04T10:10:00Z', startedAt: '2026-12-04T10:09:00Z', lastError: 'The export directory is full' }),
    job({ id: 'job-run-00003', type: 'email.pass', status: 'Running', attemptCount: 1, leaseOwner: 'host-a:1', leaseExpiresAt: '2026-12-04T10:11:00Z', startedAt: '2026-12-04T10:10:00Z' }),
    job({ id: 'job-wait-0004', type: 'export.render', status: 'Queued', runAt: '2026-12-04T10:12:00Z' }),
    job({ id: 'job-done-0005', type: 'jobs.maintenance', status: 'Done', attemptCount: 1, finishedAt: '2026-12-04T10:00:00Z', startedAt: '2026-12-04T10:00:00Z' }),
  ]
  const summary = () => {
    const live = jobs.filter(j => j.status !== 'Done' && j.status !== 'Discarded')
    const types = [...new Set(live.map(j => j.type))].sort().map(t => ({ type: t, queued: live.filter(j => j.type === t && j.status === 'Queued').length, running: live.filter(j => j.type === t && j.status === 'Running').length, retrying: live.filter(j => j.type === t && j.status === 'Retrying').length, deadLetter: live.filter(j => j.type === t && j.status === 'DeadLetter').length }))
    return { queued: live.filter(j => j.status === 'Queued').length, running: live.filter(j => j.status === 'Running').length, retrying: live.filter(j => j.status === 'Retrying').length, deadLetter: live.filter(j => j.status === 'DeadLetter').length,
      doneLast24Hours: jobs.filter(j => j.status === 'Done').length, oldestWaitingSeconds: live.some(j => j.status === 'Queued' || j.status === 'Retrying') ? 150 : null, types, asOf: '2026-12-04T10:12:30Z' }
  }
  await page.route('**/api/v1/jobs**', async (route: Route) => {
    const req = route.request(); const url = new URL(req.url()); const m = req.method()
    if (m === 'GET' && url.pathname === '/api/v1/jobs/summary') return route.fulfill({ json: summary() })
    if (m === 'GET' && url.pathname === '/api/v1/jobs') {
      const s = url.searchParams.get('status'); const t = url.searchParams.get('type')
      return route.fulfill({ json: jobs.filter(j => (!s || j.status === s) && (!t || j.type === t)) })
    }
    calls.push({ method: m, path: url.pathname, ifMatch: req.headers()['if-match'] ?? null })
    const id = url.pathname.split('/')[4].split(':')[0]; const verb = url.pathname.split(':')[1]
    const j = jobs.find(x => x.id === id)!
    if (stale) { stale = false; j.version += 1; return route.fulfill({ status: 409, json: j }) }
    if (verb === 'requeue') { j.status = 'Queued'; j.attemptCount = 0; j.finishedAt = null; j.version += 1; return route.fulfill({ json: j }) }
    if (verb === 'discard') { j.status = 'Discarded'; j.finishedAt = '2026-12-04T10:13:00Z'; j.version += 1; return route.fulfill({ json: j }) }
    return route.fulfill({ status: 404, json: {} })
  })
  return { calls, jobs: () => jobs }
}

const tab = (page: Page, name: string | RegExp) => page.getByRole('tablist', { name: 'Integrations sections' }).getByRole('tab', { name })
async function openJobs(page: Page) {
  await openPage(page, '/integrations')
  await tab(page, 'Background jobs').click()
  await expect(page.getByRole('heading', { level: 2, name: 'Jobs' })).toBeVisible()
}

test('a Viewer has no Integrations page and no jobs call is made', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/jobs')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `jobs-viewer-${stamp}@example.com`, 'Viewer')
  await page.goto('/integrations')
  await expect(page.getByText('You cannot manage integrations')).toBeVisible()
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
})

test('the tab shows the queue depth by state and each job as a word with its reason; no checkbox, radio or switch', async ({ page }) => {
  await fakeJobs(page, 'busy')
  await signIn(page, `jobs-depth-${stamp}@example.com`, 'RTE')
  await openJobs(page)
  await expect(page.getByRole('group', { name: 'Waiting' })).toContainText('The oldest job has waited 2 minutes.')
  await expect(page.getByRole('group', { name: 'Dead letters' })).toContainText('Waiting for you to requeue or discard')
  const table = page.getByRole('table', { name: 'Background jobs' })
  await expect(table.getByRole('row')).toHaveCount(6)   // header + five jobs
  await expect(table).toContainText('Dead letter')
  await expect(table).toContainText('Given up on after 5 attempts. It waits for you.')
  await expect(table).toContainText('Provider refused: 421 Service not available')
  await expect(table).toContainText('Retrying')
  await expect(table).toContainText('Attempt 1 of 2 failed; it will try again.')
  await expect(table).toContainText('Email sender')
  await expect(table).toContainText('Export render')
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
  await page.getByLabel('State').selectOption('DeadLetter')
  await expect(table.getByRole('row')).toHaveCount(2)
  await page.getByLabel('State').selectOption('')
  await page.getByLabel('Type').selectOption('export.render')
  await expect(table.getByRole('row')).toHaveCount(3)
})

test('an empty queue says so and offers nothing to act on', async ({ page }) => {
  await fakeJobs(page, 'empty')
  await signIn(page, `jobs-empty-${stamp}@example.com`, 'RTE')
  await openJobs(page)
  await expect(page.getByText('No jobs here')).toBeVisible()
  await expect(page.getByRole('group', { name: 'Waiting' })).toContainText('Nothing is waiting.')
  await expect(page.getByRole('button', { name: /Requeue|Discard job/ })).toHaveCount(0)
})

test('requeueing a dead letter asks first, says what will happen, and sends the job’s version only when confirmed', async ({ page }) => {
  const s = await fakeJobs(page, 'busy')
  await signIn(page, `jobs-requeue-${stamp}@example.com`, 'RTE')
  await openJobs(page)
  const row = page.getByRole('table', { name: 'Background jobs' }).getByRole('row', { name: /Dead letter/ })
  await row.getByRole('button', { name: 'Requeue' }).click()
  const dialog = page.getByRole('dialog', { name: 'Requeue this job?' })
  await expect(dialog).toContainText('fresh set of attempts')
  await expect(dialog).toContainText('Provider refused: 421 Service not available')
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  expect(s.calls).toEqual([])                                          // Cancel sends nothing
  await row.getByRole('button', { name: 'Requeue' }).click()
  await page.getByRole('dialog', { name: 'Requeue this job?' }).getByRole('button', { name: 'Requeue' }).click()
  await expect(page.getByRole('group', { name: 'Dead letters' })).toContainText('None')
  expect(s.calls).toEqual([{ method: 'POST', path: '/api/v1/jobs/job-dead-0001:requeue', ifMatch: '3' }])
})

test('discarding is a destructive confirmation, and a job someone else changed is reported in words and reloaded', async ({ page }) => {
  const s = await fakeJobs(page, 'busy', { staleOnce: true })
  await signIn(page, `jobs-discard-${stamp}@example.com`, 'RTE')
  await openJobs(page)
  const row = () => page.getByRole('table', { name: 'Background jobs' }).getByRole('row', { name: /Dead letter/ })
  await row().getByRole('button', { name: 'Discard' }).click()
  await expect(page.getByRole('dialog', { name: 'Discard this job?' })).toContainText('will never run')
  await page.getByRole('dialog', { name: 'Discard this job?' }).getByRole('button', { name: 'Discard job' }).click()
  await expect(page.getByRole('alert')).toContainText('Someone else changed this job')
  expect(s.calls).toEqual([{ method: 'POST', path: '/api/v1/jobs/job-dead-0001:discard', ifMatch: '3' }])
  await row().getByRole('button', { name: 'Discard' }).click()
  await page.getByRole('dialog', { name: 'Discard this job?' }).getByRole('button', { name: 'Discard job' }).click()
  await expect(page.getByRole('group', { name: 'Dead letters' })).toContainText('None')
  expect(s.calls.at(-1)).toEqual({ method: 'POST', path: '/api/v1/jobs/job-dead-0001:discard', ifMatch: '4' })   // the reloaded version
  await expect(page.getByRole('status')).toContainText('The job was discarded.')
})

for (const theme of ['light', 'dark'] as const) {
  test(`the Background jobs tab is axe-clean in ${theme} mode, with a dialog open too`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: theme })
    await fakeJobs(page, 'busy')
    await signIn(page, `jobs-axe-${theme}-${stamp}@example.com`, 'RTE')
    await openJobs(page)
    await scan(page, `Background jobs (${theme})`)
    await page.getByRole('table', { name: 'Background jobs' }).getByRole('row', { name: /Dead letter/ }).getByRole('button', { name: 'Discard' }).click()
    await expect(page.getByRole('dialog', { name: 'Discard this job?' })).toBeVisible()
    await scan(page, `Discard dialog (${theme})`)
  })
}
