import { useCallback, useEffect, useState } from 'react'
import { ApiError, getStream, type StreamRow } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, PropertyList, StatusChip, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './github.css'
import { buildManifest, clearKey, getAppManifest, getGitHub, getManifests, getTags, linkRepository, refreshInstallation, registerInstallation, removeInstallation, saveKey, syncRepository, unlinkRepository } from './githubApi.ts'
import {
  KEY_NOTE, MANIFEST_NOTE, READ_ONLY_WORDS, activeInstallations, buildBlocked, buildImpact, installationState, linkable, manifestSummary, permissionWords, registerImpact, removeInstallationImpact, removeKeyImpact, repositoryState,
  shortSha, syncImpact, tagOptions, type GhAppManifest, type GhInstallation, type GhManifest, type GhManifestItem, type GhRepository, type GhState, type GhTag,
} from './githubLogic.ts'

/**
 * GitHub (REOS-170, D61), a tab of Integrations. RTE and Release Manager only (the API's Admin policy). The App is read-only, and the screen says so before anything else: it asks for read permissions, never writes to a repository, and an
 * installation that holds a write permission is refused. Store the App's key (write-only), register an installation, link repositories, read their tags and releases, and build a release's manifest: the pull requests merged between two tags.
 * Every action that reaches GitHub or removes something asks first; a status is a word beside the dot; no checkbox or switch. The App's webhook is an ordinary GitHub receiver (Webhooks > Inbound).
 */
const WHO = 'Release Train Engineers and Release Managers'
type Confirm =
  | { kind: 'register'; id: number } | { kind: 'removeInstallation'; row: GhInstallation } | { kind: 'sync'; row: GhRepository } | { kind: 'unlink'; row: GhRepository }
  | { kind: 'build' } | { kind: 'removeKey' } | null

