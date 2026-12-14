// REOS-205: tenant offboarding: the words for each state, the typed confirmation, the impact text a person reads before a deletion is recorded, sizes and checksums, refusals, and where the screen lives (admin only).
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { isKnownPath, parsePath } from '../src/route.ts'
import { canAdmin, navFor, pageName, pathOf } from '../src/shell/nav.ts'
import {
  cancelImpact, certificateFile, deletionImpact, exportState, formatBytes, holdState, isBusy, offboardingState, refusalOf, shortHash, stepState, typedMatches, validTenantId,
  type CertificateView, type ExportView, type OffboardingSummary, type OffboardingView,
} from '../src/offboarding/offboardingLogic.ts'

const off = (o: Partial<OffboardingView> = {}): OffboardingView => ({
  id: 'o1', status: 'Open', reason: null, region: 'eu', retentionDays: 30, backupWindowDays: 35, auditRetentionYears: 7, exportWaived: false, requestedAt: '2026-12-14T10:00:00Z', deletionRequestedAt: null, deleteNotBefore: null,
  deletedAt: null, backupsExpireAt: null, auditRetainUntil: null, auditPurgedAt: null, canceledAt: null, version: 1, checklist: [], canRequestDeletion: false, blockers: [], ...o,
})
const exp = (o: Partial<ExportView> = {}): ExportView => ({
  id: 'x1', offboardingId: 'o1', status: 'Done', region: 'eu', requestedAt: '2026-12-14T10:00:00Z', completedAt: '2026-12-14T10:05:00Z', expiresAt: '2027-01-13T10:05:00Z', fileName: 'acme.zip', archiveBytes: 2048, archiveSha256: 'a'.repeat(64),
  manifestSha256: 'b'.repeat(64), dataSha256: 'c'.repeat(64), tables: 90, rows: 120, files: 3, error: null, verifiedAt: '2026-12-14T10:05:00Z', verifyOutcome: 'ok', downloadable: true, version: 2, ...o,
})
const sum = (o: Partial<OffboardingSummary> = {}): OffboardingSummary => ({
  enabled: true, tenantId: 'tn-acme', tenantName: 'Acme', tenantSlug: 'acme', region: 'eu', settings: { retentionDays: 30, backupWindowDays: 35, exportDownloadDays: 30, auditRetentionYears: 7 }, current: off(), exports: [], holds: [], certificate: null,
  isDefaultTenant: false, now: '2026-12-14T10:00:00Z', ...o,
})

test('every state is a word with a tone, never colour alone', () => {
  assert.deepEqual(offboardingState('Open'), { word: 'In progress', tone: 'info' })
  assert.deepEqual(offboardingState('DeletionRequested'), { word: 'Deletion requested', tone: 'warning' })
  assert.deepEqual(offboardingState('Deleted'), { word: 'Deleted', tone: 'success' })
  assert.deepEqual(offboardingState('Canceled'), { word: 'Canceled', tone: 'neutral' })
  assert.equal(exportState({ status: 'Done', verifiedAt: '2026-12-14T10:05:00Z' }).word, 'Ready and checked')
  assert.equal(exportState({ status: 'Done', verifiedAt: null }).word, 'Ready')
  assert.deepEqual(exportState({ status: 'Failed', verifiedAt: null }), { word: 'Failed', tone: 'danger' })
  assert.equal(exportState({ status: 'Queued', verifiedAt: null }).word, 'Waiting')
  assert.equal(stepState('Pending').word, 'To do'); assert.equal(stepState('Blocked').tone, 'danger'); assert.equal(stepState('Done').tone, 'success')
  assert.equal(holdState({ status: 'Active', scope: 'All' }).word, 'Hold: deletion stopped'); assert.equal(holdState({ status: 'Active', scope: 'Audit' }).word, 'Hold: audit data kept'); assert.equal(holdState({ status: 'Released', scope: 'All' }).word, 'Released')
})

test('the screen refreshes while an export is waiting or running and not otherwise', () => {
  assert.equal(isBusy(null), false)
  assert.equal(isBusy(sum({ exports: [exp({ status: 'Running', verifiedAt: null })] })), true)
  assert.equal(isBusy(sum({ exports: [exp({ status: 'Queued' })] })), true)
  assert.equal(isBusy(sum({ exports: [exp()] })), false)
})

