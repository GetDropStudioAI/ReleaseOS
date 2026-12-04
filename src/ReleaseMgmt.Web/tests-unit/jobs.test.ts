import assert from 'node:assert/strict'
import test from 'node:test'
import { STATUS_FILTERS, canDiscard, canRequeue, depthDetail, discardImpact, jobState, requeueImpact, typeLabel, waitText, type JobSummary, type JobView } from '../src/jobs/jobsLogic.ts'
import { TABS } from '../src/integrations/integrationsLogic.ts'

// REOS-201: the pure parts of the Background jobs tab. A state is a word with a tone, a destructive action says what it will do, and nothing here can hold a payload.

const job = (o: Partial<JobView> = {}): JobView => ({
  id: 'job-0123456789', type: 'email.pass', status: 'DeadLetter', priority: 0, runAt: '2026-12-04T10:00:00Z', attemptCount: 5, maxAttempts: 5, leaseOwner: null, leaseExpiresAt: null, startedAt: null, finishedAt: '2026-12-04T10:05:00Z',
  lastError: 'The provider refused five times', createdAt: '2026-12-04T09:00:00Z', version: 3, tenantId: 'default', idempotencyKey: null, ...o,
})
const summary = (o: Partial<JobSummary> = {}): JobSummary => ({ queued: 0, running: 0, retrying: 0, deadLetter: 0, doneLast24Hours: 0, oldestWaitingSeconds: null, types: [], asOf: '2026-12-04T10:00:00Z', ...o })

test('every state is a word with a tone, never a colour alone', () => {
  const words = (['Queued', 'Running', 'Retrying', 'Done', 'DeadLetter', 'Discarded'] as const).map(s => jobState(job({ status: s })))
  assert.deepEqual(words.map(w => w.word), ['Waiting', 'Running', 'Retrying', 'Done', 'Dead letter', 'Discarded'])
  assert.deepEqual(words.map(w => w.tone), ['neutral', 'info', 'warning', 'success', 'danger', 'neutral'])
  assert.ok(words.every(w => w.detail.length > 0))
  assert.match(jobState(job({ status: 'Retrying', attemptCount: 2, maxAttempts: 5 })).detail, /Attempt 2 of 5/)
  assert.match(jobState(job({ attemptCount: 1 })).detail, /1 attempt\./)
})

test('only a dead letter can be requeued and only a job that has not finished can be discarded', () => {
  assert.deepEqual((['Queued', 'Running', 'Retrying', 'Done', 'DeadLetter', 'Discarded'] as const).map(s => canRequeue({ status: s })), [false, false, false, false, true, false])
  assert.deepEqual((['Queued', 'Running', 'Retrying', 'Done', 'DeadLetter', 'Discarded'] as const).map(s => canDiscard({ status: s })), [true, false, true, false, true, false])
})

test('each confirmation says what will happen, and the reason the job gave up is in it', () => {
  assert.match(requeueImpact(job()), /fresh set of attempts/)
  assert.match(requeueImpact(job()), /The provider refused five times/)
  assert.match(requeueImpact(job({ lastError: null })), /not recorded/)
  assert.match(discardImpact(job()), /will never run/)
  assert.match(discardImpact(job({ status: 'Queued' })), /has not finished/)
})

test('types read as words, an unknown type reads as itself', () => {
  assert.equal(typeLabel('email.pass'), 'Email sender'); assert.equal(typeLabel('export.render'), 'Export render'); assert.equal(typeLabel('x.y'), 'x.y')
})

test('a wait reads in the largest sensible unit, and nothing waiting says so', () => {
  assert.deepEqual([waitText(null), waitText(1), waitText(45), waitText(60), waitText(150), waitText(3600), waitText(7200), waitText(3 * 86_400)],
    ['Nothing is waiting', '1 second', '45 seconds', '1 minute', '2 minutes', '1 hour', '2 hours', '3 days'])
  assert.equal(depthDetail(summary()), 'Nothing is waiting.')
  assert.equal(depthDetail(summary({ oldestWaitingSeconds: 150 })), 'The oldest job has waited 2 minutes.')
})

test('the filters offer every state once and the tab is registered', () => {
  assert.equal(new Set(STATUS_FILTERS.map(f => f.value)).size, STATUS_FILTERS.length)
  assert.equal(TABS.find(t => t.id === 'jobs')?.label, 'Background jobs')
})
