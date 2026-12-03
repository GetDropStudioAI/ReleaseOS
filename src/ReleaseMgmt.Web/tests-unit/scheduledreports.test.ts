import assert from 'node:assert/strict'
import test from 'node:test'
import {
  DAYS_OF_MONTH, FORMATS, addExternalImpact, bytesWords, draftOf, emptyDraft, filtersText, isDirty, parseFilters, pauseImpact, recipientState, scheduleBody, scheduleState, sendNowImpact, sendState, switchOnImpact, takeOverImpact, testImpact, whoGetsIt,
  type Schedule, type SendRow,
} from '../src/scheduledreports/scheduleLogic.ts'
import { TABS } from '../src/integrations/integrationsLogic.ts'

// REOS-217: the pure parts of the Scheduled reports screen.
const schedule = (o: Partial<Schedule> = {}): Schedule => ({
  id: 's1', name: 'Gate status', reportKey: 'gates', reportTitle: 'Gate board', section: null, format: 'Html', filters: { status: 'Gated' }, frequency: 'Weekly', weekDay: 1, dayOfMonth: null, runOn: null, sendTime: '08:00', zoneId: 'America/Chicago',
  subject: 'Gate status', when: 'Every Monday at 08:00 (America/Chicago)', ownerUserId: 'u1', ownerName: 'Rae', ownedByViewer: true, status: 'Draft', pauseReason: null, activatedAt: null, pausedAt: null, completedAt: null, nextFireAt: null,
  recipientCount: 3, activeRecipientCount: 3, externalRecipientCount: 1, lastSendStatus: null, lastSendAt: null, createdAt: '2026-12-03T00:00:00Z', version: 1, ...o,
})
const send = (o: Partial<SendRow> = {}): SendRow => ({
  id: 'x1', scheduleId: 's1', scheduleName: 'Gate status', kind: 'Manual', status: 'Queued', reportKey: 'gates', format: 'Html', filters: {}, ownerName: 'Rae', requestedBy: 'Rae', rowCount: 4, recipientCount: 4, sent: 4, waiting: 0, bounced: 0, givenUp: 0,
  suppressed: 0, bodyHash: 'a'.repeat(64), attachmentName: null, attachmentSize: null, attachmentSha256: null, attemptCount: 1, nextAttemptAt: null, lastError: null, createdAt: '2026-12-07T14:00:00Z', finishedAt: '2026-12-07T14:00:02Z', periodKey: 'manual:x1', version: 2, ...o,
})

test('scheduled reports are a tab of Integrations, after the executive digest', () => {
  const ids = TABS.map(t => t.id)
  assert.equal(ids.indexOf('scheduled'), ids.indexOf('digest') + 1)
  assert.equal(TABS.find(t => t.id === 'scheduled')?.label, 'Scheduled reports')
})

test('a schedule is Off, On, Paused with its reason, or Completed: a word beside the dot, never colour alone', () => {
  assert.deepEqual(scheduleState(schedule()), { word: 'Off', tone: 'neutral', detail: 'Not switched on yet' })
  assert.equal(scheduleState(schedule({ status: 'Active' })).word, 'On')
  assert.deepEqual(scheduleState(schedule({ status: 'Paused', pauseReason: 'Paused by the system: the owner is no longer an active member' })),
    { word: 'Paused', tone: 'warning', detail: 'Paused by the system: the owner is no longer an active member' })
  assert.equal(scheduleState(schedule({ status: 'Completed' })).word, 'Completed')
})

test('a send is told in words: delivered, still sending, a problem, no data, failed, retrying', () => {
  assert.deepEqual(sendState(send()), { word: 'Delivered', tone: 'success', detail: '4 of 4 delivered' })
  assert.equal(sendState(send({ sent: 3, waiting: 1 })).word, 'Sending')
  assert.equal(sendState(send({ sent: 2, bounced: 1, givenUp: 1 })).word, 'Problem')
  assert.equal(sendState(send({ sent: 0, suppressed: 4 })).word, 'Not sent')
  assert.deepEqual(sendState(send({ status: 'NoData', recipientCount: 0 })), { word: 'No data', tone: 'neutral', detail: 'Nothing was sent: the report had no rows' })
  assert.equal(sendState(send({ status: 'Failed' })).tone, 'danger')
  assert.deepEqual([sendState(send({ status: 'Pending', attemptCount: 0 })).word, sendState(send({ status: 'Pending', attemptCount: 2 })).word], ['Building', 'Retrying'])
  assert.equal(recipientState({ unsubscribed: true }).word, 'Unsubscribed')
})

