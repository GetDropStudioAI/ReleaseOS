import { test } from 'node:test'
import assert from 'node:assert/strict'
import { DRAFT_LABEL, canDraftReview, reasonWords, reviewStatusWord, supportLine, termsLine } from '../src/pir/pirLogic.ts'
import { kindWord } from '../src/drafts/draftsLogic.ts'

test('only the audit-read roles draft a review summary, and not once the review is closed', () => {
  assert.equal(canDraftReview(['RTE'], 'Required'), true)
  assert.equal(canDraftReview(['ReleaseManager'], 'Held'), true)
  assert.equal(canDraftReview(['GovernanceOfficer'], 'Scheduled'), true)
  assert.equal(canDraftReview(['Viewer'], 'Required'), false)
  assert.equal(canDraftReview(['RTE'], 'Closed'), false)
  assert.equal(canDraftReview([], 'Required'), false)
})

test('a cluster says how many reviews support it and quotes its shared words', () => {
  assert.equal(supportLine({ reviews: 3 }, 5), 'Supported by 3 of 5 reviews')
  assert.equal(termsLine({ sharedTerms: ['database', 'timeout'], moreTerms: 0 }), '"database", "timeout"')
  assert.equal(termsLine({ sharedTerms: ['database'], moreTerms: 2 }), '"database" and 2 more')
})

test('reasons and statuses are words', () => {
  assert.equal(reasonWords('RollbackPerformed'), 'a rollback was performed')
  assert.equal(reasonWords('Aborted'), 'the release was aborted')
  assert.equal(reasonWords('Manual'), 'the review was started by hand')
  assert.equal(reasonWords('CloseCode=Unsuccessful'), 'the release closed as Unsuccessful')
  assert.equal(reasonWords(null), null)
  assert.equal(reviewStatusWord('Held'), 'Review held')
  assert.equal(reviewStatusWord('Closed'), 'Review closed')
})

test('the draft is always labelled AI-generated and advisory, and has its own kind word', () => {
  assert.match(DRAFT_LABEL, /AI-generated/)
  assert.match(DRAFT_LABEL, /Advisory only/)
  assert.equal(kindWord('pir'), 'Review summary')
  assert.equal(kindWord('comms'), 'Stakeholder message')
})
