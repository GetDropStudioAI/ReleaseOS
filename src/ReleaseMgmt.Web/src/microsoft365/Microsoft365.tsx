import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError, getStream, type Me, type StreamRow } from '../api.ts'
import { announce as say } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, StatusChip, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput, When } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './microsoft365.css'
import { announce, approveAll, authorizeUrl, disconnect, exchangeCode, getOverview, listItems, retryItem, runNow, saveSecret, saveSettings } from './microsoft365Api.ts'
import {
  APPROVAL_CHOICES, IS_OFF, NO_HOST, PERMISSIONS_NOTE, REVOKED, SCOPE_WORDS, YES_NO, announceImpact, approveImpact, connectImpact, connectionState, consentReturn, disconnectImpact, draftOf, isDirty, itemState, onProblem,
  operationWord, problemWith, redirectUri, releaseLabel, runImpact, settingsBody, settingsState, subjectWord, switchOffImpact, switchOnImpact, targetWord, type Draft, type ItemRow, type Overview,
} from './microsoft365Logic.ts'

/**
 * Microsoft 365 (REOS-172, D61), a tab of Integrations. RTE and Release Manager only (the API's Admin policy). Release target dates, deployment windows, freezes and CAB meetings go to one shared Outlook calendar (the same events the ICS feeds
 * carry); announcements and approval requests go to one Teams channel. The Entra app registration with its three delegated permissions, the client secret (write-only), the consent, the targets, the opt-in (a button that asks first, never a switch),
 * the queue with its approval step and a way to write an announcement. Every outward-facing action asks first and says who gets it. Every state is words beside the dot; no checkbox or switch; times are UTC with the person's own time beside.
 */
const WHO = 'Release Train Engineers and Release Managers'
type Confirm = { kind: 'on' } | { kind: 'off' } | { kind: 'connect' } | { kind: 'disconnect' } | { kind: 'announce' } | { kind: 'approve' } | { kind: 'run' } | null

