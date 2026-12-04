import assert from 'node:assert/strict'
import test from 'node:test'
import {
  APPROVAL_CHOICES, CAB_NOTE, CHANGE_TYPES, approveImpact, askable, cabState, draftOf, isDirty, isSysId, latestApproval, operationWord, problemWith, releaseLabel, requestImpact, settingsBody, settingsState, switchOnImpact, writeState,
  type CabObservation, type ChangeRow, type Draft, type Settings,
} from '../src/servicenow/serviceNowLogic.ts'
import { TABS } from '../src/integrations/integrationsLogic.ts'

// REOS-169: the pure parts of the ServiceNow write-back screen.
const MODEL = 'a'.repeat(32), TPL = 'b'.repeat(32)
const settings = (o: Partial<Settings> = {}): Settings => ({ writeEnabled: false, requireApproval: true, changeType: null, changeModel: null, standardTemplateId: null, cabGateName: null, enabledAt: null, enabledByUserId: null, version: null, ...o })
const row = (o: Partial<ChangeRow> = {}): ChangeRow => ({ id: 'c1', trainId: 't1', releaseKey: 'RLS-4', title: 'R26.10', changeType: 'normal', operation: 'Create', changeNumber: null, status: 'Pending', upToDate: false, approvedAt: null, approvedByUserId: null,
  attemptCount: 0, nextAttemptAt: null, lastError: null, appliedAt: null, closedAt: null, version: 1, ...o })
const obs = (approval: CabObservation['approval']): CabObservation => ({ id: 'o', changeNumber: 'CHG0030001', approval, rawApproval: approval.toLowerCase(), changeState: 'Authorize', evidenceHash: 'a'.repeat(64), observedAt: '2026-12-03T10:00:00Z', gateId: 'g1', gateName: 'CAB' })

test('ServiceNow is a tab of Integrations, after the executive digest', () => {
  const ids = TABS.map(t => t.id)
  assert.ok(ids.indexOf('servicenow') > ids.indexOf('digest') && ids.indexOf('servicenow') < ids.indexOf('docs'))   // after the digest (scheduled reports sit between), before the docs
  assert.equal(TABS.find(t => t.id === 'servicenow')?.label, 'ServiceNow')
})

test('a write is told in words: waiting for approval, approved, waiting to retry, sent, closed, failed; every one has a word and a tone', () => {
  assert.equal(writeState(row()).word, 'Waiting for approval')
  assert.equal(writeState(row()).tone, 'warning')
  assert.equal(writeState(row({ status: 'Approved' })).word, 'Approved')
  const retry = writeState(row({ status: 'Approved', attemptCount: 2, nextAttemptAt: '2026-12-03T10:05:00Z' }))
  assert.equal(retry.word, 'Waiting to retry'); assert.match(retry.detail, /Attempt 2/)
  assert.equal(writeState(row({ status: 'Applied', operation: 'Create' })).word, 'Sent')
  assert.equal(writeState(row({ status: 'Applied', operation: 'Close' })).word, 'Closed')
  assert.equal(writeState(row({ status: 'Failed' })).tone, 'danger')
  for (const s of ['Pending', 'Approved', 'Applied', 'Failed'] as const) assert.ok(writeState(row({ status: s })).word.length > 0)
})

test('the three writes have their own words', () => {
  assert.equal(operationWord('Create'), 'Create the change request')
  assert.equal(operationWord('Update'), 'Update its text and planned dates')
  assert.equal(operationWord('Close'), 'Close it')
})

test('a CAB approval is always a word beside the tone, and nothing says the gate is certified', () => {
  assert.deepEqual(cabState('Approved'), { word: 'CAB approved', tone: 'success' })
  assert.deepEqual(cabState('Rejected'), { word: 'CAB rejected', tone: 'danger' })
  assert.deepEqual(cabState('Requested'), { word: 'CAB approval requested', tone: 'warning' })
  assert.deepEqual(cabState('NotRequested'), { word: 'CAB approval not requested', tone: 'neutral' })
  assert.deepEqual(cabState(null), { word: 'No CAB reading yet', tone: 'neutral' })
  for (const a of ['Approved', 'Rejected', 'Requested', 'NotRequested'] as const) assert.doesNotMatch(cabState(a).word, /certif|gate passed/i)
  assert.match(CAB_NOTE, /never certifies/)
  assert.match(CAB_NOTE, /input to a gate/)
})

