/** The pure parts of the review help panel (REOS-192; D58): the shapes the API returns and the words the screen uses. Tested without a browser. */
export interface PirEvidence { term: string; field: string; excerpt: string }
export interface PirClusterMember { pirId: string; trainId: string; trainTitle: string; status: string; requiredReason: string; link: string; evidence: PirEvidence[] }
export interface PirCluster {
  id: string; reviews: number; sharedTerms: string[]; moreTerms: number; sharedFields: string[]; commonReason: string | null; statement: string; members: PirClusterMember[]
}
export interface PirClusters { asOf: string; reviews: number; minReviews: number; enough: boolean; message: string; label: string; method: string; clusters: PirCluster[] }

export const AUDIT_ROLES = ['RTE', 'ReleaseManager', 'GovernanceOfficer']

/** Who may ask for a review draft (the API's AuditRead policy): the roles that run the close-out, while the review is open. */
export const canDraftReview = (roles: string[], pirStatus: string): boolean => pirStatus !== 'Closed' && roles.some(r => AUDIT_ROLES.includes(r))

export const DRAFT_LABEL = 'AI-generated draft. Advisory only: it changes nothing, every sentence cites the record it came from, and you decide what goes into the review.'

/** "RollbackPerformed" -> "a rollback was performed"; the three reasons the schema allows, in words. */
export function reasonWords(reason: string | null): string | null {
  if (!reason) return null
  if (reason === 'RollbackPerformed') return 'a rollback was performed'
  if (reason === 'Aborted') return 'the release was aborted'
  if (reason === 'Manual') return 'the review was started by hand'
  if (reason.startsWith('CloseCode=')) return `the release closed as ${reason.slice('CloseCode='.length)}`
  return reason
}

/** One line a person reads first: how many reviews stand behind the group, out of how many were looked at. */
export const supportLine = (c: Pick<PirCluster, 'reviews'>, total: number): string => `Supported by ${c.reviews} of ${total} reviews`

/** The shared words, quoted, with how many more there are. */
export function termsLine(c: Pick<PirCluster, 'sharedTerms' | 'moreTerms'>): string {
  const quoted = c.sharedTerms.map(t => `"${t}"`).join(', ')
  return c.moreTerms > 0 ? `${quoted} and ${c.moreTerms} more` : quoted
}

/** A review's status as a word (it is always a chip with this word, never colour alone). */
export const reviewStatusWord = (s: string): string => (s === 'Held' ? 'Review held' : s === 'Closed' ? 'Review closed' : s)
