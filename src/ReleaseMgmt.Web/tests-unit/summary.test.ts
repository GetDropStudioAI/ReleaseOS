// REOS-189 (D58): the readiness summary panel's words, grouping and citations. A state is always a chip with its word; the headline is built from the same claims the list shows.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { bySection, headline, narrativeNotice, openLabel, pieces, stateTone, stateWord } from '../src/summary/summaryLogic.ts'
import type { SummaryClaim, SummaryFacts, SummaryNarrative } from '../src/summary/summaryApi.ts'

const claim = (over: Partial<SummaryClaim> = {}): SummaryClaim => ({ id: 'C1', section: 'Gates', state: 'Open', text: 'Gate X is Pending.', ref: { type: 'Gate', id: 'g1', link: '/trains/t1/gates/g1' }, ...over })
const facts = (claims: SummaryClaim[], over: Partial<SummaryFacts> = {}): SummaryFacts => ({
  trainId: 't1', title: 'R', status: 'Planning', summarised: true, message: null, target: 'Gated', ready: false, asOf: '2026-11-30T12:00:00Z', inputHash: 'abc', label: 'Generated.',
  counts: [{ section: 'Gates', total: claims.length, attention: claims.filter(c => c.state === 'Attention').length }, { section: 'Waivers', total: 0, attention: 0 }], claims, ...over,
})
const narr = (over: Partial<SummaryNarrative> = {}): SummaryNarrative => ({ actionId: 'a1', actionVersion: 1, outcome: 'Completed', detail: null, text: 'Words.', withheld: false, withheldReason: null, model: 'm', at: '2026-11-30T12:00:00Z', fromCache: false, ...over })

test('every state is a word as well as a tone', () => {
  assert.deepEqual((['Attention', 'Open', 'Ok'] as const).map(stateWord), ['Needs attention', 'Open', 'Met'])
  assert.deepEqual((['Attention', 'Open', 'Ok'] as const).map(stateTone), ['danger', 'neutral', 'success'])
})

test('the headline counts what failed and never hides it', () => {
  assert.match(headline(facts([claim({ state: 'Attention' }), claim({ id: 'C2' })])), /Not ready for Gated\. 1 of 2 items failed or need attention\./)
  assert.match(headline(facts([claim({ state: 'Ok' })], { ready: true })), /Ready for Gated\. Nothing failed/)
  assert.equal(headline(facts([], { summarised: false, message: 'This release is Aborted.' })), 'This release is Aborted.')
})

test('claims are grouped by section in the server order, empty sections kept', () => {
  const g = bySection(facts([claim(), claim({ id: 'C2', state: 'Attention' })]))
  assert.deepEqual(g.map(s => [s.section, s.claims.length, s.attention]), [['Gates', 2, 1], ['Waivers', 0, 0]])
})

test('citations in AI wording become links only when the claim exists', () => {
  const p = pieces('Late [C2] and odd [C9].', new Set(['C1', 'C2']))
  assert.deepEqual(p, [{ kind: 'text', text: 'Late ' }, { kind: 'cite', id: 'C2' }, { kind: 'text', text: ' and odd ' }, { kind: 'text', text: '[C9]' }, { kind: 'text', text: '.' }])
})

test('the open link names the kind of row and the claim', () => {
  assert.equal(openLabel(claim({ id: 'C7', ref: { type: 'KnownIssue', id: 'k', link: '/x' } })), 'Open known issue (C7)')
})

test('with no wording the notice says why in words, and says the list is still the summary', () => {
  assert.equal(narrativeNotice(narr()), null)
  assert.match(narrativeNotice(narr({ text: null, withheld: true, withheldReason: 'It left out 1 item.' }))!.body, /every failure is on it/)
  assert.equal(narrativeNotice(narr({ text: null, outcome: 'NoKey', detail: 'No provider key is set.' }))!.title, 'AI wording is not available')
  assert.equal(narrativeNotice(narr({ text: null, outcome: 'AllowanceReached' }))!.tone, 'warning')
  assert.equal(narrativeNotice(narr({ text: null, outcome: 'ProviderError' }))!.tone, 'danger')
})
