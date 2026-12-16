import { useState } from 'react'
import type { JiraGroup, JiraItem } from '../../lib/jira'
import { assigneeName, categoryTone } from '../../lib/jira'
import { cn } from '../../lib/cn'
import { buttonClass } from '../ui/button'
import { EmptyState } from '../ui/EmptyState'
import { ChevronRightIcon } from '../ui/icons'

function WorkItemRow({ item }: { item: JiraItem }) {
  return (
    <a
      href={item.url}
      target="_blank"
      rel="noreferrer"
      className="flex w-full items-start gap-3 rounded-control px-3 py-2.5 text-left transition-colors duration-[var(--duration-fast)] hover:bg-hover active:bg-selected focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
    >
      <span className="tag w-16 shrink-0 pt-0.5 text-2xs text-primary">{item.key}</span>
      <span className="min-w-0 flex-1 text-sm leading-snug text-ink">{item.summary}</span>
      <span className={cn('w-[86px] shrink-0 pt-0.5 text-xs', categoryTone(item.statusCategory))}>
        {item.status}
      </span>
      <span className="hidden w-[92px] shrink-0 truncate pt-0.5 text-xs text-ink-muted md:block">
        {assigneeName(item)}
      </span>
    </a>
  )
}

interface WorkbenchProps {
  groups: JiraGroup[]
  itemCount: number
}

export function Workbench({ groups, itemCount }: WorkbenchProps) {
  const [collapsedIds, setCollapsedIds] = useState<string[]>([])
  const allCollapsed = groups.length > 0 && groups.every((group) => collapsedIds.includes(group.id))

  const toggleGroup = (id: string) =>
    setCollapsedIds((current) =>
      current.includes(id) ? current.filter((value) => value !== id) : [...current, id],
    )

  return (
    <section aria-label="Workbench" className="min-w-0">
      <div className="flex items-baseline justify-between gap-4">
        <div className="flex items-baseline gap-3">
          <h2 className="font-display text-xl font-medium text-ink">Workbench</h2>
          <span className="text-xs text-ink-muted">{itemCount} issues</span>
        </div>
        <button
          type="button"
          onClick={() => setCollapsedIds(allCollapsed ? [] : groups.map((group) => group.id))}
          className={buttonClass('quiet')}
        >
          {allCollapsed ? 'Expand all' : 'Collapse all'}
        </button>
      </div>

      <div className="mt-2">
        {groups.map((group) => {
          const collapsed = collapsedIds.includes(group.id)
          const panelId = `workbench-group-${group.id}`
          return (
            <section key={group.id} className="mt-4 first:mt-1">
              <h3>
                <button
                  type="button"
                  aria-expanded={!collapsed}
                  aria-controls={panelId}
                  onClick={() => toggleGroup(group.id)}
                  className="flex min-h-11 w-full items-baseline gap-2 py-2 text-left text-ink transition-colors duration-[var(--duration-fast)] hover:text-primary active:text-primary"
                >
                  <ChevronRightIcon
                    className={cn(
                      'mt-0.5 shrink-0 text-ink-muted transition-transform duration-[var(--duration-fast)]',
                      !collapsed && 'rotate-90',
                    )}
                  />
                  <span className="font-display text-lg font-medium">{group.name}</span>
                  <span className="text-xs text-ink-muted">{group.items.length}</span>
                </button>
              </h3>

              <div id={panelId} hidden={collapsed}>
                {group.items.length > 0 ? (
                  <ul className="flex flex-col">
                    {group.items.map((item) => (
                      <li key={item.key}>
                        <WorkItemRow item={item} />
                      </li>
                    ))}
                  </ul>
                ) : (
                  <EmptyState title="No child issues" body="Issues with this parent appear here." />
                )}
              </div>
            </section>
          )
        })}
      </div>
    </section>
  )
}
