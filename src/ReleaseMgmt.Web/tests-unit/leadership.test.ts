import assert from 'node:assert/strict'
import test from 'node:test'
import { changeText, changeTone, decisionInstant, figureText, figureWhy, healthShape, healthTone, moreText, plural, utcDate } from '../src/leadership/leadershipLogic.ts'
import { NAV, navFor, pageName } from '../src/shell/nav.ts'
import { isKnownPath, parsePath } from '../src/route.ts'

// REOS-219: the pure parts of the read-only Leadership page.
test('health is a word and a different shape each, never colour alone', () => {
  assert.deepEqual(['On track', 'At risk', 'Off track'].map(healthShape), ['●', '▲', '■'])
  assert.deepEqual(['On track', 'At risk', 'Off track'].map(healthTone), ['success', 'warning', 'danger'])
})

test('the week-on-week change is said in words, and a missing earlier digest says so', () => {
  assert.equal(changeText(3, null), 'No earlier digest to compare with')
  assert.equal(changeText(3, 3), 'No change since the last digest')
  assert.equal(changeText(4, 3), '+1 since the last digest')
  assert.equal(changeText(1, 3), '−2 since the last digest')
  assert.equal(changeTone(2, 1, true), 'warning')    // more at risk is worse
  assert.equal(changeTone(0, 1, true), 'success')
  assert.equal(changeTone(3, 2, false), 'success')   // more on track is better
  assert.equal(changeTone(3, null, true), 'neutral')
})

test('a figure that cannot be computed is a dash with its reason, never zero', () => {
  assert.equal(figureText({ value: null, why: 'no deployment finished this week' }), '—')
  assert.equal(figureWhy({ value: null, why: 'no deployment finished this week' }), 'no deployment finished this week')
  assert.equal(figureWhy({ value: null, why: null }), 'It could not be worked out.')
  assert.equal(figureText({ value: 0, why: null }), '0')
  assert.equal(figureText({ value: 33.333, why: null }, '%'), '33.3%')
  assert.equal(figureWhy({ value: 2, why: null }), null)
})

test('times and dates are UTC and labelled', () => {
  assert.equal(decisionInstant('2026-12-09 14:00 UTC'), '2026-12-09T14:00:00Z')
  assert.equal(decisionInstant('soon'), null)
  assert.equal(utcDate('2026-12-14'), 'Mon 14 Dec')
  assert.equal(utcDate('nonsense'), 'nonsense')
})

test('counts and "and N more" read as sentences', () => {
  assert.equal(plural(1, 'release'), '1 release'); assert.equal(plural(2, 'release'), '2 releases')
  assert.equal(moreText(5, 8), 'and 3 more'); assert.equal(moreText(5, 5), null)
})

test('Leadership is a page every role can open: one nav entry with no role requirement, and its own path', () => {
  const entries = NAV.flatMap(g => g.items).filter(i => i.view === 'leadership')
  assert.equal(entries.length, 1)
  assert.equal(entries[0].need, undefined); assert.equal(entries[0].module, undefined)
  for (const roles of [['Viewer'], ['GovernanceOfficer'], ['RTE'], ['ReleaseManager']]) assert.ok(navFor(roles).flatMap(g => g.items).some(i => i.view === 'leadership'), roles.join())
  assert.equal(pageName('leadership'), 'Leadership')
  assert.ok(isKnownPath('/leadership')); assert.equal(parsePath('/leadership').view, 'leadership')
})
