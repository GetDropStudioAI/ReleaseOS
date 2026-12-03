import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the Scheduled reports screen (REOS-217): the shapes the API returns, the words of each state and each confirmation, and the form's draft. Tested without a browser.
 * Selects, buttons and dialogs only (rule 9): a choice is a native select, switching on is a button that asks first and states who gets the report, never a checkbox or a switch. Times are UTC with the person's own beside them (D44).
 */
export type ScheduleStatus = 'Draft' | 'Active' | 'Paused' | 'Completed'
export type Format = 'Html' | 'Pdf' | 'Csv'
export type Frequency = 'Weekly' | 'Monthly' | 'Once'
export interface Schedule {
  id: string; name: string; reportKey: string; reportTitle: string; section: string | null; format: Format; filters: Record<string, string>; frequency: Frequency; weekDay: number | null; dayOfMonth: number | null; runOn: string | null
  sendTime: string; zoneId: string; subject: string; when: string; ownerUserId: string; ownerName: string; ownedByViewer: boolean; status: ScheduleStatus; pauseReason: string | null; activatedAt: string | null; pausedAt: string | null
  completedAt: string | null; nextFireAt: string | null; recipientCount: number; activeRecipientCount: number; externalRecipientCount: number; lastSendStatus: string | null; lastSendAt: string | null; createdAt: string; version: number
}
export interface Recipient { id: string; kind: 'Internal' | 'External'; userId: string | null; name: string; address: string; unsubscribed: boolean; unsubscribedAt: string | null; createdAt: string; version: number }
export interface Status { emailEnabled: boolean; publicUrlSet: boolean; canSend: boolean; cannotSendBecause: string | null; maxAttachmentBytes: number; asOf: string }
export interface Overview { schedules: Schedule[]; status: Status }
export interface Detail { schedule: Schedule; recipients: Recipient[]; status: Status }
export interface CatalogReport { key: string; title: string; module: string | null; sections: { key: string; title: string }[] }
export interface Preview {
  subject: string; html: string; text: string; bodyHash: string; nothingToReport: boolean; rowCount: number; attachmentName: string | null; attachmentSize: number | null; attachmentSha256: string | null; generatedAt: string
  recipientCount: number; externalRecipientCount: number; ownerName: string; unsubscribePlaceholder: string
}
export type SendStatus = 'Pending' | 'Queued' | 'NoData' | 'Failed'
export interface SendRow {
  id: string; scheduleId: string; scheduleName: string; kind: 'Schedule' | 'Manual' | 'Test'; status: SendStatus; reportKey: string; format: Format; filters: Record<string, string>; ownerName: string; requestedBy: string | null
  rowCount: number | null; recipientCount: number | null; sent: number; waiting: number; bounced: number; givenUp: number; suppressed: number; bodyHash: string | null; attachmentName: string | null; attachmentSize: number | null
  attachmentSha256: string | null; attemptCount: number; nextAttemptAt: string | null; lastError: string | null; createdAt: string; finishedAt: string | null; periodKey: string; version: number
}
export interface SendCopy { send: SendRow; subject: string | null; html: string | null; text: string | null }

export const DAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'].map((label, i) => ({ value: String(i), label }))
export const FORMATS = [{ value: 'Html', label: 'In the email (HTML)' }, { value: 'Pdf', label: 'PDF attachment' }, { value: 'Csv', label: 'CSV attachment' }]
export const FREQUENCIES = [{ value: 'Weekly', label: 'Every week' }, { value: 'Monthly', label: 'Every month' }, { value: 'Once', label: 'Once' }]
export const DAYS_OF_MONTH = Array.from({ length: 28 }, (_, i) => ({ value: String(i + 1), label: `Day ${i + 1}` }))
export const KIND_WORDS: Record<string, string> = { Schedule: 'On schedule', Manual: 'Sent now', Test: 'Test to one person' }
export const FILTER_HINT = 'The filters of the report, one per line as name=value (for example status=Gated). They are the ones the report\'s Export menu sends. Leave empty for every row the owner may read.'
export const OWNER_NOTE = 'The report is built with its owner\'s access, never wider: the rows the owner may read in this workspace. If the owner leaves the workspace or loses the access, the schedule pauses and says why.'

export const OFF_EMAIL = 'Email delivery is off on this host, so a report cannot be sent. You can still make and change schedules and see the preview. An administrator turns email on with Notifications:Smtp:Enabled (see Email, on the tab beside this one).'
export const NO_URL = 'App:PublicBaseUrl is not set. Every report carries an unsubscribe link, which does not work without it, so nothing is sent until it is set.'

export const scheduleState = (s: Pick<Schedule, 'status' | 'pauseReason'>): { word: string; tone: Tone; detail: string } => {
  switch (s.status) {
    case 'Active': return { word: 'On', tone: 'success', detail: 'Sent on its schedule' }
    case 'Paused': return { word: 'Paused', tone: 'warning', detail: s.pauseReason ?? 'Paused' }
    case 'Completed': return { word: 'Completed', tone: 'neutral', detail: 'A one-off that has been sent' }
    default: return { word: 'Off', tone: 'neutral', detail: 'Not switched on yet' }
  }
}

