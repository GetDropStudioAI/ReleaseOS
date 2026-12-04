import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of the Single sign-on tab (REOS-200): the shapes the API returns, the word and tone of each state (a status is always a word beside the dot), what each confirmation says it will do, and what is
 * not allowed yet and why. Tested without a browser (tests-unit/sso.test.ts). Nothing here ever holds a secret: the API never returns one.
 */
export type Protocol = 'Oidc' | 'Saml'
export interface Idp {
  id: string; protocol: Protocol; status: 'Draft' | 'Active' | 'Disabled'; displayName: string; issuer: string | null; clientId: string | null; ssoUrl: string | null; groupClaim: string
  enforceSso: boolean; clockSkewSeconds: number; defaultWorkspaceId: string | null; secretSet: boolean; secretSetAt: string | null; version: number
}
export interface Cert { id: string; thumbprint: string; subject: string | null; notBeforeAt: string; notAfterAt: string; status: 'Active' | 'Retired'; addedAt: string; retiredAt: string | null; expired: boolean; version: number }
export interface Mapping { id: string; externalGroup: string; role: string; version: number }
export interface ScimToken { id: string; name: string; prefix: string; expiresAt: string | null; state: 'Active' | 'Expired' | 'Revoked'; createdAt: string; lastUsedAt: string | null; revokedAt: string | null; version: number }
export interface WorkspaceChoice { id: string; name: string; slug: string }
export interface SsoState {
  provider: Idp | null; certificates: Cert[]; mappings: Mapping[]; scimTokens: ScimToken[]; tenantId: string; tenantSlug: string; workspaces: WorkspaceChoice[]
  scimUsers: number; scimGroups: number; boundPeople: number; roles: string[]
  urls: { login: string; acs: string; metadata: string; oidcRedirect: string; entityId: string; scim: string }
  deprovisioning: { sessionRecheckSeconds: number; absoluteSessionHours: number }
}
export interface SaveProvider { protocol: Protocol; displayName: string; issuer: string; clientId?: string; ssoUrl?: string; groupClaim: string; clockSkewSeconds: number; defaultWorkspaceId: string }

export const PROTOCOLS: { value: Protocol; label: string }[] = [{ value: 'Oidc', label: 'OpenID Connect' }, { value: 'Saml', label: 'SAML 2.0' }]
export const protocolLabel = (p: Protocol) => PROTOCOLS.find(x => x.value === p)?.label ?? p
export const ROLE_LABELS: Record<string, string> = { Viewer: 'Viewer', ReleaseManager: 'Release Manager', RTE: 'Release Train Engineer', GovernanceOfficer: 'Governance Officer' }
export const roleLabel = (r: string) => ROLE_LABELS[r] ?? r

export interface Word { word: string; tone: Tone; detail: string }

export function connectionState(p: Idp | null): Word {
  if (!p) return { word: 'Not set up', tone: 'neutral', detail: 'Nobody can sign in through your identity provider yet.' }
  if (p.status === 'Active') return p.enforceSso
    ? { word: 'Active, enforced', tone: 'success', detail: 'Everyone in the organisation signs in through it; every other way in is closed.' }
    : { word: 'Active', tone: 'success', detail: 'People can sign in through it. Other ways in are still open.' }
  if (p.status === 'Disabled') return { word: 'Off', tone: 'warning', detail: 'Turned off. Sign-in through it is refused; enforcement is off with it.' }
  return { word: 'Draft', tone: 'neutral', detail: 'Saved, not on yet.' }
}

export const DAY = 86_400_000
export const EXPIRING_DAYS = 30

export function certState(c: Cert, now: Date): Word {
  if (c.status === 'Retired') return { word: 'Retired', tone: 'neutral', detail: 'No longer trusted.' }
  if (c.expired || Date.parse(c.notAfterAt) <= now.getTime()) return { word: 'Expired', tone: 'danger', detail: 'Still trusted: add the new certificate, then retire this one.' }
  const days = Math.floor((Date.parse(c.notAfterAt) - now.getTime()) / DAY)
  if (days <= EXPIRING_DAYS) return { word: 'Expires soon', tone: 'warning', detail: `${days} day${days === 1 ? '' : 's'} left: add the new certificate before then.` }
  return { word: 'Trusted', tone: 'success', detail: `Valid for ${days} more days.` }
}

export function tokenState(t: ScimToken): Word {
  if (t.state === 'Revoked') return { word: 'Revoked', tone: 'neutral', detail: 'Refused.' }
  if (t.state === 'Expired') return { word: 'Expired', tone: 'danger', detail: 'Refused. Create a new token and give it to the identity provider.' }
  return { word: 'Active', tone: 'success', detail: t.lastUsedAt ? 'In use.' : 'Not used yet.' }
}

export const trustedCertificates = (s: SsoState) => s.certificates.filter(c => c.status === 'Active')

/** Why turning the connection on is not possible yet, or null. */
export function activateBlocked(s: SsoState): string | null {
  const p = s.provider
  if (!p) return 'Save the connection first.'
  if (p.status === 'Active') return 'It is already on.'
  if (p.protocol === 'Saml' && trustedCertificates(s).length === 0) return 'Import the identity provider’s metadata or add its signing certificate first.'
  if (s.mappings.length === 0) return 'Add at least one group-to-role mapping first: without one nobody gets a role and nobody can sign in.'
  return null
}

