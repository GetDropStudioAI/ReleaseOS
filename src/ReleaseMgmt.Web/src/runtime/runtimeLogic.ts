/** Runtime settings (REOS-212): the words, and the few decisions the screen makes, kept apart from the component so they are tested without a browser. */
import type { Tone } from '../ui/tone.ts'

export interface PdfLicence { state: 'NotSet' | 'SetByDeployment' | 'SetHere'; tier: string | null; readOnly: boolean; ready: boolean; problem: string | null; confirmedBy: string | null; confirmedAt: string | null; tiers: string[] }
export interface AiCredential { provider: string; providerSource: 'Deployment' | 'Settings' | 'Default'; providerReadOnly: boolean; providers: string[]; keyRequired: boolean; keyPresent: boolean; keyChangedBy: string | null; keyChangedAt: string | null }
export interface RuntimeView { pdf: PdfLicence; ai: AiCredential; problem: string | null }
export interface ConnectionResult { outcome: 'Works' | 'Refused' | 'NoKey' | 'Unreachable'; message: string }

export const LICENCE_TERMS_URL = 'https://www.questpdf.com/license/'
export const LICENCE_PATH = '/runtime-settings'

/** What each tier means, in plain words. QuestPDF's own terms (linked on the screen) are the authority; ReleaseOS does not decide eligibility. */
export const TIER_WORDS: Record<string, { name: string; text: string }> = {
  Community: { name: 'Community', text: 'Free of charge, for organisations that meet QuestPDF\'s eligibility conditions (they depend on the size of the organisation and on non-commercial or open-source use). If you are not sure you qualify, you do not.' },
  Professional: { name: 'Professional', text: 'A paid licence bought from QuestPDF, for organisations with a limited number of developers working with the library.' },
  Enterprise: { name: 'Enterprise', text: 'A paid licence bought from QuestPDF, with no limit on the number of developers.' },
}

export const NO_LICENCE_YET = 'No PDF licence has been chosen, so PDF exports are refused. ReleaseOS does not pick one for you: the licence is a legal choice of the organisation that runs it.'

export function licenceState(p: PdfLicence): { tone: Tone; word: string } {
  if (p.state === 'SetByDeployment') return p.ready ? { tone: 'success', word: `Set by the deployment: ${p.tier}` } : { tone: 'danger', word: 'Set by the deployment, but not valid' }
  if (p.state === 'SetHere') return { tone: 'success', word: `${p.tier} chosen` }
  return { tone: 'warning', word: 'Not chosen' }
}

export function keyState(a: AiCredential): { tone: Tone; word: string } {
  if (!a.keyRequired) return { tone: 'neutral', word: 'Not needed for this provider' }
  return a.keyPresent ? { tone: 'success', word: 'A key is saved' } : { tone: 'warning', word: 'No key saved' }
}

export const PROVIDER_NAMES: Record<string, string> = { anthropic: 'Anthropic (Claude)', fake: 'Built-in test provider (no network, no key)' }
export const providerName = (p: string) => PROVIDER_NAMES[p] ?? p

export function sourceWords(a: AiCredential): string {
  return a.providerSource === 'Deployment' ? 'Set by the deployment (Ai:Provider), so it is read-only here.' : a.providerSource === 'Settings' ? 'Chosen on this screen.' : 'The default. Nobody has chosen one on this screen.'
}

export function outcomeTone(o: ConnectionResult['outcome']): Tone { return o === 'Works' ? 'success' : o === 'Refused' ? 'danger' : 'warning' }
export const OUTCOME_WORD: Record<ConnectionResult['outcome'], string> = { Works: 'Works', Refused: 'Refused', NoKey: 'No key', Unreachable: 'Not reachable' }

/** True for the export refusals that a licence choice fixes (missing, or a tier that is not one). */
export function isLicenceProblem(message: string | null | undefined): boolean {
  return !!message && /QuestPDF licence|Pdf:QuestPdfLicense/i.test(message)
}

/** Who can open the screen: the API's Admin policy (RTE and Release Manager). */
export const isAdminRole = (roles: string[]) => roles.includes('RTE') || roles.includes('ReleaseManager')

export const CONFIRM_LICENCE = 'I have checked that my organisation is eligible for this licence tier under QuestPDF\'s licence terms.'
