import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the Deployment gate tab of Integrations (REOS-171): the shapes the API returns, the word and tone of every state, and the words of every confirmation. Tested without a browser.
 * A status is a word beside the dot (never colour alone); nothing here is a checkbox or a switch; an action that changes what GitHub is told asks first (rule 9). Times are UTC with the person's own time beside them (D44).
 * ReleaseOS only READS gates here: nothing on this tab certifies a gate or changes a status.
 */
export const MODULE_KEY = 'deployment-gate'

export interface ProtectionApp {
  id: string; appId: number; status: 'Disabled' | 'Active' | 'Revoked'; credentialVersion: number; credentialsSetAt: string | null; lastReceivedAt: string | null; lastDecidedAt: string | null; credentialsStored: boolean; version: number
}
export interface ProtectionRule { id: string; repositoryId: string; repository: string; environmentName: string; gateName: string; status: 'Active' | 'Removed'; createdAt: string; version: number }
export interface ProtectionDecision {
  id: string; repository: string; environmentName: string; ref: string | null; sha: string | null; releaseTrainId: string | null; releaseTitle: string | null; gateName: string | null; gateStatusSeen: string | null
  state: 'Held' | 'Approved' | 'Rejected' | 'Expired'; reason: string; comment: string | null; callbackStatus: 'None' | 'Pending' | 'Sent' | 'Failed'; callbackAttempts: number; lastError: string | null; duplicateCount: number
  receivedAt: string; lastCheckedAt: string | null; decidedAt: string | null; callbackAt: string | null; version: number
}
export interface ProtectionRepository { id: string; fullName: string }
export interface ProtectionState {
  app: ProtectionApp | null; rules: ProtectionRule[]; decisions: ProtectionDecision[]; repositories: ProtectionRepository[]; permissions: Record<string, string>; event: string; limits: string[]
  maxRulesPerEnvironment: number; linkConfigured: boolean; requestUrl: string | null; appManifest: string
}
export interface PassResult { rechecked: number; decided: number; expired: number; delivered: number; deliveryFailed: number }

export const READ_ONLY_NOTE = 'ReleaseOS only reads gates here. It never certifies a gate, waives one or changes any status: a person does that on the release, as before. The rule answers GitHub from what the gate says, and every answer is recorded.'
export const KEY_NOTE = 'The App’s private key and webhook secret are kept only as an encrypted file under your organisation’s own key. They are never shown again, never stored in the database and never logged.'
export const OPT_IN_NOTE = 'The deployment gate is off until an administrator connects a GitHub App and turns it on. While it is off, ReleaseOS answers nothing to GitHub and records nothing.'
export const LINK_MISSING = 'App:PublicBaseUrl is not set on this host, so the comment ReleaseOS leaves on a deployment names the release but cannot link to it. Ask the person who runs ReleaseOS to set it.'
export const HOW_IT_FINDS_THE_RELEASE = 'A deployment is approved only for the exact commit its release certified: the release’s newest GitHub manifest (Release, GitHub manifest) must end at the deployment’s commit. A tag or branch name alone never approves, and a deployment with no commit, or another commit than the certified one, is rejected with the reason.'
export const SETUP_STEPS = [
  'On GitHub, create a new GitHub App for your organisation (a second App: the read-only App that builds manifests never gets write access). Give it Deployments (read and write) and Metadata (read) and nothing else, and subscribe it to “Deployment protection rule”.',
  'Generate a private key (a .pem file), note the App id, and give the webhook a secret of your own (at least 16 characters). The address can be anything for now.',
  'Enter the App id, the private key and the webhook secret below. ReleaseOS asks GitHub what the App holds and refuses an App with more than it needs.',
  'Paste the address ReleaseOS then shows into the App’s webhook setting on GitHub, install the App on the repository, and turn the gate on here.',
  'On GitHub, open the environment’s settings, choose “Deployment protection rules”, and enable this App. Then add a rule below for the same repository and environment.',
]

export interface StateWord { word: string; tone: Tone; detail: string }

export function appState(a: Pick<ProtectionApp, 'status' | 'credentialsStored'>): StateWord {
  if (a.status === 'Revoked') return { word: 'Revoked', tone: 'neutral', detail: 'Final: connect again to start over' }
  if (!a.credentialsStored) return { word: 'No credentials', tone: 'danger', detail: 'Enter the App id, key and secret again' }
  if (a.status === 'Active') return { word: 'Active', tone: 'success', detail: 'Deciding deployments that GitHub sends' }
  return { word: 'Disabled', tone: 'warning', detail: 'Connected, but deciding nothing' }
}

