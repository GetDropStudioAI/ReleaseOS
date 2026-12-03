import { fmt, type Rec } from './analyticsFindings.ts'
import type { Palette } from './analyticsCharts.ts'

/**
 * Gate analytics (REOS-215): the pure logic behind the Gates tab of Analytics: the metric ids, the definition printed under each metric, the headline figures (a figure built from too few
 * gates is a dash with its reason, never 0), and the numbers of the two charts. No DOM, no React: unit-tested with `npm test`. Imports use the .ts extension so Node can run this file.
 */
export const GATE_METRICS = ['M29', 'M30', 'M31', 'M32', 'M33', 'M34', 'M35', 'M36'] as const
export type GateMetricId = (typeof GATE_METRICS)[number]
export const MIN_GATES = 3

/** The definition shown on screen for each metric: what it counts, and the list it ties out to. */
export const DEFINITIONS: Record<GateMetricId, { title: string; sub: string; definition: string; tiesTo: string }> = {
  M29: { title: 'Gate cycle time', sub: 'First In progress to first Certified, median and 90th percentile, in hours',
    definition: 'Counts gates first certified in the period. The clock starts when the gate first went In progress and stops when it was first Certified; the Pending time before that is not recorded. Shown for all gates, by gate name, by class, by release type and by owner team (the team that owns the gate; a gate owned by a person is "(person-owned)"). Fewer than 3 gates gives no figure.',
    tiesTo: 'Ties to the Gate board: the Certified gates whose first certification falls in the period.' },
  M30: { title: 'First-pass rate', sub: 'Gates certified without being failed or de-certified first',
    definition: 'Of the gates first certified in the period, those that never went to Failed and were never de-certified (moved from Certified back to In progress). Fewer than 3 certified gates gives no rate.',
    tiesTo: 'Ties to M29: the same certified gates, counted by gate name.' },
  M31: { title: 'Waiver rate', sub: 'Waivers granted per gate name, against the gates certified or waived in the period',
    definition: 'A waiver is granted when its second person approves it. The rate is waivers granted in the period divided by the gates certified or waived in it. Fewer than 3 gates decided gives no rate.',
    tiesTo: 'Ties to the Gate board: the waived gates and the waivers on them.' },
  M32: { title: 'Waiver reasons', sub: 'Waivers granted in the period, grouped by the reason as written',
    definition: 'Waivers carry a written reason of at least 20 characters and no reason code, so identical wording (ignoring case and surrounding spaces) is the grouping.',
    tiesTo: 'The counts add up to the waivers granted in the Waiver rate table.' },
  M33: { title: 'Open waivers', sub: 'Requested and not yet decided, oldest request first, as of now',
    definition: 'Waivers waiting for a decision on gates that are not yet Certified or Waived, in releases that are not archived. The age counts from the request. Ignores the period.',
    tiesTo: 'Ties to the Approvals queue: each row is a waiver waiting for a Governance Officer.' },
  M34: { title: 'Overdue gates', sub: 'Open gates past their due day, oldest due day first, as of now',
    definition: 'Gates not yet Certified or Waived whose due day has passed in the display zone. Business days overdue skip weekends and the workspace holidays and are at least 1 once the due day has passed (a gate due Friday and read on Saturday is 1). Buckets: 1-2, 3-5, 6-10 and 11+ business days. Ignores the period.',
    tiesTo: 'Ties to the Gate board: these are its overdue rows, in its order.' },
  M35: { title: 'Overdue ageing', sub: 'Overdue gates by business days overdue',
    definition: 'The overdue gates above counted into the buckets 1-2, 3-5, 6-10 and 11+ business days.',
    tiesTo: 'The buckets add up to the Overdue gates list.' },
  M36: { title: 'Due in the next 7 and 14 days', sub: 'Open gates due from today up to 14 days ahead, soonest first',
    definition: 'Gates not yet Certified or Waived whose due day is today or within the next 14 days, in the display zone, in releases that are not archived. Ignores the period.',
    tiesTo: 'Ties to the Gate board: the same gates, filtered by due day.' },
}

