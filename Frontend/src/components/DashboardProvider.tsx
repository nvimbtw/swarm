import type { ReactNode } from 'react'
import { DashboardContext, useDashboardPolling } from '../lib/use-dashboard'

/** Polls /data/dashboard once for the whole app: Admin, Work, Sessions and Display share it. */
export function DashboardProvider({ children }: { children: ReactNode }) {
  const state = useDashboardPolling()
  return <DashboardContext.Provider value={state}>{children}</DashboardContext.Provider>
}
