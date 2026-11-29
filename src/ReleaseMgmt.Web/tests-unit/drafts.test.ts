// REOS-188 (D58): the drafts screen's words and rules. A flag is always a sentence in words; only the requester or an administrator decides; only an RTE or Release Manager asks.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { canAskForDraft, canDecideDraft, decisionWord, flagWord, keyText, kindWord, reviewSummary, type DraftSentence } from '../src/drafts/draftsLogic.ts'

const s = (over: Partial<DraftSentence> = {}): DraftSentence => ({ index: 0, text: 'A gate is certified.', heading: false, citations: [{ key: 'Gate:g1', known: true }], flags: [], ...over })

test('the review summary says how much of the draft needs a person, in words', () => {
  assert.equal(reviewSummary({ sentences: [], flaggedCount: 0, uncitedCount: 0 }), 'The draft has no sentences.')
  assert.equal(reviewSummary({ sentences: [s(), s({ index: 1 })], flaggedCount: 0, uncitedCount: 0 }), '2 sentences, every one cites a source record and none is flagged.')
  assert.equal(reviewSummary({ sentences: [s(), s({ index: 1, citations: [], flags: [{ code: 'Uncited', message: 'x' }] }), s({ index: 2, heading: true })], flaggedCount: 1, uncitedCount: 1 }), '2 sentences, 1 flagged for review, 1 with no source cited.')
})

test('every flag the API can raise has a word, and an unknown one is shown as it is rather than hidden', () => {
  for (const c of ['Uncited', 'UnknownSource', 'FigureNotInSource', 'ModelUnsure']) assert.notEqual(flagWord(c), c)
  assert.equal(flagWord('Something'), 'Something')
})

test('a source key is shown as its kind and the start of the row id, which is what the audit trail holds', () => {
  assert.equal(keyText('Gate:0193abcd-ef01-7000-8000-000000000001'), 'Gate 0193abcd…')
  assert.equal(keyText('Train:t1'), 'Train t1')
})

test('decisions and kinds are words', () => {
  assert.equal(decisionWord('Pending'), 'Awaiting review')
  assert.equal(decisionWord('Edited'), 'Edited and accepted')
  assert.equal(kindWord('comms'), 'Stakeholder message')
  assert.equal(kindWord('release-notes'), 'Release notes')
})

test('who may decide and who may ask', () => {
  const draft = { decision: 'Pending', outcome: 'Completed', requestedBy: { id: 'u1', name: 'A' } }
  assert.equal(canDecideDraft(draft, { id: 'u1', roles: ['RTE'] }), true)
  assert.equal(canDecideDraft(draft, { id: 'u2', roles: ['ReleaseManager'] }), true)
  assert.equal(canDecideDraft(draft, { id: 'u2', roles: ['GovernanceOfficer'] }), false)
  assert.equal(canDecideDraft({ ...draft, decision: 'Accepted' }, { id: 'u1', roles: ['RTE'] }), false)
  assert.equal(canDecideDraft({ ...draft, outcome: 'NoKey' }, { id: 'u1', roles: ['RTE'] }), false)
  assert.equal(canAskForDraft(['Viewer']), false)
  assert.equal(canAskForDraft(['GovernanceOfficer']), false)
  assert.equal(canAskForDraft(['ReleaseManager']), true)
})
