import { useEffect, useRef, useState } from 'react'
import { PageHeader } from '../components/ui/PageHeader'
import { EmptyState } from '../components/ui/EmptyState'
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
  const [reloadProjects, setReloadProjects] = useState(0)
  const [reloadWork, setReloadWork] = useState(0)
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
  }, [reloadProjects])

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
  }, [projectKey, reloadWork])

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
              className="h-11 rounded-control border border-line bg-surface px-3 text-ink focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary sm:h-10"
            >
              {projects.map((project) => <option key={project.key} value={project.key}>{project.name}</option>)}
            </select>
          </label>
        ) : null}
      />

      <section aria-label="Jira work" aria-busy={loadingProjects || loadingWork || loadingMore} className="pt-2">
        {activeResult ? (
          <div className="mb-4 flex flex-col gap-3 sm:flex-row sm:items-end sm:justify-between">
            <div className="min-w-0">
              <p className="text-sm text-ink-secondary">
                {activeResult.project.name}{' '}
                <span className="tag text-xs text-ink-muted">{activeResult.project.jiraProjectKey}</span>
              </p>
              <p className="mt-1 text-xs text-ink-muted">Issue details come directly from Jira.</p>
            </div>
            <label className="flex w-full flex-col gap-1.5 text-xs text-ink-muted sm:w-auto sm:flex-row sm:items-center sm:gap-2 sm:text-sm sm:text-ink-secondary">
              <span>Filter loaded issues</span>
              <input
                type="search"
                value={query}
                onChange={(event) => setQuery(event.target.value)}
                placeholder="Key, summary, assignee…"
                className="h-11 w-full rounded-control border border-line bg-surface px-3 text-base text-ink placeholder:text-ink-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary sm:h-10 sm:w-64 sm:text-sm"
              />
            </label>
          </div>
        ) : null}

        {loadingProjects || loadingWork ? (
          <p
            role="status"
            className="rounded-sheet border border-line bg-surface px-4 py-4 text-sm text-ink-muted"
          >
            Loading Jira work…
          </p>
        ) : null}
        {error ? (
          <div
            role="alert"
            className="flex flex-wrap items-center justify-between gap-3 rounded-sheet border border-line bg-surface px-4 py-4 text-sm text-danger"
          >
            <p>Could not load work: {error}</p>
            <button
              type="button"
              onClick={() => {
                setError('')
                if (projects.length === 0) {
                  setLoadingProjects(true)
                  setReloadProjects((count) => count + 1)
                } else if (activeResult?.nextPageToken) {
                  void loadMore()
                } else if (projectKey) {
                  setLoadingWork(true)
                  setReloadWork((count) => count + 1)
                }
              }}
              className={buttonClass('quiet')}
            >
              Try again
            </button>
          </div>
        ) : null}
        {!loadingProjects && !error && projects.length === 0 ? (
          <EmptyState
            title="No Jira projects configured"
            body="Projects with a Jira project key configured on the server appear here."
          />
        ) : null}
        {!loadingProjects && !loadingWork && !error && activeResult && activeResult.items.length === 0 ? (
          <EmptyState
            title="No Jira issues found"
            body="This mapped Jira project has no issues yet."
          />
        ) : null}

        {activeResult && activeResult.items.length > 0 ? (
          <div
            role="region"
            aria-label={`Jira issues for ${activeResult.project.name}`}
            tabIndex={0}
            className="overflow-x-auto rounded-sheet border border-line bg-surface"
          >
            <table className="w-full min-w-[720px] border-collapse text-left text-sm">
              <caption className="sr-only">Jira issues for {activeResult.project.name}</caption>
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
                    <th scope="row" className="max-w-[38rem] px-4 py-3 align-top font-normal">
                      <a
                        href={item.url}
                        target="_blank"
                        rel="noreferrer"
                        className="group block rounded-sm focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
                      >
                        <span className="tag text-xs text-primary">{item.key}</span>
                        <span className="mt-1 block text-ink group-hover:text-primary group-hover:underline group-hover:underline-offset-2">
                          {item.summary}
                        </span>
                        <span className="sr-only"> (opens in a new tab)</span>
                      </a>
                    </th>
                    <td className="px-4 py-3 align-top text-ink-secondary">{item.type}</td>
                    <td className="px-4 py-3 align-top">
                      <span className="text-ink">{item.status}</span>
                      {item.statusCategory &&
                      item.statusCategory.toLowerCase() !== item.status.toLowerCase() ? (
                        <span className="mt-0.5 block text-xs text-ink-muted">{item.statusCategory}</span>
                      ) : null}
                    </td>
                    <td className="px-4 py-3 align-top text-ink-secondary">{item.assignee ?? 'Unassigned'}</td>
                    <td className="whitespace-nowrap px-4 py-3 align-top text-ink-muted">
                      <Updated value={item.updated} />
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
            {visibleItems.length === 0 ? (
              <p className="px-4 py-6 text-sm text-ink-muted">No loaded issues match this filter.</p>
            ) : null}
            {activeResult.nextPageToken ? (
              <div className="border-t border-line px-4 py-3">
                <button
                  type="button"
                  onClick={() => void loadMore()}
                  disabled={loadingMore}
                  className={buttonClass('quiet', 'min-h-11 disabled:cursor-wait')}
                >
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
