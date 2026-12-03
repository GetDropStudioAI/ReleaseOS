import { get } from '../api.ts'
import type { Leadership } from './leadershipLogic.ts'

/** GET only, Read policy (REOS-219): the page has no write call. */
export const getLeadership = (scope: string) => get<Leadership>(`/api/v1/leadership?scope=${encodeURIComponent(scope)}`)
