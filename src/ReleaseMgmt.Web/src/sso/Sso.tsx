import { useCallback, useEffect, useState } from 'react'
import { ApiError } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, PropertyList, StatusChip, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput } from '../mgmt/forms.tsx'
import { usePlanLimit } from '../billing/PlanLimit.tsx'   // REOS-203: a plan refusal (SSO and SCIM are plan features) names the way up
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './sso.css'
import { activate, addCertificate, clearSecret, createScimToken, deleteMapping, disable, enforce, getSso, importMetadata, retireCertificate, revokeScimToken, saveProvider, setMapping, setSecret, unenforce } from './ssoApi.ts'
import {
  MAPPING_NOTE, PROTOCOLS, SCIM_NOTE, SECRET_NOTE, activateBlocked, activateImpact, certState, changeMappingImpact, connectionState, deprovisionNote, disableImpact, enforceBlocked, enforceImpact, formOf, mappingError, protocolLabel,
  providerError, removeMappingImpact, retireImpact, revokeImpact, roleLabel, tokenState, trustedCertificates, type Cert, type Mapping, type SaveProvider, type ScimToken, type SsoState,
} from './ssoLogic.ts'

/**
 * Single sign-on and provisioning (REOS-200, D45, D66), a tab of Integrations. RTE and Release Manager only (the API's Admin policy), for the signed-in person's own organisation: the organisation is never chosen on this screen.
 * Set up the identity provider (OpenID Connect or SAML), say which groups give which role (no group, no role), turn the connection on, enforce it (not before you have signed in through it yourself), and create the SCIM token the
 * identity provider provisions people with. Every action that changes who can sign in asks first; a status is a word beside the dot; no checkbox or switch; no secret is ever shown, the client secret is write-only and a SCIM token is
 * shown once. Times are UTC with your own beside them.
 */
const WHO = 'Release Train Engineers and Release Managers'
type Confirm =
  | { kind: 'activate' } | { kind: 'disable' } | { kind: 'enforce' } | { kind: 'unenforce' } | { kind: 'retire'; row: Cert } | { kind: 'revoke'; row: ScimToken }
  | { kind: 'unmap'; row: Mapping } | { kind: 'map'; group: string; role: string } | { kind: 'clearSecret' } | null
const EXPIRY: { value: string; label: string; days: number | null }[] = [{ value: 'never', label: 'Does not expire', days: null }, { value: '90', label: '90 days', days: 90 }, { value: '365', label: '1 year', days: 365 }]

