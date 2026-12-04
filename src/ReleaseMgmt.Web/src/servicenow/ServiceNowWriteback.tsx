import { useCallback, useEffect, useState } from 'react'
import { ApiError, getStream, type Me, type StreamRow } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, StatusChip, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput, When } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './servicenow.css'
import { approveAll, clearClient, getOverview, getTrainView, listChanges, requestChange, retryChange, runNow, saveClient, saveSettings } from './serviceNowApi.ts'
import {
  APPROVAL_CHOICES, CAB_NOTE, CHANGE_TYPES, IS_OFF, NO_CLIENT, NO_HOST, approveImpact, askable, cabState, clearImpact, draftOf, isDirty, operationWord, problemWith, releaseLabel, requestImpact, runImpact, settingsBody,
  settingsState, switchOffImpact, switchOnImpact, writeState, type CabObservation, type ChangeRow, type Draft, type Overview,
} from './serviceNowLogic.ts'

/**
 * ServiceNow write-back (REOS-169, D61, D64), a tab of Integrations. RTE and Release Manager only (the API's Admin policy). Customers who keep ServiceNow as the system of record for change: settings with an explicit change type and model,
 * the opt-in (a button that asks first, never a switch), the OAuth client (write-only), the change requests with their approval queue, a way to ask for one for a release, and the CAB approval ReleaseOS read back as an input to a gate
 * (evidence with a hash and a time; it never certifies a gate). Every state is words beside the dot; no checkbox or switch; every outward-facing action asks first.
 */
const WHO = 'Release Train Engineers and Release Managers'
type Confirm = { kind: 'on' } | { kind: 'off' } | { kind: 'request' } | { kind: 'approve' } | { kind: 'run' } | { kind: 'clear' } | null
interface CabRow { change: ChangeRow; observations: CabObservation[] }

