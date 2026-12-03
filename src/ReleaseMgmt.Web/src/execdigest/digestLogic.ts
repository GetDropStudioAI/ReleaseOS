import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the Executive digest screen (REOS-214): the shapes the API returns, the words of each state and each confirmation, and the summary of a send. Tested without a browser.
 * Selects, buttons and dialogs only (rule 9): a choice is a native select, the opt-in is a button that asks first, never a checkbox or a switch. Times are UTC with the person's own time beside them (D44).
 */
export interface DigestSettings {
  configured: boolean; enabled: boolean; scope: 'Workspace' | 'AllReadable'; weekDay: number; weekDayName: string; sendTime: string; zoneId: string; subject: string
  senderUserId: string | null; senderName: string | null; enabledAt: string | null; nextFireAt: string | null; version: number | null
}
export interface DigestRecipient { id: string; kind: 'Internal' | 'External'; userId: string | null; name: string; address: string; unsubscribed: boolean; unsubscribedAt: string | null; createdAt: string; version: number }
export interface DigestStatus { emailEnabled: boolean; publicUrlSet: boolean; canSend: boolean; cannotSendBecause: string | null; recipientCount: number; activeRecipientCount: number; asOf: string }
export interface DigestOverview { settings: DigestSettings; recipients: DigestRecipient[]; status: DigestStatus }
export interface DigestPreview {
  subject: string; html: string; text: string; bodyHash: string; nothingToReport: boolean; nothingToReportReason: string | null; workspaces: string[]; generatedAt: string; recipientCount: number; unsubscribePlaceholder: string
}
export type SendStatus = 'Pending' | 'Queued' | 'NoData' | 'Failed'
export interface DigestSend {
  id: string; kind: 'Schedule' | 'Manual' | 'Test'; status: SendStatus; scope: string; workspaces: string[]; requestedBy: string | null; recipientCount: number | null
  sent: number; waiting: number; bounced: number; givenUp: number; suppressed: number; bodyHash: string | null; attemptCount: number; nextAttemptAt: string | null; lastError: string | null
  createdAt: string; finishedAt: string | null; periodKey: string; version: number
}
export interface DigestSendCopy { send: DigestSend; subject: string | null; html: string | null; text: string | null }

export const DAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'].map((label, i) => ({ value: String(i), label }))
export const SCOPES = [{ value: 'Workspace', label: 'This workspace only' }, { value: 'AllReadable', label: 'Every workspace I can read' }]
export const SCOPE_NOTE = 'What the digest reads is limited to what the person who last saved these settings can read: this workspace, or every workspace they belong to when it is built. It never includes a workspace they are not a member of.'
export const KIND_WORDS: Record<string, string> = { Schedule: 'On schedule', Manual: 'Sent now', Test: 'Test to one person' }

/** The words a send is shown with. A queued digest is judged by what happened to its copies: delivered, still going out, or a problem. */
export function sendState(s: Pick<DigestSend, 'status' | 'recipientCount' | 'sent' | 'waiting' | 'bounced' | 'givenUp' | 'suppressed' | 'attemptCount'>): { word: string; tone: Tone; detail: string } {
  switch (s.status) {
    case 'Pending': return { word: s.attemptCount > 0 ? 'Retrying' : 'Building', tone: 'warning', detail: s.attemptCount > 0 ? `Attempt ${s.attemptCount} failed; trying again` : 'Being built' }
    case 'NoData': return { word: 'Nothing to report', tone: 'neutral', detail: 'Nothing was sent: no release is in flight and nothing happened this week' }
    case 'Failed': return { word: 'Failed', tone: 'danger', detail: 'Not sent' }
    default: {
      const n = s.recipientCount ?? 0
      const problems = s.bounced + s.givenUp
      if (problems > 0) return { word: 'Problem', tone: 'danger', detail: `${s.sent} of ${n} delivered; ${s.bounced} bounced, ${s.givenUp} given up on` }
      if (s.waiting > 0) return { word: 'Sending', tone: 'warning', detail: `${s.sent} of ${n} delivered; ${s.waiting} waiting` }
      if (s.suppressed > 0) return { word: s.sent > 0 ? 'Delivered' : 'Not sent', tone: s.sent > 0 ? 'success' : 'neutral', detail: `${s.sent} of ${n} delivered; ${s.suppressed} on the suppression list` }
      return { word: 'Delivered', tone: 'success', detail: `${s.sent} of ${n} delivered` }
    }
  }
}

export const recipientState = (r: Pick<DigestRecipient, 'unsubscribed'>): { word: string; tone: Tone } => (r.unsubscribed ? { word: 'Unsubscribed', tone: 'neutral' } : { word: 'Subscribed', tone: 'success' })

export const scheduleWords = (s: Pick<DigestSettings, 'weekDayName' | 'sendTime' | 'zoneId'>) => `Every ${s.weekDayName} at ${s.sendTime} (${s.zoneId})`

export const OFF_EMAIL = 'Email delivery is off on this host, so the digest cannot be sent. You can still change the settings and see the preview. An administrator turns email on with Notifications:Smtp:Enabled (see Email, on the tab beside this one).'
export const NO_URL = 'App:PublicBaseUrl is not set. The digest links to the live portfolio and every copy carries an unsubscribe link, and neither works without it, so nothing is sent until it is set.'

export const switchOnImpact = (s: Pick<DigestSettings, 'weekDayName' | 'sendTime' | 'zoneId' | 'scope'>, active: number, nextUtc: string | null) =>
  `From now on the digest is sent ${scheduleWords(s).toLowerCase()} to ${active} ${active === 1 ? 'recipient' : 'recipients'}${nextUtc ? `; the first goes out ${nextUtc}` : ''}. You are named as the sender: it reads only what you can read.`
export const switchOffImpact = 'The weekly digest stops. Recipients and settings are kept, and you can switch it on again.'
export const sendNowImpact = (n: number) => `The digest goes to ${n} ${n === 1 ? 'recipient' : 'recipients'} now, as the preview shows it. This is in addition to the schedule, and it becomes the digest the next one is compared with.`
export const testImpact = (email: string) => `One test goes to ${email} and nobody else. It is marked as a test and does not count as the previous digest.`
export const removeImpact = (name: string) => `${name} stops getting the digest. They can be added again later.`
export const NOTHING_WORDS = 'Nothing to report this week: no release is in flight and nothing happened. This is what the preview says; on the schedule and with Send now nothing is mailed in that case, and the log records it.'

/** The Time zones this browser knows (the host may know fewer: it answers 422 for one it does not). */
export const knownZones = (): string[] => { try { return (Intl as unknown as { supportedValuesOf?: (k: string) => string[] }).supportedValuesOf?.('timeZone') ?? [] } catch { return [] } }

/** The send body for PUT /exec-digest, trimmed. */
export const settingsBody = (f: { scope: string; weekDay: string; sendTime: string; zoneId: string; subject: string }) => ({ scope: f.scope, weekDay: Number(f.weekDay), sendTime: f.sendTime, zoneId: f.zoneId.trim(), subject: f.subject.trim() })

export interface Draft { scope: string; weekDay: string; sendTime: string; zoneId: string; subject: string }
export const draftOf = (s: DigestSettings): Draft => ({ scope: s.scope, weekDay: String(s.weekDay), sendTime: s.sendTime, zoneId: s.zoneId, subject: s.subject })
export const isDirty = (s: DigestSettings, d: Draft) => { const a = draftOf(s); return a.scope !== d.scope || a.weekDay !== d.weekDay || a.sendTime !== d.sendTime || a.zoneId !== d.zoneId.trim() || a.subject !== d.subject.trim() }
