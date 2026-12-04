import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the GitHub tab of Integrations (REOS-170): the shapes the API returns, the words of each state and each confirmation, and the summary of a manifest. Tested without a browser.
 * The GitHub App is read-only: the screen says so in words, and offers buttons and dialogs only (rule 9). A status is always a word beside the dot; times are UTC with the person's own time beside them (D44).
 */
export interface GhInstallation {
  id: string; installationId: number; appId: number; accountLogin: string; status: 'Active' | 'Suspended' | 'Removed'; permissions: Record<string, string>; readOnly: boolean; lastSyncedAt: string | null; version: number
}
export interface GhRepository { id: string; installationRowId: string; fullName: string; status: 'Active' | 'Unlinked'; lastSyncedAt: string | null; tags: number; pullRequests: number; version: number }
export interface GhState { keyStored: boolean; installations: GhInstallation[]; repositories: GhRepository[] }
export interface GhTag { name: string; sha: string; commitAt: string | null; releaseName: string | null; releasePublishedAt: string | null; prerelease: boolean }
export interface GhManifestItem { number: number; title: string; author: string | null; mergedAt: string; mergeCommitSha: string }
export interface GhManifest {
  id: string; trainId: string; repository: string; fromTag: string; toTag: string; fromSha: string; toSha: string; commitCount: number; pullRequestCount: number; builtBy: string; builtAt: string; items: GhManifestItem[]
}
export interface GhAppManifest { permissions: Record<string, string>; events: string[]; readOnly: boolean; manifestJson: string }

/** What the App asks GitHub for, in words. Shown beside the key, so an administrator sees the request before registering anything. */
export const READ_ONLY_WORDS = 'The App asks for read permissions only (Metadata, Pull requests, Contents) and never writes to a repository. An installation that holds a write or admin permission is refused.'
export const KEY_NOTE = 'The private key is kept only as an encrypted file on this host. It is never shown again, never stored in the database and never logged.'
export const MANIFEST_NOTE = 'Choose the release, the repository and two tags. The manifest lists the pull requests merged between them. It is stored as a snapshot linked to the release and appears in the next evidence pack; a rebuild is a new snapshot.'

/** Permission names as GitHub spells them are readable enough; this only joins them: "contents: read, metadata: read, pull_requests: read". */
export function permissionWords(p: Record<string, string>): string {
  const e = Object.entries(p).sort(([a], [b]) => a.localeCompare(b))
  return e.length === 0 ? 'none' : e.map(([k, v]) => `${k}: ${v}`).join(', ')
}

export interface StateWord { word: string; tone: Tone; detail: string }
export function installationState(i: Pick<GhInstallation, 'status' | 'readOnly'>): StateWord {
  if (i.status === 'Active' && i.readOnly) return { word: 'Active', tone: 'success', detail: 'Read-only, in use' }
  if (i.status === 'Suspended') return { word: 'Suspended', tone: 'warning', detail: 'Not read until it is refreshed or registered again' }
  if (i.status === 'Removed') return { word: 'Removed', tone: 'neutral', detail: 'Its repositories are unlinked' }
  return { word: 'Not read-only', tone: 'danger', detail: 'It holds a write or admin permission and is not used' }
}

export function repositoryState(r: Pick<GhRepository, 'status' | 'lastSyncedAt'>): StateWord {
  if (r.status === 'Unlinked') return { word: 'Unlinked', tone: 'neutral', detail: 'Events for it are ignored' }
  return r.lastSyncedAt ? { word: 'Linked', tone: 'success', detail: 'Tags and releases were read' } : { word: 'Not read yet', tone: 'warning', detail: 'Read its tags and releases before building a manifest' }
}

export const linkable = (s: GhState): GhRepository[] => s.repositories.filter(r => r.status === 'Active')
export const activeInstallations = (s: GhState): GhInstallation[] => s.installations.filter(i => i.status === 'Active')

export const shortSha = (sha: string) => sha.slice(0, 12)

/** "3 merged pull requests in 4 commits between v1.0.0 and v1.1.0" */
export function manifestSummary(m: Pick<GhManifest, 'pullRequestCount' | 'commitCount' | 'fromTag' | 'toTag'>): string {
  const p = `${m.pullRequestCount} merged pull request${m.pullRequestCount === 1 ? '' : 's'}`
  return `${p} in ${m.commitCount} commit${m.commitCount === 1 ? '' : 's'} between ${m.fromTag} and ${m.toTag}`
}

/** Why Build manifest is not offered, or null when it is. */
export function buildBlocked(a: { releaseId: string; repositoryId: string; from: string; to: string; tags: number }): string | null {
  if (a.releaseId === '') return 'Choose a release.'
  if (a.repositoryId === '') return 'Choose a repository.'
  if (a.tags < 2) return 'Read the repository’s tags first: a manifest needs two tags.'
  if (a.from === '' || a.to === '') return 'Choose both tags.'
  if (a.from === a.to) return 'Choose two different tags.'
  return null
}

export function tagOptions(tags: GhTag[]): { value: string; label: string }[] {
  return tags.map(t => ({ value: t.name, label: t.releaseName ? `${t.name} (release ${t.releaseName})` : t.name }))
}

export const removeInstallationImpact = (login: string, repos: number) =>
  `ReleaseOS stops reading ${login}. ${repos === 0 ? 'No repository is linked to it.' : `Its ${repos} linked ${repos === 1 ? 'repository is' : 'repositories are'} unlinked and events for ${repos === 1 ? 'it are' : 'them are'} ignored.`} Manifests already built are kept as evidence. Nothing is changed on GitHub.`
export const registerImpact = (id: string) => `ReleaseOS asks GitHub (a read) who installation ${id} belongs to and what it may do. It is recorded only if every permission is read. Nothing is changed on GitHub.`
export const syncImpact = (repo: string) => `ReleaseOS reads the tags and releases of ${repo} from GitHub. Nothing is changed on GitHub.`
export const buildImpact = (release: string, repo: string, from: string, to: string) =>
  `ReleaseOS reads GitHub (commits and merged pull requests of ${repo}) and stores the pull requests merged between ${from} and ${to} as a snapshot linked to ${release}. The next evidence pack for it includes the snapshot. Nothing is changed on GitHub.`
export const removeKeyImpact = 'ReleaseOS can no longer ask GitHub for anything on behalf of this workspace until a key is stored again. Installations, repositories and manifests are kept.'