export function decisionState(d: Pick<ProtectionDecision, 'state'>): { word: string; tone: Tone } {
  switch (d.state) {
    case 'Approved': return { word: 'Approved', tone: 'success' }
    case 'Rejected': return { word: 'Rejected', tone: 'danger' }
    case 'Expired': return { word: 'Expired', tone: 'neutral' }
    default: return { word: 'Held', tone: 'warning' }
  }
}

export function answerState(d: Pick<ProtectionDecision, 'state' | 'callbackStatus' | 'callbackAttempts' | 'lastError'>): StateWord {
  if (d.state === 'Held') return { word: 'Waiting', tone: 'warning', detail: 'Nothing is sent to GitHub until the gate decides' }
  if (d.state === 'Expired') return { word: 'Not sent', tone: 'neutral', detail: 'GitHub stopped waiting' }
  if (d.callbackStatus === 'Sent') return { word: 'Sent to GitHub', tone: 'success', detail: 'GitHub has the answer' }
  if (d.callbackStatus === 'Failed') return { word: 'Not delivered', tone: 'danger', detail: d.lastError ?? 'GitHub did not take the answer' }
  return { word: 'Sending', tone: 'warning', detail: d.callbackAttempts > 0 ? 'The last try failed; it will try again' : 'Waiting for the next pass' }
}

export interface DecisionCounts { held: number; approved: number; rejected: number; expired: number; undelivered: number }
export function decisionCounts(rows: Pick<ProtectionDecision, 'state' | 'callbackStatus'>[]): DecisionCounts {
  return {
    held: rows.filter(r => r.state === 'Held').length, approved: rows.filter(r => r.state === 'Approved').length, rejected: rows.filter(r => r.state === 'Rejected').length,
    expired: rows.filter(r => r.state === 'Expired').length, undelivered: rows.filter(r => (r.state === 'Approved' || r.state === 'Rejected') && r.callbackStatus !== 'Sent').length,
  }
}

/** The release a deployment was placed on, or the reason it was not (for the table's second line). */
export const subjectOf = (d: Pick<ProtectionDecision, 'ref' | 'sha'>): string => d.ref ?? (d.sha ? d.sha.slice(0, 7) : '—')

export function ruleBlocked(a: { repositoryId: string; environment: string; gate: string; rules: Pick<ProtectionRule, 'repositoryId' | 'environmentName' | 'status'>[] }): string | null {
  if (a.repositoryId === '') return 'Choose a repository first'
  if (a.environment.trim() === '') return 'Enter the name of the GitHub environment'
  if (a.gate.trim() === '') return 'Enter the name of the gate that must be Certified'
  if (a.rules.some(r => r.status === 'Active' && r.repositoryId === a.repositoryId && r.environmentName.toLowerCase() === a.environment.trim().toLowerCase())) return 'That environment already has a rule: remove it first'
  return null
}

export const enableImpact = 'From now on ReleaseOS answers deployment requests from GitHub: a deployment waits until its release’s gate is Certified, is rejected if the gate Failed or no release is found, and each answer is recorded and sent to GitHub with a comment.'
export const disableImpact = 'ReleaseOS stops answering. Deployments that GitHub sends meanwhile are not recorded and keep waiting on GitHub until someone answers them there or GitHub gives up after 30 days. Deployments already held stay held.'
export const revokeImpact = 'The App’s credentials are deleted and its rules are removed. Every decision already made is kept. Deployments still waiting on GitHub stay waiting until someone answers them there or GitHub gives up after 30 days. This cannot be undone: you connect again as a new connection.'
export const replaceImpact = 'The stored App key and webhook secret are replaced by the new ones. Update the webhook secret on GitHub to match, or ReleaseOS will refuse GitHub’s requests.'
export const addRuleImpact = (repo: string, env: string, gate: string): string => `Deployments to ${env} of ${repo} will wait until gate “${gate}” of the release that lists their tag is Certified, and are rejected if it Failed. Enable this App as a protection rule on that environment in GitHub too.`
export const removeRuleImpact = (repo: string, env: string): string => `Deployments to ${env} of ${repo} will be rejected with “no active protection rule” until the rule is added again or the App is removed from the environment on GitHub. Decisions already made are kept.`
export const checkImpact = 'Looks at the held deployments now instead of at the next pass. It only reads gates.'
