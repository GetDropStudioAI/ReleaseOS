import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import { BUTTON_NOTE, KEY_NOTE, actionLabel, channelFor, connectionState, disableImpact, enableImpact, eventState, kindLabel, messageState, postBlocked, postImpact, revokeImpact, revokeLinkImpact, type SlackConnection } from '../src/slack/slackLogic.ts'

// REOS-173: the pure parts of the Slack tab of Integrations.
const conn = (o: Partial<SlackConnection> = {}): SlackConnection => ({
  id: 'c1', slackTeamId: 'T01ACME', slackTeamName: 'Acme', botUserId: 'U0BOT1', status: 'Active', announcementChannelId: 'C0ANN', announcementChannelName: 'announcements', statusChannelId: 'C0STAT', statusChannelName: 'release-status',
  credentialVersion: 1, credentialsSetAt: '2026-12-04T10:00:00Z', lastReceivedAt: null, lastSentAt: null, credentialsStored: true, version: 3, ...o,
})

test('a connection is a word with a tone and a reason: Active, Disabled (the default), Revoked, or credentials missing', () => {
  assert.deepEqual(connectionState(conn()), { word: 'Active', tone: 'success', detail: 'Sending, and answering Slack' })
  assert.equal(connectionState(conn({ status: 'Disabled' })).word, 'Disabled')
  assert.match(connectionState(conn({ status: 'Disabled' })).detail, /sending nothing and answering nothing/)
  assert.equal(connectionState(conn({ status: 'Revoked' })).tone, 'neutral')
  assert.equal(connectionState(conn({ credentialsStored: false })).word, 'No credentials')
  assert.equal(connectionState(conn({ status: 'Revoked', credentialsStored: false })).word, 'Revoked')   // revoked outranks missing credentials
})

test('a message is Queued, Retrying with its last problem, Sent, or Failed with why', () => {
  assert.equal(messageState({ status: 'Queued', attemptCount: 0, lastError: null }).word, 'Queued')
  assert.deepEqual(messageState({ status: 'Queued', attemptCount: 2, lastError: 'Slack is rate limiting requests' }), { word: 'Retrying', tone: 'warning', detail: 'Slack is rate limiting requests' })
  assert.equal(messageState({ status: 'Sent', attemptCount: 1, lastError: null }).tone, 'success')
  assert.deepEqual(messageState({ status: 'Failed', attemptCount: 5, lastError: 'Gave up: channel_not_found' }), { word: 'Failed', tone: 'danger', detail: 'Gave up: channel_not_found' })
})

test('a request from Slack shows Done, Refused or Ignored, and each button has a name a person understands', () => {
  assert.deepEqual([eventState({ status: 'Processed' }).word, eventState({ status: 'Refused' }).word, eventState({ status: 'Ignored' }).word], ['Done', 'Refused', 'Ignored'])
  assert.equal(actionLabel('reos.approval.approve'), 'Approve (approval)')
  assert.equal(actionLabel('reos.change.approve.submit'), 'Approved with a reason (form)')
  assert.equal(actionLabel('app_uninstalled'), 'App removed in Slack')
  assert.equal(actionLabel(null), 'Request')
  assert.equal(kindLabel('Status'), 'Release status')
})

test('each kind of post goes to its own channel, and none is chosen until the administrator chooses', () => {
  assert.deepEqual(channelFor(conn(), 'Announcement'), { id: 'C0ANN', name: 'announcements' })
  assert.deepEqual(channelFor(conn(), 'Status'), { id: 'C0STAT', name: 'release-status' })
  assert.equal(channelFor(conn({ statusChannelId: null, statusChannelName: null }), 'Status'), null)
})

test('Post is blocked, with the reason in words, until Slack is on, the channel is chosen and there is something to post', () => {
  const ok = { connection: conn(), kind: 'Announcement' as const, text: 'Hello', releaseId: '' }
  assert.equal(postBlocked(ok), null)
  assert.match(postBlocked({ ...ok, connection: conn({ status: 'Disabled' }) })!, /Turn Slack on first/)
  assert.match(postBlocked({ ...ok, connection: conn({ announcementChannelId: null, announcementChannelName: null }) })!, /announcement channel/)
  assert.equal(postBlocked({ ...ok, text: '   ' }), 'Write the announcement.')
  assert.match(postBlocked({ ...ok, text: 'x'.repeat(2801) })!, /2,800/)
  assert.equal(postBlocked({ ...ok, kind: 'Status' }), 'Choose the release.')
  assert.equal(postBlocked({ ...ok, kind: 'Status', releaseId: 't1' }), null)
  assert.match(postBlocked({ ...ok, kind: 'Status', releaseId: 't1', connection: conn({ statusChannelId: null, statusChannelName: null }) })!, /status channel/)
})

test('every confirmation names the channel or the Slack workspace and says what cannot be undone', () => {
  assert.match(postImpact('announcements', 'Acme', 'Announcement'), /#announcements in the Slack workspace Acme/)
  assert.match(postImpact('release-status', 'Acme', 'Status'), /status to #release-status/)
  assert.match(postImpact('announcements', 'Acme', 'Announcement'), /cannot be taken back/)
  assert.match(enableImpact('Acme'), /starts? answering the Slack workspace Acme|start answering the Slack workspace Acme/)
  assert.match(disableImpact('Acme'), /stops sending to Acme and stops answering it/)
  assert.match(revokeImpact('Acme'), /for good[\s\S]*deleted from this host[\s\S]*cannot be undone/)
  assert.match(revokeLinkImpact('Rae T'), /Rae T will no longer be recognised/)
})

test('the screen states that a button is not a status change and that the credentials are never shown again', () => {
  assert.match(BUTTON_NOTE, /not a status change/)
  assert.match(BUTTON_NOTE, /Gates are certified in ReleaseOS only/)
  assert.match(BUTTON_NOTE, /ReleaseOS is\./)
  assert.match(KEY_NOTE, /never shown again/)
})

test('the screen offers buttons and dialogs only: no checkbox, radio or switch, and no hard-coded colour (rule 9)', () => {
  const tsx = readFileSync(new URL('../src/slack/Slack.tsx', import.meta.url), 'utf8')
  const css = readFileSync(new URL('../src/slack/slack.css', import.meta.url), 'utf8')
  assert.doesNotMatch(tsx, /type="(checkbox|radio)"|role="switch"/)
  assert.doesNotMatch(css, /#[0-9a-fA-F]{3,8}\b|rgb\(|hsl\(/)
  assert.match(tsx, /type="password"/)   // the credentials are typed into password fields
  assert.match(tsx, /autoComplete="off"/)
})
