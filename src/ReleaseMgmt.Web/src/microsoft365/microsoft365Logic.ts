import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the Microsoft 365 screen (REOS-172): the shapes the API returns, the words and tone of each state, the settings draft and what it needs before write-back can be on, the words of every confirmation
 * (each one says who gets what), and the return from Microsoft's consent page. Tested without a browser. Selects, buttons and dialogs only (rule 9): a choice is a native select, the opt-in is a button that asks first, never a checkbox
 * or a switch. Status is always a word beside the dot.
 */
export interface Settings {
  writeEnabled: boolean; requireApproval: boolean; outlookEnabled: boolean; teamsEnabled: boolean
  entraTenantId: string | null; clientId: string | null; calendarId: string | null; calendarLabel: string | null; teamId: string | null; channelId: string | null; channelLabel: string | null
  consentStatus: 'NotConnected' | 'Granted' | 'Revoked'; consentedAt: string | null; consentedByUserId: string | null; enabledAt: string | null; enabledByUserId: string | null; version: number | null
}
export interface AppInfo { permissionType: string; delegatedScopes: string[]; applicationPermissions: string[]; readsMail: boolean }
export interface Overview { settings: Settings; hostEnabled: boolean; hasClientSecret: boolean; hasSignIn: boolean; app: AppInfo }
export type Target = 'OutlookEvent' | 'TeamsPost'
export type Status = 'Pending' | 'Approved' | 'Sending' | 'Applied' | 'Failed'
export type Operation = 'Create' | 'Update' | 'Delete'
export interface ItemRow {
  id: string; target: Target; subjectType: string; subjectId: string; trainId: string | null; releaseKey: string | null; summary: string; operation: Operation; status: Status; upToDate: boolean
  approvedAt: string | null; approvedByUserId: string | null; attemptCount: number; nextAttemptAt: string | null; lastError: string | null; appliedAt: string | null; closedAt: string | null; audience: string; version: number
}
export interface Authorize { url: string; adminConsentUrl: string; state: string; scopes: string[] }

export const NO_HOST = 'Microsoft 365 write-back is switched off for the whole host (Connectors:Microsoft365:Writeback:Enabled is false), so nothing is written to Microsoft 365 whatever is set here.'
export const IS_OFF = 'Write-back is off. Nothing is sent to Microsoft 365 until an administrator connects the Entra app, names the calendar and the channel, and switches it on.'
export const REVOKED = 'Microsoft refused to renew the saved sign-in: the consent may have been withdrawn, the account disabled or its password reset, or the app’s client secret expired. Nothing is written until an administrator connects again. Queued writes keep their place.'
export const PERMISSIONS_NOTE = 'The app asks for delegated permissions only, three of them. A service account you own signs in once; ReleaseOS never reads mail, chat, files, people or your directory, and uses no application permission.'
export const SCOPE_WORDS: Record<string, string> = {
  offline_access: 'Stay signed in (a refresh token, kept in the per-tenant secrets store)',
  'Calendars.ReadWrite': 'Write events to the calendar of the service account (the shared release calendar)',
  'ChannelMessage.Send': 'Post messages to the channel the service account belongs to',
}
export const YES_NO = [{ value: 'yes', label: 'Yes' }, { value: 'no', label: 'No' }]
export const APPROVAL_CHOICES = [{ value: 'yes', label: 'Each write waits for a person to approve it' }, { value: 'no', label: 'Writes go out as soon as they are queued' }]

const SUBJECT_WORDS: Record<string, string> = { DeploymentWindow: 'Deployment window', FreezeWindow: 'Freeze or chill window', CabMeeting: 'CAB meeting', ReleaseTargetDate: 'Target release date', ReleaseAnnouncement: 'Announcement', ApprovalRequest: 'Approval request' }
export const subjectWord = (s: string) => SUBJECT_WORDS[s] ?? s
export const targetWord = (t: Target) => (t === 'OutlookEvent' ? 'Outlook calendar' : 'Teams channel')
const OPERATION_WORDS: Record<Operation, string> = { Create: 'Add to the calendar or post', Update: 'Update the event', Delete: 'Remove the event' }
export const operationWord = (o: Operation, t: Target) => (t === 'TeamsPost' ? 'Post once' : OPERATION_WORDS[o] ?? o)