const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null)
const str = (v: unknown): string => (v == null ? '' : String(v))

/** "fewer than 3 gates" and why, for a figure that has none. */
export const tooFew = (n: number, what = 'gates') => n === 0 ? `no ${what} in this period` : `only ${n} ${n === 1 ? what.replace(/s$/, '') : what}, at least ${MIN_GATES} are needed`

/** A figure or a dash with the reason. */
export interface Figure { value: string; why: string | null }
export const dash = (why: string): Figure => ({ value: '—', why })

export interface GateHeadline { key: string; label: string; value: string; detail: string; tone: 'neutral' | 'success' | 'warning' | 'danger' }

/** The headline cards of the Gates tab, from the rows of M29, M30, M31, M35 and M36. */
export function gateHeadlines(r: { M29?: Rec[]; M30?: Rec[]; M31?: Rec[]; M35?: Rec[]; M36?: Rec[] }): GateHeadline[] {
  const out: GateHeadline[] = []
  if (r.M29) {
    const all = r.M29.find(x => x.dimension === 'all')
    const med = num(all?.median_h), p90 = num(all?.p90_h), n = num(all?.samples) ?? 0
    out.push({ key: 'cycle', label: 'Median cycle time', value: med === null ? '—' : `${fmt(med)} h`, tone: 'neutral',
      detail: med === null ? `No figure: ${tooFew(n)}` : `p90 ${p90 === null ? '—' : fmt(p90) + ' h'} · ${n} gates certified` })
  }
  if (r.M30) {
    const all = r.M30.find(x => x.GateName === 'All gates')
    const pct = num(all?.first_pass_pct), n = num(all?.certified) ?? 0
    out.push({ key: 'firstpass', label: 'First-pass rate', value: pct === null ? '—' : `${fmt(pct)}%`, tone: 'neutral',
      detail: pct === null ? `No figure: ${tooFew(n)}` : `${num(all?.first_pass) ?? 0} of ${n} gates passed first time` })
  }
  if (r.M31) {
    const all = r.M31.find(x => x.GateName === 'All gates')
    const pct = num(all?.waiver_pct), n = num(all?.decided) ?? 0, w = num(all?.waivers_granted) ?? 0
    out.push({ key: 'waivers', label: 'Waivers granted', value: String(w), tone: w > 0 ? 'warning' : 'neutral',
      detail: pct === null ? `Rate: no figure, ${tooFew(n)}` : `${fmt(pct)}% of ${n} gates decided` })
  }
  if (r.M35) {
    const total = r.M35.reduce((a, x) => a + (num(x.gates) ?? 0), 0)
    const oldest = r.M35.reduce((a, x) => Math.max(a, num(x.oldest_business_days) ?? 0), 0)
    out.push({ key: 'overdue', label: 'Overdue gates', value: String(total), tone: total > 0 ? 'danger' : 'success',
      detail: total > 0 ? `Oldest ${oldest} business ${oldest === 1 ? 'day' : 'days'} overdue` : 'None overdue' })
  }
  if (r.M36) {
    const soon = r.M36.filter(x => x.horizon === 'Next 7 days').length
    out.push({ key: 'due', label: 'Due in 7 days', value: String(soon), tone: 'neutral', detail: `${r.M36.length - soon} more in 8 to 14 days` })
  }
  return out
}

/** The one-line finding that titles a gate chart. */
export function findingCycle(rows: Rec[]): string {
  const gates = rows.filter(x => x.dimension === 'gate' && num(x.median_h) !== null)
  if (!gates.length) return 'No gate has enough certified gates for a cycle time in this period'
  const top = gates.reduce((a, b) => ((num(b.median_h) ?? 0) > (num(a.median_h) ?? 0) ? b : a))
  return `${str(top.value)} is the slowest gate: median ${fmt(num(top.median_h) ?? 0)} hours`
}
export function findingOverdue(rows: Rec[]): string {
  const total = rows.reduce((a, x) => a + (num(x.gates) ?? 0), 0)
  if (total === 0) return 'No gate is overdue'
  const worst = [...rows].reverse().find(x => (num(x.gates) ?? 0) > 0)!
  return `${total} ${total === 1 ? 'gate is' : 'gates are'} overdue; the oldest bucket is ${str(worst.bucket)} business days`
}

