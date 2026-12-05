import { del, get, post, put } from '../api.ts'
import type { PostKind, SlackConnection, SlackLink, SlackMessage, SlackState } from './slackLogic.ts'

/** The Slack app (REOS-173). Everything but posting is Policies.Admin (RTE and Release Manager); posting is Policies.Plan (the same two roles). No call returns the bot token or the signing secret. */
export const getSlack = () => get<SlackState>('/api/v1/slack')
export const saveCredentials = (botToken: string, signingSecret: string) => put<SlackConnection>('/api/v1/slack/credentials', { botToken, signingSecret })
export const enableSlack = (id: string, version: number) => post<SlackConnection>(`/api/v1/slack/connections/${id}:enable`, undefined, version)
export const disableSlack = (id: string, version: number) => post<SlackConnection>(`/api/v1/slack/connections/${id}:disable`, undefined, version)
export const revokeSlack = (id: string, version: number) => del<SlackConnection>(`/api/v1/slack/connections/${id}`, version)
export const saveChannels = (id: string, version: number, c: { announcementChannelId: string; announcementChannelName: string; statusChannelId: string; statusChannelName: string }) =>
  put<SlackConnection>(`/api/v1/slack/connections/${id}/channels`, c, version)
export const linkPerson = (connectionId: string, slackUserId: string, userId: string) => post<SlackLink>(`/api/v1/slack/connections/${connectionId}/links`, { slackUserId, userId })
export const revokeLink = (id: string, version: number) => post<SlackLink>(`/api/v1/slack/links/${id}:revoke`, undefined, version)
/** `confirmChannelId` is the channel the person was shown and confirmed; the server refuses without it and names the channel. */
export const postMessage = (b: { kind: PostKind; text?: string; subjectType?: string; subjectId?: string; confirmChannelId: string }) => post<SlackMessage>('/api/v1/slack/messages', b)
