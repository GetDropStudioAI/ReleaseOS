import { test } from 'node:test'
import assert from 'node:assert/strict'
import { DEFINITIONS, GATE_METRICS, MIN_GATES, cycleOption, findingCycle, findingOverdue, gateHeadlines, overdueOption, tooFew } from '../src/gateAnalyticsLogic.ts'
import { CAB_VIEW, VIEWS, defaultChoice, parseView } from '../src/analyticsExecutive.ts'
import { gateWord } from '../src/gateBoardLogic.ts'
import type { Palette } from '../src/analyticsCharts.ts'

// REOS-215: the Gates tab's pure logic. A figure built from fewer than three gates is a dash with its reason, never zero.
const pal = new Proxy({}, { get: () => '#000' }) as unknown as Palette

test('the tab is core: always offered, a valid ?view=, reading the current workspace first', () => {
  assert.ok(VIEWS.some(v => v.id === 'gates' && v.label === 'Gates'))
  assert.notEqual(CAB_VIEW.id, 'gates')
  assert.equal(parseView('gates'), 'gates')
  assert.equal(parseView('nonsense'), 'ops')
  assert.equal(defaultChoice('gates'), '')
})

test('every gate metric has its definition and the list it ties out to on screen', () => {
  assert.deepEqual([...GATE_METRICS], ['M29', 'M30', 'M31', 'M32', 'M33', 'M34', 'M35', 'M36'])
  for (const id of GATE_METRICS) {
    const d = DEFINITIONS[id]
    assert.ok(d.title.length > 0 && d.definition.length > 40 && d.tiesTo.length > 10, id)
  }
  assert.match(DEFINITIONS.M34.definition, /business days/i)
  assert.match(DEFINITIONS.M34.tiesTo, /Gate board/)
})

test('too little data is a dash with the reason, never zero', () => {
  const cards = gateHeadlines({
    M29: [{ dimension: 'all', value: 'All gates', samples: 2, median_h: null, p90_h: null }],
    M30: [{ GateName: 'All gates', certified: 2, first_pass: 2, not_first_pass: 0, first_pass_pct: null }],
    M31: [{ GateName: 'All gates', decided: 0, waivers_granted: 0, waiver_pct: null }],
  })
  const by = Object.fromEntries(cards.map(c => [c.key, c]))
  assert.equal(by.cycle.value, '—'); assert.match(by.cycle.detail, /only 2 gates, at least 3 are needed/)
  assert.equal(by.firstpass.value, '—'); assert.match(by.firstpass.detail, /only 2 gates/)
  assert.equal(by.waivers.value, '0'); assert.match(by.waivers.detail, /no figure, no gates in this period/)   // a count of waivers is a count (0 is true); the rate is the dash
  assert.equal(tooFew(0), 'no gates in this period')
  assert.equal(tooFew(1), 'only 1 gate, at least 3 are needed')
  assert.equal(MIN_GATES, 3)
})

test('headline figures read the All rows and the buckets', () => {
  const cards = gateHeadlines({
    M29: [{ dimension: 'gate', value: 'QA', samples: 9, median_h: 1, p90_h: 2 }, { dimension: 'all', value: 'All gates', samples: 10, median_h: 41.25, p90_h: 99 }],
    M30: [{ GateName: 'All gates', certified: 10, first_pass: 9, not_first_pass: 1, first_pass_pct: 90 }],
    M31: [{ GateName: 'All gates', decided: 12, waivers_granted: 3, waiver_pct: 25 }],
    M35: [{ bucket: '1-2', gates: 2, oldest_business_days: 2 }, { bucket: '3-5', gates: 0, oldest_business_days: null }, { bucket: '6-10', gates: 1, oldest_business_days: 7 }, { bucket: '11+', gates: 0, oldest_business_days: null }],
    M36: [{ horizon: 'Next 7 days' }, { horizon: 'Next 7 days' }, { horizon: '8 to 14 days' }],
  })
  const by = Object.fromEntries(cards.map(c => [c.key, c]))
  assert.equal(by.cycle.value, '41.3 h'); assert.match(by.cycle.detail, /p90 99 h · 10 gates certified/)
  assert.equal(by.firstpass.value, '90%'); assert.match(by.firstpass.detail, /9 of 10/)
  assert.equal(by.waivers.value, '3'); assert.equal(by.waivers.tone, 'warning'); assert.match(by.waivers.detail, /25% of 12 gates decided/)
  assert.equal(by.overdue.value, '3'); assert.equal(by.overdue.tone, 'danger'); assert.match(by.overdue.detail, /Oldest 7 business days/)
  assert.equal(by.due.value, '2'); assert.match(by.due.detail, /1 more in 8 to 14 days/)
  assert.equal(gateHeadlines({ M35: [{ bucket: '1-2', gates: 0, oldest_business_days: null }] })[0].tone, 'success')   // none overdue is a state, said in words
})

test('findings say what the chart shows, and say so when there is nothing to show', () => {
  assert.equal(findingCycle([{ dimension: 'gate', value: 'QA', median_h: 30, p90_h: 40 }, { dimension: 'gate', value: 'Security', median_h: 55.5, p90_h: 70 }]), 'Security is the slowest gate: median 55.5 hours')
  assert.match(findingCycle([{ dimension: 'gate', value: 'QA', median_h: null, p90_h: null }]), /enough certified gates/)
  assert.equal(findingOverdue([{ bucket: '1-2', gates: 0 }]), 'No gate is overdue')
  assert.equal(findingOverdue([{ bucket: '1-2', gates: 1 }, { bucket: '3-5', gates: 2 }, { bucket: '6-10', gates: 0 }]), '3 gates are overdue; the oldest bucket is 3-5 business days')
})

test('the chart options carry their numbers and words, and take every colour from the palette', () => {
  const c = cycleOption([{ dimension: 'gate', value: 'QA', median_h: 30, p90_h: 40 }, { dimension: 'class', value: 'Standard', median_h: 1, p90_h: 2 }], pal) as { series: { name: string; data: (number | null)[] }[]; yAxis: { data: string[] } }
  assert.deepEqual(c.yAxis.data, ['QA'])   // only gate rows with a figure are drawn
  assert.deepEqual(c.series.map(s => s.name), ['median', 'p90'])   // series are named, labelled in text: never colour alone
  assert.deepEqual(c.series.map(s => s.data[0]), [30, 40])
  const o = overdueOption([{ bucket: '1-2', gates: 2 }, { bucket: '11+', gates: 0 }], pal) as { xAxis: { data: string[] }; series: { data: number[] }[] }
  assert.deepEqual(o.xAxis.data, ['1-2 days', '11+ days']); assert.deepEqual(o.series[0].data, [2, 0])
  const colours = JSON.stringify({ c, o }).match(/#[0-9a-fA-F]{3,8}\b/g) ?? []
  assert.ok(colours.length > 0 && colours.every(x => x === '#000'), 'every colour in the options is the palette\'s (the stub\'s #000), none is a literal')
})

test('status words are the Gate board\'s', () => assert.equal(gateWord('InProgress'), 'In progress'))
