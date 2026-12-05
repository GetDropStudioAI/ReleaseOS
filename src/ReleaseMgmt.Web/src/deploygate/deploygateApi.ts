import { del, get, post, put } from '../api.ts'
import type { PassResult, ProtectionApp, ProtectionRule, ProtectionState } from './deploygateLogic.ts'

/** The deployment gate (REOS-171). Every call is Policies.Admin (RTE and Release Manager) and answers 404 while the deployment-gate module is off. No call returns the App's key or webhook secret. */
export const getGate = () => get<ProtectionState>('/api/v1/github-protection')
export const saveCredentials = (appId: number, privateKey: string, webhookSecret: string) => put<ProtectionApp>('/api/v1/github-protection/credentials', { appId, privateKey, webhookSecret })
export const enableGate = (id: string, version: number) => post<ProtectionApp>(`/api/v1/github-protection/apps/${id}:enable`, undefined, version)
export const disableGate = (id: string, version: number) => post<ProtectionApp>(`/api/v1/github-protection/apps/${id}:disable`, undefined, version)
export const revokeGate = (id: string, version: number) => del<ProtectionApp>(`/api/v1/github-protection/apps/${id}`, version)
export const addRule = (repositoryId: string, environmentName: string, gateName: string) => post<ProtectionRule>('/api/v1/github-protection/rules', { repositoryId, environmentName, gateName })
export const removeRule = (id: string, version: number) => del<ProtectionRule>(`/api/v1/github-protection/rules/${id}`, version)
export const checkNow = () => post<PassResult>('/api/v1/github-protection:check')