/** The words a send is shown with. A queued send is judged by what happened to its copies: delivered, still going out, or a problem. */
export function sendState(s: Pick<SendRow, 'status' | 'recipientCount' | 'sent' | 'waiting' | 'bounced' | 'givenUp' | 'suppressed' | 'attemptCount'>): { word: string; tone: Tone; detail: string } {
  switch (s.status) {
    case 'Pending': return { word: s.attemptCount > 0 ? 'Retrying' : 'Building', tone: 'warning', detail: s.attemptCount > 0 ? `Attempt ${s.attemptCount} failed; trying again` : 'Being built' }
    case 'NoData': return { word: 'No data', tone: 'neutral', detail: 'Nothing was sent: the report had no rows' }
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

export const recipientState = (r: Pick<Recipient, 'unsubscribed'>): { word: string; tone: Tone } => (r.unsubscribed ? { word: 'Unsubscribed', tone: 'neutral' } : { word: 'Subscribed', tone: 'success' })

const plural = (n: number, w: string) => `${n} ${w}${n === 1 ? '' : 's'}`
export const bytesWords = (n: number) => (n >= 1_048_576 ? `${(n / 1_048_576).toFixed(1)} MB` : n >= 1024 ? `${(n / 1024).toFixed(1)} KB` : `${n} bytes`)

/** Who gets it, in words: how many people and how many outside addresses. Every confirmation says this. */
export const whoGetsIt = (active: number, external: number) =>
  `${plural(active, 'recipient')}${external > 0 ? `, ${external} of them ${external === 1 ? 'an outside address' : 'outside addresses'} (people who are not users of ReleaseOS)` : ''}`

export const switchOnImpact = (s: Pick<Schedule, 'when' | 'name' | 'format' | 'ownerName' | 'activeRecipientCount' | 'externalRecipientCount'>, nextUtc: string | null) =>
  `“${s.name}” will be sent ${s.when.charAt(0).toLowerCase()}${s.when.slice(1)} as ${s.format === 'Html' ? 'an email' : `a ${s.format.toUpperCase()} attachment`} to ${whoGetsIt(s.activeRecipientCount, s.externalRecipientCount)}${nextUtc ? `; the first goes out ${nextUtc}` : ''}. It is built with your access (${s.ownerName}): only what you can read.`
export const pauseImpact = 'Nothing is built or sent while it is paused. Recipients and settings are kept; switching it on again does not send what was missed.'
export const sendNowImpact = (s: Pick<Schedule, 'name' | 'format' | 'activeRecipientCount' | 'externalRecipientCount'>) =>
  `“${s.name}” goes to ${whoGetsIt(s.activeRecipientCount, s.externalRecipientCount)} now as ${s.format === 'Html' ? 'an email' : `a ${s.format.toUpperCase()} attachment`}, exactly as the preview shows it. This is in addition to the schedule.`
export const testImpact = (email: string) => `One test goes to ${email} and nobody else. It is marked as a test.`
export const removeImpact = (name: string) => `${name} stops getting this report. They can be added again later.`
export const takeOverImpact = (owner: string) => `The report is built with its owner's access, and ${owner} owns this one. If you take it over it is built with yours from now on: it may then include more, or less, than before. The change is recorded.`
export const addExternalImpact = (address: string) => `${address} is not a user of ReleaseOS. They will receive every copy of this report, with whatever rows it holds, once the schedule is on. Add them only if they may see it.`

export interface Draft {
  name: string; reportKey: string; format: Format; section: string; frequency: Frequency; weekDay: string; dayOfMonth: string; runOn: string; sendTime: string; zoneId: string; subject: string; filters: string
}
export const emptyDraft = (zoneId: string): Draft => ({ name: '', reportKey: '', format: 'Html', section: '', frequency: 'Weekly', weekDay: '1', dayOfMonth: '1', runOn: '', sendTime: '08:00', zoneId, subject: '', filters: '' })
export const draftOf = (s: Schedule): Draft => ({
  name: s.name, reportKey: s.reportKey, format: s.format, section: s.section ?? '', frequency: s.frequency, weekDay: String(s.weekDay ?? 1), dayOfMonth: String(s.dayOfMonth ?? 1), runOn: s.runOn ?? '', sendTime: s.sendTime, zoneId: s.zoneId,
  subject: s.subject, filters: filtersText(s.filters),
})
export const filtersText = (f: Record<string, string>) => Object.entries(f).map(([k, v]) => `${k}=${v}`).join('\n')

/** The filters textarea as an object. A line with no "=" is an error the person is told about (never dropped). */
export function parseFilters(text: string): { filters: Record<string, string>; error: string | null } {
  const filters: Record<string, string> = {}
  for (const raw of text.split('\n')) {
    const line = raw.trim()
    if (line === '') continue
    const at = line.indexOf('=')
    if (at < 1) return { filters, error: `“${line.slice(0, 40)}” is not a filter. Write each as name=value.` }
    filters[line.slice(0, at).trim()] = line.slice(at + 1).trim()
  }
  return { filters, error: null }
}

export function scheduleBody(d: Draft): { body: Record<string, unknown>; error: string | null } {
  const { filters, error } = parseFilters(d.filters)
  return {
    error,
    body: {
      name: d.name.trim(), reportKey: d.reportKey, format: d.format, section: d.format === 'Csv' && d.section ? d.section : null, filters, frequency: d.frequency,
      weekDay: d.frequency === 'Weekly' ? Number(d.weekDay) : null, dayOfMonth: d.frequency === 'Monthly' ? Number(d.dayOfMonth) : null, runOn: d.frequency === 'Once' ? d.runOn : null,
      sendTime: d.sendTime, zoneId: d.zoneId.trim(), subject: d.subject.trim() || d.name.trim(),
    },
  }
}

const norm = (d: Draft) => JSON.stringify({ ...d, name: d.name.trim(), subject: d.subject.trim(), zoneId: d.zoneId.trim(), filters: Object.entries(parseFilters(d.filters).filters).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)) })
export const isDirty = (s: Schedule, d: Draft) => norm(draftOf(s)) !== norm(d)

export const knownZones = (): string[] => { try { return (Intl as unknown as { supportedValuesOf?: (k: string) => string[] }).supportedValuesOf?.('timeZone') ?? [] } catch { return [] } }
