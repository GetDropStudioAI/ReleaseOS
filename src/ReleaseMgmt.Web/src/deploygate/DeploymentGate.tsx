import { useCallback, useEffect, useState } from 'react'
import { ApiError } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, PropertyList, StatusChip, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './deploygate.css'
import { addRule, checkNow, disableGate, enableGate, getGate, removeRule, revokeGate, saveCredentials } from './deploygateApi.ts'
import {
  HOW_IT_FINDS_THE_RELEASE, KEY_NOTE, LINK_MISSING, OPT_IN_NOTE, READ_ONLY_NOTE, SETUP_STEPS, addRuleImpact, answerState, appState, checkImpact, decisionCounts, decisionState, disableImpact, enableImpact, removeRuleImpact,
  replaceImpact, revokeImpact, ruleBlocked, subjectOf, type ProtectionDecision, type ProtectionRule, type ProtectionState,
} from './deploygateLogic.ts'

/**
 * Deployment gate (REOS-171), a tab of Integrations that exists only while the workspace's deployment-gate module is on. RTE and Release Manager only (the API's Admin policy). ReleaseOS becomes an approval gate for a GitHub environment:
 * connect the protection App (write-only credentials), turn it on, add a rule per repository and environment, and read what was decided and why. The gate is read-only on gates (the note says so), opt-in at every step, and every
 * action that changes what GitHub is told asks first. A state is a word beside the dot; no checkbox or switch; times are UTC with the person's own time beside them (D44).
 */
const WHO = 'Release Train Engineers and Release Managers'

type Confirm = { kind: 'enable' } | { kind: 'disable' } | { kind: 'revoke' } | { kind: 'replace' } | { kind: 'addRule' } | { kind: 'check' } | { kind: 'removeRule'; row: ProtectionRule } | null

