import { del, get, post, put } from '../api.ts'
import type { GhAppManifest, GhInstallation, GhManifest, GhRepository, GhState, GhTag } from './githubLogic.ts'

/** The GitHub App (REOS-170). Reads are open to every role; the key, installations and repositories are Policies.Admin; building a manifest is Policies.Plan (RTE and Release Manager, as Admin). Nothing here returns a key or a token. */
export const getGitHub = () => get<GhState>('/api/v1/github')
export const getAppManifest = () => get<GhAppManifest>('/api/v1/github/app-manifest')
export const saveKey = (appId: number, privateKey: string) => put<boolean>('/api/v1/github/app-key', { appId, privateKey })
export const clearKey = () => del<boolean>('/api/v1/github/app-key')
export const registerInstallation = (installationId: number) => post<GhInstallation>('/api/v1/github/installations', { installationId })
export const refreshInstallation = (id: string) => post<GhInstallation>(`/api/v1/github/installations/${id}:refresh`)
export const removeInstallation = (id: string, version: number) => del<boolean>(`/api/v1/github/installations/${id}`, version)
export const linkRepository = (installationId: string, fullName: string) => post<GhRepository>('/api/v1/github/repositories', { installationId, fullName })
export const unlinkRepository = (id: string, version: number) => del<boolean>(`/api/v1/github/repositories/${id}`, version)
export const syncRepository = (id: string) => post<{ repository: string; tags: number; tagsAdded: number; releases: number }>(`/api/v1/github/repositories/${id}:sync`)
export const getTags = (id: string) => get<GhTag[]>(`/api/v1/github/repositories/${id}/tags`)
export const getManifests = (trainId: string) => get<GhManifest[]>(`/api/v1/releases/${trainId}/github-manifests`)
export const buildManifest = (trainId: string, repositoryId: string, fromTag: string, toTag: string) => post<GhManifest>(`/api/v1/releases/${trainId}/github-manifests`, { repositoryId, fromTag, toTag })
