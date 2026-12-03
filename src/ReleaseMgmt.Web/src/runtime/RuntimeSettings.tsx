import { useCallback, useEffect, useState } from 'react'
import { KeyRound, PlugZap } from 'lucide-react'
import { ApiError, type Me } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, ErrorState, LoadingState, NoPermissionState, Notice, PageHeading, Panel, PropertyList, StatusChip } from '../ui'
import { Field, Problem, SelectInput, TextInput, When } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import './runtime.css'
import { clearAiKey, getRuntime, saveAiKey, setAiProvider, setPdfLicence, testAiKey } from './runtimeApi.ts'
import {
  CONFIRM_LICENCE, LICENCE_TERMS_URL, NO_LICENCE_YET, OUTCOME_WORD, TIER_WORDS, isAdminRole, keyState, licenceState, outcomeTone, providerName, sourceWords,
  type ConnectionResult, type RuntimeView,
} from './runtimeLogic.ts'

/**
 * Runtime settings (REOS-212), under Teams & settings. RTE and Release Manager only (the API's Admin policy: everyone else gets 403 and the sidebar has no entry). Two panels: the PDF licence tier, and the AI
 * provider and key. There is NO default licence: the person chooses one, and a confirmation dialog records that they checked eligibility (the audit row names them). A licence set by the deployment
 * (Pdf:QuestPdfLicense) wins and is shown read-only. The AI key is write-only: once saved the screen says only that one is saved, by whom and when; it can be replaced or cleared (asks first) and tested.
 * No checkbox, no switch: a status is a dot and words. Times are UTC with the person's own time beside them.
 */
const TRAIL = ['Management', 'Teams & settings', 'Runtime settings']
const WHO = 'Release Train Engineers and Release Managers'

