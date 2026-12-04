import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the ServiceNow write-back screen (REOS-169): the shapes the API returns, the words and tone of each state, the settings draft and what it needs before write-back can be on, and the words of each
 * confirmation. Tested without a browser. Selects, buttons and dialogs only (rule 9): a choice is a native select, the opt-in is a button that asks first, never a checkbox or a switch. Status is always a word beside the dot.
 */
export interface Settings {
  writeEnabled: boolean; requireApproval: boolean; changeType: string | null; changeModel: string | null; standardTemplateId: string | null; cabGateName: string | null
  enabledAt: string | null; enabledByUserId: string | null; version: number | null
}
export interface Overview { settings: Settings; hostEnabled: boolean; hasWriteCredentials: boolean }
export type Operation = 'Create' | 'Update' | 'Close'
export type WriteStatus = 'Pending' | 'Approved' | 'Applied' | 'Failed'
export interface ChangeRow {
  id: string; trainId: string; releaseKey: string | null; title: string | null; changeType: string; operation: Operation; changeNumber: string | null; status: WriteStatus; upToDate: boolean
  approvedAt: string | null; approvedByUserId: string | null; attemptCount: number; nextAttemptAt: string | null; lastError: string | null; appliedAt: string | null; closedAt: string | null; version: number
}
export type Approval = 'NotRequested' | 'Requested' | 'Approved' | 'Rejected'
export interface CabObservation { id: string; changeNumber: string; approval: Approval; rawApproval: string; changeState: string | null; evidenceHash: string; observedAt: string; gateId: string | null; gateName: string | null }
export interface CabInput { gateId: string; gateName: string; gateStatus: string; approval: Approval; observedAt: string; changeNumber: string; evidenceHash: string }
export interface TrainServiceNow { change: ChangeRow | null; observations: CabObservation[]; gateInput: CabInput | null; writebackOn: boolean }

export const CHANGE_TYPES = [{ value: '', label: 'Choose a change type' }, { value: 'normal', label: 'Normal change' }, { value: 'standard', label: 'Standard change (from a template)' }, { value: 'emergency', label: 'Emergency change' }]
export const APPROVAL_CHOICES = [{ value: 'yes', label: 'Each write waits for a person to approve it' }, { value: 'no', label: 'Writes go out as soon as they are queued' }]
export const CAB_NOTE = 'A CAB approval in ServiceNow is an input to a gate: it is shown beside the gate with the time it was read and a hash of ServiceNow’s answer. It never certifies, waives or fails a gate. A person does that.'
export const NO_HOST = 'ServiceNow write-back is switched off for the whole host (Connectors:ServiceNow:Writeback:Enabled is false), so nothing is written to or read from ServiceNow whatever is set here.'
export const NO_CLIENT = 'No OAuth client is stored for write-back. Enter the client id and secret of a ServiceNow application registry entry (client credentials grant); the secret is kept in the host’s protected store and is never shown again.'
export const IS_OFF = 'Write-back is off. Nothing is sent to ServiceNow and nothing is read from it until an administrator switches it on.'

const OPERATION_WORDS: Record<Operation, string> = { Create: 'Create the change request', Update: 'Update its text and planned dates', Close: 'Close it' }
export const operationWord = (o: Operation) => OPERATION_WORDS[o] ?? o

/** The word a write is shown with. A write that failed for good is danger; one that waits for a person is a warning; one ServiceNow holds is success. */
export function writeState(r: Pick<ChangeRow, 'status' | 'operation' | 'attemptCount' | 'nextAttemptAt' | 'upToDate'>): { word: string; tone: Tone; detail: string } {
  switch (r.status) {
    case 'Pending': return { word: 'Waiting for approval', tone: 'warning', detail: `${operationWord(r.operation)}: nothing is sent until a person approves` }
    case 'Approved':
      return r.nextAttemptAt
        ? { word: 'Waiting to retry', tone: 'warning', detail: `Attempt ${r.attemptCount} did not go through; the next try is after ${r.nextAttemptAt}` }
        : { word: 'Approved', tone: 'info', detail: `${operationWord(r.operation)}: goes out on the next pass` }
    case 'Applied': return { word: r.operation === 'Close' ? 'Closed' : 'Sent', tone: 'success', detail: r.operation === 'Close' ? 'ServiceNow holds the close' : r.operation === 'Create' ? 'The change request was created' : 'ServiceNow holds the latest text' }
    default: return { word: 'Failed', tone: 'danger', detail: 'ServiceNow refused it. Fix the cause in ServiceNow, then retry' }
  }
}

/** The CAB approval as words. Always a word beside the dot: an approval is never colour alone. */
export function cabState(a: Approval | null | undefined): { word: string; tone: Tone } {
  switch (a) {
    case 'Approved': return { word: 'CAB approved', tone: 'success' }
    case 'Rejected': return { word: 'CAB rejected', tone: 'danger' }
    case 'Requested': return { word: 'CAB approval requested', tone: 'warning' }
    case 'NotRequested': return { word: 'CAB approval not requested', tone: 'neutral' }
    default: return { word: 'No CAB reading yet', tone: 'neutral' }
  }
}