/** The word a write is shown with. Failed is danger; waiting for a person or a retry is a warning; in flight is info; held by Microsoft is success. */
export function itemState(r: Pick<ChangeLike, 'status' | 'operation' | 'target' | 'attemptCount' | 'nextAttemptAt'>): { word: string; tone: Tone; detail: string } {
  switch (r.status) {
    case 'Pending': return { word: 'Waiting for approval', tone: 'warning', detail: `${operationWord(r.operation, r.target)}: nothing is sent until a person approves` }
    case 'Approved':
      return r.nextAttemptAt
        ? { word: 'Waiting to retry', tone: 'warning', detail: `Attempt ${r.attemptCount} did not go through; the next try is after ${r.nextAttemptAt}` }
        : { word: 'Approved', tone: 'info', detail: `${operationWord(r.operation, r.target)}: goes out on the next pass` }
    case 'Sending': return { word: 'Sending', tone: 'info', detail: 'A request is in flight' }
    case 'Applied': return { word: r.operation === 'Delete' ? 'Removed' : r.target === 'TeamsPost' ? 'Posted' : 'In the calendar', tone: 'success', detail: r.operation === 'Delete' ? 'The event is gone from the calendar' : r.target === 'TeamsPost' ? 'The message was posted once' : 'Microsoft holds the latest version' }
    default: return { word: 'Failed', tone: 'danger', detail: 'Microsoft refused it, or it may have been made. Read the problem, then retry' }
  }
}
type ChangeLike = ItemRow

/** The connection as words: always beside the dot. */
export function connectionState(s: Pick<Settings, 'consentStatus'>, hasSignIn: boolean): { word: string; tone: Tone; detail: string } {
  if (s.consentStatus === 'Revoked') return { word: 'Consent withdrawn', tone: 'danger', detail: 'Connect again before anything is written' }
  if (s.consentStatus === 'Granted' && hasSignIn) return { word: 'Connected', tone: 'success', detail: 'The service account’s sign-in is stored' }
  if (s.consentStatus === 'Granted') return { word: 'Sign-in missing', tone: 'warning', detail: 'Consent is recorded but no sign-in is stored; connect again' }
  return { word: 'Not connected', tone: 'neutral', detail: 'Nothing can be written yet' }
}
export const settingsState = (s: Pick<Settings, 'writeEnabled'>): { word: string; tone: Tone } => (s.writeEnabled ? { word: 'On', tone: 'success' } : { word: 'Off', tone: 'neutral' })

export interface Draft {
  entraTenantId: string; clientId: string; outlook: 'yes' | 'no'; calendarLabel: string; calendarId: string; teams: 'yes' | 'no'; teamId: string; channelId: string; channelLabel: string; approval: 'yes' | 'no'
}
export const draftOf = (s: Settings): Draft => ({
  entraTenantId: s.entraTenantId ?? '', clientId: s.clientId ?? '', outlook: s.outlookEnabled ? 'yes' : 'no', calendarLabel: s.calendarLabel ?? '', calendarId: s.calendarId ?? '', teams: s.teamsEnabled ? 'yes' : 'no',
  teamId: s.teamId ?? '', channelId: s.channelId ?? '', channelLabel: s.channelLabel ?? '', approval: s.requireApproval ? 'yes' : 'no',
})
const norm = (d: Draft): Draft => ({ ...d, entraTenantId: d.entraTenantId.trim().toLowerCase(), clientId: d.clientId.trim().toLowerCase(), calendarLabel: d.calendarLabel.trim(), calendarId: d.calendarId.trim(), teamId: d.teamId.trim().toLowerCase(), channelId: d.channelId.trim(), channelLabel: d.channelLabel.trim() })
export const isDirty = (s: Settings, d: Draft) => JSON.stringify(draftOf(s)) !== JSON.stringify(norm(d))

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/
export const isGuid = (s: string) => GUID.test(s.trim().toLowerCase())
export const isChannelId = (s: string) => /^19:[A-Za-z0-9:@._-]{2,197}$/.test(s.trim())

/** What is wrong with the draft, in words, or null. Used before saving and before write-back can be switched on. */
export function problemWith(d: Draft): string | null {
  if (d.entraTenantId.trim() !== '' && !isGuid(d.entraTenantId)) return 'The directory (tenant) id is the GUID on the Entra overview page.'
  if (d.clientId.trim() !== '' && !isGuid(d.clientId)) return 'The client id is the application (client) id GUID of the app registration.'
  if (d.teamId.trim() !== '' && !isGuid(d.teamId)) return 'The team id is a GUID (the groupId in the link to the team).'
  if (d.channelId.trim() !== '' && !isChannelId(d.channelId)) return 'The channel id looks like 19:abc123@thread.tacv2 (from the link to the channel).'
  if (d.calendarId.trim().length > 400) return 'The calendar id is at most 400 characters.'
  if (d.calendarLabel.trim().length > 200 || d.channelLabel.trim().length > 200) return 'The labels are at most 200 characters.'
  return null
}