test('the newest observation is the one shown', () => {
  assert.equal(latestApproval([obs('Approved'), obs('Requested')]), 'Approved')
  assert.equal(latestApproval([]), null)
})

test('write-back needs an explicit change type and model before it can be on; a standard change needs its template', () => {
  const d = (o: Partial<Draft> = {}): Draft => ({ changeType: 'normal', changeModel: MODEL, standardTemplateId: '', cabGateName: '', approval: 'yes', ...o })
  assert.equal(problemWith(d()), null)
  assert.match(problemWith(d({ changeType: '' }))!, /Choose the change type/)
  assert.match(problemWith(d({ changeModel: '' }))!, /Enter the change model/)
  assert.match(problemWith(d({ changeModel: 'not-a-sys-id' }))!, /32-character sys_id/)
  assert.match(problemWith(d({ changeType: 'standard' }))!, /needs a template|made from a template/)
  assert.equal(problemWith(d({ changeType: 'standard', standardTemplateId: TPL })), null)
  assert.match(problemWith(d({ standardTemplateId: 'nope' }))!, /template is a 32-character/)
  assert.match(problemWith(d({ cabGateName: 'x'.repeat(101) }))!, /at most 100/)
  assert.ok(isSysId(MODEL.toUpperCase()))   // the server lower-cases it
  assert.ok(!isSysId('abc'))
})

test('the change types are the three the API knows and the first option is a prompt, never a default', () => {
  assert.deepEqual(CHANGE_TYPES.map(t => t.value), ['', 'normal', 'standard', 'emergency'])
  assert.deepEqual(APPROVAL_CHOICES.map(a => a.value), ['yes', 'no'])
})

test('the draft round-trips the settings and notices an edit; the body is trimmed and a template only goes with a standard change', () => {
  const s = settings({ changeType: 'normal', changeModel: MODEL, cabGateName: 'CAB', version: 2 })
  const d = draftOf(s)
  assert.equal(isDirty(s, d), false)
  assert.equal(isDirty(s, { ...d, cabGateName: ' CAB ' }), false)   // trimmed
  assert.equal(isDirty(s, { ...d, approval: 'no' }), true)
  assert.equal(isDirty(s, { ...d, changeModel: MODEL.toUpperCase() }), false)   // case is normalised by the server
  assert.deepEqual(settingsBody({ ...d, changeModel: ` ${MODEL} `, standardTemplateId: TPL }), { changeType: 'normal', changeModel: MODEL, standardTemplateId: '', cabGateName: 'CAB', requireApproval: true })
  assert.equal(settingsBody({ ...d, changeType: 'standard', standardTemplateId: TPL }).standardTemplateId, TPL)
  assert.equal(draftOf(settings()).approval, 'yes')   // approval is required unless asked otherwise
  assert.deepEqual(settingsState(settings()), { word: 'Off', tone: 'neutral' })
  assert.deepEqual(settingsState(settings({ writeEnabled: true })), { word: 'On', tone: 'success' })
})

test('the confirmations say what will happen to ServiceNow', () => {
  assert.match(switchOnImpact({ changeType: 'normal', approval: 'yes' }), /Every write waits for a person/)
  assert.match(switchOnImpact({ changeType: 'normal', approval: 'no' }), /without a person approving each one/)
  assert.match(switchOnImpact({ changeType: 'normal', approval: 'yes' }), /Nothing is sent to ServiceNow until a release is asked for/)
  assert.match(requestImpact('RLS-4 R26.10', true), /waits for a person to approve/)
  assert.match(requestImpact('RLS-4 R26.10', false), /sent on the next pass/)
  assert.match(approveImpact(1), /^1 write is approved/)
  assert.match(approveImpact(3), /^3 writes are approved/)
})

test('only a release that is not finished and has no change request yet can be asked for', () => {
  const releases = [{ id: 't1', status: 'Planning' }, { id: 't2', status: 'Executing' }, { id: 't3', status: 'Complete' }, { id: 't4', status: 'Aborted' }, { id: 't5', status: 'Gated' }]
  assert.deepEqual(askable(releases, [{ trainId: 't2' }]).map(r => r.id), ['t1', 't5'])
  assert.equal(releaseLabel('RLS-4', 'R26.10'), 'RLS-4 R26.10')
  assert.equal(releaseLabel(null, 'R26.10'), 'R26.10')
  assert.equal(releaseLabel(null, null), 'a release')
})
