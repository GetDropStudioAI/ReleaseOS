import { test } from 'node:test'
import assert from 'node:assert/strict'
import { reportQuery, reportUrl, FORMAT_LABEL } from '../src/reportsLogic.ts'
import { gateBoardQuery, gateWord } from '../src/gateBoardLogic.ts'

// REOS-213: the Export menu sends the screen's active filters, blanks left out, in a stable order, so the same screen state is the same file.
test('reportQuery keeps set filters, drops blanks, sorts the names and appends the section', () => {
  assert.equal(reportQuery({}), '')
  assert.equal(reportQuery({ status: '', q: undefined, type: null }), '')
  assert.equal(reportQuery({ state: 'Failed', environmentId: 'e 2', q: 'pay' }), '?environmentId=e+2&q=pay&state=Failed')
  assert.equal(reportQuery({ trainId: 't1' }, 'gates'), '?trainId=t1&section=gates')
  assert.equal(reportQuery({}, 'm3'), '?section=m3')
})

test('reportUrl names the key, the format and the filters', () => {
  assert.equal(reportUrl('gates', 'csv', { status: 'Pending' }), '/api/v1/reports/gates.csv?status=Pending')
  assert.equal(reportUrl('analytics-ops', 'html'), '/api/v1/reports/analytics-ops.html')
  assert.deepEqual(Object.values(FORMAT_LABEL), ['CSV', 'PDF', 'HTML'])
})

test('the gate board reads statuses as the chip words and builds the list query', () => {
  assert.equal(gateWord('InProgress'), 'In progress')
  assert.equal(gateWord('Certified'), 'Certified')
  assert.equal(gateBoardQuery({}), '')
  assert.equal(gateBoardQuery({ status: 'Pending', overdue: 'true' }), '?status=Pending&overdue=true')
  assert.equal(gateBoardQuery({ class: 'Compliance' }), '?class=Compliance')
})