export function GitHubApp() {
  const [state, setState] = useState<GhState | null>(null)
  const [releases, setReleases] = useState<StreamRow[]>([])
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [appId, setAppId] = useState('')
  const [pem, setPem] = useState('')
  const [instId, setInstId] = useState('')
  const [linkInst, setLinkInst] = useState('')
  const [linkName, setLinkName] = useState('')
  const [appManifest, setAppManifest] = useState<GhAppManifest | null>(null)
  const [releaseId, setReleaseId] = useState('')
  const [repoId, setRepoId] = useState('')
  const [tags, setTags] = useState<GhTag[]>([])
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [manifestsOf, setManifestsOf] = useState<{ release: string; rows: GhManifest[] } | null>(null)
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null

  const load = useCallback(() => getGitHub().then(s => { setState(s); setError(null) })
    .catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the GitHub integration.')) }), [])
  useEffect(() => { void load() }, [load])
  useEffect(() => { getStream().then(setReleases).catch(() => setReleases([])) }, [])
  useEffect(() => { if (releaseId !== '') void getManifests(releaseId).then(rows => setManifestsOf({ release: releaseId, rows })).catch(() => setManifestsOf({ release: releaseId, rows: [] })) }, [releaseId])
  const syncedAt = state?.repositories.find(r => r.id === repoId)?.lastSyncedAt ?? null
  useEffect(() => { if (repoId !== '') void getTags(repoId).then(setTags).catch(() => setTags([])) }, [repoId, syncedAt])

  const fail = (e: unknown) => { setProblem(isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e)); if (isConflict(e)) void load() }
  const act = (label: string, fn: () => Promise<unknown>, done: string) => run(label, async () => {
    setProblem(null)
    try { await fn(); announce(done); await load(); setConfirm(null) } catch (e) { fail(e); setConfirm(null) }
  })

  if (denied) return <NoPermissionState what="manage the GitHub integration" who={WHO} />
  if (error) return <ErrorState what="The GitHub integration" message={error} onRetry={() => void load()} />
  if (!state) return <LoadingState what="the GitHub integration" />

  const active = activeInstallations(state)
  const repos = linkable(state)
  const lastRead = state.repositories.map(r => r.lastSyncedAt).filter((x): x is string => x !== null).sort().at(-1) ?? null
  const blocked = buildBlocked({ releaseId, repositoryId: repoId, from, to, tags: tags.length })
  const manifests = manifestsOf && manifestsOf.release === releaseId ? manifestsOf.rows : null
  const releaseTitle = releases.find(r => r.id === releaseId)?.title ?? releaseId
  const repoName = state.repositories.find(r => r.id === repoId)?.fullName ?? ''

  const saveTheKey = () => {
    const n = Number(appId)
    if (!Number.isInteger(n) || n <= 0) { setProblem('Enter the App id shown on the App’s settings page on GitHub.'); return }
    void act('Storing the key', async () => { await saveKey(n, pem); setPem(''); setAppId('') }, 'The GitHub App key is stored.')
  }

  const instColumns: Column<GhInstallation>[] = [
    { key: 'account', header: 'Account', cell: i => <TwoLine primary={i.accountLogin} secondary={<span className="mg-mono">installation {i.installationId}</span>} /> },
    { key: 'state', header: 'Status', cell: i => { const s = installationState(i); return <><StatusChip tone={s.tone}>{s.word}</StatusChip> <span className="os-muted">{s.detail}</span></> } },
    { key: 'perm', header: 'Permissions', cell: i => <span className="mg-mono">{permissionWords(i.permissions)}</span> },
    { key: 'read', header: 'Last read', cell: i => i.lastSyncedAt ? <Time at={i.lastSyncedAt} /> : <span className="os-muted">Never</span> },
    { key: 'act', header: 'Actions', cell: i => (
      <div className="gh-actions">
        <Button disabled={busy} onClick={() => void act('Refreshing', () => refreshInstallation(i.id), `Installation ${i.accountLogin} refreshed.`)}>Refresh</Button>
        <Button disabled={busy} onClick={() => setConfirm({ kind: 'removeInstallation', row: i })}>Remove</Button>
      </div>) },
  ]
  const repoColumns: Column<GhRepository>[] = [
    { key: 'name', header: 'Repository', cell: r => <span className="mg-mono">{r.fullName}</span> },
    { key: 'state', header: 'Status', cell: r => { const s = repositoryState(r); return <><StatusChip tone={s.tone}>{s.word}</StatusChip> <span className="os-muted">{s.detail}</span></> } },
    { key: 'counts', header: 'Read so far', cell: r => `${r.tags} tag${r.tags === 1 ? '' : 's'}, ${r.pullRequests} merged pull request${r.pullRequests === 1 ? '' : 's'}` },
    { key: 'read', header: 'Last read', cell: r => r.lastSyncedAt ? <Time at={r.lastSyncedAt} /> : <span className="os-muted">Never</span> },
    { key: 'act', header: 'Actions', cell: r => r.status === 'Active' ? (
      <div className="gh-actions">
        <Button disabled={busy} onClick={() => setConfirm({ kind: 'sync', row: r })}>Read tags and releases</Button>
        <Button disabled={busy} onClick={() => setConfirm({ kind: 'unlink', row: r })}>Unlink</Button>
      </div>) : null },
  ]
  const itemColumns: Column<GhManifestItem>[] = [
    { key: 'n', header: 'Pull request', cell: i => <span className="mg-mono">#{i.number}</span> },
    { key: 't', header: 'Title', cell: i => i.title },
    { key: 'a', header: 'Author', cell: i => i.author ?? '—' },
    { key: 'm', header: 'Merged', cell: i => <Time at={i.mergedAt} /> },
    { key: 'c', header: 'Merge commit', cell: i => <span className="mg-mono">{shortSha(i.mergeCommitSha)}</span> },
  ]

  return (
    <div className="mg-stack">
      <Notice tone="info" title="Read-only">{READ_ONLY_WORDS}</Notice>
      {problem && <Problem message={problem} />}
      <div className="gh-metrics">
        <MetricCard label="App key" value={state.keyStored ? 'Stored' : 'Not stored'} detail={state.keyStored ? 'An encrypted file on this host' : 'Store the App’s key to begin'} tone={state.keyStored ? 'success' : 'neutral'} />
        <MetricCard label="Installations" value={active.length} detail={state.installations.length > active.length ? `${state.installations.length - active.length} not active` : 'All active'} tone="neutral" />
        <MetricCard label="Linked repositories" value={repos.length} detail="Only these are read, and only their events are recorded" tone="neutral" />
        <MetricCard label="Last read" value={lastRead ? <Time at={lastRead} /> : 'Never'} detail="Tags and releases from GitHub" tone="neutral" />
      </div>

      <Panel title="The App" subtitle="Create the App on GitHub from the manifest below, then store its id and private key here.">
        <div className="mg-stack">
          <div className="gh-form">
            <Field label="App id" hint="Shown on the App’s settings page on GitHub"><TextInput inputMode="numeric" autoComplete="off" value={appId} onChange={e => setAppId(e.target.value)} /></Field>
            <div className="wide">
              <Field label="Private key" hint={KEY_NOTE}>
                <textarea className="mg-input gh-key" autoComplete="off" spellCheck={false} placeholder="-----BEGIN RSA PRIVATE KEY-----" value={pem} onChange={e => setPem(e.target.value)} />
              </Field>
            </div>
          </div>
          <div className="gh-actions">
            <Button variant="primary" disabled={busy || appId.trim() === '' || pem.trim() === ''} onClick={saveTheKey}>{state.keyStored ? 'Replace the key' : 'Store the key'}</Button>
            {state.keyStored && <Button disabled={busy} onClick={() => setConfirm({ kind: 'removeKey' })}>Remove the key</Button>}
            <Button disabled={busy} onClick={() => void getAppManifest().then(setAppManifest).catch(fail)}>Show the App manifest</Button>
          </div>
          {appManifest && (
            <>
              <PropertyList items={[
                { label: 'Permissions requested', value: <span className="mg-mono">{permissionWords(appManifest.permissions)}</span> },
                { label: 'Write permissions', value: 'None' },
                { label: 'Events', value: <span className="mg-mono">{appManifest.events.join(', ')}</span> },
              ]} />
              <p className="mg-note">Paste this into GitHub’s “Register a GitHub App from a manifest” flow, and replace the receiver address with the address of a GitHub receiver you made under Webhooks.</p>
              <pre className="gh-json" tabIndex={0} aria-label="GitHub App manifest">{appManifest.manifestJson}</pre>
            </>
          )}
        </div>
      </Panel>

      <Panel title="Installations" subtitle="Where the App is installed. An installation is recorded only if every permission it holds is read.">
        <div className="mg-stack">
          <div className="gh-inline">
            <Field label="Installation id" hint="The number at the end of the installation’s settings address on GitHub"><TextInput inputMode="numeric" autoComplete="off" value={instId} onChange={e => setInstId(e.target.value)} /></Field>
            {state.keyStored
              ? <Button disabled={busy || !/^\d+$/.test(instId.trim())} onClick={() => setConfirm({ kind: 'register', id: Number(instId.trim()) })}>Register installation</Button>
              : <DisabledAction reason="Store the App’s key first.">Register installation</DisabledAction>}
          </div>
          {state.installations.length === 0
            ? <EmptyState title="No installation yet">Install the App on your GitHub organisation or account, then register the installation here.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="GitHub installations" columns={instColumns} rows={state.installations} rowKey={i => i.id} empty="None." /></div>}
        </div>
      </Panel>

      <Panel title="Repositories" subtitle="Link the repositories whose pull requests and tags make up a release. Events for any other repository are ignored.">
        <div className="mg-stack">
          <div className="gh-inline">
            <Field label="Installation"><SelectInput value={linkInst} onChange={e => setLinkInst(e.target.value)} options={[{ value: '', label: 'Choose an installation' }, ...active.map(i => ({ value: i.id, label: i.accountLogin }))]} /></Field>
            <Field label="Repository" hint="owner/name, for example acme/shop"><TextInput autoComplete="off" value={linkName} onChange={e => setLinkName(e.target.value)} /></Field>
            <Button disabled={busy || linkInst === '' || linkName.trim() === ''} onClick={() => void act('Linking', async () => { await linkRepository(linkInst, linkName.trim()); setLinkName('') }, 'Repository linked.')}>Link repository</Button>
          </div>
          {repos.length === 0
            ? <EmptyState title="No repository linked">Register an installation, then link a repository to read its tags and releases.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Linked repositories" columns={repoColumns} rows={repos} rowKey={r => r.id} empty="None." /></div>}
        </div>
      </Panel>

      <Panel title="Release manifest" subtitle={MANIFEST_NOTE}>
        <div className="mg-stack">
          <div className="gh-form">
            <Field label="Release"><SelectInput value={releaseId} onChange={e => setReleaseId(e.target.value)} options={[{ value: '', label: 'Choose a release' }, ...releases.map(r => ({ value: r.id, label: r.title }))]} /></Field>
            <Field label="Repository"><SelectInput value={repoId} onChange={e => { setRepoId(e.target.value); setFrom(''); setTo(''); setTags([]) }} options={[{ value: '', label: 'Choose a repository' }, ...repos.map(r => ({ value: r.id, label: r.fullName }))]} /></Field>
            <Field label="From tag" hint="Excluded: the previous release"><SelectInput value={from} onChange={e => setFrom(e.target.value)} options={[{ value: '', label: 'Choose a tag' }, ...tagOptions(tags)]} /></Field>
            <Field label="To tag" hint="Included: this release"><SelectInput value={to} onChange={e => setTo(e.target.value)} options={[{ value: '', label: 'Choose a tag' }, ...tagOptions(tags)]} /></Field>
          </div>
          <div className="gh-actions">
            {blocked ? <DisabledAction reason={blocked}>Build manifest</DisabledAction> : <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'build' })}>Build manifest</Button>}
          </div>
          {releaseId !== '' && manifests !== null && (manifests.length === 0
            ? <EmptyState title="No manifest for this release yet">Build one above; it will be in the release’s next evidence pack.</EmptyState>
            : manifests.map(m => (
              <div key={m.id} className="mg-stack">
                <h3 className="mg-subhead">{m.repository}: {manifestSummary(m)}</h3>
                <PropertyList items={[
                  { label: 'Built', value: <Time at={m.builtAt} /> }, { label: 'Built by', value: m.builtBy },
                  { label: 'From', value: <span className="gh-hash">{m.fromTag} ({m.fromSha})</span> }, { label: 'To', value: <span className="gh-hash">{m.toTag} ({m.toSha})</span> },
                ]} />
                {m.items.length === 0 ? <EmptyState title="No pull request merged between these tags">The manifest is empty.</EmptyState>
                  : <div className="mg-tablewrap"><DataTable caption={`Pull requests merged between ${m.fromTag} and ${m.toTag}`} columns={itemColumns} rows={m.items} rowKey={i => String(i.number)} empty="None." /></div>}
              </div>)))}
        </div>
      </Panel>

      <ConfirmDialog open={confirm?.kind === 'register'} title="Register this installation?" confirmLabel="Register" pendingLabel="Registering…" pending={busy}
        onConfirm={() => confirm?.kind === 'register' && void act('Registering', async () => { await registerInstallation(confirm.id); setInstId('') }, 'Installation registered.')} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'register' && registerImpact(String(confirm.id))}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'removeInstallation'} title={confirm?.kind === 'removeInstallation' ? `Remove ${confirm.row.accountLogin}?` : ''} confirmLabel="Remove installation" pendingLabel="Removing…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'removeInstallation' && void act('Removing', () => removeInstallation(confirm.row.id, confirm.row.version), 'Installation removed.')} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'removeInstallation' && removeInstallationImpact(confirm.row.accountLogin, state.repositories.filter(r => r.installationRowId === confirm.row.id && r.status === 'Active').length)}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'sync'} title={confirm?.kind === 'sync' ? `Read ${confirm.row.fullName} from GitHub?` : ''} confirmLabel="Read from GitHub" pendingLabel="Reading…" pending={busy}
        onConfirm={() => confirm?.kind === 'sync' && void act('Reading', () => syncRepository(confirm.row.id), 'Tags and releases read.')} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'sync' && syncImpact(confirm.row.fullName)}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'unlink'} title={confirm?.kind === 'unlink' ? `Unlink ${confirm.row.fullName}?` : ''} confirmLabel="Unlink" pendingLabel="Unlinking…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'unlink' && void act('Unlinking', () => unlinkRepository(confirm.row.id, confirm.row.version), 'Repository unlinked.')} onCancel={() => setConfirm(null)}>
        Events for it are ignored from now on. What was read and every manifest built from it is kept. Nothing is changed on GitHub.
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'build'} title="Build the manifest?" confirmLabel="Build manifest" pendingLabel="Building…" pending={busy}
        onConfirm={() => void act('Building', async () => { await buildManifest(releaseId, repoId, from, to); setManifestsOf({ release: releaseId, rows: await getManifests(releaseId) }) }, 'Manifest built.')} onCancel={() => setConfirm(null)}>
        {buildImpact(releaseTitle, repoName, from, to)}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'removeKey'} title="Remove the App’s key?" confirmLabel="Remove the key" pendingLabel="Removing…" destructive pending={busy}
        onConfirm={() => void act('Removing the key', () => clearKey(), 'The GitHub App key was removed.')} onCancel={() => setConfirm(null)}>{removeKeyImpact}</ConfirmDialog>
    </div>
  )
}
