import type { Tone } from '../ui'
import type { AccuracyBand, RiskEvidence, RiskExplanation, RiskFactor, RiskView } from './riskApi.ts'

/** The pure parts of the release risk panel (REOS-187; D58): words, tones and links. Tested without a browser. Status is never colour alone: a level is always a chip with its word. */
export const levelWord = (level: string | null): string => (level ? `${level} risk` : 'Not scored')
export const levelTone = (level: string | null): Tone => (level === 'Low' ? 'success' : level === 'Medium' ? 'warning' : level === 'High' || level === 'Critical' ? 'danger' : 'neutral')

export const pointsWord = (f: RiskFactor): string => (f.applied ? `Adds ${f.points} of ${f.maxPoints}` : 'Not applied')
export const pointsTone = (f: RiskFactor): Tone => (f.applied ? 'warning' : 'neutral')

/** One sentence that says what the list adds up to. It is built from the same factors the list shows, so it cannot disagree with them. */
export function riskSentence(v: RiskView): string {
  if (!v.scored || v.level === null || v.score === null) return v.message ?? 'This release is not scored.'
  const applied = v.factors.filter(f => f.applied)
  const n = applied.length
  const from = n === 0 ? 'no factor applied' : `${n} ${n === 1 ? 'factor' : 'factors'} added up: ${applied.map(f => `${f.label} +${f.points}`).join(', ')}`
  return `${levelWord(v.level)}: score ${v.score}; ${from}. ${v.levelRule}`
}

export const shortHash = (h: string): string => h.slice(0, 12)

/** Where an evidence reference opens, or null when the reference is plain words (a freeze window has no page of its own). */
export function evidencePath(e: RiskEvidence, trainId: string): string | null {
  const t = encodeURIComponent(trainId)
  if (e.type === 'Gate') return `/trains/${t}/gates/${encodeURIComponent(e.id)}`
  if (e.type === 'Train') return `/trains/${encodeURIComponent(e.id)}`
  return null
}

export interface WordingNotice { tone: Tone; title: string; body: string }

/** What to say about the AI wording when there is no text to show: it was held back, or no call could be made. Null when there is text. */
export function wordingNotice(ex: RiskExplanation): WordingNotice | null {
  if (ex.withheld) return { tone: 'warning', title: 'The AI wording was held back', body: `${ex.withheldReason ?? 'It did not match the computed score.'} The factor list above is the score; the wording is only an aid.` }
  if (ex.text) return null
  const why = ex.detail ? ` ${ex.detail}` : ''
  switch (ex.outcome) {
    case 'AllowanceReached': case 'RateLimited': return { tone: 'warning', title: 'AI wording is not available right now', body: `The AI allowance stopped this request.${why}` }
    case 'ModuleOff': case 'KillSwitch': case 'WorkspacePaused': case 'OptedOut': case 'NotConfigured': case 'NoKey': return { tone: 'neutral', title: 'AI wording is not available', body: `AI is not set up to answer in this workspace.${why}` }
    default: return { tone: 'danger', title: 'AI wording could not be produced', body: `The request ended as ${ex.outcome}.${why}` }
  }
}

export const bandLine = (b: AccuracyBand): string =>
  b.releases === 0 ? `${b.level}: no closed release yet` : `${b.level}: ${b.failed} of ${b.releases} failed (${b.failureRatePercent ?? 0}%)${b.withIssues ? `, ${b.withIssues} with issues` : ''}`

export const outcomeWord = (o: string): string => (o === 'SuccessfulWithIssues' ? 'Successful with issues' : o)