test('the typed confirmation is the short name, any case, spaces at the ends ignored, and nothing else', () => {
  assert.equal(typedMatches('acme', 'acme'), true); assert.equal(typedMatches('  ACME ', 'acme'), true)
  assert.equal(typedMatches('', 'acme'), false); assert.equal(typedMatches('acme inc', 'acme'), false); assert.equal(typedMatches('delete', 'acme'), false)
})

test('the deletion impact names what goes, when, what stays, and that it can be cancelled', () => {
  const t = deletionImpact(sum(), false)
  assert.match(t, /permanently deleted after 30 days, and only then/); assert.match(t, /cancel the offboarding and nothing is lost/); assert.match(t, /Audit records are kept for 7 years/); assert.match(t, /backups age out within 35 days/); assert.match(t, /legal hold/)
  assert.doesNotMatch(t, /no copy of your data/)
  assert.match(deletionImpact(sum(), true), /no copy of your data/)
  assert.match(deletionImpact(sum({ current: off({ retentionDays: 1 }) }), false), /after 1 day,/)
  assert.match(deletionImpact(sum({ current: off({ retentionDays: 0 }) }), false), /as soon as the server next looks/)
  assert.match(cancelImpact(off({ status: 'DeletionRequested' })), /withdrawn and nothing is deleted/)
})

test('sizes, checksums and tenant ids read plainly', () => {
  assert.equal(formatBytes(null), '—'); assert.equal(formatBytes(900), '900 bytes'); assert.equal(formatBytes(2048), '2.0 KB'); assert.equal(formatBytes(5 * 1024 * 1024), '5.0 MB'); assert.equal(formatBytes(300 * 1024 * 1024), '300 MB')
  assert.equal(shortHash(null), '—'); assert.equal(shortHash('a'.repeat(64)), 'aaaaaaaaaaaa…')
  assert.equal(validTenantId('tn-acme'), true); assert.equal(validTenantId(' acme '), true); assert.equal(validTenantId('../x'), false); assert.equal(validTenantId('Acme'), false); assert.equal(validTenantId(''), false)
})

test('refusals keep the server’s words and the items to act on', () => {
  const r = refusalOf({ guard: 'OffboardingChecklist', message: 'The checklist is not finished', items: ['Confirm: Billing is settled', 7] })
  assert.equal(r.title, 'The checklist is not finished'); assert.deepEqual(r.items, ['Confirm: Billing is settled'])
  assert.equal(refusalOf({ guard: 'OffboardingConfirmation', message: 'Type acme' }).title, 'The name does not match')
  assert.equal(refusalOf({ guard: 'OffboardingDisabled' }).title, 'Tenant offboarding is switched off on this installation')
  assert.equal(refusalOf({ guard: 'Other', message: 'No.' }).message, 'No.'); assert.equal(refusalOf(null).title, 'That was refused')
})

test('the certificate downloads exactly as issued, named for the organisation', () => {
  const c = { id: 'k1', tenantSlug: 'acme', tenantName: 'Acme', contentSha256: 'd'.repeat(64) } as CertificateView
  const f = certificateFile(c); assert.equal(f.name, 'deletion-certificate-acme.json'); assert.deepEqual(JSON.parse(f.text), c)
})

test('the page is an admin page: its address is known, it is in the menu for administrators only', () => {
  assert.equal(isKnownPath('/offboarding'), true); assert.equal(parsePath('/offboarding').view, 'offboarding'); assert.equal(pathOf('offboarding'), '/offboarding'); assert.equal(pageName('offboarding'), 'Offboarding')
  const labels = (roles: string[]) => navFor(roles).flatMap(g => g.items.map(i => i.label))
  assert.ok(labels(['RTE']).includes('Offboarding')); assert.ok(labels(['ReleaseManager']).includes('Offboarding'))
  assert.ok(!labels(['Viewer']).includes('Offboarding')); assert.ok(!labels(['GovernanceOfficer']).includes('Offboarding'))
  assert.equal(canAdmin(['Viewer']), false)
})