export function Sso() {
  const [state, setState] = useState<SsoState | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const limit = usePlanLimit()
  const [form, setForm] = useState<SaveProvider | null>(null)
  const [secret, setSecretText] = useState('')
  const [metadata, setMetadata] = useState('')
  const [pem, setPem] = useState('')
  const [group, setGroup] = useState('')
  const [role, setRole] = useState('')
  const [tokenName, setTokenName] = useState('')
  const [expiry, setExpiry] = useState('never')
  const [shown, setShown] = useState<{ name: string; secret: string } | null>(null)
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null

  const load = useCallback(() => getSso().then(s => { setState(s); setForm(f => f ?? formOf(s.provider)); setError(null) })
    .catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the single sign-on settings.')) }), [])
  useEffect(() => { void load() }, [load])

  const fail = (e: unknown) => { if (limit.capture(e)) { setProblem(null); return }; setProblem(isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e)); if (isConflict(e)) { setForm(null); void load() } }
  const act = (label: string, fn: () => Promise<unknown>, done: string, reform = false) => run(label, async () => {
    setProblem(null); limit.clear()
    try { await fn(); announce(done); if (reform) setForm(null); await load(); setConfirm(null) } catch (e) { fail(e); setConfirm(null) }
  })

  if (denied) return <NoPermissionState what="manage single sign-on" who={WHO} />
  if (error) return <ErrorState what="The single sign-on settings" message={error} onRetry={() => void load()} />
  if (!state || !form) return <LoadingState what="the single sign-on settings" />

  const p = state.provider
  const cs = connectionState(p)
  const now = new Date()
  const set = <K extends keyof SaveProvider>(k: K, v: SaveProvider[K]) => setForm({ ...form, [k]: v })
  const locked = p?.status === 'Active'
  const activateWhy = activateBlocked(state)
  const enforceWhy = enforceBlocked(state)
  const trusted = trustedCertificates(state)
  const roleOptions = [{ value: '', label: 'Choose a role' }, ...state.roles.map(r => ({ value: r, label: roleLabel(r) }))]
  const slugBlockedByWorkspace = state.workspaces.length === 0

  const save = () => {
    const bad = providerError(form)
    if (bad) { setProblem(bad); return }
    void act('Saving', () => saveProvider(form, p?.version), 'Connection saved.', true)
  }
  const addMap = () => {
    const bad = mappingError(group, role, state.roles)
    if (bad) { setProblem(bad); return }
    if (state.mappings.some(m => m.externalGroup === group.trim())) setConfirm({ kind: 'map', group: group.trim(), role })
    else void act('Adding', async () => { await setMapping(group.trim(), role); setGroup(''); setRole('') }, 'Mapping added.')
  }
  const makeToken = () => run('Creating the token', async () => {
    setProblem(null); limit.clear()
    try {
      const days = EXPIRY.find(x => x.value === expiry)?.days ?? null
      const r = await createScimToken(tokenName.trim(), days === null ? null : new Date(Date.now() + days * 86_400_000).toISOString())
      setShown({ name: r.token.name, secret: r.secret }); setTokenName(''); announce('SCIM token created. Copy it now: it is shown once.'); await load()
    } catch (e) { fail(e) }
  })

  const certColumns: Column<Cert>[] = [
    { key: 'subject', header: 'Certificate', cell: c => <TwoLine primary={c.subject ?? 'Certificate'} secondary={<span className="mg-mono">{c.thumbprint.slice(0, 32)}…</span>} /> },
    { key: 'state', header: 'Status', cell: c => { const s = certState(c, now); return <><StatusChip tone={s.tone}>{s.word}</StatusChip> <span className="os-muted">{s.detail}</span></> } },
    { key: 'valid', header: 'Valid until', cell: c => <Time at={c.notAfterAt} /> },
    { key: 'act', header: 'Actions', cell: c => c.status === 'Active' ? <Button disabled={busy} onClick={() => setConfirm({ kind: 'retire', row: c })}>Retire</Button> : null },
  ]
  const mapColumns: Column<Mapping>[] = [
    { key: 'g', header: 'Group', cell: m => <span className="mg-mono">{m.externalGroup}</span> },
    { key: 'r', header: 'Role', cell: m => roleLabel(m.role) },
    { key: 'a', header: 'Actions', cell: m => <Button disabled={busy} onClick={() => setConfirm({ kind: 'unmap', row: m })}>Remove</Button> },
  ]
  const tokenColumns: Column<ScimToken>[] = [
    { key: 'n', header: 'Token', cell: t => <TwoLine primary={t.name} secondary={<span className="mg-mono">{t.prefix}…</span>} /> },
    { key: 's', header: 'Status', cell: t => { const s = tokenState(t); return <><StatusChip tone={s.tone}>{s.word}</StatusChip> <span className="os-muted">{s.detail}</span></> } },
    { key: 'e', header: 'Expires', cell: t => t.expiresAt ? <Time at={t.expiresAt} /> : <span className="os-muted">Never</span> },
    { key: 'u', header: 'Last used', cell: t => t.lastUsedAt ? <Time at={t.lastUsedAt} /> : <span className="os-muted">Never</span> },
    { key: 'a', header: 'Actions', cell: t => t.state === 'Active' ? <Button disabled={busy} onClick={() => setConfirm({ kind: 'revoke', row: t })}>Revoke</Button> : null },
  ]

  return (
    <div className="mg-stack">
      <Notice tone="info" title="Your organisation’s own sign-in">People of this organisation sign in through your identity provider and are removed when it removes them. A person gets a role only from a group listed below; there is no default role.</Notice>
      {limit.node}
      {problem && <Problem message={problem} />}
      <div className="sso-metrics">
        <MetricCard label="Connection" value={cs.word} detail={p ? `${protocolLabel(p.protocol)}: ${p.displayName}` : 'Not set up'} tone={cs.tone} />
        <MetricCard label={p?.protocol === 'Saml' ? 'Trusted certificates' : 'Client secret'} value={p?.protocol === 'Saml' ? trusted.length : p?.secretSet ? 'Stored' : 'Not stored'} detail={p?.protocol === 'Saml' ? 'Responses must be signed by one of them' : 'An encrypted file on this host'} tone="neutral" />
        <MetricCard label="Group mappings" value={state.mappings.length} detail="Group-to-role rules" tone="neutral" />
        <MetricCard label="Provisioned people" value={state.scimUsers} detail={`${state.scimGroups} group${state.scimGroups === 1 ? '' : 's'} pushed by SCIM; ${state.boundPeople} signed in through the connection`} tone="neutral" />
      </div>

      <Panel title="Connection" subtitle={cs.detail}>
        <div className="mg-stack">
          <div className="sso-form">
            <Field label="Protocol" hint={locked ? 'Turn the connection off to change it' : undefined}>
              <SelectInput value={form.protocol} disabled={locked} onChange={e => set('protocol', e.target.value as SaveProvider['protocol'])} options={PROTOCOLS} />
            </Field>
            <Field label="Name" hint="Shown to your administrators, for example “Acme Entra ID”"><TextInput autoComplete="off" value={form.displayName} onChange={e => set('displayName', e.target.value)} /></Field>
            <Field label={form.protocol === 'Oidc' ? 'Issuer' : 'Entity ID'} hint={form.protocol === 'Oidc' ? 'The https address the ID token names as its issuer' : 'The identity provider’s entity ID'}>
              <TextInput autoComplete="off" value={form.issuer} disabled={locked} onChange={e => set('issuer', e.target.value)} /></Field>
            {form.protocol === 'Oidc'
              ? <Field label="Client id" hint="The application id the identity provider gave this app"><TextInput autoComplete="off" value={form.clientId ?? ''} onChange={e => set('clientId', e.target.value)} /></Field>
              : <Field label="Single sign-on address" hint="https; the identity provider’s HTTP-Redirect address"><TextInput autoComplete="off" value={form.ssoUrl ?? ''} onChange={e => set('ssoUrl', e.target.value)} /></Field>}
            <Field label="Group claim" hint="The claim or attribute that carries a person’s groups"><TextInput autoComplete="off" value={form.groupClaim} onChange={e => set('groupClaim', e.target.value)} /></Field>
            <Field label="Clock skew allowed (seconds)" hint="0 to 300"><TextInput inputMode="numeric" autoComplete="off" value={String(form.clockSkewSeconds)} onChange={e => set('clockSkewSeconds', Number(e.target.value.replace(/\D/g, '')) || 0)} /></Field>
            <Field label="Workspace people join" hint="Where people provisioned by sign-in or SCIM get their role">
              <SelectInput value={form.defaultWorkspaceId} onChange={e => set('defaultWorkspaceId', e.target.value)} options={[{ value: '', label: 'The oldest workspace' }, ...state.workspaces.map(w => ({ value: w.id, label: w.name }))]} /></Field>
          </div>
          <div className="sso-actions">
            <Button variant="primary" disabled={busy || slugBlockedByWorkspace} onClick={save}>{p ? 'Save changes' : 'Save connection'}</Button>
          </div>

          {p?.protocol === 'Oidc' && (
            <div className="mg-stack">
              <Field label="Client secret" hint={SECRET_NOTE}>
                <TextInput type="password" autoComplete="new-password" value={secret} onChange={e => setSecretText(e.target.value)} />
              </Field>
              <div className="sso-actions">
                <Button disabled={busy || secret.trim() === ''} onClick={() => void act('Storing the secret', async () => { await setSecret(secret); setSecretText('') }, 'The client secret is stored.')}>{p.secretSet ? 'Replace the secret' : 'Store the secret'}</Button>
                {p.secretSet && <Button disabled={busy} onClick={() => setConfirm({ kind: 'clearSecret' })}>Remove the secret</Button>}
              </div>
            </div>
          )}

          {p?.protocol === 'Saml' && (
            <div className="mg-stack">
              <h3 className="mg-subhead">Signing certificates</h3>
              {state.certificates.length === 0
                ? <EmptyState title="No certificate yet">Import the identity provider’s metadata, or add its signing certificate. Responses are accepted only when signed by a certificate on this list.</EmptyState>
                : <div className="mg-tablewrap"><DataTable caption="Signing certificates" columns={certColumns} rows={state.certificates} rowKey={c => c.id} empty="None." /></div>}
              <p className="mg-note">To rotate: add the new certificate first (both are trusted together), switch the identity provider over, then retire the old one.</p>
            </div>
          )}
          {(!p || p.protocol === 'Saml') && (
            <div className="sso-form">
              <div className="wide"><Field label="Identity provider metadata (SAML)" hint="Paste the XML. The app never fetches it. It sets the entity ID and single sign-on address and adds its signing certificates.">
                <textarea className="mg-input sso-area" autoComplete="off" spellCheck={false} value={metadata} onChange={e => setMetadata(e.target.value)} /></Field></div>
              <div className="sso-actions"><Button disabled={busy || metadata.trim() === ''} onClick={() => void act('Importing', async () => { await importMetadata(metadata); setMetadata('') }, 'Metadata imported.', true)}>Import metadata</Button></div>
            </div>
          )}
          {p?.protocol === 'Saml' && (
            <div className="sso-form">
              <div className="wide"><Field label="Add a signing certificate" hint="The public certificate (PEM). A private key is refused.">
                <textarea className="mg-input sso-area" autoComplete="off" spellCheck={false} placeholder="-----BEGIN CERTIFICATE-----" value={pem} onChange={e => setPem(e.target.value)} /></Field></div>
              <div className="sso-actions"><Button disabled={busy || pem.trim() === ''} onClick={() => void act('Adding', async () => { await addCertificate(pem); setPem('') }, 'Certificate added.')}>Add certificate</Button></div>
            </div>
          )}
        </div>
      </Panel>

      <Panel title="What to give your identity provider" subtitle="Register this app there with these addresses.">
        <PropertyList items={[
          { label: 'Sign-in address (give this to people)', value: <span className="sso-copy">{state.urls.login}</span> },
          ...(form.protocol === 'Oidc'
            ? [{ label: 'Redirect address', value: <span className="sso-copy">{state.urls.oidcRedirect}</span> }]
            : [{ label: 'Entity ID (audience)', value: <span className="sso-copy">{state.urls.entityId}</span> }, { label: 'Assertion consumer address (HTTP-POST)', value: <span className="sso-copy">{state.urls.acs}</span> }, { label: 'Metadata', value: <span className="sso-copy">{state.urls.metadata}</span> }]),
        ]} />
      </Panel>

      <Panel title="Turn on" subtitle="Turning a connection on checks it first. Enforcing it closes every other way in for your people.">
        <div className="mg-stack">
          <div className="sso-actions">
            {activateWhy ? <DisabledAction reason={activateWhy}>Turn on</DisabledAction> : <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'activate' })}>Turn on</Button>}
            {p?.status === 'Active' && <Button disabled={busy} onClick={() => setConfirm({ kind: 'disable' })}>Turn off</Button>}
            {p?.enforceSso
              ? <Button disabled={busy} onClick={() => setConfirm({ kind: 'unenforce' })}>Stop enforcing</Button>
              : enforceWhy ? <DisabledAction reason={enforceWhy}>Enforce single sign-on</DisabledAction> : <Button disabled={busy} onClick={() => setConfirm({ kind: 'enforce' })}>Enforce single sign-on</Button>}
          </div>
          {p && <StatusLine word={cs.word} tone={cs.tone} detail={cs.detail} />}
        </div>
      </Panel>

      <Panel title="Group to role" subtitle={MAPPING_NOTE}>
        <div className="mg-stack">
          <div className="sso-inline">
            <Field label="Group" hint="Exactly as the identity provider sends it (a name or an object id)"><TextInput autoComplete="off" value={group} onChange={e => setGroup(e.target.value)} /></Field>
            <Field label="Role"><SelectInput value={role} onChange={e => setRole(e.target.value)} options={roleOptions} /></Field>
            <Button disabled={busy || group.trim() === '' || role === ''} onClick={addMap}>Add mapping</Button>
          </div>
          {state.mappings.length === 0
            ? <EmptyState title="No mapping yet">Until a group is listed here nobody gets a role, and nobody can sign in through the connection.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Group-to-role mappings" columns={mapColumns} rows={state.mappings} rowKey={m => m.id} empty="None." /></div>}
        </div>
      </Panel>

      <Panel title="Provisioning (SCIM)" subtitle="Let the identity provider add and remove people and groups itself.">
        <div className="mg-stack">
          <PropertyList items={[{ label: 'SCIM address', value: <span className="sso-copy">{state.urls.scim}</span> }, { label: 'When someone is removed', value: deprovisionNote(state.deprovisioning) }]} />
          <p className="mg-note">{SCIM_NOTE}</p>
          {shown && (
            <Notice tone="warning" title={`Copy the token ${shown.name} now`}>
              <span className="sso-copy" aria-label="New SCIM token">{shown.secret}</span>
              <p className="mg-note">It will not be shown again. Give it to the identity provider as its bearer token.</p>
              <Button onClick={() => setShown(null)}>I have copied it</Button>
            </Notice>
          )}
          <div className="sso-inline">
            <Field label="Token name" hint="What uses it, for example “Entra provisioning”"><TextInput autoComplete="off" value={tokenName} onChange={e => setTokenName(e.target.value)} /></Field>
            <Field label="Expires"><SelectInput value={expiry} onChange={e => setExpiry(e.target.value)} options={EXPIRY.map(x => ({ value: x.value, label: x.label }))} /></Field>
            <Button disabled={busy || tokenName.trim() === ''} onClick={() => void makeToken()}>Create token</Button>
          </div>
          {state.scimTokens.length === 0
            ? <EmptyState title="No SCIM token yet">Create one to let the identity provider provision people.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="SCIM tokens" columns={tokenColumns} rows={state.scimTokens} rowKey={t => t.id} empty="None." /></div>}
        </div>
      </Panel>

      <ConfirmDialog open={confirm?.kind === 'activate'} title="Turn the connection on?" confirmLabel="Turn on" pendingLabel="Checking and turning on…" pending={busy}
        onConfirm={() => p && void act('Turning on', () => activate(p.version), 'The connection is on.')} onCancel={() => setConfirm(null)}>{p && activateImpact(p)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'disable'} title="Turn the connection off?" confirmLabel="Turn off" pendingLabel="Turning off…" destructive pending={busy}
        onConfirm={() => p && void act('Turning off', () => disable(p.version), 'The connection is off.')} onCancel={() => setConfirm(null)}>{p && disableImpact(p)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'enforce'} title="Enforce single sign-on?" confirmLabel="Enforce" pendingLabel="Enforcing…" destructive pending={busy}
        onConfirm={() => p && void act('Enforcing', () => enforce(p.version), 'Single sign-on is enforced.')} onCancel={() => setConfirm(null)}>{enforceImpact}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'unenforce'} title="Stop enforcing single sign-on?" confirmLabel="Stop enforcing" pendingLabel="Saving…" pending={busy}
        onConfirm={() => p && void act('Saving', () => unenforce(p.version), 'Single sign-on is no longer enforced.')} onCancel={() => setConfirm(null)}>The other ways in are open again for your people. The connection stays on.</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'retire'} title="Retire this certificate?" confirmLabel="Retire certificate" pendingLabel="Retiring…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'retire' && void act('Retiring', () => retireCertificate(confirm.row.id, confirm.row.version), 'Certificate retired.')} onCancel={() => setConfirm(null)}>{confirm?.kind === 'retire' && retireImpact(confirm.row)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'revoke'} title="Revoke this token?" confirmLabel="Revoke token" pendingLabel="Revoking…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'revoke' && void act('Revoking', () => revokeScimToken(confirm.row.id, confirm.row.version), 'Token revoked.')} onCancel={() => setConfirm(null)}>{confirm?.kind === 'revoke' && revokeImpact(confirm.row)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'unmap'} title="Remove this mapping?" confirmLabel="Remove mapping" pendingLabel="Removing…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'unmap' && void act('Removing', () => deleteMapping(confirm.row.id, confirm.row.version), 'Mapping removed.')} onCancel={() => setConfirm(null)}>{confirm?.kind === 'unmap' && removeMappingImpact(confirm.row)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'map'} title="Change this mapping?" confirmLabel="Change role" pendingLabel="Changing…" pending={busy}
        onConfirm={() => confirm?.kind === 'map' && void act('Changing', async () => { await setMapping(confirm.group, confirm.role); setGroup(''); setRole('') }, 'Mapping changed.')} onCancel={() => setConfirm(null)}>{confirm?.kind === 'map' && changeMappingImpact(confirm.group, confirm.role)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'clearSecret'} title="Remove the client secret?" confirmLabel="Remove the secret" pendingLabel="Removing…" destructive pending={busy}
        onConfirm={() => void act('Removing the secret', () => clearSecret(), 'The client secret was removed.')} onCancel={() => setConfirm(null)}>The file is deleted. If the identity provider needs a secret for this app, sign-in fails until you store one again.</ConfirmDialog>
    </div>
  )
}

function StatusLine({ word, tone, detail }: { word: string; tone: Parameters<typeof StatusChip>[0]['tone']; detail: string }) {
  return <p><StatusChip tone={tone}>{word}</StatusChip> <span className="os-muted">{detail}</span></p>
}
