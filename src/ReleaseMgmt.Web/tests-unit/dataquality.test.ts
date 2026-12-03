import assert from 'node:assert/strict'
import { test } from 'node:test'
import type { Finding, Rule } from '../src/dataquality/dataQualityApi.ts'
import { MIN_REASON, SEVERITY_WORD, badgeLabel, byRule, groupsOf, mayAct, reasonProblem, severityTone } from '../src/dataquality/dataQualityLogic.ts'
import { navFor, pageName } from '../src/shell/nav.ts'
import { buildPath, isKnownPath, parsePath } from '../src/route.ts'

const rule = (key: string, group: string, severity: Rule['severity']): Rule => ({ key, group, name: key, threshold: 't', severity, explanation: 'e', whoCanFix: 'w' })
const finding = (ruleKey: string, group: string, severity: Finding['severity'], id: string): Finding =>
  ({ key: `${ruleKey}:${id}`, ruleKey, group, severity, severityWord: SEVERITY_WORD[severity], subject: id, detail: 'd', path: '/x', whoCanFix: 'w', mute: null })

const rules = [rule('a', 'Releases', 'WorthALook'), rule('b', 'Releases', 'NeedsAction'), rule('c', 'Connectors', 'NeedsAction')]
const findings = [finding('a', 'Releases', 'WorthALook', '1'), finding('b', 'Releases', 'NeedsAction', '2'), finding('b', 'Releases', 'NeedsAction', '3'), finding('c', 'Connectors', 'NeedsAction', '4')]

test('severity is a word and a tone, never colour alone', () => {
  assert.equal(SEVERITY_WORD.NeedsAction, 'Needs action'); assert.equal(SEVERITY_WORD.WorthALook, 'Worth a look')
  assert.equal(severityTone('NeedsAction'), 'danger'); assert.equal(severityTone('WorthALook'), 'warning')
})

test('findings sit under their rule, Needs action first, and the filters narrow them', () => {
  assert.deepEqual(byRule(rules, findings, '', '').map(g => `${g.rule.key}:${g.findings.length}`), ['b:2', 'c:1', 'a:1'])
  assert.deepEqual(byRule(rules, findings, 'WorthALook', '').map(g => g.rule.key), ['a'])
  assert.deepEqual(byRule(rules, findings, '', 'Connectors').map(g => g.rule.key), ['c'])
  assert.deepEqual(byRule(rules, findings, 'WorthALook', 'Connectors'), [])
  assert.deepEqual(groupsOf(rules), ['Releases', 'Connectors'])
})

test('a mute needs a written reason of a sane length', () => {
  assert.ok(reasonProblem('short')); assert.ok(reasonProblem('   ')); assert.equal(reasonProblem('x'.repeat(MIN_REASON)), null); assert.ok(reasonProblem('x'.repeat(501)))
})

test('the badge says what it counts, and only an administrator acts', () => {
  assert.equal(badgeLabel(1), 'finding needs action'); assert.equal(badgeLabel(4), 'findings need action')   // CountBadge adds the number itself
  assert.ok(mayAct(['RTE'])); assert.ok(mayAct(['ReleaseManager'])); assert.ok(!mayAct(['GovernanceOfficer'])); assert.ok(!mayAct(['Viewer']))
})

test('Data quality is a page of its own in the navigation for every role, and its address round-trips', () => {
  for (const roles of [['Viewer'], ['RTE']]) assert.ok(navFor(roles).flatMap(g => g.items).some(i => i.view === 'data-quality'))
  assert.equal(pageName('data-quality'), 'Data quality')
  assert.ok(isKnownPath('/data-quality'))
  assert.equal(parsePath('/data-quality').view, 'data-quality')
  assert.equal(buildPath(parsePath('/data-quality')), '/data-quality')
})