export const settingsState = (s: Pick<Settings, 'writeEnabled'>): { word: string; tone: Tone } => (s.writeEnabled ? { word: 'On', tone: 'success' } : { word: 'Off', tone: 'neutral' })

export interface Draft { changeType: string; changeModel: string; standardTemplateId: string; cabGateName: string; approval: 'yes' | 'no' }
export const draftOf = (s: Settings): Draft => ({ changeType: s.changeType ?? '', changeModel: s.changeModel ?? '', standardTemplateId: s.standardTemplateId ?? '', cabGateName: s.cabGateName ?? '', approval: s.requireApproval ? 'yes' : 'no' })
export const isDirty = (s: Settings, d: Draft) => {
  const a = draftOf(s)
  return a.changeType !== d.changeType || a.changeModel !== d.changeModel.trim().toLowerCase() || a.standardTemplateId !== d.standardTemplateId.trim().toLowerCase() || a.cabGateName !== d.cabGateName.trim() || a.approval !== d.approval
}
const SYS_ID = /^[0-9a-f]{32}$/
export const isSysId = (s: string) => SYS_ID.test(s.trim().toLowerCase())

/** What is wrong with the draft, in words, or null. Write-back needs a type and a model; a standard change needs its template; a typed sys_id must be one. */
export function problemWith(d: Draft): string | null {
  if (d.changeType === '') return 'Choose the change type. ReleaseOS never picks a default.'
  if (d.changeModel.trim() === '') return 'Enter the change model: the 32-character sys_id of a change model (chg_model) in ServiceNow.'
  if (!isSysId(d.changeModel)) return 'The change model is a 32-character sys_id (letters a to f and digits).'
  if (d.changeType === 'standard' && d.standardTemplateId.trim() === '') return 'A standard change is made from a template: enter the template’s 32-character sys_id.'
  if (d.standardTemplateId.trim() !== '' && !isSysId(d.standardTemplateId)) return 'The template is a 32-character sys_id (letters a to f and digits).'
  if (d.cabGateName.trim().length > 100) return 'The CAB gate name is at most 100 characters.'
  return null
}

/** The body for PUT /connectors/ServiceNow/writeback: only what is typed, trimmed; empty strings clear a value on the server. */
export const settingsBody = (d: Draft) => ({ changeType: d.changeType, changeModel: d.changeModel.trim(), standardTemplateId: d.changeType === 'standard' ? d.standardTemplateId.trim() : '', cabGateName: d.cabGateName.trim(), requireApproval: d.approval === 'yes' })

export const switchOnImpact = (d: Pick<Draft, 'changeType' | 'approval'>) =>
  `From now on ReleaseOS can create, update and close ServiceNow ${d.changeType} change requests for releases a person asks for, and reads each one’s CAB approval back as an input to a gate. ${d.approval === 'yes' ? 'Every write waits for a person to approve it.' : 'Writes go out as soon as they are queued, without a person approving each one.'} Nothing is sent to ServiceNow until a release is asked for.`
export const switchOffImpact = 'Nothing more is sent to ServiceNow and nothing is read from it. Change requests already made stay in ServiceNow as they are, and the settings are kept.'
export const requestImpact = (label: string, approval: boolean) =>
  `ReleaseOS will ask ServiceNow to create a change request for ${label}. ${approval ? 'It waits for a person to approve before anything is sent.' : 'It is sent on the next pass.'} Afterwards its text and planned dates follow the release, and it is closed when the release completes or is aborted.`
export const approveImpact = (n: number) => `${n} ${n === 1 ? 'write is' : 'writes are'} approved and go to ServiceNow on the next pass: change requests are created, updated or closed there.`
export const runImpact = 'ReleaseOS contacts ServiceNow now: it queues what changed, sends what is approved and reads each open change request’s CAB approval. This is what the timer does every 30 seconds.'
export const clearImpact = 'The stored OAuth client is deleted. Nothing more can be written to ServiceNow until a client is entered again; queued writes wait.'

/** The release a person picks for a change request: not finished, not archived, and without one already. */
export function askable<T extends { id: string; status: string }>(releases: T[], rows: Pick<ChangeRow, 'trainId'>[]): T[] {
  const have = new Set(rows.map(r => r.trainId))
  return releases.filter(r => r.status !== 'Complete' && r.status !== 'Aborted' && !have.has(r.id))
}

export const releaseLabel = (key: string | null, title: string | null) => [key, title].filter(Boolean).join(' ') || 'a release'

/** Newest first: the observation that is the gate input is the first one. */
export const latestApproval = (o: CabObservation[]): Approval | null => o[0]?.approval ?? null
