import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import { TABS, tabsFor } from '../src/integrations/integrationsLogic.ts'
import {
  HOW_IT_FINDS_THE_RELEASE, MODULE_KEY, READ_ONLY_NOTE, SETUP_STEPS, addRuleImpact, answerState, appState, decisionCounts, decisionState, disableImpact, enableImpact, removeRuleImpact, revokeImpact, ruleBlocked, subjectOf,
  type ProtectionApp, type ProtectionDecision,
} from '../src/deploygate/deploygateLogic.ts'

// REOS-171: the pure parts of the Deployment gate tab of Integrations.
const app = (o: Partial<ProtectionApp> = {}): ProtectionApp => ({ id: 'a1', appId: 777, status: 'Active', credentialVersion: 1, credentialsSetAt: '2026-12-05T10:00:00Z', lastReceivedAt: null, lastDecidedAt: null, credentialsStored: true, version: 3, ...o })
const decision = (o: Partial<ProtectionDecision> = {}): ProtectionDecision => ({
  id: 'd1', repository: 'acme/shop', environmentName: 'production', ref: 'v4.5.0', sha: 'a'.repeat(40), releaseTrainId: 't1', releaseTitle: 'R26.10', gateName: 'Code Freeze', gateStatusSeen: 'Pending', state: 'Held',
  reason: 'Waiting for gate "Code Freeze" of release R26.10: it is pending.', comment: null, callbackStatus: 'None', callbackAttempts: 0, lastError: null, duplicateCount: 0, receivedAt: '2026-12-05T10:00:00Z', lastCheckedAt: null, decidedAt: null, callbackAt: null, version: 1, ...o,
})

test('the tab belongs to the deployment-gate module: absent until the module is known and while it is off, there when it is on', () => {
  assert.equal(MODULE_KEY, 'deployment-gate')
  assert.equal(TABS.find(t => t.id === 'deploygate')?.label, 'Deployment gate')
  assert.equal(TABS.find(t => t.id === 'deploygate')?.module, 'deployment-gate')
  assert.ok(!tabsFor(null).some(t => t.id === 'deploygate'))
  assert.ok(!tabsFor(new Set()).some(t => t.id === 'deploygate'))
  assert.ok(!tabsFor(new Set(['cab', 'ai'])).some(t => t.id === 'deploygate'))
  assert.ok(tabsFor(new Set(['deployment-gate'])).some(t => t.id === 'deploygate'))
  // nothing else moves: with the module on, the tabs are the others plus this one, in the same order
  assert.deepEqual(tabsFor(new Set(['deployment-gate'])).map(t => t.id).filter(i => i !== 'deploygate'), tabsFor(null).map(t => t.id))
  assert.deepEqual(tabsFor(null).map(t => Object.keys(t).sort()), tabsFor(null).map(() => ['id', 'label']))
})

test('the App is a word with a tone and a reason: Active, Disabled (the default), Revoked, or credentials missing', () => {
  assert.deepEqual(appState(app()), { word: 'Active', tone: 'success', detail: 'Deciding deployments that GitHub sends' })
  assert.equal(appState(app({ status: 'Disabled' })).word, 'Disabled')
  assert.match(appState(app({ status: 'Disabled' })).detail, /deciding nothing/)
  assert.equal(appState(app({ status: 'Revoked' })).tone, 'neutral')
  assert.equal(appState(app({ credentialsStored: false })).word, 'No credentials')
  assert.equal(appState(app({ status: 'Revoked', credentialsStored: false })).word, 'Revoked')   // revoked outranks missing credentials
})

test('a decision is a word: Held, Approved, Rejected, Expired, and the answer to GitHub says whether GitHub has it', () => {
  assert.deepEqual(['Held', 'Approved', 'Rejected', 'Expired'].map(s => decisionState({ state: s as ProtectionDecision['state'] }).word), ['Held', 'Approved', 'Rejected', 'Expired'])
  assert.deepEqual(['Held', 'Approved', 'Rejected', 'Expired'].map(s => decisionState({ state: s as ProtectionDecision['state'] }).tone), ['warning', 'success', 'danger', 'neutral'])
  assert.equal(answerState(decision()).word, 'Waiting')
  assert.match(answerState(decision()).detail, /Nothing is sent to GitHub until the gate decides/)
  assert.deepEqual(answerState(decision({ state: 'Approved', callbackStatus: 'Sent' })), { word: 'Sent to GitHub', tone: 'success', detail: 'GitHub has the answer' })
  assert.deepEqual(answerState(decision({ state: 'Rejected', callbackStatus: 'Failed', callbackAttempts: 5, lastError: 'GitHub is no longer waiting for an answer to this deployment (HTTP 422)' })).word, 'Not delivered')
  assert.match(answerState(decision({ state: 'Rejected', callbackStatus: 'Failed', lastError: 'GitHub is no longer waiting' })).detail, /no longer waiting/)
  assert.equal(answerState(decision({ state: 'Approved', callbackStatus: 'Pending', callbackAttempts: 1 })).word, 'Sending')
  assert.equal(answerState(decision({ state: 'Expired' })).word, 'Not sent')
})

