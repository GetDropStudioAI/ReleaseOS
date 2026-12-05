import assert from 'node:assert/strict'
import test from 'node:test'
import {
  PERMISSIONS_NOTE, SCOPE_WORDS, announceImpact, approveImpact, connectionState, consentReturn, draftOf, isChannelId, isDirty, isGuid, itemState, onProblem, operationWord, problemWith, redirectUri, settingsBody, settingsState,
  subjectWord, switchOnImpact, targetWord, type Draft, type ItemRow, type Settings,
} from '../src/microsoft365/microsoft365Logic.ts'
import { TABS } from '../src/integrations/integrationsLogic.ts'

// REOS-172: the pure parts of the Microsoft 365 screen.
const G1 = '11111111-2222-4333-8444-555555555555', G2 = '66666666-7777-4888-8999-000000000000', CH = '19:abc123@thread.tacv2'
const settings = (o: Partial<Settings> = {}): Settings => ({ writeEnabled: false, requireApproval: true, outlookEnabled: false, teamsEnabled: false, entraTenantId: null, clientId: null, calendarId: null, calendarLabel: null, teamId: null, channelId: null,
  channelLabel: null, consentStatus: 'NotConnected', consentedAt: null, consentedByUserId: null, enabledAt: null, enabledByUserId: null, version: null, ...o })
const row = (o: Partial<ItemRow> = {}): ItemRow => ({ id: 'i1', target: 'OutlookEvent', subjectType: 'DeploymentWindow', subjectId: 'dw1', trainId: 't1', releaseKey: 'RLS-4', summary: 'RLS-4 R26.10: deployment window', operation: 'Create', status: 'Pending', upToDate: false,
  approvedAt: null, approvedByUserId: null, attemptCount: 0, nextAttemptAt: null, lastError: null, appliedAt: null, closedAt: null, audience: 'Everyone who can see the calendar', version: 1, ...o })
const full = (o: Partial<Draft> = {}): Draft => ({ ...draftOf(settings({ consentStatus: 'Granted', entraTenantId: G1, clientId: G2, outlookEnabled: true, calendarLabel: 'Release calendar', teamsEnabled: true, teamId: G1, channelId: CH, channelLabel: 'Release management / General' })), ...o })

test('Microsoft 365 is a tab of Integrations, after GitHub', () => {
  const ids = TABS.map(t => t.id)
  assert.equal(ids.indexOf('microsoft365'), ids.indexOf('github') + 1)
  assert.equal(TABS.find(t => t.id === 'microsoft365')?.label, 'Microsoft 365')
})

test('every state of an item is told in words with a tone: waiting, approved, retrying, sending, in the calendar, posted, removed, failed', () => {
  assert.deepEqual([itemState(row()).word, itemState(row()).tone], ['Waiting for approval', 'warning'])
  assert.equal(itemState(row({ status: 'Approved' })).word, 'Approved')
  const retry = itemState(row({ status: 'Approved', attemptCount: 2, nextAttemptAt: '2026-12-04T10:05:00Z' }))
  assert.equal(retry.word, 'Waiting to retry'); assert.match(retry.detail, /Attempt 2/)
  assert.equal(itemState(row({ status: 'Sending', target: 'TeamsPost' })).word, 'Sending')
  assert.equal(itemState(row({ status: 'Applied' })).word, 'In the calendar')
  assert.equal(itemState(row({ status: 'Applied', target: 'TeamsPost', subjectType: 'ReleaseAnnouncement' })).word, 'Posted')
  assert.equal(itemState(row({ status: 'Applied', operation: 'Delete' })).word, 'Removed')
  const failed = itemState(row({ status: 'Failed' })); assert.equal(failed.tone, 'danger'); assert.match(failed.detail, /may have been made/)
  assert.equal(operationWord('Update', 'OutlookEvent'), 'Update the event'); assert.equal(operationWord('Create', 'TeamsPost'), 'Post once')
  assert.equal(subjectWord('CabMeeting'), 'CAB meeting'); assert.equal(subjectWord('ReleaseTargetDate'), 'Target release date'); assert.equal(targetWord('TeamsPost'), 'Teams channel')
})

test('the connection is a word beside the dot: not connected, connected, sign-in missing, consent withdrawn', () => {
  assert.deepEqual(connectionState(settings(), false), { word: 'Not connected', tone: 'neutral', detail: 'Nothing can be written yet' })
  assert.equal(connectionState(settings({ consentStatus: 'Granted' }), true).word, 'Connected')
  assert.equal(connectionState(settings({ consentStatus: 'Granted' }), false).word, 'Sign-in missing')
  assert.deepEqual([connectionState(settings({ consentStatus: 'Revoked' }), true).word, connectionState(settings({ consentStatus: 'Revoked' }), true).tone], ['Consent withdrawn', 'danger'])
  assert.equal(settingsState({ writeEnabled: true }).word, 'On'); assert.equal(settingsState({ writeEnabled: false }).word, 'Off')
})