/** The dimension word shown in the table. */
export const DIMENSION_WORD: Record<string, string> = { all: 'All', gate: 'Gate', class: 'Class', release_type: 'Release type', owner_team: 'Owner team' }

/** ECharts options for the two gate charts, read from the same rows as their data tables. Registered into BUILDERS by analyticsCharts.ts. */
export function cycleOption(rows: Rec[], p: Palette): Record<string, unknown> {
  const gates = rows.filter(x => x.dimension === 'gate' && num(x.median_h) !== null).sort((a, b) => (num(b.median_h) ?? 0) - (num(a.median_h) ?? 0))
  const bar = (name: string, key: 'median_h' | 'p90_h', color: string) => ({ name, type: 'bar', barMaxWidth: 12, itemStyle: { color },
    label: { show: true, position: 'right', color: p.label, fontFamily: p.mono, fontSize: 10.5, formatter: (x: { value: unknown }) => `${name} ${fmt(Number(x.value))}` }, data: gates.map(g => num(g[key])) })
  return {
    animation: false, backgroundColor: p.bg, textStyle: { fontFamily: p.sans, color: p.secondary, fontSize: 11 },
    tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' }, backgroundColor: p.bg, borderColor: p.rule, textStyle: { color: p.label, fontFamily: p.sans, fontSize: 12 }, confine: true },
    legend: { top: 0, right: 0, borderColor: p.rule, itemWidth: 10, itemHeight: 10, textStyle: { color: p.secondary, fontSize: 11, fontFamily: p.sans }, data: ['median', 'p90'] },
    grid: { left: 8, right: 90, top: 28, bottom: 8, containLabel: true },
    xAxis: { type: 'value', name: 'hours', min: 0, nameTextStyle: { color: p.secondary, fontSize: 11, align: 'left' }, axisLabel: { color: p.secondary, fontFamily: p.mono, fontSize: 10.5 }, splitLine: { lineStyle: { color: p.grid } }, axisLine: { show: false }, axisTick: { show: false } },
    yAxis: { type: 'category', inverse: true, data: gates.map(g => str(g.value)), axisLine: { lineStyle: { color: p.label } }, axisTick: { show: false }, axisLabel: { color: p.label, fontSize: 12 } },
    series: [bar('median', 'median_h', p.accent), bar('p90', 'p90_h', p.tertiary)],
  }
}
export function overdueOption(rows: Rec[], p: Palette): Record<string, unknown> {
  return {
    animation: false, backgroundColor: p.bg, textStyle: { fontFamily: p.sans, color: p.secondary, fontSize: 11 },
    tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' }, backgroundColor: p.bg, borderColor: p.rule, textStyle: { color: p.label, fontFamily: p.sans, fontSize: 12 }, confine: true },
    grid: { left: 8, right: 16, top: 12, bottom: 28, containLabel: true },
    xAxis: { type: 'category', data: rows.map(r => `${str(r.bucket)} days`), name: 'Business days overdue', nameLocation: 'middle', nameGap: 26, nameTextStyle: { color: p.secondary, fontSize: 11 }, axisLine: { lineStyle: { color: p.label } }, axisTick: { show: false }, axisLabel: { color: p.secondary, fontSize: 11 } },
    yAxis: { type: 'value', name: 'gates', min: 0, minInterval: 1, nameTextStyle: { color: p.secondary, fontSize: 11, align: 'left' }, axisLabel: { color: p.secondary, fontFamily: p.mono, fontSize: 10.5 }, splitLine: { lineStyle: { color: p.grid } }, axisLine: { show: false }, axisTick: { show: false } },
    series: [{ name: 'Overdue gates', type: 'bar', barMaxWidth: 36, itemStyle: { color: p.bad }, label: { show: true, position: 'top', color: p.label, fontFamily: p.mono, fontSize: 10.5, formatter: (x: { value: unknown }) => String(x.value) }, data: rows.map(r => num(r.gates) ?? 0) }],
  }
}
