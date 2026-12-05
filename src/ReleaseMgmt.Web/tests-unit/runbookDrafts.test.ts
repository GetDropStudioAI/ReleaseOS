// REOS-191 (D58): the runbook drafts screen's words and rules. A flag is always a sentence in words; only the requester or an RTE / Release Manager decides; only an RTE or Release Manager applies, and only an accepted plan.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { canApplyRunbook, canDecideRunbook, flagWord, offsetText, planSummary, rehearsalSentence, stateTone, type RdChecked } from '../src/runbooks/runbookDraftsLogic.ts'

const c = (code: string): RdChecked => ({ step: { code, section: 'Deploy', title: 't', instructions: '', offsetMinutes: 0, durationMin: 5, dependsOn: [], changesState: true, undoStep: null, undoNote: null, sources: [], review: false }, citations: [], flags: [], needsUndo: true, flagged: false, hard: false })

test('every flag the API can raise has a word, and an unknown one is shown as it is rather than hidden', () => {
  for (const code of ['NoUndoPath', 'BadUndo', 'Uncited', 'UnknownSource', 'ModelUnsure', 'NoRollbackSection', 'UnknownDependency', 'DependencyCycle', 'DuplicateCode', 'BadStep']) assert.notEqual(flagWord(code), code)
  assert.equal(flagWord('Other'), 'Other')
})

test('a planned offset is said in words from the start of the deployment window', () => {
  assert.equal(offsetText(0), 'At the start')
  assert.equal(offsetText(30), '30 min after the start')
  assert.equal(offsetText(-30), '30 min before the start')
  assert.equal(offsetText(90), '1 h 30 min after the start')
  assert.equal(offsetText(-120), '2 h before the start')
})

test('the plan summary names the steps with no undo path, and says when the plan could not be read', () => {
  assert.match(planSummary({ readable: false, parseError: 'no JSON', steps: [], flaggedCount: 0, unprotected: [] }), /could not be read as a plan: no JSON/)
  assert.equal(planSummary({ readable: true, parseError: null, steps: [], flaggedCount: 0, unprotected: [] }), 'The plan has no steps.')
  assert.equal(planSummary({ readable: true, parseError: null, steps: [c('D1')], flaggedCount: 0, unprotected: [] }), '1 steps, none flagged. Every state-changing step has an undo step.')
  assert.equal(planSummary({ readable: true, parseError: null, steps: [c('D1'), c('D2')], flaggedCount: 1, unprotected: [c('D2')] }), '2 steps, 1 flagged for review. 1 state-changing step has no usable undo path: D2.')
})

test('who may decide and who may apply', () => {
  const me = { id: 'u1', roles: ['Viewer'] }
  const d = { decision: 'Pending', outcome: 'Completed', requestedBy: { id: 'u1', name: 'A' } }
  assert.equal(canDecideRunbook(d, me), true)
  assert.equal(canDecideRunbook({ ...d, requestedBy: { id: 'u2', name: 'B' } }, me), false)
  assert.equal(canDecideRunbook({ ...d, requestedBy: { id: 'u2', name: 'B' } }, { id: 'u1', roles: ['RTE'] }), true)
  assert.equal(canDecideRunbook({ ...d, decision: 'Accepted' }, me), false)
  const a = { decision: 'Accepted', applied: null, hasHardFault: false }
  assert.equal(canApplyRunbook(a, ['RTE']), true)
  assert.equal(canApplyRunbook(a, ['Viewer']), false)
  assert.equal(canApplyRunbook({ ...a, decision: 'Pending' }, ['RTE']), false)       // nobody has accepted it
  assert.equal(canApplyRunbook({ ...a, decision: 'Rejected' }, ['RTE']), false)
  assert.equal(canApplyRunbook({ ...a, applied: { at: 'x', byName: null, steps: 1 } }, ['RTE']), false)
  assert.equal(canApplyRunbook({ ...a, hasHardFault: true }, ['RTE']), false)
})

test('rehearsal tracking is said in words, and status is a word with a tone, never colour alone', () => {
  const run = { runId: 'r', startedAt: 'a', endedAt: 'b', outcome: 'Completed', startedById: 'u', startedByName: 'Sam' }
  assert.equal(rehearsalSentence({ lastCompleted: run, inProgress: null, state: 'x' }), 'Last rehearsed by Sam')
  assert.equal(rehearsalSentence({ lastCompleted: null, inProgress: run, state: 'x' }), 'A rehearsal started by Sam is in progress')
  assert.equal(rehearsalSentence({ lastCompleted: null, inProgress: null, state: 'x' }), 'Never rehearsed')
  assert.equal(stateTone('Draft (AI)'), 'warning'); assert.equal(stateTone('Reviewed, awaiting rehearsal'), 'warning'); assert.equal(stateTone('Reviewed and rehearsed'), 'success'); assert.equal(stateTone('Rejected'), 'danger')
})
