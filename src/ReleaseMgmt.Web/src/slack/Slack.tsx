import { useCallback, useEffect, useState } from 'react'
import { ApiError, getStream, type StreamRow, type UserRow } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { getUsers } from '../cab/cabApi.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, PropertyList, StatusChip, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './slack.css'
import { disableSlack, enableSlack, getSlack, linkPerson, postMessage, revokeLink, revokeSlack, saveChannels, saveCredentials } from './slackApi.ts'
import {
  BUTTON_NOTE, HOST_OFF_WORDS, KEY_NOTE, OPT_IN_NOTE, SETUP_STEPS, actionLabel, channelFor, connectionState, disableImpact, enableImpact, eventState, kindLabel, messageState, postBlocked, postImpact, replaceImpact,
  revokeImpact, revokeLinkImpact, type PostKind, type SlackEvent, type SlackLink, type SlackMessage, type SlackState,
} from './slackLogic.ts'

/**
 * Slack (REOS-173), a tab of Integrations. RTE and Release Manager only (the API's Admin policy). Connect the workspace's own Slack app (the bot token and signing secret are write-only), turn it on, choose the two channels, link people,
 * and post an announcement or a release's status. Slack is opt-in at every step and says so; every action that reaches Slack asks first and names the channel; turning it off, replacing the credentials and revoking each ask too. A button in Slack
 * is never a status write (the note says how it works). A status is a word beside the dot; no checkbox or switch; times are UTC with the person's own time beside them (D44).
 */
const WHO = 'Release Train Engineers and Release Managers'
type Confirm = { kind: 'enable' } | { kind: 'disable' } | { kind: 'revoke' } | { kind: 'replace' } | { kind: 'post' } | { kind: 'revokeLink'; row: SlackLink } | null

