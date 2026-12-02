import { useReducer } from 'react'
import { SessionList } from '../components/admin/SessionList'
import { Workbench } from '../components/admin/Workbench'
import { PageHeader } from '../components/ui/PageHeader'
import { adminReducer, groupWorkItems, initialAdminState, workCounts } from '../lib/admin-state'
import { cn } from '../lib/cn'
import { usePageMeta } from '../lib/document-meta'
import { dashboardNote, useDashboard } from '../lib/use-dashboard'

function Note() {
  const dashboard = useDashboard()
  return (
    <p className={cn('mb-6 text-xs', dashboard.error ? 'text-warning' : 'text-ink-muted')}>
      {dashboardNote(dashboard)}
    </p>
  )
}

export function WorkPage() {
  usePageMeta({ title: 'Work · Swarm', description: 'Every work item, grouped by initiative.', path: '/work' })
  const { data } = useDashboard()
  const [state, dispatch] = useReducer(adminReducer, initialAdminState)
  const initiatives = data?.initiatives ?? []
  const items = data?.workItems ?? []
  const counts = workCounts(items)
  const allCollapsed = initiatives.length > 0 && state.collapsedGroupIds.length === initiatives.length
  const known = (value: number) => (data ? value : '—')

  return (
    <>
      <PageHeader
        title="Work"
        stats={[
          { value: known(counts.open), label: 'open' },
          { value: known(counts.inProgress), label: 'in progress' },
          { value: known(counts.verification), label: 'verification' },
          { value: known(counts.closed), label: 'closed' },
        ]}
      />
      <Note />
      <Workbench
        groups={groupWorkItems(initiatives, items, state.collapsedGroupIds)}
        itemCount={items.length}
        allCollapsed={allCollapsed}
        selectedItemId={state.selectedItemId}
        onSelectItem={(id) => dispatch({ type: 'select-item', id })}
        onToggleGroup={(id) => dispatch({ type: 'toggle-group', id })}
        onToggleAll={() =>
          allCollapsed
            ? dispatch({ type: 'expand-all-groups' })
            : dispatch({ type: 'set-groups-collapsed', ids: initiatives.map((initiative) => initiative.id) })
        }
      />
    </>
  )
}

export function SessionsPage() {
  usePageMeta({ title: 'Sessions · Swarm', description: 'Every agent session and what it is doing.', path: '/sessions' })
  const { data } = useDashboard()
  const sessions = data?.sessions ?? []
  const connected = sessions.filter((session) => session.connected).length

  return (
    <>
      <PageHeader
        title="Sessions"
        stats={[
          { value: data ? connected : '—', label: 'connected' },
          { value: data ? sessions.length - connected : '—', label: 'offline' },
        ]}
      />
      <Note />
      <div className="max-w-[640px]">
        <SessionList sessions={sessions} />
      </div>
    </>
  )
}
