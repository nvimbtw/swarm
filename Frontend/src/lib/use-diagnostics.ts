import { createContext, useContext, useEffect, useState } from 'react'
import { DIAGNOSTICS_URL, type DiagnosticsSnapshot } from './diagnostics'

export interface DiagnosticsState {
  snapshot: DiagnosticsSnapshot | null
  updatedAt: Date | null
  error: string | null
}

const REFRESH_MS = 1000
const TIMEOUT_MS = 5000

function isSnapshot(value: unknown): value is DiagnosticsSnapshot {
  const snapshot = value as DiagnosticsSnapshot | null
  return (
    !!snapshot &&
    typeof snapshot.uptime === 'string' &&
    Number.isFinite(snapshot.activeConnectionCount) &&
    Number.isFinite(snapshot.totalConnections) &&
    !!snapshot.sendDuration &&
    Array.isArray(snapshot.activeConnections) &&
    Array.isArray(snapshot.recentDisconnections)
  )
}

export interface PolledState<T> {
  data: T | null
  updatedAt: Date | null
  error: string | null
}

/**
 * Polls a same-origin JSON endpoint: one request at a time, each starting `refreshMs` after
 * the last one finished, paused while the tab is hidden. Keeps the last good value on error.
 */
export function usePolling<T>(
  url: string,
  isValid: (value: unknown) => value is T,
  what: string,
  refreshMs = REFRESH_MS,
): PolledState<T> {
  const [state, setState] = useState<PolledState<T>>({ data: null, updatedAt: null, error: null })

  useEffect(() => {
    let disposed = false
    let refreshTimer: number | undefined
    let activeRequest: AbortController | undefined

    async function refresh() {
      refreshTimer = undefined
      const controller = new AbortController()
      activeRequest = controller
      const timeout = window.setTimeout(() => controller.abort(), TIMEOUT_MS)

      try {
        const response = await fetch(url, {
          signal: controller.signal,
          cache: 'no-store',
          credentials: 'same-origin',
        })

        if (!response.ok) {
          // Show the server's own reason when it sends one, such as a missing database file.
          const body = (await response.json().catch(() => null)) as { error?: unknown } | null
          throw new Error(typeof body?.error === 'string' ? body.error : `The server returned HTTP ${response.status}.`)
        }

        const data: unknown = await response.json()
        if (!isValid(data)) {
          throw new Error(`The server returned unexpected ${what} data.`)
        }

        if (!disposed) {
          setState({ data, updatedAt: new Date(), error: null })
        }
      } catch (error) {
        if (!disposed) {
          const message = controller.signal.aborted
            ? `The ${what} request timed out.`
            : error instanceof SyntaxError
              ? 'The server returned a response that is not JSON.'
              : error instanceof Error
                ? error.message
                : `The ${what} request failed.`

          // Preserve the last successful snapshot, but show it as stale in the UI.
          setState((current) => ({ ...current, error: message }))
        }
      } finally {
        window.clearTimeout(timeout)
        activeRequest = undefined
        schedule()
      }
    }

    // Schedule after completion so slow requests never overlap. A hidden tab
    // stops polling and refreshes as soon as it becomes visible again.
    function schedule() {
      if (disposed || refreshTimer !== undefined || activeRequest) return
      if (document.visibilityState === 'hidden') return
      refreshTimer = window.setTimeout(() => void refresh(), refreshMs)
    }

    function onVisibilityChange() {
      if (document.visibilityState !== 'visible' || activeRequest) return
      window.clearTimeout(refreshTimer)
      void refresh()
    }

    document.addEventListener('visibilitychange', onVisibilityChange)
    void refresh()

    return () => {
      disposed = true
      document.removeEventListener('visibilitychange', onVisibilityChange)
      window.clearTimeout(refreshTimer)
      activeRequest?.abort()
    }
  }, [url, isValid, what, refreshMs])

  return state
}

/**
 * The single polling loop for the diagnostics snapshot. Mounted once by
 * DiagnosticsProvider; everything else reads the result with useDiagnostics().
 */
export function useDiagnosticsPolling(): DiagnosticsState {
  const { data, updatedAt, error } = usePolling(DIAGNOSTICS_URL, isSnapshot, 'diagnostics')
  return { snapshot: data, updatedAt, error }
}

export const DiagnosticsContext = createContext<DiagnosticsState | null>(null)

export function useDiagnostics(): DiagnosticsState {
  const state = useContext(DiagnosticsContext)
  if (!state) throw new Error('useDiagnostics must be used inside <DiagnosticsProvider>.')
  return state
}
