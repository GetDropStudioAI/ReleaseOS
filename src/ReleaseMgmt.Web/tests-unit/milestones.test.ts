import { test } from 'node:test'
import assert from 'node:assert/strict'
import {
  RULE_WORDS, STATUSES, STATUS_SHAPE, STATUS_TONE, canPlanDependencies, countByStatus, dependencyChoices, lateWords, moveWords, pathSummary, slipQuery, slipWords, slippedCount,
  type SlipDetail, type SlipPath, type SlipRow,
} from '../src/slip/milestonesLogic.ts'
import { navFor } from '../src/shell/nav.ts'
import { isKnownPath, parsePath } from '../src/route.ts'

const row = (o: Partial<SlipRow>): SlipRow => ({
  id: 'a', trainId: 't1', trainTitle: 'R26.10', releaseKey: null, trainStatus: 'Planning', name: 'Code complete', dueOn: '2026-10-16', originalDueOn: '2026-10-16', slipDays: 0, status: 'On track',
  done: false, doneAt: null, ownerUserId: null, ownerTeamId: null, owner: null, version: 1, needsCount: 0, neededByCount: 0, late: [], onCriticalPath: false, ...o,
})

// REOS-216: status is a word and a shape, never colour alone; the five differ by shape.
test('every status word has its own shape, a tone and a line of the rule', () => {
  assert.deepEqual([...STATUSES], ['On track', 'At risk', 'Late', 'Done', 'Done late'])
  assert.equal(new Set(STATUSES.map(s => STATUS_SHAPE[s])).size, 5)
  for (const s of STATUSES) { assert.ok(STATUS_TONE[s]); assert.ok(RULE_WORDS[s].length > 10) }
  assert.match(RULE_WORDS['At risk'], /5 business days/)
})

test('slip is said in words: on plan, slipped N days, or N days earlier', () => {
  assert.equal(slipWords(0), 'On plan')
  assert.equal(slipWords(1), 'Slipped 1 day')
  assert.equal(slipWords(7), 'Slipped 7 days')
  assert.equal(slipWords(-3), '3 days earlier')
  assert.equal(moveWords({ from: '2026-10-16', to: '2026-10-19', days: 3 }), '2026-10-16 to 2026-10-19, 3 days later')
  assert.equal(moveWords({ from: '2026-10-23', to: '2026-10-22', days: -1 }), '2026-10-23 to 2026-10-22, 1 day earlier')
})

test('the list query keeps set filters in a stable order and leaves the status out unless asked (the tabs filter the loaded rows)', () => {
  assert.equal(slipQuery({}), '')
  assert.equal(slipQuery({ trainId: 't 1', owner: 'u1', status: 'Late', sort: 'slip' }), '?trainId=t+1&owner=u1&sort=slip')
  assert.equal(slipQuery({ trainId: 't1', status: 'Late' }, true), '?trainId=t1&status=Late')
  assert.equal(slipQuery({ team: 'tm1' }), '?team=tm1')
})

test('counts per status feed the tab badges and the slipped figure', () => {
  const rows = [row({ id: '1', status: 'Late', slipDays: 4 }), row({ id: '2', status: 'Late' }), row({ id: '3', status: 'Done late', slipDays: 1 }), row({ id: '4', status: 'On track', slipDays: -2 })]
  assert.deepEqual(countByStatus(rows), { 'On track': 1, 'At risk': 0, Late: 2, Done: 0, 'Done late': 1 })
  assert.equal(slippedCount(rows), 2)
})

test('only planners change dependencies', () => {
  assert.equal(canPlanDependencies(['RTE']), true)
  assert.equal(canPlanDependencies(['ReleaseManager']), true)
  assert.equal(canPlanDependencies(['Viewer']), false)
  assert.equal(canPlanDependencies(['GovernanceOfficer']), false)
})

test('the dependency choices leave out the milestone itself and what it already needs, nearest date first, with the release named', () => {
  const rows = [row({ id: 'a' }), row({ id: 'b', name: 'UAT', dueOn: '2026-10-20', trainTitle: 'R26.10' }), row({ id: 'c', name: 'Cert', dueOn: '2026-10-18', trainTitle: 'R26.11' }), row({ id: 'd', name: 'Docs', dueOn: '2026-10-25' })]
  const detail = { milestone: rows[0], needs: [{ milestoneId: 'd' }], neededBy: [] } as unknown as SlipDetail
  assert.deepEqual(dependencyChoices(rows, detail).map(c => c.value), ['c', 'b'])
  assert.equal(dependencyChoices(rows, detail)[0].label, 'Cert · R26.11 · due 2026-10-18')
})

test('the critical path and a late dependency are said in words', () => {
  const p: SlipPath = { trainId: 't', trainTitle: 'R26.11', targetDate: '2026-11-30', chain: [row({ id: 'x' }), row({ id: 'y' }), row({ id: 'z' })], spanDays: 31, daysBeforeTarget: 20 }
  assert.equal(pathSummary(p), '3 milestones across 31 days; the last one is due 20 days before the release target (2026-11-30).')
  assert.equal(pathSummary({ ...p, daysBeforeTarget: -2 }), '3 milestones across 31 days; the last one is due 2 days after the release target (2026-11-30).')
  assert.match(pathSummary({ ...p, chain: [] }), /No milestone of this release is part of a chain/)
  assert.equal(lateWords({ dependencyId: 'd', dependsOnId: 'x', name: 'Code complete', trainTitle: 'R26.10', finishesOn: '2026-10-26', days: 4, finishedAlready: false }),
    'Code complete (R26.10) finishes 2026-10-26, 4 days after it is due')
})

test('the Milestones page is one destination, in the More group for everyone, and /milestones is a known path', () => {
  for (const roles of [['Viewer'], ['RTE']]) assert.ok(navFor(roles).flatMap(g => g.items).some(i => i.view === 'milestones' && i.label === 'Milestones'))
  assert.equal(isKnownPath('/milestones'), true)
  assert.equal(parsePath('/milestones').view, 'milestones')
})
