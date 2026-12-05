import { test } from 'node:test'
import assert from 'node:assert/strict'
import { alertWord, budgetText, overallWords, pct, quotaTone, quotaWord, sloTone, sloWord, stateTone, windowWords, type Slo } from '../src/observability/obsLogic.ts'

const slo = (o: Partial<Slo>): Slo => ({ name: 'Availability', target: 0.995, sli: 1, good: 0, total: 0, budgetUsed: 0, budgetRemaining: 1, burnRate: 0, status: 'Met', ...o })

test('a percentage has a plain percent sign and the decimals asked for', () => {
  assert.equal(pct(0.995), '99.50%')
  assert.equal(pct(0.5, 0), '50%')
  assert.equal(pct(-0.4, 0), '-40%')
})

test('every status is a word, never colour alone, and each word has its own tone', () => {
  for (const s of ['Met', 'AtRisk', 'Breached', 'NoData']) assert.ok(sloWord(s).length > 0)
  assert.equal(sloWord('AtRisk'), 'At risk')
  assert.deepEqual(['Met', 'AtRisk', 'Breached', 'NoData'].map(sloTone), ['success', 'warning', 'danger', 'neutral'])
  assert.deepEqual(['Ok', 'Warning', 'Exhausted'].map(quotaTone), ['success', 'warning', 'danger'])
  assert.deepEqual(['Ok', 'Warning', 'Exhausted'].map(quotaWord), ['Within quota', 'Nearly used', 'Used up'])
  assert.deepEqual(['Operational', 'Degraded', 'Outage'].map(stateTone), ['success', 'warning', 'danger'])
})

test('the budget is told in words, and a negative budget says it is used up', () => {
  assert.equal(budgetText(slo({ budgetRemaining: 0.62 })), '62% of the error budget left')
  assert.equal(budgetText(slo({ budgetRemaining: -0.4, status: 'Breached' })), 'Budget used up (-40%)')
  assert.equal(budgetText(slo({ status: 'NoData' })), 'No requests in this window yet')
})

test('windows and alert kinds read as words', () => {
  assert.equal(windowWords(1440), 'the last 24 hours')
  assert.equal(windowWords(10080), 'the last 7 days')
  assert.equal(windowWords(120), 'the last 2 hours')
  assert.equal(windowWords(45), 'the last 45 minutes')
  assert.equal(alertWord('Mismatch'), 'Budget burning')
  assert.equal(alertWord('RateLimited'), 'Capacity')
})

test('the public page says it in words', () => {
  assert.equal(overallWords('Operational'), 'All systems operational')
  assert.equal(overallWords('Outage'), 'Some systems are down')
})
