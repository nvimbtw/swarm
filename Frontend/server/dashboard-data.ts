/**
 * Reads the Swarm server's SQLite database (read-only) and shapes it for the dashboard.
 * The backend has no browser endpoint for sessions, requests or work items, so the
 * dev and preview servers read its database file directly instead. Nothing is written.
 *
 * shortcut: this mirrors the backend's table layout; update the queries when its schema changes.
 */
import { existsSync } from 'node:fs'
import { DatabaseSync } from 'node:sqlite'

type Pose = 'generating' | 'request-sent' | 'request-received' | 'away' | 'completed' | 'offline'

// Statuses from the backend's WorkRequestRepository and AgentRouter.
const OPEN = ['sending', 'queued', 'injected', 'started']
const FAILED = ['failed', 'interrupted', 'unknown']
// The backend forgets undelivered requests after 24 hours; older open rows are stale.
const OPEN_FOR_MS = 24 * 60 * 60 * 1000
const COMPLETED_POSE_MS = 10 * 60 * 1000
const HISTORY_LIMIT = 20

const ms = (iso: string | null) => (iso ? Date.parse(iso) : Number.NaN)

export function age(iso: string | null, now: number) {
  const seconds = Math.max(0, Math.round((now - ms(iso)) / 1000))
  if (!Number.isFinite(seconds)) return ''
  if (seconds < 60) return `${seconds}s`
  if (seconds < 3600) return `${Math.floor(seconds / 60)}m`
  if (seconds < 86400) return `${Math.floor(seconds / 3600)}h`
  return `${Math.floor(seconds / 86400)}d`
}

/** The first line of a prompt, short enough for one row. */
function title(prompt: string) {
  const line = prompt.trim().split('\n')[0] ?? ''
  return line.length > 120 ? `${line.slice(0, 119)}…` : line || '(empty prompt)'
}

interface SessionRow { id: string; owner: string; harness: string; machine: string; state: string }
interface RequestRow {
  id: string; prompt: string; sessionId: string; requesterSessionId: string | null
  itemId: number | null; status: string; delivery: string; createdAt: string; finishedAt: string | null
}

