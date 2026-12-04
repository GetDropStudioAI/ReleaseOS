import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the Background jobs tab (REOS-201): the shapes the API returns, the word and tone of each job state (a status is always a word beside the dot), what each confirmation says it will do,
 * and how long a wait reads. Tested without a browser (tests-unit/jobs.test.ts). No payload is ever returned by the API, so none can be shown here.
 */
export type JobStatus = 'Queued' | 'Running' | 'Retrying' | 'Done' | 'DeadLetter' | 'Discarded'
export interface JobView {
  id: string; type: string; status: JobStatus; priority: number; runAt: string; attemptCount: number; maxAttempts: number; leaseOwner: string | null; leaseExpiresAt: string | null
  startedAt: string | null; finishedAt: string | null; lastError: string | null; createdAt: string; version: number; tenantId: string; idempotencyKey: string | null
}
export interface JobTypeCount { type: string; queued: number; running: number; retrying: number; deadLetter: number }
export interface JobSummary { queued: number; running: number; retrying: number; deadLetter: number; doneLast24Hours: number; oldestWaitingSeconds: number | null; types: JobTypeCount[]; asOf: string }

export interface Word { word: string; tone: Tone; detail: string }

export const STATUS_FILTERS: { value: '' | JobStatus; label: string }[] = [
  { value: '', label: 'All states' }, { value: 'DeadLetter', label: 'Dead letters' }, { value: 'Retrying', label: 'Retrying' }, { value: 'Running', label: 'Running' }, { value: 'Queued', label: 'Waiting' },
  { value: 'Done', label: 'Done' }, { value: 'Discarded', label: 'Discarded' },
]

export function jobState(j: Pick<JobView, 'status' | 'attemptCount' | 'maxAttempts'>): Word {
  switch (j.status) {
    case 'Queued': return { word: 'Waiting', tone: 'neutral', detail: 'Queued, not started.' }
    case 'Running': return { word: 'Running', tone: 'info', detail: `Attempt ${j.attemptCount} of ${j.maxAttempts}.` }
    case 'Retrying': return { word: 'Retrying', tone: 'warning', detail: `Attempt ${j.attemptCount} of ${j.maxAttempts} failed; it will try again.` }
    case 'Done': return { word: 'Done', tone: 'success', detail: 'Finished.' }
    case 'DeadLetter': return { word: 'Dead letter', tone: 'danger', detail: `Given up on after ${j.attemptCount} attempt${j.attemptCount === 1 ? '' : 's'}. It waits for you.` }
    case 'Discarded': return { word: 'Discarded', tone: 'neutral', detail: 'Someone chose not to run it.' }
  }
}

const LABELS: Record<string, string> = {
  'email.pass': 'Email sender', 'export.render': 'Export render', 'export.maintenance': 'Export retention', 'jobs.maintenance': 'Queue housekeeping',
}
export const typeLabel = (t: string) => LABELS[t] ?? t

/** "45 seconds", "3 minutes", "2 hours", "5 days": how long something has waited, from the server's own clock. */
export function waitText(seconds: number | null): string {
  if (seconds === null) return 'Nothing is waiting'
  if (seconds < 60) return `${seconds} second${seconds === 1 ? '' : 's'}`
  const m = Math.floor(seconds / 60)
  if (m < 60) return `${m} minute${m === 1 ? '' : 's'}`
  const h = Math.floor(m / 60)
  if (h < 48) return `${h} hour${h === 1 ? '' : 's'}`
  const d = Math.floor(h / 24)
  return `${d} day${d === 1 ? '' : 's'}`
}

export const canRequeue = (j: Pick<JobView, 'status'>) => j.status === 'DeadLetter'
export const canDiscard = (j: Pick<JobView, 'status'>) => j.status === 'DeadLetter' || j.status === 'Queued' || j.status === 'Retrying'

export const requeueImpact = (j: JobView) =>
  `${typeLabel(j.type)} goes back in the queue with a fresh set of attempts and runs again as soon as a worker is free. The alert for it is resolved. The reason it gave up was: ${j.lastError ?? 'not recorded'}. If that has not been fixed it will fail the same way.`
export const discardImpact = (j: JobView) =>
  j.status === 'DeadLetter'
    ? `${typeLabel(j.type)} will never run. The work it was for stays undone. The alert for it is resolved, and the job stays in the history as discarded.`
    : `${typeLabel(j.type)} has not finished and will never run. The job stays in the history as discarded.`

export function depthDetail(s: JobSummary): string {
  return s.oldestWaitingSeconds === null ? 'Nothing is waiting.' : `The oldest job has waited ${waitText(s.oldestWaitingSeconds)}.`
}
