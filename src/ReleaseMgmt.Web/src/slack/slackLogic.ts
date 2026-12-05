import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the Slack tab of Integrations (REOS-173): the shapes the API returns, the word and tone of every state, and the words of every confirmation. Tested without a browser.
 * A status is a word beside the dot (never colour alone); nothing here is a checkbox or a switch; an action that reaches Slack asks first and names the channel (rule 9). Times are UTC with the person's own time beside them (D44).
 */
export interface SlackConnection {
  id: string; slackTeamId: string; slackTeamName: string; botUserId: string | null; status: 'Disabled' | 'Active' | 'Revoked'
  announcementChannelId: string | null; announcementChannelName: string | null; statusChannelId: string | null; statusChannelName: string | null
  credentialVersion: number; credentialsSetAt: string | null; lastReceivedAt: string | null; lastSentAt: string | null; credentialsStored: boolean; version: number
}
export interface SlackLink { id: string; slackUserId: string; userId: string; userName: string | null; verifiedEmail: string; status: 'Active' | 'Revoked'; linkedAt: string; revokedAt: string | null; lastUsedAt: string | null; version: number }
export interface SlackMessage { id: string; kind: 'Announcement' | 'Status' | 'ApprovalPrompt'; channelName: string; subjectType: string | null; subjectId: string | null; text: string; status: 'Queued' | 'Sent' | 'Failed'; slackTs: string | null; attemptCount: number; lastError: string | null; createdByName: string | null; createdAt: string; sentAt: string | null; version: number }
export interface SlackEvent { id: string; kind: 'Event' | 'Command' | 'Interaction'; actionId: string | null; slackUserId: string | null; status: 'Processed' | 'Refused' | 'Ignored'; outcome: string | null; refusalGuard: string | null; runAsName: string | null; receivedAt: string }
export interface SlackState {
  hostEnabled: boolean; connection: SlackConnection | null; links: SlackLink[]; messages: SlackMessage[]; events: SlackEvent[]
  requestUrls: { events: string; commands: string; interactions: string } | null; scopes: string[]; commandName: string
}
export type PostKind = 'Announcement' | 'Status'

export const KEY_NOTE = 'The bot token and the signing secret are kept only as an encrypted file under your organisation’s own key. They are never shown again, never stored in the database and never logged.'
export const OPT_IN_NOTE = 'Slack is off until an administrator connects a Slack app and turns it on. While it is off, ReleaseOS sends nothing to Slack and answers nothing from Slack.'
export const BUTTON_NOTE = 'A button in Slack is not a status change. It runs the same check as ReleaseOS, as the ReleaseOS person your Slack email belongs to: the same people may decide, nobody decides what they requested, and a reason is asked for where ReleaseOS asks for one. Gates are certified in ReleaseOS only. The Slack message is never the record; ReleaseOS is.'
export const HOST_OFF_WORDS = 'Slack is not switched on for this host (Slack:Enabled), so nothing below does anything yet. Ask the person who runs ReleaseOS to switch it on.'

export interface StateWord { word: string; tone: Tone; detail: string }

export function connectionState(c: Pick<SlackConnection, 'status' | 'credentialsStored'>): StateWord {
  if (c.status === 'Revoked') return { word: 'Revoked', tone: 'neutral', detail: 'Final: connect again to start over' }
  if (!c.credentialsStored) return { word: 'No credentials', tone: 'danger', detail: 'Enter the bot token and signing secret again' }
  if (c.status === 'Active') return { word: 'Active', tone: 'success', detail: 'Sending, and answering Slack' }
  return { word: 'Disabled', tone: 'warning', detail: 'Connected, but sending nothing and answering nothing' }
}

export function messageState(m: Pick<SlackMessage, 'status' | 'attemptCount' | 'lastError'>): StateWord {
  if (m.status === 'Sent') return { word: 'Sent', tone: 'success', detail: 'Posted to Slack' }
  if (m.status === 'Failed') return { word: 'Failed', tone: 'danger', detail: m.lastError ?? 'It could not be sent' }
  return m.attemptCount > 0 ? { word: 'Retrying', tone: 'warning', detail: m.lastError ?? 'The last try failed; it will try again' } : { word: 'Queued', tone: 'warning', detail: 'Waiting for the background worker' }
}

