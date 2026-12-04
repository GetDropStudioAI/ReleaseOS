import { get, post } from '../api.ts'
import type { JobStatus, JobSummary, JobView } from './jobsLogic.ts'

/** The durable job queue's operations calls (REOS-201). Policies.Admin, for the signed-in person's own tenant. No call returns a payload. */
export const getJobSummary = () => get<JobSummary>('/api/v1/jobs/summary')
export const listJobs = (status: '' | JobStatus, type: string) => get<JobView[]>(`/api/v1/jobs?limit=100${status ? `&status=${status}` : ''}${type ? `&type=${encodeURIComponent(type)}` : ''}`)
export const requeueJob = (id: string, version: number) => post<JobView>(`/api/v1/jobs/${id}:requeue`, undefined, version)
export const discardJob = (id: string, version: number) => post<JobView>(`/api/v1/jobs/${id}:discard`, undefined, version)
