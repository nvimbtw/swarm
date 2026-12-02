import type { Initiative, RequestState, WorkItem } from '../lib/admin-state'

// The shapes returned by /data/dashboard (server/dashboard-data.ts), read from the Swarm database.

/** The harness name as the connector registered it, e.g. codex or t3code. */
export type Harness = string

export type CompanionPose =
  | 'generating'
  | 'request-sent'
  | 'request-received'
  | 'away'
  | 'completed'
  | 'offline'

export interface Session {
  id: string
  owner: string
  harness: Harness
  machine: string
  pose: CompanionPose
  connected: boolean
}

export interface Request {
  id: string
  title: string
  sessionId: string
  itemId: string | null
  state: RequestState
  delivery: 'queue' | 'inject'
  age: string
}

export interface HistoryEvent {
  id: string
  text: string
  detail: string
  age: string
  kind: 'request' | 'session' | 'permission' | 'state' | 'failed'
}

export interface DashboardData {
  sessions: Session[]
  /** The request a session is working on right now, if any. */
  nowRequest: Request | null
  /** Open requests other than nowRequest, oldest first. */
  requests: Request[]
  history: HistoryEvent[]
  initiatives: Initiative[]
  workItems: WorkItem[]
}

export const DASHBOARD_URL = '/data/dashboard'
