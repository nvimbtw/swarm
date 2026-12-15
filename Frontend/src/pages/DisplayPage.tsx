import { useEffect, useState, type ReactNode } from 'react'
import { Link } from 'react-router-dom'
import type { JiraItem } from '../lib/jira'
import { UNASSIGNED, boardColumns, categoryTone, groupByAssignee, jiraCounts } from '../lib/jira'
import { useJiraDashboard } from '../lib/use-jira'
import { cn } from '../lib/cn'
import { connectionStatus } from '../lib/connection-status'
import { usePageMeta } from '../lib/document-meta'
import { useDiagnostics } from '../lib/use-diagnostics'
import type { CompanionPose } from '../components/ui/pose'
import { buttonClass } from '../components/ui/button'
import { Companion } from '../components/ui/Companion'
import { SectionTexture } from '../components/shell/SectionTexture'

const EVERYONE = 'Everyone'
const EXIT_VISIBLE_MS = 5000
const touch = 'h-11 px-4'
const tile =
  'flex min-h-0 flex-col items-center justify-center gap-1 rounded-sheet border border-line bg-surface p-3 text-center transition-colors duration-[var(--duration-fast)] hover:bg-hover active:bg-selected'

function isDone(item: JiraItem) {
  return item.statusCategory.toLowerCase() === 'done'
}

function isInProgress(item: JiraItem) {
  return item.statusCategory.toLowerCase() === 'in progress'
}

function poseFor(items: JiraItem[]): CompanionPose {
  if (items.some(isInProgress)) return 'generating'
  if (items.some((item) => !isDone(item))) return 'away'
  return items.length > 0 ? 'completed' : 'offline'
}

function openCount(items: JiraItem[]) {
  return items.filter((item) => !isDone(item)).length
}

function Line({ label, children }: { label: string; children: ReactNode }) {
  return (
    <span className="flex w-full items-baseline justify-center gap-1.5 text-xs">
      <span className="shrink-0 text-ink-muted">{label}:</span>
      <span className="min-w-0 truncate">{children}</span>
    </span>
  )
}

function PersonTile({
  name,
  items,
  onOpen,
}: {
  name: string
  items: JiraItem[]
  onOpen: () => void
}) {
  const current = items.find(isInProgress) ?? items.find((item) => !isDone(item))
  return (
    <button type="button" onClick={onOpen} className={tile}>
      <Companion pose={poseFor(items)} size={88} />
      <span className="mb-1 font-display text-xl font-medium text-ink">{name}</span>
      <Line label="Open">
        <span className="text-ink-secondary">{openCount(items)}</span>
      </Line>
      <Line label="Now">
        {current ? (
          <span className={cn('text-ink-secondary', categoryTone(current.statusCategory))}>
            {current.summary}
          </span>
        ) : (
          <span className="text-ink-muted">idle</span>
        )}
      </Line>
    </button>
  )
}

function Stat({ value, label }: { value: ReactNode; label: string }) {
  return (
    <div className="flex items-baseline gap-1.5">
      <span className="figure text-md text-ink">{value}</span>
      <span className="text-2xs text-ink-muted">{label}</span>
    </div>
  )
}

function Menu({
  people,
  items,
  onOpen,
}: {
  people: Array<{ name: string; items: JiraItem[] }>
  items: JiraItem[]
  onOpen: (owner: string) => void
}) {
  const { snapshot } = useDiagnostics()
  const counts = jiraCounts(items)

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-3">
      <h1 className="sr-only">Swarm display</h1>
      <div className="grid min-h-0 flex-1 auto-rows-fr grid-cols-2 gap-3 sm:grid-cols-4">
        {people.map((person) => (
          <PersonTile
            key={person.name}
            name={person.name}
            items={person.items}
            onOpen={() => onOpen(person.name)}
          />
        ))}
        <button type="button" onClick={() => onOpen(EVERYONE)} className={tile}>
          <span className="figure flex size-[88px] items-center justify-center text-3xl text-ink">
            {items.length}
          </span>
          <span className="mb-1 font-display text-xl font-medium text-ink">{EVERYONE}</span>
          <Line label="Board">
            <span className="text-ink-secondary">all issues</span>
          </Line>
          <Line label="People">
            <span className="text-ink-secondary">{people.length}</span>
          </Line>
        </button>
      </div>

      <div className="flex shrink-0 flex-wrap justify-center gap-x-8 gap-y-1">
        <Stat value={snapshot?.activeConnectionCount ?? '-'} label="live connections" />
        <Stat value={snapshot?.uptime ?? '-'} label="server uptime" />
        <Stat value={counts.open} label="open issues" />
        <Stat value={counts.total} label="total issues" />
      </div>
    </div>
  )
}

function BoardCard({ item, showOwner }: { item: JiraItem; showOwner: boolean }) {
  return (
    <li className="shrink-0 rounded-control border border-line bg-surface px-2.5 py-2">
      <div className="flex items-baseline justify-between gap-2">
        <span className="tag text-2xs text-primary">{item.key}</span>
        {showOwner ? (
          <span className="truncate text-2xs text-ink-secondary">{item.assignee ?? UNASSIGNED}</span>
        ) : null}
      </div>
      <p className="mt-0.5 line-clamp-2 text-xs leading-snug text-ink">{item.summary}</p>
    </li>
  )
}

