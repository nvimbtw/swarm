import { useReducer } from 'react'
import { Link } from 'react-router-dom'
import {
  initiatives,
  nowRequest,
  requests,
  sessionById,
  sessions,
  workItems,
  history,
} from '../data/fixtures'
import { adminReducer, groupWorkItems, initialAdminState } from '../lib/admin-state'
import { buttonClass } from '../components/ui/button'
import { PauseIcon, PlayIcon } from '../components/ui/icons'
import { PageHeader } from '../components/ui/PageHeader'
import { QueuePanel } from '../components/admin/QueuePanel'
import { SessionList } from '../components/admin/SessionList'
import { Workbench } from '../components/admin/Workbench'
import { usePageMeta } from '../lib/document-meta'

function enterDisplayFullscreen() {
  const request = document.documentElement.requestFullscreen?.()
  if (request) void request.catch(() => {})
}

export function AdminPage() {
  // The preview opens with the waiting request selected so the queue-to-workbench
  // relationship (and the steel marker) is visible in the default picture.
  const [state, dispatch] = useReducer(adminReducer, {
    ...initialAdminState,
    selectedItemId: '409',
  })

  usePageMeta({
    title: 'Admin · Swarm',
    description: 'Design preview of the Swarm queue, sessions, and workbench using demo data.',
    path: '/admin',
  })

  const groups = groupWorkItems(initiatives, workItems, state.collapsedGroupIds)
  const allCollapsed = state.collapsedGroupIds.length === initiatives.length

  return (
    <>
      <PageHeader
        title="Admin"
        actions={
          <>
            <Link to="/display" onClick={enterDisplayFullscreen} className={buttonClass('quiet')}>
              Display mode
            </Link>
            <button
              type="button"
              onClick={() => dispatch({ type: 'toggle-queue' })}
              className={buttonClass('primary')}
              aria-pressed={state.queuePaused}
            >
              {state.queuePaused ? <PlayIcon /> : <PauseIcon />}
              {state.queuePaused ? 'Resume queue' : 'Pause queue'}
            </button>
          </>
        }
      />

      <p className="mb-6 border-l-2 border-line-strong py-0.5 pl-3 text-xs leading-relaxed text-ink-muted">
        Sessions, queue, work, and the controls on this page are demo data and only change this
        preview. The connection count is live from the server; Overview lists each connection.
      </p>

      <div className="grid gap-10 xl:grid-cols-[360px_minmax(0,1fr)] xl:gap-12">
        <div className="grid min-w-0 content-start gap-10 md:grid-cols-[minmax(0,1fr)_280px] xl:grid-cols-1 xl:gap-10">
          <QueuePanel
            tab={state.tab}
            onTabChange={(id) =>
              dispatch({ type: 'set-tab', tab: id === 'history' ? 'history' : 'queue' })
            }
            paused={state.queuePaused}
            nowRequest={nowRequest}
            requests={requests}
            history={history}
            sessionFor={(request) => sessionById(request.sessionId)}
            selectedItemId={state.selectedItemId}
            onSelectItem={(id) => dispatch({ type: 'select-item', id })}
          />
          <SessionList sessions={sessions} />
        </div>

        <Workbench
          groups={groups}
          itemCount={workItems.length}
          allCollapsed={allCollapsed}
          selectedItemId={state.selectedItemId}
          onSelectItem={(id) => dispatch({ type: 'select-item', id })}
          onToggleGroup={(id) => dispatch({ type: 'toggle-group', id })}
          onToggleAll={() =>
            allCollapsed
              ? dispatch({ type: 'expand-all-groups' })
              : dispatch({
                  type: 'set-groups-collapsed',
                  ids: initiatives.map((initiative) => initiative.id),
                })
          }
        />
      </div>
    </>
  )
}
