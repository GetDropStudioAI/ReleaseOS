import type { Finding, Rule, Severity } from './dataQualityApi.ts'
import type { Tone } from '../ui/tone.ts'

/** Severity is a word and a chip (a dot and the word), never colour alone. */
export const SEVERITY_WORD: Record<Severity, string> = { NeedsAction: 'Needs action', WorthALook: 'Worth a look' }
export const severityTone = (s: Severity): Tone => (s === 'NeedsAction' ? 'danger' : 'warning')

export const MIN_REASON = 10
export const MUTE_DAYS = [{ value: '7', label: '7 days' }, { value: '14', label: '14 days' }, { value: '30', label: '30 days' }, { value: '60', label: '60 days' }, { value: '90', label: '90 days' }]

/** The words after the count in the navigation badge (CountBadge puts the number in front: "27 findings need action"). */
export const badgeLabel = (n: number) => (n === 1 ? 'finding needs action' : 'findings need action')

export interface RuleGroup { rule: Rule; findings: Finding[] }

/** The findings under their rule (so the rule's name, threshold and plain-words explanation are said once), Needs action first, then in the rule order the server sent. */
export function byRule(rules: Rule[], findings: Finding[], severity: string, group: string): RuleGroup[] {
  const keep = (f: Finding) => (severity === '' || f.severity === severity) && (group === '' || f.group === group)
  return rules
    .map((rule, i) => ({ rule, i, findings: findings.filter(f => f.ruleKey === rule.key && keep(f)) }))
    .filter(g => g.findings.length > 0)
    .sort((a, b) => (a.rule.severity === b.rule.severity ? a.i - b.i : a.rule.severity === 'NeedsAction' ? -1 : 1))
    .map(({ rule, findings: f }) => ({ rule, findings: f }))
}

export const groupsOf = (rules: Rule[]) => [...new Set(rules.map(r => r.group))]

/** A reason the person typed: trimmed, and long enough to tell the next person what was decided. Null when fine, else the words. */
export function reasonProblem(text: string): string | null {
  const t = text.trim()
  return t.length < MIN_REASON ? `Say why in at least ${MIN_REASON} characters, so the next person knows what was decided.` : t.length > 500 ? 'The reason may be at most 500 characters.' : null
}

/** Only a Release Manager or RTE may mute; the badge is theirs too (the server refuses anyone else). */
export const mayAct = (roles: string[]) => roles.includes('RTE') || roles.includes('ReleaseManager')
