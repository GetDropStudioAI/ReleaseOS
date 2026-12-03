import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the Leadership page (REOS-219): the shapes GET /api/v1/leadership returns (the weekly digest's own model, so the page and the email agree to the figure), and the words
 * and shapes it draws. Read-only: nothing here sends anything to the server. Health is the digest's three words with a shape each (never colour alone). Tested without a browser.
 */
export interface Figure { value: number | null; why: string | null }
export interface Headline { inFlight: number; onTrack: number; atRisk: number; offTrack: number; previousAt: string | null; previousInFlight: number | null; previousOnTrack: number | null; previousAtRisk: number | null; previousOffTrack: number | null }
export interface LeadRelease { key: string; name: string; workspace: string; target: string; status: string; health: string; reason: string; owner: string; link: string | null; overdue: boolean }
export interface GateLine { gate: string; release: string; dueOn: string | null }
export interface MilestoneLine { milestone: string; release: string; dueOn: string; daysLate: number | null }
export interface Decision { title: string; detail: string; release: string; dueAtUtc: string; actionBy: string | null }
export interface LeadershipModel {
  generatedAtUtc: string; weekFromUtc: string; zoneId: string; workspaces: string[]; headline: Headline
  releases: LeadRelease[]; releasesNotShown: number
  gates: { passedThisWeek: number; waiversGranted: number; dueNextWeek: GateLine[]; dueNextWeekCount: number; overdue: GateLine[]; overdueCount: number }
  milestones: { hitThisWeek: number; slipped: MilestoneLine[]; slippedCount: number; dueNextWeek: MilestoneLine[]; dueNextWeekCount: number }
  delivery: { changeFailureThisWeek: Figure; releasesFinishedThisWeek: number; changeFailureTrend: Figure; releasesFinishedTrend: number; rollbacksThisWeek: Figure; rollbacksWeeklyAverage: Figure; deploymentsThisWeek: Figure; deploymentsWeeklyAverage: Figure }
  decisions: Decision[]; decisionsNotShown: number; noDataReason: string | null
}
export interface Leadership { model: LeadershipModel; scope: 'Workspace' | 'AllReadable'; quality: { generatedAtUtc: string; sources: string[]; gaps: { figure: string; why: string }[] } }

export const SCOPES = [{ value: 'Workspace', label: 'This workspace' }, { value: 'AllReadable', label: 'Every workspace I can read' }]

export const HEALTH_WORDS = ['On track', 'At risk', 'Off track'] as const
/** A shape beside the word: circle, triangle, square (the digest's own, ExecDigestHealth.Shape). */
export const healthShape = (h: string) => (h === 'Off track' ? '■' : h === 'At risk' ? '▲' : '●')
export const healthTone = (h: string): Tone => (h === 'Off track' ? 'danger' : h === 'At risk' ? 'warning' : 'success')

/** The week-on-week change of one count, in words: "+1 since the last digest", "No change", or why there is nothing to compare. */
export function changeText(now: number, before: number | null): string {
  if (before === null) return 'No earlier digest to compare with'
  const d = now - before
  return d === 0 ? 'No change since the last digest' : `${d > 0 ? '+' : '−'}${Math.abs(d)} since the last digest`
}
/** A change is only worth a tone when it is worse (more at risk or off track) or better (fewer); on track going up is better. */
export function changeTone(now: number, before: number | null, worseWhenUp: boolean): Tone {
  if (before === null || now === before) return 'neutral'
  return (now > before) === worseWhenUp ? 'warning' : 'success'
}

/** A figure that could not be computed is a dash; the reason is shown beside it (never zero). */
export const figureText = (f: Figure, unit = '') => (f.value === null ? '—' : `${Math.round(f.value * 10) / 10}${unit}`)
export const figureWhy = (f: Figure) => (f.value === null ? (f.why ?? 'It could not be worked out.') : null)

/** The digest writes decision times as "2026-12-09 14:00 UTC"; the page shows them with the person's own time beside. */
export function decisionInstant(text: string): string | null {
  const m = /^(\d{4}-\d{2}-\d{2}) (\d{2}:\d{2}) UTC$/.exec(text)
  return m ? `${m[1]}T${m[2]}:00Z` : null
}

/** "Mon 14 Dec": a UTC date shown as the UTC day (the page says so in its column headings). */
export function utcDate(day: string): string {
  const d = new Date(`${day}T00:00:00Z`)
  if (Number.isNaN(d.getTime())) return day
  return d.toLocaleDateString('en-GB', { weekday: 'short', day: 'numeric', month: 'short', timeZone: 'UTC' })
}

export const plural = (n: number, one: string, many = one + 's') => `${n} ${n === 1 ? one : many}`
export const moreText = (shown: number, total: number) => (total > shown ? `and ${total - shown} more` : null)
