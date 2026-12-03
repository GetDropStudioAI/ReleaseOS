import assert from 'node:assert/strict'
import { test } from 'node:test'
import { isAdminRole, isLicenceProblem, keyState, licenceState, outcomeTone, sourceWords, TIER_WORDS, type AiCredential, type PdfLicence } from '../src/runtime/runtimeLogic.ts'
import { navFor, pageName } from '../src/shell/nav.ts'

const pdf = (o: Partial<PdfLicence>): PdfLicence => ({ state: 'NotSet', tier: null, readOnly: false, ready: false, problem: null, confirmedBy: null, confirmedAt: null, tiers: ['Community', 'Professional', 'Enterprise'], ...o })
const ai = (o: Partial<AiCredential>): AiCredential => ({ provider: 'anthropic', providerSource: 'Default', providerReadOnly: false, providers: ['anthropic'], keyRequired: true, keyPresent: false, keyChangedBy: null, keyChangedAt: null, ...o })

test('the licence state is words and a tone, and nothing is chosen for the person', () => {
  assert.deepEqual(licenceState(pdf({})), { tone: 'warning', word: 'Not chosen' })
  assert.deepEqual(licenceState(pdf({ state: 'SetHere', tier: 'Community', ready: true })), { tone: 'success', word: 'Community chosen' })
  assert.match(licenceState(pdf({ state: 'SetByDeployment', tier: 'Enterprise', ready: true, readOnly: true })).word, /^Set by the deployment: Enterprise/)
  assert.equal(licenceState(pdf({ state: 'SetByDeployment', tier: 'Freeware', ready: false })).tone, 'danger')
  assert.deepEqual(Object.keys(TIER_WORDS), ['Community', 'Professional', 'Enterprise'])
})

test('the key state never carries a value: only whether one is saved', () => {
  assert.equal(keyState(ai({})).word, 'No key saved')
  assert.equal(keyState(ai({ keyPresent: true })).word, 'A key is saved')
  assert.equal(keyState(ai({ provider: 'fake', keyRequired: false })).tone, 'neutral')
  assert.match(sourceWords(ai({ providerSource: 'Deployment' })), /read-only/)
  assert.equal(outcomeTone('Works'), 'success'); assert.equal(outcomeTone('Refused'), 'danger'); assert.equal(outcomeTone('NoKey'), 'warning')
})

test('a licence refusal is recognised by its words, and only an administrator gets the link', () => {
  assert.ok(isLicenceProblem('The QuestPDF licence is not configured. An administrator chooses one in Runtime settings'))
  assert.ok(isLicenceProblem("Pdf:QuestPdfLicense is 'Freeware', which is not a QuestPDF licence tier."))
  assert.ok(!isLicenceProblem('The export could not be queued.')); assert.ok(!isLicenceProblem(null))
  assert.ok(isAdminRole(['RTE'])); assert.ok(isAdminRole(['ReleaseManager'])); assert.ok(!isAdminRole(['GovernanceOfficer'])); assert.ok(!isAdminRole(['Viewer']))
})

test('Runtime settings is in the sidebar for administrators only, right after Teams & settings', () => {
  const items = (roles: string[]) => navFor(roles).flatMap(g => g.items.map(i => i.label))
  assert.ok(items(['RTE']).includes('Runtime settings')); assert.ok(items(['ReleaseManager']).includes('Runtime settings'))
  for (const r of ['GovernanceOfficer', 'Viewer']) assert.ok(!items([r]).includes('Runtime settings'), r)
  const rte = items(['RTE'])
  assert.equal(rte[rte.indexOf('Teams & settings') + 1], 'Runtime settings')
  assert.equal(pageName('runtime-settings'), 'Runtime settings')
})