function Board({
  owner,
  people,
  items,
  onBack,
}: {
  owner: string
  people: Array<{ name: string; items: JiraItem[] }>
  items: JiraItem[]
  onBack: () => void
}) {
  const team = owner === EVERYONE
  const person = team ? undefined : people.find((entry) => entry.name === owner)
  const ownerItems = person ? person.items : items
  const current = ownerItems.find(isInProgress) ?? ownerItems.find((item) => !isDone(item))

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-3">
      <header className="flex shrink-0 items-center gap-3">
        {person ? <Companion pose={poseFor(person.items)} size={44} /> : null}
        <div className="min-w-0 flex-1">
          <h1 className="font-display text-xl font-medium leading-tight text-ink">{owner}</h1>
          {current ? (
            <p className="flex items-center gap-2 text-xs">
              <span className="text-ink-muted">Now:</span>
              <span className="truncate text-ink-secondary">{current.summary}</span>
              <span className={cn('shrink-0', categoryTone(current.statusCategory))}>
                {current.status}
              </span>
            </p>
          ) : null}
        </div>
        <button type="button" onClick={onBack} className={buttonClass('primary', touch)}>
          Back
        </button>
      </header>

      <div className="grid min-h-0 flex-1 auto-rows-fr grid-cols-2 gap-3 sm:grid-cols-4">
        {boardColumns(ownerItems).map((column) => {
          const columnItems = ownerItems.filter(
            (item) => (item.statusCategory || 'No category') === column,
          )
          return (
            <section key={column} aria-label={column} className="flex min-h-0 flex-col">
              <h2 className="flex shrink-0 items-baseline gap-2 border-b border-line pb-1.5">
                <span className={cn('text-sm font-medium', categoryTone(column))}>{column}</span>
                <span className="text-xs text-ink-muted">{columnItems.length}</span>
              </h2>
              {columnItems.length > 0 ? (
                <ul className="mt-2 flex min-h-0 flex-1 flex-col gap-2 overflow-y-auto overscroll-contain">
                  {columnItems.map((item) => (
                    <BoardCard key={item.key} item={item} showOwner={team} />
                  ))}
                </ul>
              ) : (
                <p className="mt-2 text-xs text-ink-muted">Nothing here</p>
              )}
            </section>
          )
        })}
      </div>
    </div>
  )
}

/** The status line along the bottom. Tapping it reveals Exit for a few seconds. */
function StatusBar({ jiraNote }: { jiraNote: string }) {
  const status = connectionStatus(useDiagnostics())
  const [showExit, setShowExit] = useState(false)

  useEffect(() => {
    if (!showExit) return
    const timer = window.setTimeout(() => setShowExit(false), EXIT_VISIBLE_MS)
    return () => window.clearTimeout(timer)
  }, [showExit])

  const statusText =
    (status.tone === 'live' ? 'Connected to Swarm' : status.note ?? 'Connecting to server') +
    (status.count !== null ? ` - ${status.count} ${status.noun}` : '') +
    (jiraNote ? ` - ${jiraNote}` : '')

  return (
    <footer className="relative flex h-11 shrink-0 items-center justify-between gap-3">
      <button
        type="button"
        onClick={() => setShowExit((shown) => !shown)}
        aria-expanded={showExit}
        aria-label={`${statusText}. Show display options`}
        className="flex h-full min-w-0 flex-1 items-center gap-2 text-left text-xs"
      >
        <span
          aria-hidden="true"
          className={cn('size-2 shrink-0 rounded-full', status.tone === 'live' ? 'bg-success' : 'bg-warning')}
        />
        <span className="truncate text-ink-secondary">{statusText}</span>
      </button>
      {showExit ? (
        <Link
          to="/admin"
          onClick={() => {
            if (document.fullscreenElement) void document.exitFullscreen().catch(() => {})
          }}
          className={buttonClass('quiet', touch)}
        >
          Exit display
        </Link>
      ) : null}
    </footer>
  )
}

/**
 * Full-screen kiosk view sized for the Raspberry Pi 7" touchscreen (800x480).
 * The page never scrolls; only board columns scroll inside themselves.
 */
export function DisplayPage() {
  const [owner, setOwner] = useState<string | null>(null)
  const { result, loading, error, retry } = useJiraDashboard()

  usePageMeta({
    title: 'Display - Swarm',
    description: 'What everyone on the Swarm is working on right now.',
    path: '/display',
  })

  const items = result?.items ?? []
  const people = groupByAssignee(items).filter((group) => group.name !== UNASSIGNED)
  const jiraNote = error
    ? 'Jira unavailable'
    : loading
      ? 'Loading Jira issues'
      : result
        ? `${result.project.name} - ${result.project.jiraProjectKey}`
        : 'No Jira project configured'

  return (
    <div className="relative flex h-svh flex-col gap-2 overflow-hidden bg-canvas px-3 pt-3">
      <SectionTexture />
      <main className="relative flex min-h-0 flex-1 flex-col">
        {loading && !result ? (
          <div role="status" className="flex flex-1 items-center justify-center text-sm text-ink-muted">
            Loading Jira issues
          </div>
        ) : error ? (
          <div role="alert" className="flex flex-1 flex-col items-center justify-center gap-3 text-center">
            <p className="text-sm text-danger">Could not load Jira issues: {error}</p>
            <button type="button" onClick={retry} className={buttonClass('primary', touch)}>
              Try again
            </button>
          </div>
        ) : !result ? (
          <div className="flex flex-1 items-center justify-center text-center text-sm text-ink-muted">
            No Jira projects configured on the server.
          </div>
        ) : owner ? (
          <Board
            owner={owner}
            people={people}
            items={items}
            onBack={() => setOwner(null)}
          />
        ) : (
          <Menu people={people} items={items} onOpen={setOwner} />
        )}
      </main>
      <StatusBar jiraNote={jiraNote} />
    </div>
  )
}
