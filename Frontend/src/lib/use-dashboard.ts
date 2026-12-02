import { createContext, useContext } from 'react'
import { DASHBOARD_URL, type DashboardData } from '../data/dashboard'
import { usePolling, type PolledState } from './use-diagnostics'

// Sessions and requests change less often than the connection count, and each read opens the database.
const REFRESH_MS = 2000

function isDashboard(value: unknown): value is DashboardData {
  const data = value as DashboardData | null
  return (
    !!data &&
    Array.isArray(data.sessions) &&
    Array.isArray(data.requests) &&
    Array.isArray(data.history) &&
    Array.isArray(data.initiatives) &&
    Array.isArray(data.workItems) &&
    (data.nowRequest === null || typeof data.nowRequest === 'object')
  )
}

/** The single polling loop for the dashboard data, mounted once by DashboardProvider. */
export function useDashboardPolling() {
  return usePolling(DASHBOARD_URL, isDashboard, 'dashboard', REFRESH_MS)
}

/** One line saying where the page's data comes from, or why it is missing. */
export function dashboardNote({ data, error }: PolledState<DashboardData>) {
  if (error && data) return `Database unreachable, showing the last read. ${error}`
  if (error) return `Dashboard data unavailable. ${error}`
  if (!data) return 'Reading the Swarm database…'
  return "Sessions, queue and work are read from the Swarm server's database every 2 seconds."
}

export const DashboardContext = createContext<PolledState<DashboardData> | null>(null)

export function useDashboard(): PolledState<DashboardData> {
  const state = useContext(DashboardContext)
  if (!state) throw new Error('useDashboard must be used inside <DashboardProvider>.')
  return state
}
