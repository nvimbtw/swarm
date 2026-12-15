export interface Project {
  key: string
  name: string
  jiraProjectKey: string
}

export interface JiraParent {
  key: string
  summary: string | null
  type: string | null
}

export interface JiraItem {
  key: string
  summary: string
  type: string
  status: string
  statusCategory: string
  labels: string[]
  priority: string | null
  parent: JiraParent | null
  assignee: string | null
  created: string | null
  updated: string | null
  url: string
  isEpic?: boolean
}

export interface WorkResult {
  project: Project
  items: JiraItem[]
  nextPageToken: string | null
}

export interface JiraCounts {
  total: number
  open: number
  todo: number
  inProgress: number
  done: number
}

export interface JiraGroup {
  id: string
  key: string | null
  name: string
  items: JiraItem[]
}

export interface AssigneeGroup {
  name: string
  items: JiraItem[]
}

export const UNASSIGNED = 'Unassigned'

async function responseError(response: Response) {
  try {
    const body = (await response.json()) as { error?: string }
    return body.error ?? `Request failed (${response.status})`
  } catch {
    return response.status >= 500 ? 'Backend or Jira service unavailable' : `Request failed (${response.status})`
  }
}

async function getJson<T>(path: string, signal?: AbortSignal): Promise<T> {
  const response = await fetch(path, { signal })
  if (!response.ok) throw new Error(await responseError(response))
  return response.json() as Promise<T>
}

export function fetchProjects(signal?: AbortSignal) {
  return getJson<Project[]>('/api/dashboard/projects', signal)
}

export function fetchWork(projectKey: string, pageToken?: string | null, signal?: AbortSignal) {
  const params = new URLSearchParams()
  if (pageToken) params.set('pageToken', pageToken)
  const query = params.toString()
  return getJson<WorkResult>(
    `/api/dashboard/work/${encodeURIComponent(projectKey)}${query ? `?${query}` : ''}`,
    signal,
  )
}

export function assigneeName(item: JiraItem) {
  return item.assignee?.trim() || UNASSIGNED
}

export function isEpicItem(item: JiraItem) {
  return item.isEpic ?? item.type.toLowerCase() === 'epic'
}

export function categoryTone(category: string) {
  switch (category.toLowerCase()) {
    case 'done':
      return 'text-closed'
    case 'in progress':
      return 'text-progress'
    default:
      return 'text-ink-muted'
  }
}

export function jiraCounts(items: JiraItem[]): JiraCounts {
  let todo = 0
  let inProgress = 0
  let done = 0
  for (const item of items) {
    switch (item.statusCategory.toLowerCase()) {
      case 'done':
        done += 1
        break
      case 'in progress':
        inProgress += 1
        break
      default:
        todo += 1
    }
  }
  return { total: items.length, open: todo + inProgress, todo, inProgress, done }
}

export function groupJiraWork(items: JiraItem[]): JiraGroup[] {
  const groups = new Map<string, JiraGroup>()
  const ensure = (id: string, key: string | null, name: string) => {
    let group = groups.get(id)
    if (!group) {
      group = { id, key, name, items: [] }
      groups.set(id, group)
    }
    return group
  }

  for (const item of items) {
    if (isEpicItem(item)) ensure(item.key, item.key, item.summary)
  }
  for (const item of items) {
    if (isEpicItem(item)) continue
    if (item.parent) {
      const parent = ensure(item.parent.key, item.parent.key, item.parent.summary ?? item.parent.key)
      parent.items.push(item)
    }
  }
  const standalone = items.filter((item) => !isEpicItem(item) && !item.parent)
  if (standalone.length > 0) ensure('standalone', null, 'Standalone work').items = standalone
  return [...groups.values()]
}

export function groupByAssignee(items: JiraItem[]): AssigneeGroup[] {
  const groups = new Map<string, JiraItem[]>()
  for (const item of items) {
    const name = assigneeName(item)
    const group = groups.get(name)
    if (group) group.push(item)
    else groups.set(name, [item])
  }
  return [...groups.entries()]
    .map(([name, grouped]) => ({ name, items: grouped }))
    .sort((a, b) => {
      if (a.name === UNASSIGNED) return 1
      if (b.name === UNASSIGNED) return -1
      return a.name.localeCompare(b.name)
    })
}

export const STATUS_COLUMNS = ['To Do', 'In Progress', 'Done']

export function boardColumns(items: JiraItem[]) {
  const extra = [
    ...new Set(
      items
        .map((item) => item.statusCategory || 'No category')
        .filter((category) => !STATUS_COLUMNS.includes(category)),
    ),
  ]
  return [...STATUS_COLUMNS, ...extra]
}
