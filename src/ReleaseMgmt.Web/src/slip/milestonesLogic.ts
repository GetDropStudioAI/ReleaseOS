import type { Tone } from '../ui/tone.ts'

/**
 * The Milestones screen's pure parts (REOS-216): the types of GET /api/v1/milestones, the five status words with their shapes and tones, slip in words, the query, the counts.
 * Slip is the current due date minus the original date in the audit trail; nothing here computes it, the server does and the tests cross-check it.
 */
export const STATUSES = ['On track', 'At risk', 'Late', 'Done', 'Done late'] as const
export type Status = (typeof STATUSES)[number]

/** A shape for every word, so status is never colour alone (D41): circle, triangle, square, tick, diamond. */
export const STATUS_SHAPE: Record<Status, string> = { 'On track': '●', 'At risk': '▲', Late: '■', Done: '✓', 'Done late': '◆' }
export const STATUS_TONE: Record<Status, Tone> = { 'On track': 'success', 'At risk': 'warning', Late: 'danger', Done: 'success', 'Done late': 'warning' }
export const isStatus = (s: string): s is Status => (STATUSES as readonly string[]).includes(s)

/** The rule as shown on screen. The server sends the same text with the list; this is the copy used before it arrives and in the tests. */
export const RULE_WORDS: Record<Status, string> = {
  'On track': 'Not done, due in more than 5 business days, and nothing it depends on finishes after it is due.',
  'At risk': 'Not done and due within 5 business days, or something it depends on finishes after it is due.',
  Late: 'Not done and past its due date.',
  Done: 'Finished on or before its due date.',
  'Done late': 'Finished after its due date.',
}

export interface SlipLate { dependencyId: string; dependsOnId: string; name: string; trainTitle: string; finishesOn: string; days: number; finishedAlready: boolean }
export interface SlipRow {
  id: string; trainId: string; trainTitle: string; releaseKey: string | null; trainStatus: string; name: string; dueOn: string; originalDueOn: string; slipDays: number; status: Status
  done: boolean; doneAt: string | null; ownerUserId: string | null; ownerTeamId: string | null; owner: string | null; version: number
  needsCount: number; neededByCount: number; late: SlipLate[]; onCriticalPath: boolean
}
export interface SlipList { rule: string; rows: SlipRow[] }
export interface SlipMove { at: string; byUserId: string | null; by: string | null; from: string; to: string; days: number; reason: string | null; kind: string }
export interface SlipLink { dependencyId: string; milestoneId: string; name: string; trainId: string; trainTitle: string; dueOn: string; status: Status; done: boolean; finishesOn: string; late: boolean; lateDays: number }
export interface SlipDetail { milestone: SlipRow; originalRecorded: boolean; targetDate: string; moves: SlipMove[]; needs: SlipLink[]; neededBy: SlipLink[] }
export interface SlipPath { trainId: string; trainTitle: string; targetDate: string; chain: SlipRow[]; spanDays: number; daysBeforeTarget: number }

export const plural = (n: number, one: string, many = `${one}s`) => `${n} ${Math.abs(n) === 1 ? one : many}`

/** Slip in words: "On plan", "Slipped 7 days" (later than first planned) or "3 days earlier". */
export function slipWords(days: number): string {
  if (days === 0) return 'On plan'
  return days > 0 ? `Slipped ${plural(days, 'day')}` : `${plural(-days, 'day')} earlier`
}

/** A move in words: "16 Oct to 19 Oct, 3 days later". */
export function moveWords(m: Pick<SlipMove, 'from' | 'to' | 'days'>): string {
  return `${m.from} to ${m.to}, ${m.days > 0 ? `${plural(m.days, 'day')} later` : `${plural(-m.days, 'day')} earlier`}`
}

export interface SlipFilters { trainId?: string; owner?: string; team?: string; status?: string; sort?: string }

/** The query of the list. The status is not sent to the list (the tabs filter the loaded rows and show every count), but it is part of the Export menu's query. */
export function slipQuery(f: SlipFilters, withStatus = false): string {
  const p = new URLSearchParams()
  if (f.trainId) p.set('trainId', f.trainId)
  if (f.owner) p.set('owner', f.owner)
  if (f.team) p.set('team', f.team)
  if (withStatus && f.status) p.set('status', f.status)
  if (f.sort) p.set('sort', f.sort)
  const s = p.toString()
  return s ? `?${s}` : ''
}

export const countByStatus = (rows: SlipRow[]): Record<Status, number> => {
  const c: Record<Status, number> = { 'On track': 0, 'At risk': 0, Late: 0, Done: 0, 'Done late': 0 }
  for (const r of rows) if (isStatus(r.status)) c[r.status]++
  return c
}

export const slippedCount = (rows: SlipRow[]) => rows.filter(r => r.slipDays > 0).length

/** Planners (RTE, Release Manager) add and remove dependencies, as they edit milestones; everyone else reads. */
export const canPlanDependencies = (roles: string[]) => roles.includes('RTE') || roles.includes('ReleaseManager')

/** What to put in the "Depends on" select: every other milestone not already needed, nearest date first, named with its release so two "UAT sign-off" can be told apart. */
export function dependencyChoices(rows: SlipRow[], detail: SlipDetail): { value: string; label: string }[] {
  const taken = new Set(detail.needs.map(n => n.milestoneId))
  return rows.filter(r => r.id !== detail.milestone.id && !taken.has(r.id))
    .sort((a, b) => a.dueOn.localeCompare(b.dueOn) || a.name.localeCompare(b.name) || a.id.localeCompare(b.id))
    .map(r => ({ value: r.id, label: `${r.name} · ${r.trainTitle} · due ${r.dueOn}` }))
}

/** "3 milestones across 31 days; the last one is due 20 days before the release target (2026-11-30)." */
export function pathSummary(p: SlipPath): string {
  if (p.chain.length === 0) return 'No milestone of this release is part of a chain of dependencies yet.'
  const before = p.daysBeforeTarget >= 0 ? `${plural(p.daysBeforeTarget, 'day')} before` : `${plural(-p.daysBeforeTarget, 'day')} after`
  return `${plural(p.chain.length, 'milestone')} across ${plural(p.spanDays, 'day')}; the last one is due ${before} the release target (${p.targetDate}).`
}

/** The late flag in words, with its shape for the screen: "▲ Late dependency: Code complete (R26.10) finishes 2026-10-26, 4 days after it is due". */
export function lateWords(l: SlipLate): string {
  return `${l.name} (${l.trainTitle}) ${l.finishedAlready ? 'was finished' : 'finishes'} ${l.finishesOn}, ${plural(l.days, 'day')} after it is due`
}
