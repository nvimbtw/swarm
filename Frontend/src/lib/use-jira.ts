import { useCallback, useEffect, useState } from 'react'
import { fetchProjects, fetchWork, type Project, type WorkResult } from './jira'

export interface JiraDashboard {
  projects: Project[]
  projectKey: string
  result: WorkResult | null
  loading: boolean
  error: string
  selectProject: (key: string) => void
  retry: () => void
}

/** Loads the configured projects and the Jira issues of the selected one. */
export function useJiraDashboard(): JiraDashboard {
  const [projects, setProjects] = useState<Project[]>([])
  const [projectKey, setProjectKey] = useState('')
  const [result, setResult] = useState<WorkResult | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [attempt, setAttempt] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    void fetchProjects(controller.signal)
      .then((items) => {
        if (controller.signal.aborted) return
        setProjects(items)
        setProjectKey((current) =>
          items.some((project) => project.key === current) ? current : items[0]?.key ?? '',
        )
        if (items.length === 0) {
          setResult(null)
          setLoading(false)
        }
      })
      .catch((cause: unknown) => {
        if (controller.signal.aborted) return
        setError(cause instanceof Error ? cause.message : 'Could not load projects')
        setLoading(false)
      })
    return () => controller.abort()
  }, [attempt])

  useEffect(() => {
    if (!projectKey) return
    const controller = new AbortController()
    void fetchWork(projectKey, undefined, controller.signal)
      .then((work) => {
        if (!controller.signal.aborted) setResult(work)
      })
      .catch((cause: unknown) => {
        if (!controller.signal.aborted) {
          setError(cause instanceof Error ? cause.message : 'Could not load Jira work')
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false)
      })
    return () => controller.abort()
  }, [projectKey, attempt])

  const selectProject = useCallback((key: string) => {
    setResult(null)
    setError('')
    setLoading(true)
    setProjectKey(key)
  }, [])

  const retry = useCallback(() => {
    setError('')
    setLoading(true)
    setAttempt((count) => count + 1)
  }, [])

  return { projects, projectKey, result, loading, error, selectProject, retry }
}
