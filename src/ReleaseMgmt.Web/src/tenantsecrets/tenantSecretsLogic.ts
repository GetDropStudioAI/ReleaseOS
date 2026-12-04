/** Tenant secrets (REOS-202): the words and the few decisions the screen makes, kept apart from the component so they are tested without a browser. No type here has a field for a key or a secret. */
import type { Tone } from '../ui/tone.ts'

export interface KeyRow {
  id: string; tenantId: string; keyVersion: number; providerKind: string; kmsKeyRef: string; kekVersion: number; status: 'Active' | 'Retired' | 'Destroyed' | string
  createdAt: string; rewrappedAt: string | null; retiredAt: string | null; destroyedAt: string | null; destroyReason: string | null; version: number
}
export interface TenantInfo { id: string; slug: string; name: string; status: string }
export interface KeyStatus { tenant: TenantInfo; provider: string; keys: KeyRow[]; asOf: string }
export interface AccessEntry { id: string; secretName: string; operation: string; outcome: 'Ok' | 'Denied' | 'Failed' | string; actorUserId: string | null; actorName: string | null; occurredAt: string }
export interface RewrapSummary { tenants: number; keysRewrapped: number; kekVersion: number }
export interface SweepSummary { tenantId: string; reencrypted: number }
export interface ShredResult { tenantId: string; keysDestroyed: number; destroyedAt: string }

/** Who can open the screen: the API's Admin policy (RTE and Release Manager). */
export const isAdminRole = (roles: string[]) => roles.includes('RTE') || roles.includes('ReleaseManager')
export const WHO = 'Release Train Engineers and Release Managers'

const KEY_TONE: Record<string, Tone> = { Active: 'success', Retired: 'neutral', Destroyed: 'danger' }
export const keyTone = (status: string): Tone => KEY_TONE[status] ?? 'neutral'
const OUTCOME_TONE: Record<string, Tone> = { Ok: 'success', Denied: 'warning', Failed: 'danger' }
export const outcomeTone = (outcome: string): Tone => OUTCOME_TONE[outcome] ?? 'neutral'
export const OUTCOME_WORD: Record<string, string> = { Ok: 'Succeeded', Denied: 'Refused', Failed: 'Failed' }
export const outcomeWord = (o: string) => OUTCOME_WORD[o] ?? o

export const PROVIDER_NAMES: Record<string, string> = { Local: 'Local (this host, protected by its Data Protection key ring)', Aws: 'AWS KMS', Azure: 'Azure Key Vault', Gcp: 'Google Cloud KMS' }
export const providerName = (p: string) => PROVIDER_NAMES[p] ?? p

/** What the access log's operation words mean, in plain language. */
const OPERATION_WORD: Record<string, string> = { Read: 'Read', Write: 'Saved', Delete: 'Deleted', Rewrap: 'Re-wrapped', Rotate: 'Rotated', Shred: 'Shredded', Migrate: 'Upgraded' }
export const operationWord = (o: string) => OPERATION_WORD[o] ?? o

export const activeKey = (keys: KeyRow[]): KeyRow | undefined => keys.find(k => k.status === 'Active')
export const isShredded = (keys: KeyRow[]) => keys.length > 0 && keys.every(k => k.status === 'Destroyed')
export const liveKeys = (keys: KeyRow[]) => keys.filter(k => k.status !== 'Destroyed').length

/** The overall state of the tenant's keys, as the panel's chip says it: a dot and words, never colour alone. */
export function overallState(keys: KeyRow[]): { tone: Tone; word: string } {
  if (keys.length === 0) return { tone: 'neutral', word: 'No key yet' }
  if (isShredded(keys)) return { tone: 'danger', word: 'Destroyed' }
  const a = activeKey(keys)
  return a ? { tone: 'success', word: `Active: version ${a.keyVersion}` } : { tone: 'warning', word: 'No active key' }
}

/** Why an action is not offered, in words (the button is described by it), or null when it is. */
export function whyNot(action: 'rotate' | 'rewrap' | 'sweep' | 'shred', keys: KeyRow[]): string | null {
  if (keys.length === 0) return 'The tenant has no key yet. The first one is created when the first secret is saved.'
  if (isShredded(keys)) return 'These keys were destroyed. A destroyed key cannot be rotated, re-wrapped or used again.'
  if (action === 'rotate' && !activeKey(keys)) return 'There is no active key to rotate.'
  if (action === 'sweep' && keys.length < 2) return 'Only one key version exists, so every secret is already under it.'
  return null
}

/** Shredding is confirmed by typing the tenant's slug back (case-insensitive, like the column) and giving a reason. */
export const slugMatches = (typed: string, slug: string) => typed.trim() !== '' && typed.trim().toLowerCase() === slug.toLowerCase()
export const REASON_MAX = 500
export const reasonOk = (reason: string) => reason.trim().length > 0 && reason.trim().length <= REASON_MAX
export const canShred = (typed: string, slug: string, reason: string) => slugMatches(typed, slug) && reasonOk(reason)

/** The sentence that says what is missing from the shred dialog, so the disabled button is explained. */
export function shredHint(typed: string, slug: string, reason: string): string {
  if (!slugMatches(typed, slug)) return `Type ${slug} to enable the button.`
  if (!reasonOk(reason)) return reason.trim().length > REASON_MAX ? `The reason is at most ${REASON_MAX} characters.` : 'Give a reason to enable the button.'
  return 'Both are given. The button is on.'
}

export const ROTATE_CONSEQUENCES = [
  'A new data key becomes the active key; the current one is retired.',
  'Secrets already saved keep working: the retired key still decrypts them.',
  'Each secret is re-encrypted under the new key the next time it is saved, or all at once with "Re-encrypt secrets".',
  'Nothing stops while this happens. The change is recorded in the audit history with your name and the time.',
]

export const SHRED_CONSEQUENCES = [
  'Every encryption key of this tenant is destroyed, and the key that protects them is destroyed at the key provider.',
  'Every stored connector credential, AI key and GitHub App key of this tenant becomes unreadable, for good, in backups too. They must be entered again.',
  'This cannot be undone, and the tenant can never get a new key. A returning customer is a new tenant.',
  'It is recorded in the audit history and the access log with your name, the time and your reason.',
]

export const KEEP_COPIES = 'A copy of the key files made outside this host before the shred (an off-box backup of the secrets folder) can still read an older database copy. Delete those copies too.'

/** One line for what a rewrap did, said in words. */
export function rewrapSentence(r: RewrapSummary): string {
  return r.keysRewrapped === 0 ? 'Nothing needed re-wrapping.' : `${r.keysRewrapped} data ${r.keysRewrapped === 1 ? 'key was' : 'keys were'} re-wrapped under key-encryption key version ${r.kekVersion}. No secret was touched and nothing stopped.`
}
export function sweepSentence(s: SweepSummary): string {
  return s.reencrypted === 0 ? 'Every secret is already under the active key.' : `${s.reencrypted} ${s.reencrypted === 1 ? 'secret was' : 'secrets were'} re-encrypted under the active key.`
}