test('the draft knows when it differs from what is saved, ignoring case and spaces in ids', () => {
  const s = settings({ entraTenantId: G1, clientId: G2 })
  const d = draftOf(s)
  assert.equal(isDirty(s, d), false)
  assert.equal(isDirty(s, { ...d, entraTenantId: ` ${G1.toUpperCase()} ` }), false)
  assert.equal(isDirty(s, { ...d, calendarLabel: 'Releases' }), true)
  assert.equal(isDirty(s, { ...d, approval: 'no' }), true)
})

test('what is wrong with the ids is said in words, and an empty draft has nothing wrong (it is just off)', () => {
  assert.equal(problemWith(draftOf(settings())), null)
  assert.match(problemWith(full({ entraTenantId: 'nope' }))!, /directory/)
  assert.match(problemWith(full({ clientId: 'nope' }))!, /client id/)
  assert.match(problemWith(full({ teamId: 'nope' }))!, /team id/)
  assert.match(problemWith(full({ channelId: 'general' }))!, /19:/)
  assert.equal(problemWith(full()), null)
  assert.ok(isGuid(G1.toUpperCase())); assert.ok(!isGuid('1234')); assert.ok(isChannelId(CH)); assert.ok(!isChannelId('19:'))
})

test('switching on needs consent, the ids and a named target, and says which is missing', () => {
  const ok = settings({ consentStatus: 'Granted', entraTenantId: G1, clientId: G2, outlookEnabled: true, calendarLabel: 'Release calendar' })
  assert.equal(onProblem(ok, draftOf(ok), true), null)
  assert.match(onProblem(settings(), draftOf(settings()), false)!, /Enter the app details/)
  assert.match(onProblem(settings(), draftOf(settings()), true)!, /Connect Microsoft 365 first/)
  assert.match(onProblem(settings({ consentStatus: 'Revoked' }), draftOf(settings()), true)!, /withdrew/)
  assert.match(onProblem(ok, full({ outlook: 'no', teams: 'no' }), true)!, /Choose what to write/)
  assert.match(onProblem(ok, full({ calendarLabel: '' }), true)!, /Name the calendar/)
  assert.match(onProblem(ok, full({ channelLabel: '' }), true)!, /channel label/)
})

test('the body sent is trimmed and normalised, and the ids are lower case', () => {
  const b = settingsBody(full({ entraTenantId: ` ${G1.toUpperCase()} `, channelLabel: '  General  ', approval: 'no' }))
  assert.equal(b.entraTenantId, G1); assert.equal(b.channelLabel, 'General'); assert.equal(b.requireApproval, false); assert.equal(b.outlookEnabled, true)
})

test('every confirmation says who gets it', () => {
  const on = switchOnImpact({ outlook: 'yes', calendarLabel: 'Release calendar', teams: 'yes', channelLabel: 'Release management / General', approval: 'yes' })
  assert.match(on, /everyone who can see the calendar “Release calendar”/); assert.match(on, /no invitation is sent/)
  assert.match(on, /everyone in the Teams channel “Release management \/ General”/); assert.match(on, /waits for a person to approve/)
  assert.match(switchOnImpact({ outlook: 'no', calendarLabel: '', teams: 'yes', channelLabel: 'General', approval: 'no' }), /without approval/)
  const a = approveImpact([row(), row({ id: 'i2' }), row({ id: 'i3', target: 'TeamsPost' })], { calendarLabel: 'Release calendar', channelLabel: 'General' })
  assert.match(a, /2 calendar changes for everyone who can see the calendar “Release calendar”/); assert.match(a, /1 post for everyone in the Teams channel “General”/)
  assert.match(approveImpact([row()], { calendarLabel: 'C', channelLabel: null }), /1 calendar change /)
  assert.match(announceImpact('  Freeze  ', 'General', true), /“Freeze” will be posted for everyone in the Teams channel “General”.*waits for a person/)
  assert.match(announceImpact('x', 'General', false), /posted on the next pass/)
})

test('the permissions are stated: delegated, three scopes, each explained, never mail', () => {
  assert.match(PERMISSIONS_NOTE, /delegated/); assert.match(PERMISSIONS_NOTE, /never reads mail/); assert.match(PERMISSIONS_NOTE, /no application permission/)
  assert.deepEqual(Object.keys(SCOPE_WORDS), ['offline_access', 'Calendars.ReadWrite', 'ChannelMessage.Send'])
  assert.ok(!Object.keys(SCOPE_WORDS).some(k => /^Mail|\.All$/.test(k)))
})

test('the consent comes back as a code and a state, or as an error, or as nothing', () => {
  assert.deepEqual(consentReturn('?code=abc&state=xyz&session_state=1'), { code: 'abc', state: 'xyz' })
  assert.deepEqual(consentReturn('?error=access_denied&error_description=The+admin+said+no'), { error: 'The admin said no' })
  assert.deepEqual(consentReturn('?error=access_denied'), { error: 'access_denied' })
  assert.equal(consentReturn(''), null); assert.equal(consentReturn('?code=abc'), null)
  assert.equal(redirectUri('https://releaseos.example.com'), 'https://releaseos.example.com/integrations')
})
