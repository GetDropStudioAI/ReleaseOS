import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import {
  activeKey, canShred, isAdminRole, isShredded, keyTone, outcomeTone, outcomeWord, overallState, providerName, reasonOk, rewrapSentence, shredHint, slugMatches, sweepSentence, whyNot,
  ROTATE_CONSEQUENCES, SHRED_CONSEQUENCES, type KeyRow,
} from '../src/tenantsecrets/tenantSecretsLogic.ts'
import { navFor, pageName, pathOf } from '../src/shell/nav.ts'
import { isKnownPath, parsePath } from '../src/route.ts'

const key = (o: Partial<KeyRow>): KeyRow => ({ id: 'k', tenantId: 't', keyVersion: 1, providerKind: 'Local', kmsKeyRef: 'ref', kekVersion: 1, status: 'Active', createdAt: '2026-12-01T10:00:00Z', rewrappedAt: null, retiredAt: null, destroyedAt: null, destroyReason: null, version: 1, ...o })

test('a key status is a word and a tone, never colour alone', () => {
  assert.equal(keyTone('Active'), 'success'); assert.equal(keyTone('Retired'), 'neutral'); assert.equal(keyTone('Destroyed'), 'danger')
  assert.deepEqual(overallState([]), { tone: 'neutral', word: 'No key yet' })
  assert.deepEqual(overallState([key({ status: 'Retired' }), key({ keyVersion: 2, status: 'Active' })]), { tone: 'success', word: 'Active: version 2' })
  assert.deepEqual(overallState([key({ status: 'Destroyed' })]), { tone: 'danger', word: 'Destroyed' })
  assert.equal(overallState([key({ status: 'Retired' })]).tone, 'warning')
  assert.equal(outcomeTone('Ok'), 'success'); assert.equal(outcomeTone('Denied'), 'warning'); assert.equal(outcomeTone('Failed'), 'danger')
  assert.equal(outcomeWord('Denied'), 'Refused'); assert.match(providerName('Local'), /Local/); assert.equal(providerName('Aws'), 'AWS KMS')
})

test('an action that cannot be taken says why, in words', () => {
  const live = [key({ keyVersion: 1, status: 'Retired' }), key({ keyVersion: 2 })]
  for (const a of ['rotate', 'rewrap', 'sweep', 'shred'] as const) assert.equal(whyNot(a, live), null, a)
  for (const a of ['rotate', 'rewrap', 'sweep', 'shred'] as const) assert.match(whyNot(a, [])!, /no key yet/i, a)
  for (const a of ['rotate', 'rewrap', 'sweep', 'shred'] as const) assert.match(whyNot(a, [key({ status: 'Destroyed' })])!, /destroyed/i, a)
  assert.match(whyNot('sweep', [key({})])!, /already under it/)
  assert.equal(whyNot('rotate', [key({})]), null)
  assert.equal(activeKey(live)?.keyVersion, 2); assert.ok(isShredded([key({ status: 'Destroyed' })])); assert.ok(!isShredded([]))
})

test('a shred needs the slug typed back and a reason, and the dialog says which is missing', () => {
  assert.ok(slugMatches('ACME ', 'acme')); assert.ok(!slugMatches('', 'acme')); assert.ok(!slugMatches('acm', 'acme')); assert.ok(!slugMatches('default', 'acme'))
  assert.ok(reasonOk('Customer left')); assert.ok(!reasonOk('   ')); assert.ok(!reasonOk('x'.repeat(501)))
  assert.ok(!canShred('acme', 'acme', '')); assert.ok(!canShred('', 'acme', 'because')); assert.ok(canShred('acme', 'acme', 'because'))
  assert.match(shredHint('', 'acme', 'because'), /Type acme/)
  assert.match(shredHint('acme', 'acme', ''), /reason/)
  assert.match(shredHint('acme', 'acme', 'x'.repeat(501)), /at most 500/)
  assert.match(shredHint('acme', 'acme', 'ok'), /button is on/)
})

test('the dialogs state the consequences, and the sentences are words', () => {
  assert.ok(SHRED_CONSEQUENCES.some(c => /cannot be undone/i.test(c)) && SHRED_CONSEQUENCES.some(c => /unreadable/i.test(c)) && SHRED_CONSEQUENCES.some(c => /audit/i.test(c)))
  assert.ok(ROTATE_CONSEQUENCES.some(c => /retired/i.test(c)) && ROTATE_CONSEQUENCES.some(c => /Nothing stops/i.test(c)))
  assert.equal(rewrapSentence({ tenants: 1, keysRewrapped: 0, kekVersion: 1 }), 'Nothing needed re-wrapping.')
  assert.match(rewrapSentence({ tenants: 1, keysRewrapped: 2, kekVersion: 3 }), /^2 data keys were re-wrapped under key-encryption key version 3/)
  assert.equal(sweepSentence({ tenantId: 't', reencrypted: 0 }), 'Every secret is already under the active key.')
  assert.equal(sweepSentence({ tenantId: 't', reencrypted: 1 }), '1 secret was re-encrypted under the active key.')
})

test('Tenant secrets is in the sidebar for administrators only, and is a page of its own', () => {
  const items = (roles: string[]) => navFor(roles).flatMap(g => g.items.map(i => i.label))
  assert.ok(items(['RTE']).includes('Tenant secrets')); assert.ok(items(['ReleaseManager']).includes('Tenant secrets'))
  for (const r of ['GovernanceOfficer', 'Viewer']) assert.ok(!items([r]).includes('Tenant secrets'), r)
  assert.equal(pageName('tenant-secrets'), 'Tenant secrets'); assert.equal(pathOf('tenant-secrets'), '/tenant-secrets')
  assert.ok(isKnownPath('/tenant-secrets')); assert.equal(parsePath('/tenant-secrets').view, 'tenant-secrets')
  assert.ok(isAdminRole(['RTE'])); assert.ok(isAdminRole(['ReleaseManager'])); assert.ok(!isAdminRole(['GovernanceOfficer'])); assert.ok(!isAdminRole(['Viewer']))
})

test('the screen has no checkbox, no switch and no colour literal, and its API has no field for a key', () => {
  const dir = new URL('../src/tenantsecrets/', import.meta.url)
  const tsx = readFileSync(new URL('TenantSecrets.tsx', dir), 'utf8'), css = readFileSync(new URL('tenantSecrets.css', dir), 'utf8'), logic = readFileSync(new URL('tenantSecretsLogic.ts', dir), 'utf8')
  assert.ok(!/type=["']checkbox["']|role=["']switch["']/.test(tsx))
  assert.ok(!/#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(/.test(css + tsx))
  assert.ok(!/wrappedDataKey|dataKey|secretValue|plaintext/i.test(logic.replace(/\/\*\*[^*]*\*\//g, '').split('\n').filter(l => l.startsWith('export interface')).join('\n')))
})