export function ServiceNowWriteback({ me }: { me: Me }) {
  void me
  const [data, setData] = useState<Overview | null>(null)
  const [rows, setRows] = useState<ChangeRow[] | null>(null)
  const [releases, setReleases] = useState<StreamRow[]>([])
  const [cab, setCab] = useState<CabRow[]>([])
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [draft, setDraft] = useState<Draft | null>(null)
  const [picked, setPicked] = useState('')
  const [clientId, setClientId] = useState('')
  const [clientSecret, setClientSecret] = useState('')
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null

  const load = useCallback(() => Promise.all([getOverview(), listChanges(), getStream()]).then(async ([o, r, s]) => {
    setData(o); setRows(r); setReleases(s); setError(null)
    setDraft(cur => (cur && isDirty(o.settings, cur) ? cur : draftOf(o.settings)))
    const made = r.filter(x => x.changeNumber).slice(0, 25)
    const views = await Promise.all(made.map(x => getTrainView(x.trainId).then(v => ({ change: x, observations: v.observations })).catch(() => ({ change: x, observations: [] as CabObservation[] }))))
    setCab(views)
  }).catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load ServiceNow write-back.')) }), [])
  useEffect(() => { void load() }, [load])

  const fail = (e: unknown) => { setProblem(isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e)); if (isConflict(e)) void load() }

  if (denied) return <NoPermissionState what="manage ServiceNow write-back" who={WHO} />
  if (error) return <ErrorState what="ServiceNow write-back" message={error} onRetry={() => void load()} />
  if (!data || !rows || !draft) return <LoadingState what="ServiceNow write-back" />

  const { settings, hostEnabled, hasWriteCredentials } = data
  const dirty = isDirty(settings, draft)
  const invalid = problemWith(draft)
  const state = settingsState(settings)
  const waiting = rows.filter(r => r.status === 'Pending')
  const failed = rows.filter(r => r.status === 'Failed')
  const open = rows.filter(r => r.changeNumber && !r.closedAt)
  const pickable = askable(releases, rows)
  const chosen = releases.find(r => r.id === picked)
  const chosenLabel = chosen ? releaseLabel(chosen.key, chosen.title) : 'a release'
  const lastRead = cab.flatMap(c => c.observations).map(o => o.observedAt).sort().at(-1)
  const canAsk = settings.writeEnabled && hostEnabled && hasWriteCredentials

  const save = () => run('Saving…', async () => {
    setProblem(null)
    try { await saveSettings(settingsBody(draft), settings.version); announce('ServiceNow settings saved.'); await load() } catch (e) { fail(e) }
  })
  const toggle = (on: boolean) => run(on ? 'Switching on…' : 'Switching off…', async () => {
    setProblem(null)
    try { await saveSettings({ ...settingsBody(draft), writeEnabled: on }, settings.version); setConfirm(null); announce(on ? 'ServiceNow write-back is on.' : 'ServiceNow write-back is off.'); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const storeClient = () => run('Saving the client…', async () => {
    setProblem(null)
    try { await saveClient(clientId.trim(), clientSecret); setClientId(''); setClientSecret(''); announce('The OAuth client was stored.'); await load() } catch (e) { fail(e) }
  })
  const dropClient = () => run('Removing…', async () => {
    setProblem(null)
    try { await clearClient(); setConfirm(null); announce('The OAuth client was removed.'); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const ask = () => run('Asking…', async () => {
    setProblem(null)
    try { await requestChange(picked); setConfirm(null); setPicked(''); announce(`A ServiceNow change request was queued for ${chosenLabel}.`); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const approve = () => run('Approving…', async () => {
    setProblem(null)
    try { const n = await approveAll(); setConfirm(null); announce(`${n} ${n === 1 ? 'write' : 'writes'} approved.`); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const retry = (r: ChangeRow) => run('Retrying…', async () => {
    setProblem(null)
    try { await retryChange(r.id, r.version); announce('The write will be sent again on the next pass.'); await load() } catch (e) { fail(e) }
  })
  const pass = () => run('Running a pass…', async () => {
    setProblem(null)
    try { await runNow(); setConfirm(null); announce('A write-back pass ran.'); await load() } catch (e) { setConfirm(null); fail(e) }
  })

  const changeColumns: Column<ChangeRow>[] = [
    { key: 'release', header: 'Release', cell: r => <TwoLine primary={releaseLabel(r.releaseKey, r.title)} secondary={`${r.changeType} change`} /> },
    { key: 'chg', header: 'Change request', cell: r => (r.changeNumber ? <span className="mg-mono">{r.changeNumber}</span> : <span className="os-muted">Not created yet</span>) },
    { key: 'write', header: 'Next write', cell: r => operationWord(r.operation) },
    { key: 'state', header: 'State', cell: r => { const s = writeState(r); return <TwoLine primary={<StatusChip tone={s.tone}>{s.word}</StatusChip>} secondary={s.detail} /> } },
    { key: 'when', header: 'Last sent', cell: r => <When iso={r.appliedAt} /> },
    { key: 'err', header: 'Problem', cell: r => r.lastError ?? 'None' },
    { key: 'act', header: '', cell: r => (r.status === 'Failed' ? <Button disabled={busy} onClick={() => void retry(r)}>{`Retry ${r.changeNumber ?? releaseLabel(r.releaseKey, r.title)}`}</Button> : null) },
  ]
  const cabColumns: Column<CabRow>[] = [
    { key: 'release', header: 'Release', cell: r => <TwoLine primary={releaseLabel(r.change.releaseKey, r.change.title)} secondary={<span className="mg-mono">{r.change.changeNumber}</span>} /> },
    { key: 'cab', header: 'CAB approval in ServiceNow', cell: r => { const s = cabState(r.observations[0]?.approval); return <TwoLine primary={<StatusChip tone={s.tone}>{s.word}</StatusChip>} secondary={r.observations[0]?.changeState ? `Change state: ${r.observations[0].changeState}` : undefined} /> } },
    { key: 'gate', header: 'Shown beside gate', cell: r => r.observations[0]?.gateName ?? <span className="os-muted">The release only</span> },
    { key: 'read', header: 'Read', cell: r => <When iso={r.observations[0]?.observedAt} /> },
    { key: 'hash', header: 'Evidence (SHA-256 of the answer)', cell: r => (r.observations[0] ? <span className="sn-hash">{r.observations[0].evidenceHash}</span> : <span className="os-muted">Nothing read yet</span>) },
  ]

  return (
    <div className="sn-page">
      {!hostEnabled && <Notice tone="warning" title="Write-back is off for the whole host">{NO_HOST}</Notice>}
      {hostEnabled && !settings.writeEnabled && <Notice tone="info" title="Write-back is off">{IS_OFF}</Notice>}
      {settings.writeEnabled && !hasWriteCredentials && <Notice tone="warning" title="No OAuth client is stored">{NO_CLIENT}</Notice>}
      {failed.length > 0 && <Notice tone="danger" title={`${failed.length} ${failed.length === 1 ? 'write failed' : 'writes failed'}`}>ServiceNow refused {failed.length === 1 ? 'it' : 'them'}. The reason is in the table, and the failure is also raised on Sync health. Fix the cause in ServiceNow, then retry.</Notice>}
      {problem && <Problem message={problem} />}

      <div className="sn-metrics">
        <MetricCard label="Write-back" value={state.word} detail={settings.writeEnabled ? (settings.requireApproval ? 'Each write waits for approval' : 'Writes go out without approval') : 'Nothing is written or read'} tone={settings.writeEnabled ? 'success' : 'neutral'} />
        <MetricCard label="Change requests" value={rows.filter(r => r.changeNumber).length} detail={`${open.length} open in ServiceNow`} tone="neutral" />
        <MetricCard label="Waiting for approval" value={waiting.length} detail={waiting.length > 0 ? 'Nothing is sent until approved' : 'Nothing waiting'} tone={waiting.length > 0 ? 'warning' : 'neutral'} />
        <MetricCard label="Failed" value={failed.length} detail={failed.length > 0 ? 'Needs a person' : 'None'} tone={failed.length > 0 ? 'danger' : 'neutral'} />
      </div>

      <Panel title="Change model and approval" subtitle="Which kind of change request ReleaseOS creates, and whether each write waits for a person. It is off until you switch it on." meta={<StatusChip tone={state.tone}>{state.word}</StatusChip>}>
        <div className="mg-stack">
          <div className="sn-form">
            <Field label="Change type" hint="The sn_chg_rest endpoint a change request is created on"><SelectInput options={CHANGE_TYPES} value={draft.changeType} onChange={e => setDraft({ ...draft, changeType: e.target.value })} /></Field>
            <Field label="Change model (sys_id)" hint="32 characters, from the change model in ServiceNow. Never defaulted."><TextInput className="mg-mono" autoComplete="off" spellCheck={false} maxLength={64} value={draft.changeModel} onChange={e => setDraft({ ...draft, changeModel: e.target.value })} /></Field>
            {draft.changeType === 'standard' && <Field label="Standard change template (sys_id)" hint="Required for a standard change"><TextInput className="mg-mono" autoComplete="off" spellCheck={false} maxLength={64} value={draft.standardTemplateId} onChange={e => setDraft({ ...draft, standardTemplateId: e.target.value })} /></Field>}
            <Field label="CAB gate" hint="The release's gate (by name) a CAB approval is shown beside. Leave empty to show it against the release only."><TextInput maxLength={100} autoComplete="off" value={draft.cabGateName} onChange={e => setDraft({ ...draft, cabGateName: e.target.value })} /></Field>
            <Field label="Approval"><SelectInput options={APPROVAL_CHOICES} value={draft.approval} onChange={e => setDraft({ ...draft, approval: e.target.value as 'yes' | 'no' })} /></Field>
          </div>
          <p className="sn-note">{CAB_NOTE}</p>
          {dirty && invalid && <Problem message={invalid} />}
          <div className="sn-actions">
            <Button variant="primary" disabled={busy || !dirty || (settings.writeEnabled && invalid !== null)} onClick={() => void save()}>Save settings</Button>
            {settings.writeEnabled
              ? <Button disabled={busy || dirty} onClick={() => setConfirm({ kind: 'off' })}>Switch write-back off</Button>
              : !hostEnabled ? <DisabledAction reason="The host switch is off.">Switch write-back on</DisabledAction>
              : invalid ? <DisabledAction reason={invalid}>Switch write-back on</DisabledAction>
              : dirty ? <DisabledAction reason="Save the settings first.">Switch write-back on</DisabledAction>
              : <Button disabled={busy} onClick={() => setConfirm({ kind: 'on' })}>Switch write-back on</Button>}
          </div>
        </div>
      </Panel>

      <Panel title="OAuth client" subtitle="A ServiceNow application registry entry with the client credentials grant. The secret is write-only: it is stored in the host's protected store and never shown again." meta={<StatusChip tone={hasWriteCredentials ? 'success' : 'neutral'}>{hasWriteCredentials ? 'Client stored' : 'No client'}</StatusChip>}>
        <div className="mg-stack">
          <div className="sn-inline">
            <Field label="Client id"><TextInput autoComplete="off" maxLength={256} value={clientId} onChange={e => setClientId(e.target.value)} /></Field>
            <Field label="Client secret"><TextInput type="password" autoComplete="new-password" maxLength={2048} value={clientSecret} onChange={e => setClientSecret(e.target.value)} /></Field>
            <Button disabled={busy || clientId.trim() === '' || clientSecret === ''} onClick={() => void storeClient()}>{hasWriteCredentials ? 'Replace client' : 'Save client'}</Button>
            {hasWriteCredentials && <Button disabled={busy} onClick={() => setConfirm({ kind: 'clear' })}>Remove client</Button>}
          </div>
        </div>
      </Panel>

      <Panel title="Ask for a change request" subtitle="A change request exists because a person asked for one. Afterwards its text and planned dates follow the release and it is closed when the release ends.">
        <div className="mg-stack">
          <div className="sn-inline">
            <Field label="Release"><SelectInput value={picked} onChange={e => setPicked(e.target.value)} options={[{ value: '', label: 'Choose a release' }, ...pickable.map(r => ({ value: r.id, label: releaseLabel(r.key, r.title) }))]} /></Field>
            {canAsk
              ? <Button variant="primary" disabled={busy || picked === ''} onClick={() => setConfirm({ kind: 'request' })}>Ask for a change request</Button>
              : <DisabledAction reason={!hostEnabled ? 'The host switch is off.' : !settings.writeEnabled ? 'Write-back is off.' : 'No OAuth client is stored.'}>Ask for a change request</DisabledAction>}
          </div>
        </div>
      </Panel>

      <Panel title="Change requests" subtitle="What ReleaseOS owes ServiceNow, and what it has sent." meta={`${rows.length} ${rows.length === 1 ? 'row' : 'rows'}`}>
        <div className="mg-stack">
          <div className="sn-actions">
            {waiting.length > 0 ? <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'approve' })}>{`Approve ${waiting.length} waiting ${waiting.length === 1 ? 'write' : 'writes'}`}</Button> : <DisabledAction reason="Nothing is waiting for approval.">Approve waiting writes</DisabledAction>}
            {settings.writeEnabled && hostEnabled ? <Button disabled={busy} onClick={() => setConfirm({ kind: 'run' })}>Run a pass now</Button> : <DisabledAction reason="Write-back is off.">Run a pass now</DisabledAction>}
          </div>
          {rows.length === 0
            ? <EmptyState title="No change requests yet">Switch write-back on, then ask for a change request for a release.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="ServiceNow change requests" columns={changeColumns} rows={rows} rowKey={r => r.id} empty="None." /></div>}
        </div>
      </Panel>

      <Panel title="CAB approval as a gate input" subtitle={CAB_NOTE} meta={lastRead ? <>Last read <Time at={lastRead} /></> : 'Nothing read yet'}>
        <div className="mg-stack">
          {cab.length === 0
            ? <EmptyState title="No change requests to read yet">When a change request exists, ReleaseOS reads its approval from ServiceNow and shows it here and beside the gate.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="CAB approvals read from ServiceNow" columns={cabColumns} rows={cab} rowKey={r => r.change.id} empty="None." /></div>}
        </div>
      </Panel>

      <ConfirmDialog open={confirm?.kind === 'on'} title="Switch ServiceNow write-back on?" confirmLabel="Switch on" pendingLabel="Switching on…" pending={busy} onConfirm={() => void toggle(true)} onCancel={() => setConfirm(null)}>{switchOnImpact(draft)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'off'} title="Switch ServiceNow write-back off?" confirmLabel="Switch off" pendingLabel="Switching off…" pending={busy} onConfirm={() => void toggle(false)} onCancel={() => setConfirm(null)}>{switchOffImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'request'} title={`Ask ServiceNow for a change request for ${chosenLabel}?`} confirmLabel="Ask for it" pendingLabel="Asking…" pending={busy} onConfirm={() => void ask()} onCancel={() => setConfirm(null)}>{requestImpact(chosenLabel, settings.requireApproval)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'approve'} title={`Approve ${waiting.length} ${waiting.length === 1 ? 'write' : 'writes'} to ServiceNow?`} confirmLabel={`Approve ${waiting.length}`} pendingLabel="Approving…" pending={busy} onConfirm={() => void approve()} onCancel={() => setConfirm(null)}>{approveImpact(waiting.length)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'run'} title="Contact ServiceNow now?" confirmLabel="Run a pass" pendingLabel="Running…" pending={busy} onConfirm={() => void pass()} onCancel={() => setConfirm(null)}>{runImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'clear'} title="Remove the OAuth client?" confirmLabel="Remove client" pendingLabel="Removing…" destructive pending={busy} onConfirm={() => void dropClient()} onCancel={() => setConfirm(null)}>{clearImpact}</ConfirmDialog>
    </div>
  )
}