export function Microsoft365({ me }: { me: Me }) {
  void me
  const [data, setData] = useState<Overview | null>(null)
  const [rows, setRows] = useState<ItemRow[] | null>(null)
  const [releases, setReleases] = useState<StreamRow[]>([])
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [draft, setDraft] = useState<Draft | null>(null)
  const [secret, setSecret] = useState('')
  const [picked, setPicked] = useState('')
  const [title, setTitle] = useState('')
  const [text, setText] = useState('')
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null
  const returned = useRef(false)

  // The release list only feeds the announcement picker, and on a large installation it is the slowest read: it loads on its own, so the screen and its actions never wait for it.
  const loadReleases = useCallback(() => getStream().then(setReleases).catch(e => setProblem(errMsg(e, 'Could not load the release list for the announcement picker.'))), [])
  const load = useCallback(() => Promise.all([getOverview(), listItems()]).then(([o, r]) => {
    setData(o); setRows(r); setError(null)
    setDraft(cur => (cur && isDirty(o.settings, cur) ? cur : draftOf(o.settings)))
  }).catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load Microsoft 365.')) }), [])
  useEffect(() => { void load(); void loadReleases() }, [load, loadReleases])

  const fail = (e: unknown) => { setProblem(isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e)); if (isConflict(e)) void load() }

  // Back from Microsoft's consent page: finish the consent with the code, then clear it from the address.
  useEffect(() => {
    if (returned.current) return
    const back = consentReturn(window.location.search)
    if (!back) return
    returned.current = true
    window.history.replaceState(null, '', window.location.pathname)
    if ('error' in back) { setProblem(`Microsoft did not complete the consent: ${back.error}`); return }
    void run('Finishing the consent…', async () => {
      try { await exchangeCode({ ...back, redirectUri: redirectUri(window.location.origin) }); say('Microsoft 365 is connected.'); await load() } catch (e) { fail(e) }
    })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  if (denied) return <NoPermissionState what="manage Microsoft 365" who={WHO} />
  if (error) return <ErrorState what="Microsoft 365" message={error} onRetry={() => void load()} />
  if (!data || !rows || !draft) return <LoadingState what="Microsoft 365" />

  const { settings, hostEnabled, hasClientSecret, hasSignIn, app } = data
  const dirty = isDirty(settings, draft)
  const invalid = problemWith(draft)
  const cannotOn = onProblem(settings, draft, hasClientSecret)
  const state = settingsState(settings)
  const conn = connectionState(settings, hasSignIn)
  const waiting = rows.filter(r => r.status === 'Pending')
  const failed = rows.filter(r => r.status === 'Failed')
  const canWrite = settings.writeEnabled && hostEnabled && settings.consentStatus === 'Granted'
  const canPost = canWrite && settings.teamsEnabled
  const chosen = releases.find(r => r.id === picked)

  const save = () => run('Saving…', async () => {
    setProblem(null)
    try { await saveSettings(settingsBody(draft), settings.version); say('Microsoft 365 settings saved.'); await load() } catch (e) { fail(e) }
  })
  const toggle = (on: boolean) => run(on ? 'Switching on…' : 'Switching off…', async () => {
    setProblem(null)
    try { await saveSettings({ ...settingsBody(draft), writeEnabled: on }, settings.version); setConfirm(null); say(on ? 'Microsoft 365 write-back is on.' : 'Microsoft 365 write-back is off.'); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const storeSecret = () => run('Saving the secret…', async () => {
    setProblem(null)
    try { await saveSecret(secret); setSecret(''); say('The client secret was stored.'); await load() } catch (e) { fail(e) }
  })
  const connect = () => run('Opening Microsoft…', async () => {
    setProblem(null)
    try { const a = await authorizeUrl(redirectUri(window.location.origin)); setConfirm(null); window.location.assign(a.url) } catch (e) { setConfirm(null); fail(e) }
  })
  const drop = () => run('Disconnecting…', async () => {
    setProblem(null)
    try { await disconnect(); setConfirm(null); say('Microsoft 365 was disconnected.'); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const post = () => run('Queueing…', async () => {
    setProblem(null)
    try { await announce({ trainId: picked || undefined, title: title.trim(), text: text.trim() }); setConfirm(null); setTitle(''); setText(''); setPicked(''); say('The announcement was queued.'); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const approve = () => run('Approving…', async () => {
    setProblem(null)
    try { const n = await approveAll(); setConfirm(null); say(`${n} ${n === 1 ? 'write' : 'writes'} approved.`); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const retry = (r: ItemRow) => run('Retrying…', async () => {
    setProblem(null)
    try { await retryItem(r.id, r.version); say('The write will be sent again on the next pass.'); await load() } catch (e) { fail(e) }
  })
  const pass = () => run('Running a pass…', async () => {
    setProblem(null)
    try { await runNow(); setConfirm(null); say('A write-back pass ran.'); await load() } catch (e) { setConfirm(null); fail(e) }
  })

  const itemColumns: Column<ItemRow>[] = [
    { key: 'what', header: 'What', cell: r => <TwoLine primary={r.summary} secondary={`${subjectWord(r.subjectType)}${r.releaseKey ? ` · ${r.releaseKey}` : ''}`} /> },
    { key: 'where', header: 'Where', cell: r => <TwoLine primary={targetWord(r.target)} secondary={r.audience} /> },
    { key: 'write', header: 'Next write', cell: r => operationWord(r.operation, r.target) },
    { key: 'state', header: 'State', cell: r => { const s = itemState(r); return <TwoLine primary={<StatusChip tone={s.tone}>{s.word}</StatusChip>} secondary={s.detail} /> } },
    { key: 'when', header: 'Last sent', cell: r => <When iso={r.appliedAt} /> },
    { key: 'err', header: 'Problem', cell: r => r.lastError ?? 'None' },
    { key: 'act', header: '', cell: r => (r.status === 'Failed' ? <Button disabled={busy} onClick={() => void retry(r)}>{`Retry ${r.summary}`}</Button> : null) },
  ]

  return (
    <div className="m3-page">
      {!hostEnabled && <Notice tone="warning" title="Write-back is off for the whole host">{NO_HOST}</Notice>}
      {hostEnabled && !settings.writeEnabled && settings.consentStatus !== 'Revoked' && <Notice tone="info" title="Write-back is off">{IS_OFF}</Notice>}
      {settings.consentStatus === 'Revoked' && <Notice tone="danger" title="Microsoft withdrew the consent">{REVOKED}</Notice>}
      {failed.length > 0 && <Notice tone="danger" title={`${failed.length} ${failed.length === 1 ? 'write failed' : 'writes failed'}`}>Microsoft refused {failed.length === 1 ? 'it' : 'them'}, or {failed.length === 1 ? 'it' : 'they'} may have been made. The reason is in the table, and the failure is also raised on Sync health.</Notice>}
      {problem && <Problem message={problem} />}

      <div className="m3-metrics">
        <MetricCard label="Write-back" value={state.word} detail={settings.writeEnabled ? (settings.requireApproval ? 'Each write waits for approval' : 'Writes go out without approval') : 'Nothing is written'} tone={settings.writeEnabled ? 'success' : 'neutral'} />
        <MetricCard label="Connection" value={conn.word} detail={conn.detail} tone={conn.tone} />
        <MetricCard label="Waiting for approval" value={waiting.length} detail={waiting.length > 0 ? 'Nothing is sent until approved' : 'Nothing waiting'} tone={waiting.length > 0 ? 'warning' : 'neutral'} />
        <MetricCard label="Failed" value={failed.length} detail={failed.length > 0 ? 'Needs a person' : 'None'} tone={failed.length > 0 ? 'danger' : 'neutral'} />
      </div>

      <Panel title="Entra app registration" subtitle="Your organisation registers the app in Microsoft Entra; ReleaseOS holds its client secret and one sign-in, both in the per-tenant secrets store, never in the database." meta={<StatusChip tone={conn.tone}>{conn.word}</StatusChip>}>
        <div className="mg-stack">
          <div className="m3-form">
            <Field label="Directory (tenant) id" hint="The GUID on the Entra overview page"><TextInput className="mg-mono" autoComplete="off" spellCheck={false} maxLength={64} disabled={settings.consentStatus !== 'NotConnected'} value={draft.entraTenantId} onChange={e => setDraft({ ...draft, entraTenantId: e.target.value })} /></Field>
            <Field label="Application (client) id" hint="From the app registration. Not a secret."><TextInput className="mg-mono" autoComplete="off" spellCheck={false} maxLength={64} disabled={settings.consentStatus !== 'NotConnected'} value={draft.clientId} onChange={e => setDraft({ ...draft, clientId: e.target.value })} /></Field>
          </div>
          <div className="m3-inline">
            <Field label="Client secret" hint={hasClientSecret ? 'A secret is stored. Enter a new one to replace it.' : 'Write-only: stored once and never shown again.'}><TextInput type="password" autoComplete="new-password" maxLength={2048} value={secret} onChange={e => setSecret(e.target.value)} /></Field>
            {settings.clientId === null || dirty
              ? <DisabledAction reason={dirty ? 'Save the app details first.' : 'Save the client id first.'}>Save client secret</DisabledAction>
              : <Button disabled={busy || secret === ''} onClick={() => void storeSecret()}>{hasClientSecret ? 'Replace client secret' : 'Save client secret'}</Button>}
          </div>
          <p className="m3-note">{PERMISSIONS_NOTE} Register <code>{redirectUri(window.location.origin)}</code> as the app’s web redirect address.</p>
          <ul className="m3-scopes" aria-label="Permissions the app asks for">
            {app.delegatedScopes.map(s => <li key={s}><code>{s}</code>: {SCOPE_WORDS[s] ?? 'Delegated permission'}</li>)}
          </ul>
          <p className="m3-note">Permission type: {app.permissionType}. Application permissions: {app.applicationPermissions.length === 0 ? 'none' : app.applicationPermissions.join(', ')}. Mail: never read.</p>
          <div className="m3-actions">
            {settings.consentStatus === 'Granted' && hasSignIn
              ? <Button disabled={busy} onClick={() => setConfirm({ kind: 'disconnect' })}>Disconnect Microsoft 365</Button>
              : !hasClientSecret || settings.entraTenantId === null || settings.clientId === null || dirty
                ? <DisabledAction reason={dirty ? 'Save the app details first.' : 'Save the directory id and client id, and the client secret, first.'}>Connect Microsoft 365</DisabledAction>
                : <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'connect' })}>{settings.consentStatus === 'Revoked' ? 'Connect again' : 'Connect Microsoft 365'}</Button>}
            {settings.consentStatus !== 'NotConnected' && !(settings.consentStatus === 'Granted' && hasSignIn) && <Button disabled={busy} onClick={() => setConfirm({ kind: 'disconnect' })}>Disconnect Microsoft 365</Button>}
          </div>
          {settings.consentedAt && <p className="m3-note">Consent recorded <When iso={settings.consentedAt} />.</p>}
        </div>
      </Panel>

      <Panel title="Where it writes" subtitle="One shared calendar and one channel, named here. Nothing is written until you switch it on, and then only what a person approved." meta={<StatusChip tone={state.tone}>{state.word}</StatusChip>}>
        <div className="mg-stack">
          <div className="m3-form">
            <Field label="Write to the Outlook calendar"><SelectInput options={YES_NO} value={draft.outlook} onChange={e => setDraft({ ...draft, outlook: e.target.value as 'yes' | 'no' })} /></Field>
            <Field label="Calendar label" hint="How people know the calendar. Shown in every confirmation."><TextInput maxLength={200} autoComplete="off" value={draft.calendarLabel} onChange={e => setDraft({ ...draft, calendarLabel: e.target.value })} /></Field>
            <Field label="Calendar id (optional)" hint="Empty = the service account’s own calendar"><TextInput className="mg-mono" maxLength={400} autoComplete="off" spellCheck={false} value={draft.calendarId} onChange={e => setDraft({ ...draft, calendarId: e.target.value })} /></Field>
            <Field label="Post to the Teams channel"><SelectInput options={YES_NO} value={draft.teams} onChange={e => setDraft({ ...draft, teams: e.target.value as 'yes' | 'no' })} /></Field>
            <Field label="Team id" hint="The groupId in the link to the team"><TextInput className="mg-mono" maxLength={64} autoComplete="off" spellCheck={false} value={draft.teamId} onChange={e => setDraft({ ...draft, teamId: e.target.value })} /></Field>
            <Field label="Channel id" hint="19:…@thread.tacv2, from the link to the channel"><TextInput className="mg-mono" maxLength={200} autoComplete="off" spellCheck={false} value={draft.channelId} onChange={e => setDraft({ ...draft, channelId: e.target.value })} /></Field>
            <Field label="Channel label" hint="For example Release management / General"><TextInput maxLength={200} autoComplete="off" value={draft.channelLabel} onChange={e => setDraft({ ...draft, channelLabel: e.target.value })} /></Field>
            <Field label="Approval"><SelectInput options={APPROVAL_CHOICES} value={draft.approval} onChange={e => setDraft({ ...draft, approval: e.target.value as 'yes' | 'no' })} /></Field>
          </div>
          <p className="m3-note">The calendar events are the ICS feed’s own: the same UID, title, times, place and notes, so a calendar subscribed to the feed and the Outlook calendar agree. They have no attendees, so Outlook sends no invitation. The feeds remain as the fallback.</p>
          {dirty && invalid && <Problem message={invalid} />}
          <div className="m3-actions">
            <Button variant="primary" disabled={busy || !dirty || invalid !== null} onClick={() => void save()}>Save settings</Button>
            {settings.writeEnabled
              ? <Button disabled={busy || dirty} onClick={() => setConfirm({ kind: 'off' })}>Switch write-back off</Button>
              : !hostEnabled ? <DisabledAction reason="The host switch is off.">Switch write-back on</DisabledAction>
              : cannotOn ? <DisabledAction reason={cannotOn}>Switch write-back on</DisabledAction>
              : dirty ? <DisabledAction reason="Save the settings first.">Switch write-back on</DisabledAction>
              : <Button disabled={busy} onClick={() => setConfirm({ kind: 'on' })}>Switch write-back on</Button>}
          </div>
        </div>
      </Panel>

      <Panel title="Announce in Teams" subtitle="Write a short announcement for the channel, optionally about a release (it carries a link back to it). Approvals are decided in ReleaseOS, never in Teams.">
        <div className="mg-stack">
          <div className="m3-form">
            <Field label="Release (optional)"><SelectInput value={picked} onChange={e => setPicked(e.target.value)} options={[{ value: '', label: 'Not about one release' }, ...releases.map(r => ({ value: r.id, label: releaseLabel(r.key, r.title) }))]} /></Field>
            <Field label="Title"><TextInput maxLength={150} autoComplete="off" value={title} onChange={e => setTitle(e.target.value)} /></Field>
          </div>
          <Field label="Text" hint="Plain text, at most 2,000 characters"><textarea className="mg-input m3-textarea" maxLength={2000} value={text} onChange={e => setText(e.target.value)} /></Field>
          <div className="m3-actions">
            {canPost
              ? <Button variant="primary" disabled={busy || title.trim() === '' || text.trim() === ''} onClick={() => setConfirm({ kind: 'announce' })}>Post an announcement</Button>
              : <DisabledAction reason={!hostEnabled ? 'The host switch is off.' : !settings.writeEnabled ? 'Write-back is off.' : settings.consentStatus !== 'Granted' ? 'Microsoft 365 is not connected.' : 'Posting to Teams is switched off.'}>Post an announcement</DisabledAction>}
          </div>
        </div>
      </Panel>

      <Panel title="Calendar events and posts" subtitle="What ReleaseOS owes Microsoft 365, and what it has sent." meta={`${rows.length} ${rows.length === 1 ? 'row' : 'rows'}`}>
        <div className="mg-stack">
          <div className="m3-actions">
            {waiting.length > 0 ? <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'approve' })}>{`Approve ${waiting.length} waiting ${waiting.length === 1 ? 'write' : 'writes'}`}</Button> : <DisabledAction reason="Nothing is waiting for approval.">Approve waiting writes</DisabledAction>}
            {canWrite ? <Button disabled={busy} onClick={() => setConfirm({ kind: 'run' })}>Run a pass now</Button> : <DisabledAction reason={settings.consentStatus === 'Revoked' ? 'Microsoft withdrew the consent.' : 'Write-back is off.'}>Run a pass now</DisabledAction>}
          </div>
          {rows.length === 0
            ? <EmptyState title="Nothing queued yet">Switch write-back on and the release dates, windows, freezes and CAB meetings are queued here for approval.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Microsoft 365 calendar events and posts" columns={itemColumns} rows={rows} rowKey={r => r.id} empty="None." /></div>}
        </div>
      </Panel>

      <ConfirmDialog open={confirm?.kind === 'on'} title="Switch Microsoft 365 write-back on?" confirmLabel="Switch on" pendingLabel="Switching on…" pending={busy} onConfirm={() => void toggle(true)} onCancel={() => setConfirm(null)}>{switchOnImpact(draft)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'off'} title="Switch Microsoft 365 write-back off?" confirmLabel="Switch off" pendingLabel="Switching off…" pending={busy} onConfirm={() => void toggle(false)} onCancel={() => setConfirm(null)}>{switchOffImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'connect'} title="Go to Microsoft to connect?" confirmLabel="Go to Microsoft" pendingLabel="Opening…" pending={busy} onConfirm={() => void connect()} onCancel={() => setConfirm(null)}>{connectImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'disconnect'} title="Disconnect Microsoft 365?" confirmLabel="Disconnect" pendingLabel="Disconnecting…" destructive pending={busy} onConfirm={() => void drop()} onCancel={() => setConfirm(null)}>{disconnectImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'announce'} title={`Post “${title.trim()}” to Teams${chosen ? ` about ${releaseLabel(chosen.key, chosen.title)}` : ''}?`} confirmLabel="Queue the post" pendingLabel="Queueing…" pending={busy} onConfirm={() => void post()} onCancel={() => setConfirm(null)}>{announceImpact(title, settings.channelLabel ?? '', settings.requireApproval)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'approve'} title={`Approve ${waiting.length} ${waiting.length === 1 ? 'write' : 'writes'} to Microsoft 365?`} confirmLabel={`Approve ${waiting.length}`} pendingLabel="Approving…" pending={busy} onConfirm={() => void approve()} onCancel={() => setConfirm(null)}>{approveImpact(waiting, settings)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'run'} title="Contact Microsoft 365 now?" confirmLabel="Run a pass" pendingLabel="Running…" pending={busy} onConfirm={() => void pass()} onCancel={() => setConfirm(null)}>{runImpact}</ConfirmDialog>
    </div>
  )
}