/** Why enforcing is not possible yet, or null. */
export function enforceBlocked(s: SsoState): string | null {
  const p = s.provider
  if (!p || p.status !== 'Active') return 'Turn the connection on first.'
  if (p.enforceSso) return 'It is already enforced.'
  if (s.boundPeople === 0) return 'Sign in once through the connection yourself first, so you cannot be locked out.'
  return null
}

export const SECRET_NOTE = 'Write-only. It is kept as an encrypted file on this host, never in the database, never shown again and never in a log.'
export const SCIM_NOTE = 'A token is shown once, when you create it. Only a fingerprint is kept, so it cannot be shown again: copy it into the identity provider straight away.'
export const MAPPING_NOTE = 'A person gets a role only from a group listed here. A group that is not listed gives nothing, and a person in no listed group cannot sign in. If someone is in several listed groups they get the first of Viewer, Release Manager, Release Train Engineer, Governance Officer.'

export function deprovisionNote(d: SsoState['deprovisioning']): string {
  return `When the identity provider removes someone (SCIM), their sessions and live connections close at once on this host and their next request is refused. If another process on another host holds their session, it stops within ${d.sessionRecheckSeconds} seconds. A person removed only at the identity provider, with no SCIM, loses access when their session reaches its limit of ${d.absoluteSessionHours} hours.`
}

export const activateImpact = (p: Idp) => p.protocol === 'Oidc'
  ? 'The app asks the issuer for its discovery document and keys first; if it does not answer, nothing changes. Once on, people of this organisation can start signing in from the sign-in page.'
  : 'Once on, people of this organisation can start signing in through your SAML identity provider from the sign-in page. Responses are accepted only when signed by a certificate on this list.'
export const disableImpact = (p: Idp) => `Sign-in through ${p.displayName} stops at once for everyone.${p.enforceSso ? ' Enforcement is turned off with it, so people can use the other ways in.' : ''} Accounts, roles and the audit trail are kept.`
export const enforceImpact = 'From now on people of this organisation can sign in only through this connection. The development sign-in and the host’s shared sign-in are refused for them. You can turn enforcement off again here.'
export const retireImpact = (c: Cert) => `Responses signed with ${c.subject ?? c.thumbprint.slice(0, 16)} are refused from now on. Add the new certificate first: the last trusted certificate of an active connection cannot be retired.`
export const revokeImpact = (t: ScimToken) => `The identity provider is refused with the token ${t.name} (${t.prefix}…) at once, and provisioning through it stops until you give it a new one.`
export const removeMappingImpact = (m: Mapping) => `People who have a role only because of ${m.externalGroup} lose it, and lose access if no other group of theirs is listed. This takes effect for provisioned people now and for everyone else at their next sign-in.`
export const changeMappingImpact = (group: string, role: string) => `People in ${group} get the role ${roleLabel(role)}. Provisioned people change now; everyone else at their next sign-in.`

export function mappingError(group: string, role: string, roles: string[]): string | null {
  const g = group.trim()
  if (g === '') return 'Enter the group exactly as your identity provider sends it.'
  if (g.length > 255) return 'A group is at most 255 characters.'
  if (!roles.includes(role)) return 'Choose a role.'
  return null
}

export function providerError(f: SaveProvider): string | null {
  if (f.displayName.trim() === '') return 'Give the connection a name, for example “Acme Entra ID”.'
  if (f.issuer.trim() === '') return f.protocol === 'Oidc' ? 'Enter the issuer address (https://…).' : 'Enter the identity provider’s entity ID.'
  if (f.protocol === 'Oidc') {
    if (!/^https:\/\//i.test(f.issuer.trim())) return 'The issuer must be an https address.'
    if ((f.clientId ?? '').trim() === '') return 'Enter the client id (application id).'
  } else if (!/^https:\/\//i.test((f.ssoUrl ?? '').trim())) return 'Enter the identity provider’s single sign-on address (https://…).'
  if (!Number.isInteger(f.clockSkewSeconds) || f.clockSkewSeconds < 0 || f.clockSkewSeconds > 300) return 'The clock skew allowed is 0 to 300 seconds.'
  return null
}

export function formOf(p: Idp | null): SaveProvider {
  return { protocol: p?.protocol ?? 'Oidc', displayName: p?.displayName ?? '', issuer: p?.issuer ?? '', clientId: p?.clientId ?? '', ssoUrl: p?.ssoUrl ?? '', groupClaim: p?.groupClaim ?? 'groups', clockSkewSeconds: p?.clockSkewSeconds ?? 120, defaultWorkspaceId: p?.defaultWorkspaceId ?? '' }
}

/** The address a person types or follows to sign in through their own organisation. */
export const organisationLoginPath = (slug: string) => `/sso/${encodeURIComponent(slug.trim().toLowerCase())}/login`
export const validSlug = (slug: string) => /^[a-z0-9-]{1,40}$/.test(slug.trim().toLowerCase())
