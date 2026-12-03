import { del, get, post } from '../api.ts'
import { slipQuery, type SlipDetail, type SlipFilters, type SlipList, type SlipPath } from './milestonesLogic.ts'

/** Milestone slip and dependencies (REOS-216). Kept apart from milestonesApi.ts, which is the release page's milestone panel. */
export const getSlipList = (f: SlipFilters) => get<SlipList>(`/api/v1/milestones${slipQuery(f)}`)
export const getSlipDetail = (id: string) => get<SlipDetail>(`/api/v1/milestones/${encodeURIComponent(id)}/slip`)
export const getSlipPath = (trainId: string) => get<SlipPath>(`/api/v1/trains/${encodeURIComponent(trainId)}/milestone-path`)
export const addDependency = (milestoneId: string, dependsOnMilestoneId: string) => post<unknown>(`/api/v1/milestones/${encodeURIComponent(milestoneId)}/dependencies`, { dependsOnMilestoneId })
export const removeDependency = (dependencyId: string) => del<unknown>(`/api/v1/milestone-dependencies/${encodeURIComponent(dependencyId)}`)