/** What switching write-back on still needs, in words, or null. */
export function onProblem(s: Settings, d: Draft, hasSecret: boolean): string | null {
  const bad = problemWith(d); if (bad) return bad
  if (s.consentStatus === 'Revoked') return 'Microsoft withdrew the consent: connect Microsoft 365 again first.'
  if (s.consentStatus !== 'Granted') return hasSecret ? 'Connect Microsoft 365 first: sign in as the service account and consent.' : 'Enter the app details and the client secret, then connect Microsoft 365.'
  if (d.entraTenantId.trim() === '' || d.clientId.trim() === '') return 'Enter the directory id and the client id of the Entra app.'
  if (d.outlook === 'no' && d.teams === 'no') return 'Choose what to write: the calendar, the Teams channel, or both.'
  if (d.outlook === 'yes' && d.calendarLabel.trim() === '') return 'Name the calendar. Its label is shown in every confirmation that says who sees an event.'
  if (d.teams === 'yes' && (d.teamId.trim() === '' || d.channelId.trim() === '' || d.channelLabel.trim() === '')) return 'Name the team, the channel and the channel label: ReleaseOS never posts to a default channel.'
  return null
}

/** The body for PUT /connectors/Microsoft365/writeback: only what is typed, trimmed; empty strings clear a value on the server. */
export const settingsBody = (d: Draft) => {
  const n = norm(d)
  return { entraTenantId: n.entraTenantId, clientId: n.clientId, outlookEnabled: n.outlook === 'yes', calendarLabel: n.calendarLabel, calendarId: n.calendarId, teamsEnabled: n.teams === 'yes', teamId: n.teamId, channelId: n.channelId, channelLabel: n.channelLabel, requireApproval: n.approval === 'yes' }
}

// ---- who gets it: every outward-facing action says so ------------------------------------------------------------------------
const calendarWho = (label: string) => `everyone who can see the calendar “${label || 'not named'}” (no invitation is sent: the events have no attendees)`
const channelWho = (label: string) => `everyone in the Teams channel “${label || 'not named'}”`
export const switchOnImpact = (d: Pick<Draft, 'outlook' | 'calendarLabel' | 'teams' | 'channelLabel' | 'approval'>) => {
  const parts: string[] = []
  if (d.outlook === 'yes') parts.push(`release target dates, deployment windows, freezes and CAB meetings are written as events that ${calendarWho(d.calendarLabel)} can see`)
  if (d.teams === 'yes') parts.push(`announcements and approval requests are posted for ${channelWho(d.channelLabel)}`)
  return `From now on ${parts.join(', and ')}. ${d.approval === 'yes' ? 'Every write waits for a person to approve it first.' : 'Writes are sent as soon as they are queued, without approval.'} Switch it off at any time; what is already in Microsoft 365 stays there.`
}
export const switchOffImpact = 'Nothing more is sent to Microsoft 365. Events and posts already made stay as they are, queued writes wait, and the settings are kept.'
export const connectImpact = 'You are taken to Microsoft to sign in as the service account and consent to three delegated permissions (Calendars.ReadWrite, ChannelMessage.Send, offline_access). Nothing is written to your calendar or channel by connecting. You come back to this page.'
export const disconnectImpact = 'The client secret and the saved sign-in are deleted and write-back is switched off. Nothing more can be written until you connect again; events and posts already made stay as they are.'
export const runImpact = 'ReleaseOS contacts Microsoft 365 now: it queues what changed and sends what is approved and due. This is what the timer does every 30 seconds.'
export const announceImpact = (title: string, channelLabel: string, approval: boolean) =>
  `“${title.trim()}” will be posted for ${channelWho(channelLabel)}. ${approval ? 'It waits for a person to approve before anything is posted.' : 'It is posted on the next pass.'} A post is made once and cannot be edited or recalled from ReleaseOS.`

/** What approving sends, and to whom: the events count for the calendar's audience, the posts for the channel's. */
export function approveImpact(waiting: Pick<ItemRow, 'target'>[], s: Pick<Settings, 'calendarLabel' | 'channelLabel'>): string {
  const cal = waiting.filter(w => w.target === 'OutlookEvent').length
  const posts = waiting.length - cal
  const parts: string[] = []
  if (cal > 0) parts.push(`${cal} calendar ${cal === 1 ? 'change' : 'changes'} for ${calendarWho(s.calendarLabel ?? '')}`)
  if (posts > 0) parts.push(`${posts} ${posts === 1 ? 'post' : 'posts'} for ${channelWho(s.channelLabel ?? '')}`)
  return `Approving sends ${parts.join(' and ')} on the next pass. A post cannot be recalled from ReleaseOS.`
}

export const releaseLabel = (key: string | null, title: string | null) => [key, title].filter(Boolean).join(' ') || 'a release'

/** The page Microsoft sends the person back to carries ?code=...&state=...; the screen finishes the consent from it. Null when the address is not such a return. */
export function consentReturn(search: string): { code: string; state: string } | { error: string } | null {
  const p = new URLSearchParams(search)
  const error = p.get('error')
  if (error) return { error: p.get('error_description') ?? error }
  const code = p.get('code'), state = p.get('state')
  return code && state ? { code, state } : null
}
export const redirectUri = (origin: string) => `${origin}/integrations`
