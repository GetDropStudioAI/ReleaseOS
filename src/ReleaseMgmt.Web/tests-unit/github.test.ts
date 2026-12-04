import { test } from 'node:test'
import assert from 'node:assert/strict'
import { TABS } from '../src/integrations/integrationsLogic.ts'
import {
  activeInstallations, buildBlocked, buildImpact, installationState, linkable, manifestSummary, permissionWords, READ_ONLY_WORDS, registerImpact, removeInstallationImpact, repositoryState, shortSha, syncImpact, tagOptions,
  type GhInstallation, type GhRepository, type GhState,
} from '../src/github/githubLogic.ts'

const inst = (o: Partial<GhInstallation> = {}): GhInstallation => ({ id: 'i1', installationId: 1001, appId: 55, accountLogin: 'acme', status: 'Active', permissions: { metadata: 'read', pull_requests: 'read' }, readOnly: true, lastSyncedAt: null, version: 1, ...o })
const repo = (o: Partial<GhRepository> = {}): GhRepository => ({ id: 'r1', installationRowId: 'i1', fullName: 'acme/shop', status: 'Active', lastSyncedAt: null, tags: 0, pullRequests: 0, version: 1, ...o })

test('the GitHub tab sits before the developer docs and after the digest', () => {
  const ids = TABS.map(t => t.id)
  assert.ok(ids.indexOf('github') > ids.indexOf('digest'))   // after the digest (scheduled reports and ServiceNow sit between)
  assert.equal(ids.at(-1), 'docs')
  assert.equal(TABS.find(t => t.id === 'github')?.label, 'GitHub')
})

test('the screen says the App is read-only in words', () => {
  assert.match(READ_ONLY_WORDS, /read permissions only/)
  assert.match(READ_ONLY_WORDS, /never writes/)
  assert.match(READ_ONLY_WORDS, /write or admin permission is refused/)
})

test('permissions are listed in a fixed order, as GitHub spells them', () => {
  assert.equal(permissionWords({ pull_requests: 'read', contents: 'read', metadata: 'read' }), 'contents: read, metadata: read, pull_requests: read')
  assert.equal(permissionWords({}), 'none')
})

test('an installation state is a word, a tone and a reason; only an active read-only one is in use', () => {
  assert.deepEqual(installationState(inst()), { word: 'Active', tone: 'success', detail: 'Read-only, in use' })
  assert.equal(installationState(inst({ status: 'Suspended' })).word, 'Suspended')
  assert.equal(installationState(inst({ status: 'Suspended' })).tone, 'warning')
  assert.equal(installationState(inst({ status: 'Removed' })).word, 'Removed')
  const bad = installationState(inst({ readOnly: false }))
  assert.equal(bad.word, 'Not read-only')
  assert.equal(bad.tone, 'danger')
})

test('a repository says whether its tags were read', () => {
  assert.equal(repositoryState(repo()).word, 'Not read yet')
  assert.equal(repositoryState(repo({ lastSyncedAt: '2026-12-03T12:00:00Z' })).word, 'Linked')
  assert.equal(repositoryState(repo({ status: 'Unlinked' })).word, 'Unlinked')
})

test('only active installations and linked repositories are offered', () => {
  const s: GhState = { keyStored: true, installations: [inst(), inst({ id: 'i2', status: 'Suspended' })], repositories: [repo(), repo({ id: 'r2', status: 'Unlinked' })] }
  assert.deepEqual(activeInstallations(s).map(i => i.id), ['i1'])
  assert.deepEqual(linkable(s).map(r => r.id), ['r1'])
})

test('Build manifest says why it is not offered, in the order a person fixes it', () => {
  const ok = { releaseId: 't1', repositoryId: 'r1', from: 'v1.0.0', to: 'v1.1.0', tags: 3 }
  assert.equal(buildBlocked(ok), null)
  assert.match(buildBlocked({ ...ok, releaseId: '' })!, /release/)
  assert.match(buildBlocked({ ...ok, repositoryId: '' })!, /repository/)
  assert.match(buildBlocked({ ...ok, tags: 1 })!, /tags first/)
  assert.match(buildBlocked({ ...ok, from: '' })!, /both tags/)
  assert.match(buildBlocked({ ...ok, to: 'v1.0.0' })!, /different/)
})

test('a manifest is summarised with its counts and its tags', () => {
  assert.equal(manifestSummary({ pullRequestCount: 3, commitCount: 4, fromTag: 'v1.0.0', toTag: 'v1.1.0' }), '3 merged pull requests in 4 commits between v1.0.0 and v1.1.0')
  assert.equal(manifestSummary({ pullRequestCount: 1, commitCount: 1, fromTag: 'a', toTag: 'b' }), '1 merged pull request in 1 commit between a and b')
  assert.equal(shortSha('0123456789abcdef0123'), '0123456789ab')
})

test('tags show their release name when GitHub has one', () => {
  assert.deepEqual(tagOptions([{ name: 'v1.1.0', sha: 'a', commitAt: null, releaseName: 'Shop 1.1', releasePublishedAt: null, prerelease: false }, { name: 'v1.0.0', sha: 'b', commitAt: null, releaseName: null, releasePublishedAt: null, prerelease: false }]),
    [{ value: 'v1.1.0', label: 'v1.1.0 (release Shop 1.1)' }, { value: 'v1.0.0', label: 'v1.0.0' }])
})

test('every confirmation says what changes and that nothing is changed on GitHub', () => {
  for (const t of [registerImpact('1001'), syncImpact('acme/shop'), buildImpact('R26.12', 'acme/shop', 'v1', 'v2'), removeInstallationImpact('acme', 2)]) assert.match(t, /Nothing is changed on GitHub/)
  assert.match(removeInstallationImpact('acme', 0), /No repository is linked/)
  assert.match(removeInstallationImpact('acme', 1), /1 linked repository is unlinked/)
  assert.match(removeInstallationImpact('acme', 2), /2 linked repositories are unlinked/)
  assert.match(buildImpact('R26.12', 'acme/shop', 'v1', 'v2'), /next evidence pack/)
})