test('every confirmation states who gets the report, how many, and how many are outside addresses', () => {
  assert.equal(whoGetsIt(1, 0), '1 recipient')
  assert.equal(whoGetsIt(3, 1), '3 recipients, 1 of them an outside address (people who are not users of ReleaseOS)')
  assert.equal(whoGetsIt(4, 2), '4 recipients, 2 of them outside addresses (people who are not users of ReleaseOS)')
  assert.match(switchOnImpact(schedule(), '2026-12-14 14:00 UTC'), /“Gate status” will be sent every Monday at 08:00 \(America\/Chicago\) as an email to 3 recipients, 1 of them an outside address.*the first goes out 2026-12-14 14:00 UTC.*built with your access/)
  assert.match(switchOnImpact(schedule({ format: 'Pdf' }), null), /as a PDF attachment/)
  assert.match(sendNowImpact(schedule({ format: 'Csv' })), /goes to 3 recipients, 1 of them an outside address.* now as a CSV attachment/)
  assert.match(testImpact('rae@example.com'), /rae@example\.com and nobody else/)
  assert.match(addExternalImpact('ceo@example.com'), /ceo@example\.com is not a user of ReleaseOS\. They will receive every copy/)
  assert.match(takeOverImpact('Rae'), /Rae owns this one.*built with yours/)
  assert.match(pauseImpact, /does not send what was missed/)
})

test('the filters are name=value lines, parsed and printed the same way, and a line that is not one is an error, never dropped', () => {
  assert.deepEqual(parseFilters('status=Gated\n  class = Compliance \n\n'), { filters: { status: 'Gated', class: 'Compliance' }, error: null })
  assert.equal(parseFilters('status=a=b').filters.status, 'a=b')
  assert.match(parseFilters('status Gated').error ?? '', /“status Gated” is not a filter/)
  assert.equal(parseFilters('=x').error?.includes('not a filter'), true)
  assert.equal(filtersText({ status: 'Gated', class: 'Compliance' }), 'status=Gated\nclass=Compliance')
})

test('the form becomes the body the API takes: only the fields of the chosen frequency and format are sent', () => {
  const d = { ...emptyDraft('America/Chicago'), name: ' Gate status ', reportKey: 'gates', filters: 'status=Gated', frequency: 'Monthly' as const, dayOfMonth: '15' }
  const { body, error } = scheduleBody(d)
  assert.equal(error, null)
  assert.deepEqual(body, { name: 'Gate status', reportKey: 'gates', format: 'Html', section: null, filters: { status: 'Gated' }, frequency: 'Monthly', weekDay: null, dayOfMonth: 15, runOn: null, sendTime: '08:00', zoneId: 'America/Chicago', subject: 'Gate status' })
  const once = scheduleBody({ ...d, frequency: 'Once', runOn: '2026-12-24', format: 'Csv', section: 'gates' }).body
  assert.deepEqual([once.weekDay, once.dayOfMonth, once.runOn, once.section], [null, null, '2026-12-24', 'gates'])
  assert.equal(scheduleBody({ ...d, format: 'Pdf', section: 'gates' }).body.section, null)   // only a CSV picks a table
  assert.match(scheduleBody({ ...d, filters: 'nonsense' }).error ?? '', /not a filter/)
  assert.deepEqual(FORMATS.map(f => f.value), ['Html', 'Pdf', 'Csv'])
  assert.equal(DAYS_OF_MONTH.length, 28)
})

test('a draft is dirty only when something the person typed differs, whatever the spacing or the order of the filters', () => {
  const s = schedule({ filters: { status: 'Gated', class: 'Compliance' } })
  assert.equal(isDirty(s, draftOf(s)), false)
  assert.equal(isDirty(s, { ...draftOf(s), name: ' Gate status ', filters: 'class=Compliance\nstatus=Gated' }), false)   // spacing in the name is trimmed; the filter order is the same set
  assert.equal(isDirty(s, { ...draftOf(s), sendTime: '09:00' }), true)
  assert.equal(isDirty(s, { ...draftOf(s), filters: 'status=Gated' }), true)
})

test('sizes are said in words', () => {
  assert.deepEqual([bytesWords(900), bytesWords(2048), bytesWords(5 * 1_048_576)], ['900 bytes', '2.0 KB', '5.0 MB'])
})