test('the counts say how many are held, decided and not yet taken by GitHub', () => {
  const rows = [decision(), decision({ state: 'Approved', callbackStatus: 'Sent' }), decision({ state: 'Approved', callbackStatus: 'Pending' }), decision({ state: 'Rejected', callbackStatus: 'Failed' }), decision({ state: 'Expired' })]
  assert.deepEqual(decisionCounts(rows), { held: 1, approved: 2, rejected: 1, expired: 1, undelivered: 2 })
  assert.deepEqual(decisionCounts([]), { held: 0, approved: 0, rejected: 0, expired: 0, undelivered: 0 })
})

test('a deployment is named by its tag, else its commit', () => {
  assert.equal(subjectOf(decision()), 'v4.5.0')
  assert.equal(subjectOf(decision({ ref: null })), 'aaaaaaa')
  assert.equal(subjectOf(decision({ ref: null, sha: null })), '—')
})

test('a rule needs a repository, an environment and a gate, and an environment has one rule whatever its case', () => {
  const rules = [{ repositoryId: 'r1', environmentName: 'Production', status: 'Active' as const }, { repositoryId: 'r1', environmentName: 'old', status: 'Removed' as const }]
  assert.match(ruleBlocked({ repositoryId: '', environment: 'x', gate: 'g', rules }) ?? '', /repository/)
  assert.match(ruleBlocked({ repositoryId: 'r1', environment: ' ', gate: 'g', rules }) ?? '', /environment/)
  assert.match(ruleBlocked({ repositoryId: 'r1', environment: 'x', gate: '', rules }) ?? '', /gate/)
  assert.match(ruleBlocked({ repositoryId: 'r1', environment: 'production', gate: 'g', rules }) ?? '', /already has a rule/)
  assert.equal(ruleBlocked({ repositoryId: 'r2', environment: 'production', gate: 'g', rules }), null)
  assert.equal(ruleBlocked({ repositoryId: 'r1', environment: 'old', gate: 'g', rules }), null)   // a removed rule does not block a new one
})

test('every confirmation says what happens in words, and the known limits and the read-only promise are stated', () => {
  assert.match(enableImpact, /waits until its release’s gate is Certified/)
  assert.match(disableImpact, /not recorded and keep waiting on GitHub/)
  assert.match(revokeImpact, /cannot be undone/)
  assert.match(addRuleImpact('acme/shop', 'production', 'Code Freeze'), /acme\/shop.*“Code Freeze”.*Certified/)
  assert.match(removeRuleImpact('acme/shop', 'production'), /rejected with “no active protection rule”/)
  assert.match(READ_ONLY_NOTE, /never certifies a gate/)
  assert.match(HOW_IT_FINDS_THE_RELEASE, /manifest/)
  assert.ok(SETUP_STEPS.some(s => /Deployments \(read and write\)/.test(s)) && SETUP_STEPS.some(s => /Deployment protection rule/.test(s)))
})

test('the screen follows the UI rules: no checkbox or switch, no hard-coded colour, a confirmation for every action that changes what GitHub is told', () => {
  const tsx = readFileSync(new URL('../src/deploygate/DeploymentGate.tsx', import.meta.url), 'utf8')
  const css = readFileSync(new URL('../src/deploygate/deploygate.css', import.meta.url), 'utf8')
  assert.ok(!/type="checkbox"|role="switch"|type='checkbox'/.test(tsx))
  assert.ok(!/#[0-9a-fA-F]{3,8}\b|rgb\(|hsl\(/.test(css), 'colours come from tokens')
  assert.ok(!/#[0-9a-fA-F]{3,8}\b/.test(tsx))
  for (const kind of ['enable', 'disable', 'revoke', 'replace', 'addRule', 'removeRule', 'check']) assert.ok(tsx.includes(`confirm?.kind === '${kind}'`), `a confirmation for ${kind}`)
  assert.ok(/destructive/.test(tsx))
  assert.ok(tsx.includes('<Time at='), 'times use the shared UTC-with-local component')
  assert.ok(!/type="password"[^>]*value=\{[^}]*\}[^>]*defaultValue/.test(tsx))
})
