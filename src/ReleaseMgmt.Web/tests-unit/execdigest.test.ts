import assert from 'node:assert/strict'
import test from 'node:test'
import { DAYS, SCOPES, draftOf, isDirty, recipientState, removeImpact, scheduleWords, sendNowImpact, sendState, settingsBody, switchOnImpact, testImpact, type DigestSend, type DigestSettings } from '../src/execdigest/digestLogic.ts'
import { TABS } from '../src/integrations/integrationsLogic.ts'

// REOS-214: the pure parts of the Executive digest screen.
const settings = (o: Partial<DigestSettings> = {}): DigestSettings => ({ configured: true, enabled: false, scope: 'Workspace', weekDay: 1, weekDayName: 'Monday', sendTime: '08:00', zoneId: 'America/Chicago', subject: 'Weekly status',
  senderUserId: 'u1', senderName: 'Rae', enabledAt: null, nextFireAt: null, version: 1, ...o })
const send = (o: Partial<DigestSend> = {}): DigestSend => ({ id: 's1', kind: 'Manual', status: 'Queued', scope: 'Workspace', workspaces: ['Default'], requestedBy: 'Rae', recipientCount: 4, sent: 4, waiting: 0, bounced: 0, givenUp: 0, suppressed: 0,
  bodyHash: 'a'.repeat(64), attemptCount: 1, nextAttemptAt: null, lastError: null, createdAt: '2026-12-07T14:00:00Z', finishedAt: '2026-12-07T14:00:02Z', periodKey: 'manual:s1', version: 2, ...o })

test('the digest is a tab of Integrations, after Email', () => {
  const ids = TABS.map(t => t.id)
  assert.ok(ids.indexOf('digest') === ids.indexOf('email') + 1)
  assert.equal(TABS.find(t => t.id === 'digest')?.label, 'Executive digest')
})

test('the days run Sunday to Saturday with the API\'s numbers and the scopes are the two the API knows', () => {
  assert.deepEqual(DAYS.map(d => d.label), ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'])
  assert.equal(DAYS[1].value, '1')
  assert.deepEqual(SCOPES.map(s => s.value), ['Workspace', 'AllReadable'])
})

test('a send is told in words: delivered, still sending, a problem, nothing to report, failed, retrying; every one has a word and a tone', () => {
  assert.deepEqual(sendState(send()), { word: 'Delivered', tone: 'success', detail: '4 of 4 delivered' })
  assert.deepEqual(sendState(send({ sent: 3, waiting: 1 })), { word: 'Sending', tone: 'warning', detail: '3 of 4 delivered; 1 waiting' })
  assert.deepEqual(sendState(send({ sent: 2, bounced: 1, givenUp: 1 })), { word: 'Problem', tone: 'danger', detail: '2 of 4 delivered; 1 bounced, 1 given up on' })
  assert.equal(sendState(send({ sent: 3, suppressed: 1 })).word, 'Delivered')
  assert.equal(sendState(send({ sent: 0, suppressed: 4 })).word, 'Not sent')
  assert.equal(sendState(send({ status: 'NoData', recipientCount: 0 })).word, 'Nothing to report')
  assert.equal(sendState(send({ status: 'Failed' })).word, 'Failed')
  assert.deepEqual([sendState(send({ status: 'Pending', attemptCount: 0 })).word, sendState(send({ status: 'Pending', attemptCount: 2 })).word], ['Building', 'Retrying'])
})

test('a recipient is Subscribed or Unsubscribed, in words', () => {
  assert.equal(recipientState({ unsubscribed: false }).word, 'Subscribed')
  assert.equal(recipientState({ unsubscribed: true }).word, 'Unsubscribed')
})

test('the confirmations state who and how many, so the person knows what they are agreeing to', () => {
  assert.match(sendNowImpact(4), /4 recipients now/)
  assert.match(sendNowImpact(1), /1 recipient now/)
  assert.match(testImpact('rae@example.com'), /rae@example\.com and nobody else/)
  assert.match(switchOnImpact(settings(), 3, '2026-12-14 14:00 UTC'), /every monday at 08:00 \(america\/chicago\) to 3 recipients; the first goes out 2026-12-14 14:00 UTC/)
  assert.match(removeImpact('Pat'), /Pat stops getting the digest/)
  assert.equal(scheduleWords(settings()), 'Every Monday at 08:00 (America/Chicago)')
})

test('the draft is dirty only when something differs from what is saved, and the body is trimmed and numeric', () => {
  const s = settings()
  assert.equal(isDirty(s, draftOf(s)), false)
  assert.equal(isDirty(s, { ...draftOf(s), subject: 'Weekly status ' }), false)
  assert.equal(isDirty(s, { ...draftOf(s), sendTime: '09:00' }), true)
  assert.deepEqual(settingsBody({ scope: 'AllReadable', weekDay: '5', sendTime: '17:30', zoneId: ' Europe/London ', subject: ' Friday status ' }), { scope: 'AllReadable', weekDay: 5, sendTime: '17:30', zoneId: 'Europe/London', subject: 'Friday status' })
})
