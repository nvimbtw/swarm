import { Link } from 'react-router-dom'
import { buttonClass } from '../components/ui/button'
import { EmptyState } from '../components/ui/EmptyState'
import { PageHeader } from '../components/ui/PageHeader'
import { Workbench } from '../components/admin/Workbench'
import { usePageMeta } from '../lib/document-meta'
import { categoryTone, groupByAssignee, groupJiraWork, jiraCounts } from '../lib/jira'
import { useJiraDashboard } from '../lib/use-jira'

function enterDisplayFullscreen() {
  const request = document.documentElement.requestFullscreen?.()
  if (request) void request.catch(() => {})
}

export function AdminPage() {
  const { projects, projectKey, result, loading, error, selectProject, retry } = useJiraDashboard()

  usePageMeta({
    title: 'Admin - Swarm',
    description: 'Live Jira issues for configured Swarm projects.',
    path: '/admin',
  })

  const items = result?.items ?? []
  const counts = jiraCounts(items)
  const groups = groupJiraWork(items)
  const assignees = groupByAssignee(items)

  return (
    <>
      <PageHeader
        title="Admin"
        stats={
          result
            ? [
                { value: counts.open, label: 'open' },
                { value: counts.inProgress, label: 'in progress' },
                { value: counts.done, label: 'done' },
              ]
            : []
        }
        actions={
          <>
            <Link to="/display" onClick={enterDisplayFullscreen} className={buttonClass('quiet')}>
              Display mode
            </Link>
            {projects.length > 1 ? (
              <label className="flex items-center gap-2 text-sm text-ink-secondary">
                <span>Project</span>
                <select
                  value={projectKey}
                  onChange={(event) => selectProject(event.target.value)}
                  className="h-11 rounded-control border border-line bg-surface px-3 text-ink focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary sm:h-10"
                >
                  {projects.map((project) => (
                    <option key={project.key} value={project.key}>
                      {project.name}
                    </option>
                  ))}
                </select>
              </label>
            ) : null}
          </>
        }
      />

      <p className="mb-6 border-l-2 border-line-strong py-0.5 pl-3 text-xs leading-relaxed text-ink-muted">
        Jira issues for mapped projects load live from the Swarm server.
      </p>

      {loading ? (
        <p role="status" className="rounded-sheet border border-line bg-surface px-4 py-4 text-sm text-ink-muted">
          Loading Jira issues
        </p>
      ) : error ? (
        <div
          role="alert"
          className="flex flex-wrap items-center justify-between gap-3 rounded-sheet border border-line bg-surface px-4 py-4 text-sm text-danger"
        >
          <p>Could not load issues: {error}</p>
          <button type="button" onClick={retry} className={buttonClass('quiet')}>
            Try again
          </button>
        </div>
      ) : !result ? (
        <EmptyState
          title="No Jira projects configured"
          body="Projects with a Jira project key configured on the server appear here."
        />
      ) : items.length === 0 ? (
        <EmptyState title="No Jira issues found" body="This mapped Jira project has no issues yet." />
      ) : (
        <div className="grid gap-10 xl:grid-cols-[280px_minmax(0,1fr)] xl:gap-12">
          <div className="grid min-w-0 content-start gap-8">
            <section aria-label="Status breakdown" className="rounded-sheet border border-line bg-surface p-4">
              <h2 className="font-display text-lg font-medium text-ink">Status</h2>
              <dl className="mt-3 flex flex-col gap-2 text-sm">
                {[
                  { label: 'To do', value: counts.todo, category: 'To Do' },
                  { label: 'In progress', value: counts.inProgress, category: 'In Progress' },
                  { label: 'Done', value: counts.done, category: 'Done' },
                ].map((row) => (
                  <div key={row.label} className="flex items-baseline justify-between gap-3">
                    <dt className={categoryTone(row.category)}>{row.label}</dt>
                    <dd className="figure text-ink">{row.value}</dd>
                  </div>
                ))}
              </dl>
            </section>

            <section aria-label="Assignees">
              <div className="flex items-baseline justify-between gap-3">
                <h2 className="font-display text-lg font-medium text-ink">Assignees</h2>
                <span className="text-xs text-ink-muted">{assignees.length}</span>
              </div>
              <ul className="mt-2 flex flex-col">
                {assignees.map((group) => (
                  <li
                    key={group.name}
                    className="flex items-baseline justify-between gap-3 border-b border-line py-2 text-sm last:border-b-0"
                  >
                    <span className="min-w-0 truncate text-ink">{group.name}</span>
                    <span className="tag shrink-0 text-xs text-ink-muted">{group.items.length}</span>
                  </li>
                ))}
              </ul>
            </section>
          </div>

          <Workbench groups={groups} itemCount={items.length} />
        </div>
      )}
    </>
  )
}