export function RuntimeSettings({ me }: { me: Me }) {
  const admin = isAdminRole(me.roles)
  const [view, setView] = useState<RuntimeView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(!admin)
  const [tier, setTier] = useState('')
  const [provider, setProvider] = useState('')
  const [key, setKey] = useState('')
  const [problem, setProblem] = useState<{ where: 'pdf' | 'provider' | 'key'; message: string } | null>(null)
  const [result, setResult] = useState<ConnectionResult | null>(null)
  const [confirm, setConfirm] = useState<'licence' | 'clear' | null>(null)
  const { run, pending } = useAction()

  const load = useCallback(() => getRuntime().then(v => { setView(v); setProvider(p => p || v.ai.provider); setError(null) })
    .catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the runtime settings.')) }), [])
  useEffect(() => { if (admin) void load() }, [admin, load])

  if (denied) return <div className="os-page"><PageHeading trail={TRAIL} title="Runtime settings" /><NoPermissionState what="change runtime settings" who={WHO} /></div>
  if (error) return <div className="os-page"><PageHeading trail={TRAIL} title="Runtime settings" /><ErrorState what="The runtime settings" message={error} onRetry={() => void load()} /></div>
  if (!view) return <div className="os-page"><PageHeading trail={TRAIL} title="Runtime settings" /><LoadingState what="the runtime settings" /></div>

  const { pdf, ai } = view
  const busy = pending !== null
  const fail = (where: 'pdf' | 'provider' | 'key', e: unknown) => setProblem({ where, message: isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e) })
  const saveLicence = () => run('Saving the licence…', async () => {
    setProblem(null)
    try { const v = await setPdfLicence(tier); setView(v); setTier(''); setConfirm(null); announce(`PDF licence saved: ${v.pdf.tier}. PDF exports use it now.`) } catch (e) { setConfirm(null); fail('pdf', e) }
  })
  const saveProvider = () => run('Saving the provider…', async () => {
    setProblem(null)
    try { setView(await setAiProvider(provider)); announce('AI provider saved.') } catch (e) { fail('provider', e) }
  })
  const saveKey = () => run('Saving the key…', async () => {
    setProblem(null); setResult(null)
    try { setView(await saveAiKey(key)); setKey(''); announce('AI key saved. It will not be shown again.') } catch (e) { fail('key', e) }
  })
  const clearKey = () => run('Clearing the key…', async () => {
    setProblem(null); setResult(null)
    try { setView(await clearAiKey()); setConfirm(null); announce('AI key cleared.') } catch (e) { setConfirm(null); fail('key', e) }
  })
  const test = () => run('Testing…', async () => {
    setProblem(null); setResult(null)
    try { const r = await testAiKey(); setResult(r); announce(`Connection test: ${OUTCOME_WORD[r.outcome]}. ${r.message}`) } catch (e) { fail('key', e) }
  })

  const lic = licenceState(pdf)
  const ks = keyState(ai)
  const providerChanged = provider !== '' && provider !== ai.provider
  return (
    <div className="os-page">
      <PageHeading trail={TRAIL} title="Runtime settings"
        description="The PDF licence and the AI credential, set here instead of in a configuration file. Changes apply at once: no restart. Every change is recorded in the audit history." />
      <div className="rs-page">
        <Panel title="PDF licence" subtitle="QuestPDF draws every PDF export. Its licence is a legal choice of the organisation that runs ReleaseOS."
          meta={<StatusChip tone={lic.tone}>{lic.word}</StatusChip>}>
          <div className="mg-stack">
            {view.problem && <Notice tone="danger" title="The settings file has a problem">{view.problem}</Notice>}
            {pdf.state === 'SetByDeployment'
              ? <>
                  <Notice tone="info" title="Set by the deployment">
                    The licence is set in this host's configuration or environment (Pdf:QuestPdfLicense). That value wins, so it is read-only here. To change it, change the deployment configuration.
                  </Notice>
                  {pdf.problem && <Notice tone="danger" title="That value cannot be used">{pdf.problem}</Notice>}
                  <PropertyList items={[{ label: 'Licence tier', value: pdf.tier ?? 'None' }, { label: 'Set by', value: 'The deployment (configuration or environment)' }]} />
                </>
              : <>
                  {pdf.state === 'NotSet'
                    ? <Notice tone="warning" title="PDF exports are refused until a licence is chosen">{NO_LICENCE_YET}</Notice>
                    : <PropertyList items={[{ label: 'Licence tier', value: pdf.tier }, { label: 'Confirmed by', value: pdf.confirmedBy ?? 'Not recorded' }, { label: 'Confirmed on', value: <When iso={pdf.confirmedAt} /> }]} />}
                  <dl className="rs-tiers" aria-label="What each licence tier means">
                    {pdf.tiers.map(t => <div className="rs-tier" key={t}><dt>{TIER_WORDS[t]?.name ?? t}</dt><dd>{TIER_WORDS[t]?.text}</dd></div>)}
                  </dl>
                  <p className="mg-note">Read <a className="os-link" href={LICENCE_TERMS_URL} target="_blank" rel="noreferrer noopener">QuestPDF's licence terms (opens in a new tab)</a> before you choose. ReleaseOS does not check eligibility for you.</p>
                  <div className="rs-row">
                    <Field label="Licence tier" hint={pdf.state === 'SetHere' ? 'Choose another tier to change it.' : 'There is no default. Choose one.'}>
                      <SelectInput value={tier} onChange={e => setTier(e.target.value)} disabled={busy}
                        options={[{ value: '', label: 'Choose a licence tier…' }, ...pdf.tiers.filter(t => t !== pdf.tier).map(t => ({ value: t, label: TIER_WORDS[t]?.name ?? t }))]} />
                    </Field>
                    <Button variant="primary" disabled={busy || tier === ''} onClick={() => setConfirm('licence')}>Save licence…</Button>
                  </div>
                  {problem?.where === 'pdf' && <Problem message={problem.message} />}
                </>}
          </div>
        </Panel>

        <Panel title="AI credentials" subtitle="Which provider the AI features call, and the key they use. The monthly allowance and the module switches stay in the AI settings."
          meta={<StatusChip tone={ks.tone}>{ks.word}</StatusChip>}>
          <div className="mg-stack">
            <div className="rs-row">
              <Field label="Provider" hint={sourceWords(ai)}>
                <SelectInput value={provider || ai.provider} onChange={e => setProvider(e.target.value)} disabled={busy || ai.providerReadOnly}
                  options={ai.providers.includes(ai.provider) ? ai.providers.map(p => ({ value: p, label: providerName(p) })) : [ai.provider, ...ai.providers].map(p => ({ value: p, label: providerName(p) }))} />
              </Field>
              {!ai.providerReadOnly && <Button disabled={busy || !providerChanged} onClick={() => void saveProvider()}>Save provider</Button>}
            </div>
            {problem?.where === 'provider' && <Problem message={problem.message} />}

            {ai.keyRequired
              ? <>
                  <PropertyList items={[
                    { label: 'API key', value: ai.keyPresent ? 'Saved. It is never shown again.' : 'None saved' },
                    ...(ai.keyPresent ? [{ label: 'Last changed by', value: ai.keyChangedBy ?? 'Not recorded' }, { label: 'Last changed on', value: <When iso={ai.keyChangedAt} /> }] : []),
                  ]} />
                  <div className="rs-row">
                    <Field label={ai.keyPresent ? 'New API key' : 'API key'} hint="Write-only. It is stored protected on the host, never in the database or a configuration file, and no screen or log shows it.">
                      <TextInput type="password" autoComplete="off" spellCheck={false} value={key} onChange={e => setKey(e.target.value)} disabled={busy} />
                    </Field>
                    <Button variant="primary" icon={KeyRound} disabled={busy || key.trim() === ''} onClick={() => void saveKey()}>{ai.keyPresent ? 'Replace key' : 'Save key'}</Button>
                  </div>
                  <div className="mg-actions">
                    <Button icon={PlugZap} disabled={busy} onClick={() => void test()}>Test connection</Button>
                    {ai.keyPresent && <Button variant="destructive" disabled={busy} onClick={() => setConfirm('clear')}>Clear key…</Button>}
                  </div>
                  {problem?.where === 'key' && <Problem message={problem.message} />}
                  {result && <div className="rs-result" role="status"><StatusChip tone={outcomeTone(result.outcome)}>{OUTCOME_WORD[result.outcome]}</StatusChip><p className="rs-hint">{result.message}</p></div>}
                </>
              : <p className="mg-note">This provider needs no key. <Button disabled={busy} onClick={() => void test()}>Test connection</Button></p>}
            {!ai.keyRequired && result && <div className="rs-result" role="status"><StatusChip tone={outcomeTone(result.outcome)}>{OUTCOME_WORD[result.outcome]}</StatusChip><p className="rs-hint">{result.message}</p></div>}
          </div>
        </Panel>
      </div>

      <ConfirmDialog open={confirm === 'licence'} title={`Save the ${tier} licence?`} confirmLabel="Confirm and save licence" pendingLabel="Saving…" pending={busy} onConfirm={() => void saveLicence()} onCancel={() => setConfirm(null)}>
        <p>{CONFIRM_LICENCE}</p>
        <p>You are signed in as {me.name}. Saving records in the audit history that you confirmed this, with your name and the time. PDF exports use the licence from the next export, with no restart.</p>
      </ConfirmDialog>
      <ConfirmDialog open={confirm === 'clear'} destructive title="Clear the AI key?" confirmLabel="Clear key" pendingLabel="Clearing…" pending={busy} onConfirm={() => void clearKey()} onCancel={() => setConfirm(null)}>
        <p>The AI features stop working until a new key is saved. The key cannot be read back, so keep it somewhere safe if you may need it again.</p>
      </ConfirmDialog>
    </div>
  )
}
