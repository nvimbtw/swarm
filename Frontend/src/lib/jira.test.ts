import { describe, expect, it } from 'vitest'
import {
  UNASSIGNED,
  boardColumns,
  groupByAssignee,
  groupJiraWork,
  jiraCounts,
  type JiraItem,
} from './jira'

function item(overrides: Partial<JiraItem>): JiraItem {
  return {
    key: 'SWARM-1',
    summary: 'Issue',
    type: 'Task',
    status: 'To Do',
    statusCategory: 'To Do',
    labels: [],
    priority: null,
    parent: null,
    assignee: null,
    created: null,
    updated: null,
    url: 'https://example.atlassian.net/browse/SWARM-1',
    ...overrides,
  }
}

const items: JiraItem[] = [
  item({ key: 'SWARM-1', type: 'Epic', isEpic: true, summary: 'Connector' }),
  item({
    key: 'SWARM-2',
    status: 'In Progress',
    statusCategory: 'In Progress',
    parent: { key: 'SWARM-1', summary: 'Connector', type: 'Epic' },
    assignee: 'aleks',
  }),
  item({
    key: 'SWARM-3',
    status: 'Done',
    statusCategory: 'Done',
    parent: { key: 'SWARM-1', summary: 'Connector', type: 'Epic' },
    assignee: 'jan',
  }),
  item({ key: 'SWARM-4', assignee: 'aleks' }),
]

describe('jira helpers', () => {
  it('counts issues by status category', () => {
    expect(jiraCounts(items)).toEqual({ total: 4, open: 3, todo: 2, inProgress: 1, done: 1 })
  })

  it('groups child issues under their parent and keeps standalone issues together', () => {
    const groups = groupJiraWork(items)
    expect(groups.map((group) => group.id)).toEqual(['SWARM-1', 'standalone'])
    expect(groups[0].items.map((entry) => entry.key)).toEqual(['SWARM-2', 'SWARM-3'])
    expect(groups[1].items.map((entry) => entry.key)).toEqual(['SWARM-4'])
  })

  it('groups assignees alphabetically with unassigned last', () => {
    const groups = groupByAssignee([...items, item({ key: 'SWARM-5' }), item({ key: 'SWARM-6', assignee: ' ' })])
    expect(groups.map((group) => group.name)).toEqual(['aleks', 'jan', UNASSIGNED])
  })

  it('keeps to do, in progress and done columns plus any unknown category', () => {
    expect(boardColumns(items)).toEqual(['To Do', 'In Progress', 'Done'])
    expect(boardColumns([...items, item({ statusCategory: 'Blocked' })])).toContain('Blocked')
  })
})
