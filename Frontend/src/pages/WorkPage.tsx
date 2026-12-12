import { useEffect, useRef, useState } from 'react'
import { PageHeader } from '../components/ui/PageHeader'
import { buttonClass } from '../components/ui/button'
import { usePageMeta } from '../lib/document-meta'

interface Project {
  key: string
  name: string
  jiraProjectKey: string
}

interface JiraItem {
  key: string
  summary: string
  type: string
  status: string
  statusCategory: string
  assignee: string | null
  updated: string | null
  url: string
}

interface WorkPageResult {
  project: Project
  items: JiraItem[]
  nextPageToken: string | null
}

async function responseError(response: Response) {
  try {
    const body = await response.json() as { error?: string }
    return body.error ?? `Request failed (${response.status})`
  } catch {
    return response.status >= 500 ? 'Backend or Jira service unavailable' : `Request failed (${response.status})`
  }
}

function Updated({ value }: { value: string | null }) {
  if (!value) return <span className="text-ink-muted">—</span>
  const date = new Date(value)
  return <time dateTime={value}>{Number.isNaN(date.valueOf()) ? value : date.toLocaleDateString()}</time>
}

export function WorkPage() {
  const [projects, setProjects] = useState<Project[]>([])
  const [projectKey, setProjectKey] = useState('')
  const [result, setResult] = useState<WorkPageResult | null>(null)
  const [loadingProjects, setLoadingProjects] = useState(true)
  const [loadingWork, setLoadingWork] = useState(false)
  const [loadingMore, setLoadingMore] = useState(false)
  const [error, setError] = useState('')
  const [query, setQuery] = useState('')
  const moreController = useRef<AbortController | null>(null)

  usePageMeta({
    title: 'Work · Swarm',
    description: 'Jira issues for configured Swarm projects.',
    path: '/work',
  })

  useEffect(() => {
    const controller = new AbortController()
    void fetch('/api/dashboard/projects', { signal: controller.signal })
      .then(async (response) => {
        if (!response.ok) throw new Error(await responseError(response))
        return response.json() as Promise<Project[]>
      })
      .then((items) => {
        setProjects(items)
        if (items[0]) {
          setLoadingWork(true)
          setError('')
        }
        setProjectKey(items[0]?.key ?? '')
      })
      .catch((cause: unknown) => {
        if (!controller.signal.aborted) setError(cause instanceof Error ? cause.message : 'Could not load projects')
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoadingProjects(false)
      })
    return () => controller.abort()
  }, [])

  useEffect(() => {
    moreController.current?.abort()
    if (!projectKey) {
      return
    }
    const controller = new AbortController()
    void fetch(`/api/dashboard/work/${encodeURIComponent(projectKey)}`, { signal: controller.signal })
      .then(async (response) => {
        if (!response.ok) throw new Error(await responseError(response))
        return response.json() as Promise<WorkPageResult>
      })
      .then(setResult)
      .catch((cause: unknown) => {
        if (!controller.signal.aborted) setError(cause instanceof Error ? cause.message : 'Could not load Jira work')
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoadingWork(false)
      })
    return () => controller.abort()
  }, [projectKey])

  const activeResult = result?.project.key === projectKey ? result : null

  async function loadMore() {
    if (!activeResult?.nextPageToken || loadingMore) return
    moreController.current?.abort()
    const controller = new AbortController()
    moreController.current = controller
    setLoadingMore(true)
    setError('')
    const params = new URLSearchParams({ pageToken: activeResult.nextPageToken })
    try {
      const response = await fetch(`/api/dashboard/work/${encodeURIComponent(projectKey)}?${params}`, {
        signal: controller.signal,
      })
      if (!response.ok) throw new Error(await responseError(response))
      const next = await response.json() as WorkPageResult
      setResult((current) => current ? {
        ...current,
        items: [...current.items, ...next.items],
        nextPageToken: next.nextPageToken,
      } : current)
    } catch (cause) {
      if (!controller.signal.aborted) setError(cause instanceof Error ? cause.message : 'Could not load more Jira work')
    } finally {
      if (!controller.signal.aborted) setLoadingMore(false)
    }
  }

  const visibleItems = activeResult?.items.filter((item) =>
    `${item.key} ${item.summary} ${item.assignee ?? ''} ${item.status}`.toLowerCase().includes(query.trim().toLowerCase()),
  ) ?? []

  return (
    <>
      <PageHeader
        title="Work"
        actions={projects.length > 1 ? (
          <label className="flex items-center gap-2 text-sm text-ink-secondary">
            <span>Project</span>
            <select
              value={projectKey}
              onChange={(event) => {
                setResult(null)
                setQuery('')
                setError('')
                setLoadingMore(false)
                setLoadingWork(Boolean(event.target.value))
                setProjectKey(event.target.value)
              }}
              className="h-10 rounded-control border border-line bg-surface px-3 text-ink focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
            >
              {projects.map((project) => <option key={project.key} value={project.key}>{project.name}</option>)}
            </select>
          </label>
        ) : null}
      />

      <section aria-label="Jira work" aria-busy={loadingProjects || loadingWork || loadingMore} className="pt-2">
        {activeResult ? (
          <div className="mb-4 flex flex-wrap items-end justify-between gap-3">
            <div>
              <p className="text-sm text-ink-secondary">{activeResult.project.name} <span className="tag text-xs text-ink-muted">{activeResult.project.jiraProjectKey}</span></p>
              <p className="mt-1 text-xs text-ink-muted">Issue details come directly from Jira.</p>
            </div>
            <label className="flex min-h-11 items-center gap-2 text-sm text-ink-secondary">
              <span>Filter loaded issues</span>
              <input
                type="search"
                value={query}
                onChange={(event) => setQuery(event.target.value)}
                placeholder="Key, summary, assignee…"
                className="h-10 w-60 max-w-[55vw] rounded-control border border-line bg-surface px-3 text-ink placeholder:text-ink-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
              />
            </label>
          </div>
        ) : null}

        {loadingProjects || loadingWork ? <p role="status" className="py-8 text-sm text-ink-muted">Loading Jira work…</p> : null}
        {error ? <p role="alert" className="py-8 text-sm text-danger">Could not load work: {error}</p> : null}
        {!loadingProjects && !error && projects.length === 0 ? (
          <p className="py-8 text-sm text-ink-secondary">No Jira projects are configured for this backend.</p>
        ) : null}
        {!loadingProjects && !loadingWork && !error && activeResult && activeResult.items.length === 0 ? (
          <p className="py-8 text-sm text-ink-secondary">No Jira issues found for this project.</p>
        ) : null}

        {activeResult && activeResult.items.length > 0 ? (
          <div className="overflow-x-auto rounded-sheet border border-line bg-surface">
            <table className="w-full min-w-[720px] border-collapse text-left text-sm">
              <thead className="bg-sunken text-xs text-ink-muted">
                <tr>
                  <th scope="col" className="px-4 py-3 font-medium">Issue</th>
                  <th scope="col" className="px-4 py-3 font-medium">Type</th>
                  <th scope="col" className="px-4 py-3 font-medium">Status</th>
                  <th scope="col" className="px-4 py-3 font-medium">Assignee</th>
                  <th scope="col" className="px-4 py-3 font-medium">Updated</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-line">
                {visibleItems.map((item) => (
                  <tr key={item.key} className="hover:bg-hover">
                    <th scope="row" className="max-w-[38rem] px-4 py-3 font-normal">
                      <a href={item.url} target="_blank" rel="noreferrer" className="group block rounded-sm focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary">
                        <span className="tag text-xs text-primary">{item.key}</span>
                        <span className="mt-1 block text-ink group-hover:text-primary">{item.summary}</span>
                      </a>
                    </th>
                    <td className="px-4 py-3 text-ink-secondary">{item.type}</td>
                    <td className="px-4 py-3">
                      <span className="text-ink">{item.status}</span>
                      <span className="mt-0.5 block text-xs text-ink-muted">{item.statusCategory}</span>
                    </td>
                    <td className="px-4 py-3 text-ink-secondary">{item.assignee ?? 'Unassigned'}</td>
                    <td className="px-4 py-3 text-ink-muted"><Updated value={item.updated} /></td>
                  </tr>
                ))}
              </tbody>
            </table>
            {visibleItems.length === 0 ? <p className="px-4 py-6 text-sm text-ink-muted">No issues match this filter.</p> : null}
            {activeResult.nextPageToken ? (
              <div className="border-t border-line px-4 py-3">
                <button type="button" onClick={() => void loadMore()} disabled={loadingMore}
                  className={buttonClass('quiet', 'min-h-11 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary disabled:cursor-wait disabled:opacity-60')}>
                  {loadingMore ? 'Loading…' : 'Load more issues'}
                </button>
              </div>
            ) : null}
          </div>
        ) : null}
      </section>
    </>
  )
}