export function DeploymentGate() {
  const [state, setState] = useState<ProtectionState | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [appId, setAppId] = useState('')
  const [key, setKey] = useState('')
  const [secret, setSecret] = useState('')
  const [replacing, setReplacing] = useState(false)
  const [repo, setRepo] = useState('')
  const [env, setEnv] = useState('')
  const [gate, setGate] = useState('')
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null

  const load = useCallback(() => getGate().then(s => { setState(s); setError(null) })
    .catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the deployment gate.')) }), [])
  useEffect(() => { void load() }, [load])

  const fail = (e: unknown) => { setProblem(isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e)); if (isConflict(e)) void load() }
  const act = (label: string, fn: () => Promise<unknown>, done: string) => run(label, async () => {
    setProblem(null)
    try { await fn(); announce(done); await load() } catch (e) { fail(e) }
    setConfirm(null)
  })

  if (denied) return <NoPermissionState what="manage the deployment gate" who={WHO} />
  if (error) return <ErrorState what="The deployment gate" message={error} onRetry={() => void load()} />
  if (!state) return <LoadingState what="the deployment gate" />

  const a = state.app
  const word = a ? appState(a) : null
  const counts = decisionCounts(state.decisions)
  const credsReady = appId.trim() !== '' && Number.isFinite(Number(appId)) && key.trim() !== '' && secret.trim() !== ''
  const showForm = a === null || (a.status !== 'Revoked' && !a.credentialsStored)
  const blocked = ruleBlocked({ repositoryId: repo, environment: env, gate, rules: state.rules })
  const repoName = state.repositories.find(r => r.id === repo)?.fullName ?? ''

  const saveCreds = () => act('Storing the credentials', async () => { await saveCredentials(Number(appId), key.trim(), secret.trim()); setAppId(''); setKey(''); setSecret(''); setReplacing(false) },
    a ? 'The GitHub App credentials were replaced.' : 'The GitHub App is connected, and turned off until you turn it on.')

  const ruleColumns: Column<ProtectionRule>[] = [
    { key: 'repo', header: 'Repository', cell: r => <span className="mg-mono">{r.repository}</span> },
    { key: 'env', header: 'Environment', cell: r => r.environmentName },
    { key: 'gate', header: 'Waits for gate', cell: r => r.gateName },
    { key: 'at', header: 'Added', cell: r => <Time at={r.createdAt} /> },
    { key: 'act', header: 'Actions', cell: r => <Button disabled={busy} onClick={() => setConfirm({ kind: 'removeRule', row: r })}>Remove rule</Button> },
  ]
  const decisionColumns: Column<ProtectionDecision>[] = [
    { key: 'what', header: 'Deployment', cell: d => <TwoLine primary={<><span className="mg-mono">{d.repository}</span> to {d.environmentName}</>} secondary={<span className="mg-mono">{subjectOf(d)}</span>} /> },
    { key: 'rel', header: 'Release and gate', cell: d => d.releaseTitle ? <TwoLine primary={d.releaseTitle} secondary={<>{d.gateName ?? '—'}{d.gateStatusSeen ? `: ${d.gateStatusSeen}` : ''}</>} /> : <span className="os-muted">No release found</span> },
    { key: 'state', header: 'Decision', cell: d => { const s = decisionState(d); return <StatusChip tone={s.tone}>{s.word}</StatusChip> } },
    { key: 'why', header: 'Why', cell: d => <span className="dg-small">{d.reason}</span> },
    { key: 'answer', header: 'GitHub', cell: d => { const s = answerState(d); return <TwoLine primary={<StatusChip tone={s.tone}>{s.word}</StatusChip>} secondary={<span className="dg-small">{s.detail}</span>} /> } },
    { key: 'at', header: 'Received', cell: d => <Time at={d.receivedAt} /> },
  ]

  return (
    <div className="mg-stack">
      <Notice tone="info" title="Opt-in, and read-only on gates">{OPT_IN_NOTE} {READ_ONLY_NOTE}</Notice>
      <Notice tone="warning" title="Known limits of GitHub’s feature">
        <ul className="dg-limits" aria-label="Known limits">{state.limits.map(l => <li key={l}>{l}</li>)}</ul>
      </Notice>
      {!state.linkConfigured && <Notice tone="warning" title="Comments cannot link back yet">{LINK_MISSING}</Notice>}
      {problem && <Problem message={problem} />}

      {a && word && (
        <div className="dg-metrics">
          <MetricCard label="Connection" value={word.word} detail={word.detail} tone={word.tone === 'danger' ? 'danger' : word.tone === 'success' ? 'success' : word.tone === 'warning' ? 'warning' : 'neutral'} />
          <MetricCard label="Held now" value={counts.held} detail={counts.held > 0 ? 'Waiting for a gate to be Certified' : 'Nothing is waiting'} tone={counts.held > 0 ? 'warning' : 'neutral'} />
          <MetricCard label="Approved" value={counts.approved} detail="Gate was Certified" tone="neutral" />
          <MetricCard label="Rejected" value={counts.rejected} detail="Gate Failed, or no release or rule" tone="neutral" />
          <MetricCard label="Not delivered" value={counts.undelivered} detail={counts.undelivered > 0 ? 'GitHub has not taken the answer' : 'Every answer was taken'} tone={counts.undelivered > 0 ? 'danger' : 'neutral'} />
        </div>
      )}

      <Panel title={a ? 'Connection' : 'Connect a GitHub App'} subtitle={a ? 'Turn the gate on or off, replace the credentials, or end the connection.' : 'ReleaseOS uses a GitHub App that you create for your organisation. Its credentials stay on this host.'}>
        <div className="mg-stack">
          {a && <PropertyList items={[
            { label: 'Status', value: word ? <><StatusChip tone={word.tone}>{word.word}</StatusChip> <span className="os-muted">{word.detail}</span></> : '' },
            { label: 'GitHub App id', value: <span className="mg-mono">{a.appId}</span> },
            { label: 'Credentials', value: a.credentialsStored ? <>Stored (version {a.credentialVersion}){a.credentialsSetAt && <>, set <Time at={a.credentialsSetAt} /></>}</> : 'Not stored' },
            { label: 'Last request from GitHub', value: a.lastReceivedAt ? <Time at={a.lastReceivedAt} /> : <span className="os-muted">None yet</span> },
            { label: 'Last decision', value: a.lastDecidedAt ? <Time at={a.lastDecidedAt} /> : <span className="os-muted">None yet</span> },
          ]} />}
          {(showForm || replacing) && (
            <>
              <ol className="int-steps" aria-label="Setup steps">{SETUP_STEPS.map(s => <li key={s}>{s}</li>)}</ol>
              <div className="dg-form">
                <Field label="GitHub App id" hint="On the App’s settings page"><TextInput inputMode="numeric" autoComplete="off" value={appId} onChange={e => setAppId(e.target.value)} /></Field>
                <Field label="Webhook secret" hint="The one you gave the App (16 characters or more)"><TextInput type="password" autoComplete="off" spellCheck={false} value={secret} onChange={e => setSecret(e.target.value)} /></Field>
                <div className="wide"><Field label="Private key" hint="The whole .pem file"><textarea className="mg-input dg-key" autoComplete="off" spellCheck={false} value={key} onChange={e => setKey(e.target.value)} /></Field></div>
              </div>
              <p className="mg-note">{KEY_NOTE}</p>
            </>
          )}
          <div className="dg-actions">
            {showForm && <Button variant="primary" disabled={busy || !credsReady} onClick={saveCreds}>Connect and check with GitHub</Button>}
            {a && a.status === 'Disabled' && a.credentialsStored && <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'enable' })}>Turn the gate on</Button>}
            {a && a.status === 'Active' && <Button disabled={busy} onClick={() => setConfirm({ kind: 'disable' })}>Turn the gate off</Button>}
            {a && a.status !== 'Revoked' && a.credentialsStored && !replacing && <Button disabled={busy} onClick={() => setReplacing(true)}>Replace the credentials</Button>}
            {a && replacing && <Button variant="primary" disabled={busy || !credsReady} onClick={() => setConfirm({ kind: 'replace' })}>Replace the credentials</Button>}
            {a && replacing && <Button disabled={busy} onClick={() => { setReplacing(false); setAppId(''); setKey(''); setSecret('') }}>Cancel</Button>}
            {a && a.status !== 'Revoked' && !replacing && <Button disabled={busy} onClick={() => setConfirm({ kind: 'revoke' })}>Revoke the connection</Button>}
          </div>
        </div>
      </Panel>

      {a && state.requestUrl && a.status !== 'Revoked' && (
        <Panel title="In the GitHub App" subtitle="Paste this address into the App’s webhook setting. GitHub signs every delivery with the webhook secret.">
          <div className="mg-stack">
            <PropertyList items={[
              { label: 'Permissions', value: <span className="mg-mono">{Object.entries(state.permissions).map(([k, v]) => `${k}: ${v}`).join(', ')}</span> },
              { label: 'Event', value: <span className="mg-mono">{state.event}</span> },
            ]} />
            <pre className="dg-url" tabIndex={0} aria-label="Webhook address">{state.requestUrl}</pre>
            <p className="mg-note">ReleaseOS refuses a delivery that is not signed or whose signature does not match, and answers a repeated delivery once. {HOW_IT_FINDS_THE_RELEASE}</p>
          </div>
        </Panel>
      )}

      {a && a.status !== 'Revoked' && (
        <Panel title="Rules" subtitle="Which gate of a release each GitHub environment waits for. One rule per repository and environment; GitHub allows at most 6 custom rules on an environment, counting every App.">
          <div className="mg-stack">
            {state.rules.length === 0
              ? <EmptyState title="No rule yet">Without a rule, every deployment ReleaseOS is asked about is rejected with the reason. Add one for each protected environment.</EmptyState>
              : <div className="mg-tablewrap"><DataTable caption="Protection rules" columns={ruleColumns} rows={state.rules} rowKey={r => r.id} empty="None." /></div>}
            <div className="dg-form">
              <Field label="Repository" hint="Linked under Integrations, GitHub"><SelectInput value={repo} onChange={e => setRepo(e.target.value)} options={[{ value: '', label: 'Choose a repository' }, ...state.repositories.map(r => ({ value: r.id, label: r.fullName }))]} /></Field>
              <Field label="GitHub environment" hint="Exactly as GitHub shows it, for example production"><TextInput autoComplete="off" value={env} onChange={e => setEnv(e.target.value)} /></Field>
              <Field label="Gate that must be Certified" hint="By name, as the release’s template spells it"><TextInput autoComplete="off" value={gate} onChange={e => setGate(e.target.value)} /></Field>
            </div>
            <div className="dg-actions">
              {blocked ? <DisabledAction reason={blocked}>Add the rule</DisabledAction> : <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'addRule' })}>Add the rule</Button>}
            </div>
          </div>
        </Panel>
      )}

      {a && (
        <Panel title="Decisions" subtitle="Every deployment GitHub asked about, newest first: what ReleaseOS decided, why, and whether GitHub has the answer. These rows are the audit trail and are never deleted."
          meta={a.status === 'Active' ? <Button disabled={busy} onClick={() => setConfirm({ kind: 'check' })}>Check held deployments now</Button> : undefined}>
          {state.decisions.length === 0
            ? <EmptyState title="Nothing decided yet">When GitHub asks about a deployment to a protected environment, it appears here.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Deployment decisions" columns={decisionColumns} rows={state.decisions} rowKey={d => d.id} empty="None." /></div>}
        </Panel>
      )}

      <ConfirmDialog open={confirm?.kind === 'enable'} title="Turn the deployment gate on?" confirmLabel="Turn the gate on" pendingLabel="Turning on…" pending={busy}
        onConfirm={() => a && void act('Turning the gate on', () => enableGate(a.id, a.version), 'The deployment gate is on.')} onCancel={() => setConfirm(null)}>{enableImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'disable'} title="Turn the deployment gate off?" confirmLabel="Turn the gate off" pendingLabel="Turning off…" pending={busy}
        onConfirm={() => a && void act('Turning the gate off', () => disableGate(a.id, a.version), 'The deployment gate is off.')} onCancel={() => setConfirm(null)}>{disableImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'revoke'} title="Revoke the GitHub App connection?" confirmLabel="Revoke the connection" pendingLabel="Revoking…" destructive pending={busy}
        onConfirm={() => a && void act('Revoking', () => revokeGate(a.id, a.version), 'The GitHub App connection was revoked.')} onCancel={() => setConfirm(null)}>{revokeImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'replace'} title="Replace the credentials?" confirmLabel="Replace" pendingLabel="Checking with GitHub…" pending={busy}
        onConfirm={() => void saveCreds()} onCancel={() => setConfirm(null)}>{replaceImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'addRule'} title="Add this protection rule?" confirmLabel="Add the rule" pendingLabel="Adding…" pending={busy}
        onConfirm={() => void act('Adding the rule', async () => { await addRule(repo, env.trim(), gate.trim()); setEnv(''); setGate('') }, 'The rule was added.')} onCancel={() => setConfirm(null)}>{addRuleImpact(repoName, env.trim(), gate.trim())}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'removeRule'} title={confirm?.kind === 'removeRule' ? `Remove the rule for ${confirm.row.environmentName}?` : ''} confirmLabel="Remove the rule" pendingLabel="Removing…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'removeRule' && void act('Removing the rule', () => removeRule(confirm.row.id, confirm.row.version), 'The rule was removed.')} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'removeRule' && removeRuleImpact(confirm.row.repository, confirm.row.environmentName)}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'check'} title="Check held deployments now?" confirmLabel="Check now" pendingLabel="Checking…" pending={busy}
        onConfirm={() => void act('Checking', async () => { const r = await checkNow(); announce(`${r.rechecked} held, ${r.decided} decided, ${r.expired} expired, ${r.delivered} answers sent.`) }, 'Checked the held deployments.')} onCancel={() => setConfirm(null)}>{checkImpact}</ConfirmDialog>
    </div>
  )
}