export function Slack() {
  const [state, setState] = useState<SlackState | null>(null)
  const [releases, setReleases] = useState<StreamRow[]>([])
  const [people, setPeople] = useState<UserRow[]>([])
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [token, setToken] = useState('')
  const [secret, setSecret] = useState('')
  const [annId, setAnnId] = useState('')
  const [annName, setAnnName] = useState('')
  const [statId, setStatId] = useState('')
  const [statName, setStatName] = useState('')
  const [kind, setKind] = useState<PostKind>('Announcement')
  const [text, setText] = useState('')
  const [releaseId, setReleaseId] = useState('')
  const [slackUser, setSlackUser] = useState('')
  const [person, setPerson] = useState('')
  const [replacing, setReplacing] = useState(false)
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null

  const load = useCallback(() => getSlack().then(s => {
    setState(s); setError(null)
    const c = s.connection
    if (c) { setAnnId(c.announcementChannelId ?? ''); setAnnName(c.announcementChannelName ?? ''); setStatId(c.statusChannelId ?? ''); setStatName(c.statusChannelName ?? '') }
  }).catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the Slack integration.')) }), [])
  useEffect(() => { void load() }, [load])
  useEffect(() => { getStream().then(setReleases).catch(() => setReleases([])); getUsers().then(u => setPeople(u.filter(x => x.isActive))).catch(() => setPeople([])) }, [])

  const fail = (e: unknown) => { setProblem(isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e)); if (isConflict(e)) void load() }
  const act = (label: string, fn: () => Promise<unknown>, done: string) => run(label, async () => {
    setProblem(null)
    try { await fn(); announce(done); await load() } catch (e) { fail(e) }
    setConfirm(null)
  })

  if (denied) return <NoPermissionState what="manage the Slack integration" who={WHO} />
  if (error) return <ErrorState what="The Slack integration" message={error} onRetry={() => void load()} />
  if (!state) return <LoadingState what="the Slack integration" />

  const c = state.connection
  const word = c ? connectionState(c) : null
  const activeLinks = state.links.filter(l => l.status === 'Active')
  const blocked = c ? postBlocked({ connection: c, kind, text, releaseId }) : null
  const channel = c ? channelFor(c, kind) : null
  const showForm = c === null
  const releaseTitle = releases.find(r => r.id === releaseId)?.title ?? ''

  const saveCreds = () => act('Storing the credentials', async () => { await saveCredentials(token.trim(), secret.trim()); setToken(''); setSecret(''); setReplacing(false) }, c ? 'The Slack credentials were replaced.' : 'The Slack app is connected, and turned off until you turn it on.')

  const linkColumns: Column<SlackLink>[] = [
    { key: 'who', header: 'Person', cell: l => <TwoLine primary={l.userName ?? l.userId} secondary={<span className="mg-mono">{l.verifiedEmail}</span>} /> },
    { key: 'slack', header: 'Slack user', cell: l => <span className="mg-mono">{l.slackUserId}</span> },
    { key: 'state', header: 'Status', cell: l => l.status === 'Active' ? <StatusChip tone="success">Linked</StatusChip> : <><StatusChip tone="neutral">Revoked</StatusChip> {l.revokedAt && <Time at={l.revokedAt} />}</> },
    { key: 'used', header: 'Last used', cell: l => l.lastUsedAt ? <Time at={l.lastUsedAt} /> : <span className="os-muted">Never</span> },
    { key: 'act', header: 'Actions', cell: l => l.status === 'Active' ? <Button disabled={busy} onClick={() => setConfirm({ kind: 'revokeLink', row: l })}>Revoke link</Button> : null },
  ]
  const messageColumns: Column<SlackMessage>[] = [
    { key: 'kind', header: 'Message', cell: m => <TwoLine primary={kindLabel(m.kind)} secondary={<>#{m.channelName}</>} /> },
    { key: 'text', header: 'Text', cell: m => <span className="sl-error">{m.text}</span> },
    { key: 'state', header: 'Status', cell: m => { const s = messageState(m); return <><StatusChip tone={s.tone}>{s.word}</StatusChip> <span className="os-muted">{s.detail}</span></> } },
    { key: 'by', header: 'By', cell: m => m.createdByName ?? '—' },
    { key: 'at', header: 'Queued', cell: m => <Time at={m.createdAt} /> },
  ]
  const eventColumns: Column<SlackEvent>[] = [
    { key: 'what', header: 'Request', cell: e => <TwoLine primary={actionLabel(e.actionId)} secondary={<span className="mg-mono">{e.slackUserId ?? 'Slack'}</span>} /> },
    { key: 'state', header: 'Result', cell: e => { const s = eventState(e); return <StatusChip tone={s.tone}>{s.word}</StatusChip> } },
    { key: 'out', header: 'What happened', cell: e => <span className="sl-error">{e.outcome ?? '—'}</span> },
    { key: 'as', header: 'As', cell: e => e.runAsName ?? <span className="os-muted">Nobody</span> },
    { key: 'at', header: 'When', cell: e => <Time at={e.receivedAt} /> },
  ]

  return (
    <div className="mg-stack">
      {!state.hostEnabled && <Notice tone="warning" title="Slack is not switched on for this host">{HOST_OFF_WORDS}</Notice>}
      <Notice tone="info" title="Opt-in, and never the record">{OPT_IN_NOTE} {BUTTON_NOTE}</Notice>
      {problem && <Problem message={problem} />}

      {c && word && (
        <div className="sl-metrics">
          <MetricCard label="Connection" value={word.word} detail={word.detail} tone={word.tone === 'danger' ? 'danger' : word.tone === 'success' ? 'success' : word.tone === 'warning' ? 'warning' : 'neutral'} />
          <MetricCard label="Slack workspace" value={c.slackTeamName} detail={<span className="mg-mono">{c.slackTeamId}</span>} tone="neutral" />
          <MetricCard label="Linked people" value={activeLinks.length} detail="Matched by the email Slack reports" tone="neutral" />
          <MetricCard label="Last sent" value={c.lastSentAt ? <Time at={c.lastSentAt} /> : 'Never'} detail="An announcement, status post or prompt" tone="neutral" />
        </div>
      )}

      <Panel title={c ? 'Connection' : 'Connect your Slack app'} subtitle={c ? 'Turn Slack on or off, replace the credentials, or end the connection.' : 'ReleaseOS uses a Slack app that you create in your own Slack workspace. Its credentials stay on this host.'}>
        <div className="mg-stack">
          {c && <PropertyList items={[
            { label: 'Status', value: word ? <><StatusChip tone={word.tone}>{word.word}</StatusChip> <span className="os-muted">{word.detail}</span></> : '' },
            { label: 'Bot user', value: <span className="mg-mono">{c.botUserId ?? 'Not verified'}</span> },
            { label: 'Credentials', value: c.credentialsStored ? <>Stored (version {c.credentialVersion}){c.credentialsSetAt && <>, set <Time at={c.credentialsSetAt} /></>}</> : 'Not stored' },
            { label: 'Last request from Slack', value: c.lastReceivedAt ? <Time at={c.lastReceivedAt} /> : <span className="os-muted">None yet</span> },
          ]} />}
          {(showForm || replacing || (c !== null && !c.credentialsStored)) && (
            <>
              <ol className="int-steps" aria-label="Setup steps">{SETUP_STEPS.map(s => <li key={s}>{s}</li>)}</ol>
              <div className="sl-form">
                <Field label="Bot token" hint="Starts with xoxb-"><TextInput type="password" autoComplete="off" spellCheck={false} value={token} onChange={e => setToken(e.target.value)} /></Field>
                <Field label="Signing secret" hint="Basic Information, App Credentials"><TextInput type="password" autoComplete="off" spellCheck={false} value={secret} onChange={e => setSecret(e.target.value)} /></Field>
              </div>
              <p className="mg-note">{KEY_NOTE}</p>
            </>
          )}
          <div className="sl-actions">
            {(showForm || (c !== null && !c.credentialsStored)) && <Button variant="primary" disabled={busy || token.trim() === '' || secret.trim() === ''} onClick={saveCreds}>Connect and check with Slack</Button>}
            {c && c.status === 'Disabled' && c.credentialsStored && <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'enable' })}>Turn Slack on</Button>}
            {c && c.status === 'Active' && <Button disabled={busy} onClick={() => setConfirm({ kind: 'disable' })}>Turn Slack off</Button>}
            {c && c.status !== 'Revoked' && c.credentialsStored && !replacing && <Button disabled={busy} onClick={() => setReplacing(true)}>Replace the credentials</Button>}
            {c && replacing && <Button variant="primary" disabled={busy || token.trim() === '' || secret.trim() === ''} onClick={() => setConfirm({ kind: 'replace' })}>Replace the credentials</Button>}
            {c && replacing && <Button disabled={busy} onClick={() => { setReplacing(false); setToken(''); setSecret('') }}>Cancel</Button>}
            {c && c.status !== 'Revoked' && !replacing && <Button disabled={busy} onClick={() => setConfirm({ kind: 'revoke' })}>Revoke the connection</Button>}
          </div>
        </div>
      </Panel>

      {c && state.requestUrls && (
        <Panel title="In the Slack app" subtitle="Paste these addresses into the Slack app, and add the bot scopes.">
          <div className="mg-stack">
            <PropertyList items={[
              { label: 'Bot scopes', value: <span className="mg-mono">{state.scopes.join(', ')}</span> },
              { label: 'Slash command', value: <span className="mg-mono">{state.commandName}</span> },
              { label: 'Events', value: <span className="mg-mono">app_uninstalled, tokens_revoked</span> },
            ]} />
            <pre className="sl-url" tabIndex={0} aria-label="Slack request addresses">{`Events:       ${state.requestUrls.events}\nCommands:     ${state.requestUrls.commands}\nInteractions: ${state.requestUrls.interactions}`}</pre>
            <p className="mg-note">Slack signs every request with the signing secret. ReleaseOS refuses a request that is not signed, one older than five minutes, and one it has already handled.</p>
          </div>
        </Panel>
      )}

      {c && c.status !== 'Revoked' && (
        <Panel title="Channels" subtitle="Where announcements and status posts go. Invite the bot to each channel first. Use Slack’s channel id (it starts with C or G), and the name people know it by.">
          <div className="mg-stack">
            <div className="sl-form">
              <Field label="Announcement channel id"><TextInput autoComplete="off" value={annId} onChange={e => setAnnId(e.target.value)} /></Field>
              <Field label="Announcement channel name"><TextInput autoComplete="off" value={annName} onChange={e => setAnnName(e.target.value)} /></Field>
              <Field label="Status channel id"><TextInput autoComplete="off" value={statId} onChange={e => setStatId(e.target.value)} /></Field>
              <Field label="Status channel name"><TextInput autoComplete="off" value={statName} onChange={e => setStatName(e.target.value)} /></Field>
            </div>
            <div className="sl-actions">
              <Button disabled={busy} onClick={() => void act('Saving the channels', () => saveChannels(c.id, c.version, { announcementChannelId: annId, announcementChannelName: annName, statusChannelId: statId, statusChannelName: statName }), 'Channels saved.')}>Save the channels</Button>
            </div>
          </div>
        </Panel>
      )}

      {c && c.status !== 'Revoked' && (
        <Panel title="Post to Slack" subtitle="An announcement you write, or a release’s status built by ReleaseOS. You confirm the channel before anything is sent.">
          <div className="mg-stack">
            <div className="sl-form">
              <Field label="What to post"><SelectInput value={kind} onChange={e => setKind(e.target.value as PostKind)} options={[{ value: 'Announcement', label: 'An announcement' }, { value: 'Status', label: 'A release’s status' }]} /></Field>
              {kind === 'Status' && <Field label="Release"><SelectInput value={releaseId} onChange={e => setReleaseId(e.target.value)} options={[{ value: '', label: 'Choose a release' }, ...releases.map(r => ({ value: r.id, label: r.title }))]} /></Field>}
              {kind === 'Announcement' && <div className="wide"><Field label="Announcement" hint="Plain text. Slack’s @channel and links are shown as typed, not acted on."><textarea className="mg-input sl-text" maxLength={2800} value={text} onChange={e => setText(e.target.value)} /></Field></div>}
            </div>
            <div className="sl-actions">
              {blocked ? <DisabledAction reason={blocked}>Post to Slack</DisabledAction> : <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'post' })}>Post to Slack</Button>}
            </div>
          </div>
        </Panel>
      )}

      {c && (
        <Panel title="People" subtitle="A Slack user is matched to the ReleaseOS person with the same email the first time they use a button or command. An administrator can also link or revoke.">
          <div className="mg-stack">
            {state.links.length === 0
              ? <EmptyState title="Nobody linked yet">People are linked the first time they use /releaseos or a button.</EmptyState>
              : <div className="mg-tablewrap"><DataTable caption="Linked Slack users" columns={linkColumns} rows={state.links} rowKey={l => l.id} empty="None." /></div>}
            {c.status !== 'Revoked' && (
              <div className="sl-form">
                <Field label="Slack member id" hint="Slack’s profile menu, Copy member ID (starts with U or W)"><TextInput autoComplete="off" value={slackUser} onChange={e => setSlackUser(e.target.value)} /></Field>
                <Field label="ReleaseOS person"><SelectInput value={person} onChange={e => setPerson(e.target.value)} options={[{ value: '', label: 'Choose a person' }, ...people.map(p => ({ value: p.id, label: `${p.displayName} (${p.email})` }))]} /></Field>
                <Button disabled={busy || slackUser.trim() === '' || person === ''} onClick={() => void act('Linking', async () => { await linkPerson(c.id, slackUser.trim(), person); setSlackUser(''); setPerson('') }, 'The Slack user was linked.')}>Link this person</Button>
              </div>
            )}
          </div>
        </Panel>
      )}

      {c && (
        <Panel title="Messages" subtitle="What ReleaseOS asked Slack to post, newest first.">
          {state.messages.length === 0
            ? <EmptyState title="Nothing posted yet">An announcement or status post you confirm appears here.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Slack messages" columns={messageColumns} rows={state.messages} rowKey={m => m.id} empty="None." /></div>}
        </Panel>
      )}

      {c && (
        <Panel title="Requests from Slack" subtitle="Commands and buttons ReleaseOS received, who they ran as, and what happened. A refusal says why in words.">
          {state.events.length === 0
            ? <EmptyState title="No request yet">When someone uses /releaseos or a button, it is recorded here.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Requests from Slack" columns={eventColumns} rows={state.events} rowKey={e => e.id} empty="None." /></div>}
        </Panel>
      )}

      <ConfirmDialog open={confirm?.kind === 'enable'} title="Turn Slack on?" confirmLabel="Turn Slack on" pendingLabel="Checking with Slack…" pending={busy}
        onConfirm={() => c && void act('Turning Slack on', () => enableSlack(c.id, c.version), 'Slack is on.')} onCancel={() => setConfirm(null)}>{c && enableImpact(c.slackTeamName)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'disable'} title="Turn Slack off?" confirmLabel="Turn Slack off" pendingLabel="Turning off…" pending={busy}
        onConfirm={() => c && void act('Turning Slack off', () => disableSlack(c.id, c.version), 'Slack is off.')} onCancel={() => setConfirm(null)}>{c && disableImpact(c.slackTeamName)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'revoke'} title="Revoke the Slack connection?" confirmLabel="Revoke the connection" pendingLabel="Revoking…" destructive pending={busy}
        onConfirm={() => c && void act('Revoking', () => revokeSlack(c.id, c.version), 'The Slack connection was revoked.')} onCancel={() => setConfirm(null)}>{c && revokeImpact(c.slackTeamName)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'replace'} title="Replace the credentials?" confirmLabel="Replace" pendingLabel="Checking with Slack…" pending={busy}
        onConfirm={() => void saveCreds()} onCancel={() => setConfirm(null)}>{replaceImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'revokeLink'} title={confirm?.kind === 'revokeLink' ? `Revoke the link of ${confirm.row.userName ?? confirm.row.slackUserId}?` : ''} confirmLabel="Revoke link" pendingLabel="Revoking…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'revokeLink' && void act('Revoking the link', () => revokeLink(confirm.row.id, confirm.row.version), 'The link was revoked.')} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'revokeLink' && revokeLinkImpact(confirm.row.userName ?? confirm.row.slackUserId)}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'post'} title={channel ? `Post to #${channel.name}?` : 'Post to Slack?'} confirmLabel="Post to Slack" pendingLabel="Queuing…" pending={busy}
        onConfirm={() => channel && void act('Queuing', () => postMessage(kind === 'Status' ? { kind, subjectType: 'Release', subjectId: releaseId, confirmChannelId: channel.id } : { kind, text: text.trim(), confirmChannelId: channel.id }), 'Queued for Slack.').then(() => { if (kind === 'Announcement') setText('') })}
        onCancel={() => setConfirm(null)}>
        {c && channel && <>
          <p>{postImpact(channel.name, c.slackTeamName, kind)}</p>
          {kind === 'Announcement' ? <blockquote className="mg-note">{text.trim()}</blockquote> : <p className="mg-note">Release: {releaseTitle}</p>}
        </>}
      </ConfirmDialog>
    </div>
  )
}
