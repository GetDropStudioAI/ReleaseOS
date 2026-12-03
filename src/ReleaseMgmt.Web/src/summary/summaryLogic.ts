import type { Tone } from '../ui'
import type { SummaryClaim, SummaryFacts, SummaryNarrative } from './summaryApi.ts'

/** The pure parts of the readiness summary panel (REOS-189; D58): words, tones, grouping and citations. Tested without a browser. Status is never colour alone: a claim's state is always a chip with its word. */
export const stateWord = (s: SummaryClaim['state']): string => (s === 'Attention' ? 'Needs attention' : s === 'Ok' ? 'Met' : 'Open')
export const stateTone = (s: SummaryClaim['state']): Tone => (s === 'Attention' ? 'danger' : s === 'Ok' ? 'success' : 'neutral')

export const typeWord = (t: string): string => (t === 'KnownIssue' ? 'known issue' : t.toLowerCase())

/** The row a claim comes from opens on its own page (a gate's row on the gate's page). */
export const openLabel = (c: SummaryClaim): string => `Open ${typeWord(c.ref.type)} (${c.id})`

export function bySection(f: SummaryFacts): { section: string; total: number; attention: number; claims: SummaryClaim[] }[] {
  return f.counts.map(c => ({ ...c, claims: f.claims.filter(x => x.section === c.section) }))
}

/** One sentence from the same claims the list shows, so it cannot disagree with them. */
export function headline(f: SummaryFacts): string {
  if (!f.summarised) return f.message ?? 'This release is not summarised.'
  const n = f.claims.filter(c => c.state === 'Attention').length
  const ready = f.ready ? `Ready for ${f.target}.` : `Not ready for ${f.target}.`
  return n === 0 ? `${ready} Nothing failed or needs attention across ${f.claims.length} items.` : `${ready} ${n} of ${f.claims.length} items failed or need attention.`
}

export type Piece = { kind: 'text'; text: string } | { kind: 'cite'; id: string }

/** Splits AI wording into text and citation markers such as [C4], so each citation can link to the claim it names. Only ids that exist become links. */
export function pieces(text: string, known: ReadonlySet<string>): Piece[] {
  const out: Piece[] = []
  let last = 0
  for (const m of text.matchAll(/\[(C\d{1,4})\]/g)) {
    const at = m.index ?? 0
    if (at > last) out.push({ kind: 'text', text: text.slice(last, at) })
    out.push(known.has(m[1]) ? { kind: 'cite', id: m[1] } : { kind: 'text', text: m[0] })
    last = at + m[0].length
  }
  if (last < text.length) out.push({ kind: 'text', text: text.slice(last) })
  return out
}

export interface WordingNotice { tone: Tone; title: string; body: string }

/** What to say about the AI wording when there is no text to show. Null when there is text. */
export function narrativeNotice(n: SummaryNarrative): WordingNotice | null {
  if (n.withheld) return { tone: 'warning', title: 'The AI wording was held back', body: `${n.withheldReason ?? 'It did not match the list.'} The list above is the summary; every failure is on it.` }
  if (n.text) return null
  const why = n.detail ? ` ${n.detail}` : ''
  switch (n.outcome) {
    case 'AllowanceReached': case 'RateLimited': return { tone: 'warning', title: 'AI wording is not available right now', body: `The AI allowance stopped this request.${why}` }
    case 'ModuleOff': case 'KillSwitch': case 'WorkspacePaused': case 'OptedOut': case 'NotConfigured': case 'NoKey': return { tone: 'neutral', title: 'AI wording is not available', body: `AI is not set up to answer in this workspace.${why}` }
    default: return { tone: 'danger', title: 'AI wording could not be produced', body: `The request ended as ${n.outcome}.${why}` }
  }
}