export function eventState(e: Pick<SlackEvent, 'status'>): { word: string; tone: Tone } {
  return e.status === 'Processed' ? { word: 'Done', tone: 'success' } : e.status === 'Refused' ? { word: 'Refused', tone: 'warning' } : { word: 'Ignored', tone: 'neutral' }
}

export const kindLabel = (k: string): string => k === 'Announcement' ? 'Announcement' : k === 'Status' ? 'Release status' : k === 'ApprovalPrompt' ? 'Approval prompt' : k
export const actionLabel = (a: string | null): string => {
  switch (a) {
    case 'status': return 'Status command'
    case 'reos.approval.approve': return 'Approve (approval)'
    case 'reos.approval.changes': return 'Request changes (approval)'
    case 'reos.approval.changes.submit': return 'Changes requested (form)'
    case 'reos.change.approve': return 'Approve (CAB change)'
    case 'reos.change.approve.submit': return 'Approved with a reason (form)'
    case 'reos.change.reject': return 'Reject (CAB change)'
    case 'reos.change.reject.submit': return 'Rejected (form)'
    case 'app_uninstalled': case 'tokens_revoked': return 'App removed in Slack'
    default: return a ?? 'Request'
  }
}

/** The channel a kind of post goes to, or null when the administrator has not chosen one. */
export function channelFor(c: SlackConnection, kind: PostKind): { id: string; name: string } | null {
  const [id, name] = kind === 'Status' ? [c.statusChannelId, c.statusChannelName] : [c.announcementChannelId, c.announcementChannelName]
  return id && name ? { id, name } : null
}

/** Why Post cannot be pressed yet, in words; null when it can. */
export function postBlocked(o: { connection: SlackConnection; kind: PostKind; text: string; releaseId: string }): string | null {
  if (o.connection.status !== 'Active') return 'Turn Slack on first: a Disabled connection sends nothing.'
  if (channelFor(o.connection, o.kind) === null) return `Choose the ${o.kind === 'Status' ? 'status' : 'announcement'} channel first.`
  if (o.kind === 'Announcement' && o.text.trim() === '') return 'Write the announcement.'
  if (o.kind === 'Announcement' && o.text.trim().length > 2800) return 'An announcement is at most 2,800 characters.'
  if (o.kind === 'Status' && o.releaseId === '') return 'Choose the release.'
  return null
}

export const postImpact = (channelName: string, teamName: string, kind: PostKind): string =>
  `This will post ${kind === 'Status' ? 'the release’s status' : 'your announcement'} to #${channelName} in the Slack workspace ${teamName}, where everyone in that channel can read it. A message in Slack cannot be taken back from here.`
export const enableImpact = (teamName: string): string =>
  `ReleaseOS will start answering the Slack workspace ${teamName}: its people can use /releaseos and the buttons ReleaseOS posts, and announcements you confirm can be sent to the channels you chose. ReleaseOS first asks Slack whether the stored token still works.`
export const disableImpact = (teamName: string): string =>
  `ReleaseOS stops sending to ${teamName} and stops answering it. What is already queued is not sent. Nothing is deleted; you can turn it on again.`
export const revokeImpact = (teamName: string): string =>
  `This ends the connection to ${teamName} for good. The bot token and signing secret are deleted from this host, every link between a Slack user and a ReleaseOS person is revoked, and anything still queued is marked failed. It cannot be undone; you would connect again from the start. The app itself stays installed in Slack until you remove it there.`
export const revokeLinkImpact = (who: string): string =>
  `${who} will no longer be recognised when they use a button or command in Slack, until an administrator links them again. Nothing they did before is changed.`
export const replaceImpact = 'The stored bot token and signing secret are replaced. The connection keeps its state, its channels and its links.'

/** The first line of an SSO-style checklist: what to put in the Slack app, so the three addresses and the scopes are not guessed. */
export const SETUP_STEPS = [
  'Create a Slack app for your workspace (api.slack.com/apps), from scratch.',
  'Under OAuth & Permissions add the bot scopes listed here, install the app to your workspace, and copy the Bot User OAuth Token (xoxb-…).',
  'Under Basic Information copy the Signing Secret. Store both below.',
  'Under Slash Commands add /releaseos with the Commands address; under Interactivity turn it on with the Interactions address; under Event Subscriptions use the Events address and subscribe to app_uninstalled and tokens_revoked.',
  'Invite the bot to the channels you choose, enter their ids and names below, then turn Slack on.',
]
