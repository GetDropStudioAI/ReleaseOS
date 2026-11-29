// REOS-187 (D58): the release risk panel's words, tones and links. A level is always a chip with its word; the sentence is built from the same factors the list shows.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { bandLine, evidencePath, levelTone, levelWord, outcomeWord, pointsTone, pointsWord, riskSentence, shortHash, wordingNotice } from '../src/risk/riskLogic.ts'
import type { RiskExplanation, RiskFactor, RiskView } from '../src/risk/riskApi.ts'

const factor = (over: Partial<RiskFactor> = {}): RiskFactor => ({ rule: 'Blockers', label: 'Open readiness blockers', applied: false, points: 0, maxPoints: 3, why: 'Nothing stops the move.', source: 'Readiness', evidence: [], ...over })
const view = (over: Partial<RiskView> = {}): RiskView => ({
  trainId: 't1', title: 'R26.12', status: 'Planning', scored: true, level: 'High', score: 5, levelRule: 'Score 0 is Low, 1 to 2 Medium, 3 to 5 High, 6 or more Critical.', rulesVersion: 'risk-rules/1', asOf: '2026-11-30T12:00:00Z',
  inputHash: 'abcdef0123456789abcdef', factors: [factor({ applied: true, points: 3 }), factor({ rule: 'GateSlip', label: 'Gates behind schedule', applied: true, points: 2 }), factor({ rule: 'History', label: 'History of similar releases' })], historyNote: 'Cold start', advisory: 'Advisory only', message: null, ...over,
})
const ex = (over: Partial<RiskExplanation> = {}): RiskExplanation => ({ actionId: 'a1', actionVersion: 1, outcome: 'Completed', detail: null, text: 'Words.', withheld: false, withheldReason: null, model: 'm', at: '2026-11-30T12:00:00Z', ...over })

test('a level is a chip with its word, never colour alone, and an unscored release says so', () => {
  assert.equal(levelWord('Medium'), 'Medium risk')
  assert.equal(levelWord(null), 'Not scored')
  assert.deepEqual(['Low', 'Medium', 'High', 'Critical', null].map(levelTone), ['success', 'warning', 'danger', 'danger', 'neutral'])
})

test('each factor says what it added out of what it could add, or that it did not apply', () => {
  assert.equal(pointsWord(factor({ applied: true, points: 2 })), 'Adds 2 of 3')
  assert.equal(pointsWord(factor()), 'Not applied')
  assert.equal(pointsTone(factor({ applied: true, points: 1 })), 'warning')
  assert.equal(pointsTone(factor()), 'neutral')
})

test('the sentence names the level, the score and exactly the factors that applied', () => {
  const s = riskSentence(view())
  assert.match(s, /^High risk: score 5; 2 factors added up: Open readiness blockers \+3, Gates behind schedule \+2\./)
  assert.ok(!s.includes('History of similar releases'))
  assert.match(riskSentence(view({ level: 'Low', score: 0, factors: [factor()] })), /no factor applied/)
  assert.equal(riskSentence(view({ scored: false, level: null, score: null, message: 'This release is Complete, so it is no longer scored.' })), 'This release is Complete, so it is no longer scored.')
})

test('evidence opens the gate or the release it names and is plain words otherwise', () => {
  assert.equal(evidencePath({ type: 'Gate', id: 'g 1', text: '' }, 't1'), '/trains/t1/gates/g%201')
  assert.equal(evidencePath({ type: 'Train', id: 't0', text: '' }, 't1'), '/trains/t0')
  assert.equal(evidencePath({ type: 'FreezeWindow', id: 'f1', text: '' }, 't1'), null)
})

test('the AI wording is shown only when it matches; otherwise a notice says why in words', () => {
  assert.equal(wordingNotice(ex()), null)
  const held = wordingNotice(ex({ text: null, withheld: true, withheldReason: 'The wording says low risk, but the computed level is High' }))!
  assert.equal(held.title, 'The AI wording was held back')
  assert.match(held.body, /computed level is High/)
  assert.match(held.body, /factor list above is the score/)
  assert.equal(wordingNotice(ex({ text: null, outcome: 'AllowanceReached', detail: 'The month\'s allowance is used up.' }))!.tone, 'warning')
  assert.equal(wordingNotice(ex({ text: null, outcome: 'WorkspacePaused' }))!.tone, 'neutral')
  assert.equal(wordingNotice(ex({ text: null, outcome: 'ProviderError' }))!.tone, 'danger')
})

test('accuracy lines and hashes are short and in words', () => {
  assert.equal(shortHash('abcdef0123456789'), 'abcdef012345')
  assert.equal(bandLine({ level: 'High', releases: 4, failed: 1, withIssues: 1, failureRatePercent: 25 }), 'High: 1 of 4 failed (25%), 1 with issues')
  assert.equal(bandLine({ level: 'Low', releases: 0, failed: 0, withIssues: 0, failureRatePercent: null }), 'Low: no closed release yet')
  assert.equal(outcomeWord('SuccessfulWithIssues'), 'Successful with issues')
})