export function readDashboard(db: DatabaseSync, now = Date.now()) {
  const sessionRows = db.prepare(`
    SELECT s.ID id, COALESCE(mem.DisplayName, u.Name) owner, h.Name harness, m.Name machine,
      s.ConnectionState state
    FROM Session s
    JOIN "User" u ON u.ID = s.OwnerUserID
    JOIN Machine m ON m.ID = s.MachineID
    JOIN Harness h ON h.ID = s.HarnessID
    LEFT JOIN Member mem ON mem.ID = s.OwnerMemberID
    ORDER BY s.ConnectionState = 'connected' DESC, s.LastSeenAt DESC
    LIMIT 100`).all() as unknown as SessionRow[]

  const requestRows = db.prepare(`
    SELECT ID id, Prompt prompt, TargetSessionID sessionId, RequesterSessionID requesterSessionId,
      WorkItemID itemId, Status status, DeliveryMode delivery, CreatedAt createdAt, FinishedAt finishedAt
    FROM WorkRequest
    ORDER BY CreatedAt DESC
    LIMIT 500`).all() as unknown as RequestRow[]

  const open = requestRows.filter((r) => OPEN.includes(r.status) && now - ms(r.createdAt) < OPEN_FOR_MS)

  const pose = (session: SessionRow): Pose => {
    if (session.state !== 'connected') return 'offline'
    const target = open.filter((r) => r.sessionId === session.id)
    if (target.some((r) => r.status === 'started')) return 'generating'
    if (target.length > 0) return 'request-received'
    if (open.some((r) => r.requesterSessionId === session.id)) return 'request-sent'
    const last = requestRows.find((r) => r.sessionId === session.id && r.finishedAt)
    if (last?.status === 'completed' && now - ms(last.finishedAt) < COMPLETED_POSE_MS) return 'completed'
    return 'away'
  }

  const sessions = sessionRows.map((s) => ({
    id: s.id,
    owner: s.owner,
    harness: s.harness,
    machine: s.machine,
    pose: pose(s),
    connected: s.state === 'connected',
  }))

  // Oldest first, like a queue; the most recently started request is the one running "now".
  const shaped = [...open].reverse().map((r) => ({
    id: r.id,
    title: title(r.prompt),
    sessionId: r.sessionId,
    itemId: r.itemId === null ? null : String(r.itemId),
    state: r.status === 'started' ? ('in-progress' as const) : ('queued' as const),
    delivery: r.delivery === 'inject' ? ('inject' as const) : ('queue' as const),
    age: age(r.createdAt, now),
  }))
  const nowRequest = [...shaped].reverse().find((r) => r.state === 'in-progress') ?? null
  const requests = shaped.filter((r) => r !== nowRequest)

  const sessionName = new Map(sessions.map((s) => [s.id, `${s.owner} / ${s.harness}`]))
  const history = [
    ...(db.prepare(`
      SELECT e.ID id, e.Kind kind, e.CreatedAt at, r.TargetSessionID sessionId, r.WorkItemID itemId
      FROM RequestEvent e JOIN WorkRequest r ON r.ID = e.RequestID
      ORDER BY e.CreatedAt DESC LIMIT ${HISTORY_LIMIT}`).all() as unknown as Array<{
        id: number; kind: string; at: string; sessionId: string; itemId: number | null }>
    ).map((e) => ({
      id: `r${e.id}`,
      text: `Request ${e.kind}`,
      detail: [e.itemId === null ? null : `#${e.itemId}`, sessionName.get(e.sessionId)].filter(Boolean).join(' — '),
      at: e.at,
      kind: FAILED.includes(e.kind) ? ('failed' as const) : ('request' as const),
    })),
    ...(db.prepare(`
      SELECT e.ID id, e.WorkItemID itemId, e.NewStatus status, e.Summary summary, e.CreatedAt at,
        COALESCE(mem.DisplayName, '') actor
      FROM WorkItemEvent e LEFT JOIN Member mem ON mem.ID = e.ActorMemberID
      ORDER BY e.CreatedAt DESC LIMIT ${HISTORY_LIMIT}`).all() as unknown as Array<{
        id: number; itemId: number; status: string | null; summary: string; at: string; actor: string }>
    ).map((e) => ({
      id: `w${e.id}`,
      text: e.status ? `Moved to ${e.status.replace('-', ' ')}` : e.summary,
      detail: [`#${e.itemId}`, e.actor].filter(Boolean).join(' — '),
      at: e.at,
      kind: 'state' as const,
    })),
    ...sessionRows.flatMap((s) => {
      const row = db.prepare('SELECT ConnectedAt c, DisconnectedAt d FROM Session WHERE ID = ?').get(s.id) as
        { c: string | null; d: string | null }
      const detail = `${s.owner} / ${s.harness} — ${s.machine}`
      return [
        row.c ? { id: `c${s.id}`, text: 'Session connected', detail, at: row.c, kind: 'session' as const } : null,
        row.d ? { id: `d${s.id}`, text: 'Session disconnected', detail, at: row.d, kind: 'session' as const } : null,
      ].filter((event) => event !== null)
    }),
  ]
    .sort((a, b) => ms(b.at) - ms(a.at))
    .slice(0, HISTORY_LIMIT)
    .map(({ at, ...event }) => ({ ...event, age: age(at, now) }))

  const latestSession = db.prepare(
    'SELECT TargetSessionID s FROM WorkRequest WHERE WorkItemID = ? ORDER BY CreatedAt DESC LIMIT 1',
  )
  const workItems = (db.prepare(`
    SELECT w.ID id, w.Title title, w.InitiativeID initiativeId, w.Status state,
      COALESCE(mem.DisplayName, '') owner
    FROM WorkItem w LEFT JOIN Member mem ON mem.ID = w.OwnerMemberID
    WHERE w.DeletedAt IS NULL
    ORDER BY w.Priority DESC, w.ID DESC
    LIMIT 500`).all() as unknown as Array<{
      id: number; title: string; initiativeId: number | null; state: string; owner: string }>
  ).map((w) => ({
    id: String(w.id),
    title: w.title,
    initiativeId: w.initiativeId === null ? 'none' : String(w.initiativeId),
    state: w.state,
    owner: w.owner,
    sessionId: (latestSession.get(w.id) as { s: string } | undefined)?.s ?? null,
  }))

  const initiatives = (db.prepare(
    'SELECT ID id, Title name FROM Initiative WHERE DeletedAt IS NULL ORDER BY ID',
  ).all() as unknown as Array<{ id: number; name: string }>).map((i) => ({ id: String(i.id), name: i.name }))
  if (workItems.some((w) => w.initiativeId === 'none')) initiatives.push({ id: 'none', name: 'No initiative' })

  return { sessions, nowRequest, requests, history, initiatives, workItems }
}

/** Opens the database read-only for one read, so the backend never waits on this process. */
export function loadDashboard(path: string) {
  if (!existsSync(path)) throw new Error(`No Swarm database at ${path}. Start the backend once, or set SWARM_DB.`)
  const db = new DatabaseSync(path, { readOnly: true })
  try {
    db.exec('PRAGMA busy_timeout = 2000')
    return readDashboard(db)
  } finally {
    db.close()
  }
}
