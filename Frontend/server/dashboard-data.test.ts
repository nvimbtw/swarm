// @vitest-environment node
import { DatabaseSync } from 'node:sqlite'
import { describe, expect, it } from 'vitest'
import { age, readDashboard } from './dashboard-data'

const NOW = Date.parse('2026-12-02T12:00:00Z')
const at = (minutesAgo: number) => new Date(NOW - minutesAgo * 60_000).toISOString()

// Only the columns the dashboard reads, with the backend's names.
function database() {
  const db = new DatabaseSync(':memory:')
  db.exec(`
    CREATE TABLE "User" (ID INTEGER PRIMARY KEY, DiscordUserID TEXT, Name TEXT);
    CREATE TABLE Machine (ID INTEGER PRIMARY KEY, Name TEXT);
    CREATE TABLE Harness (ID INTEGER PRIMARY KEY, Name TEXT);
    CREATE TABLE Member (ID INTEGER PRIMARY KEY, DisplayName TEXT);
    CREATE TABLE Session (ID TEXT PRIMARY KEY, OwnerUserID INTEGER, MachineID INTEGER, HarnessID INTEGER,
      OwnerMemberID INTEGER, ConnectionState TEXT, ConnectedAt TEXT, LastSeenAt TEXT, DisconnectedAt TEXT);
    CREATE TABLE WorkRequest (ID TEXT PRIMARY KEY, TargetSessionID TEXT, RequesterSessionID TEXT,
      WorkItemID INTEGER, Prompt TEXT, Status TEXT, DeliveryMode TEXT, CreatedAt TEXT, FinishedAt TEXT);
    CREATE TABLE RequestEvent (ID INTEGER PRIMARY KEY, RequestID TEXT, Kind TEXT, CreatedAt TEXT);
    CREATE TABLE Initiative (ID INTEGER PRIMARY KEY, Title TEXT, DeletedAt TEXT);
    CREATE TABLE WorkItem (ID INTEGER PRIMARY KEY, InitiativeID INTEGER, OwnerMemberID INTEGER, Status TEXT,
      Title TEXT, Priority INTEGER DEFAULT 0, DeletedAt TEXT);
    CREATE TABLE WorkItemEvent (ID INTEGER PRIMARY KEY, WorkItemID INTEGER, ActorMemberID INTEGER,
      NewStatus TEXT, Summary TEXT, CreatedAt TEXT);

    INSERT INTO "User" VALUES (1, '111', '111'), (2, '222', '222');
    INSERT INTO Machine VALUES (1, 'jan@framework'), (2, 'aleks@t14');
    INSERT INTO Harness VALUES (1, 'codex'), (2, 't3code');
    INSERT INTO Member VALUES (1, 'jan');
  `)
  const session = db.prepare('INSERT INTO Session VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)')
  session.run('busy', 1, 1, 1, 1, 'connected', at(30), at(0), null)
  session.run('asker', 2, 2, 2, null, 'connected', at(20), at(0), null)
  session.run('gone', 2, 2, 1, null, 'disconnected', at(90), at(60), at(60))
  const request = db.prepare('INSERT INTO WorkRequest VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)')
  request.run('r1', 'busy', 'asker', 7, 'Fix the reconnect bug\nwith details', 'started', 'inject', at(5), null)
  request.run('r2', 'busy', null, null, 'Second task', 'queued', 'queue', at(2), null)
  request.run('r3', 'busy', null, null, 'Ancient task', 'queued', 'queue', at(60 * 30), null)
  db.exec(`
    INSERT INTO RequestEvent VALUES (1, 'r1', 'started', '${at(4)}'), (2, 'r3', 'failed', '${at(3)}');
    INSERT INTO Initiative VALUES (5, 'Connector', NULL);
    INSERT INTO WorkItem VALUES (7, 5, 1, 'in-progress', 'Reconnect', 1, NULL), (8, NULL, NULL, 'open', 'Loose', 0, NULL),
      (9, 5, 1, 'closed', 'Deleted one', 0, '${at(1)}');
    INSERT INTO WorkItemEvent VALUES (1, 7, 1, 'in-progress', 'moved', '${at(1)}');
  `)
  return db
}

describe('readDashboard', () => {
  const data = readDashboard(database(), NOW)

  it('names sessions by member, falls back to the user, and derives the pose from requests', () => {
    expect(data.sessions.map((s) => [s.id, s.owner, s.harness, s.pose, s.connected])).toEqual([
      ['busy', 'jan', 'codex', 'generating', true],
      ['asker', '222', 't3code', 'request-sent', true],
      ['gone', '222', 'codex', 'offline', false],
    ])
  })

  it('runs the started request now, queues the rest oldest first, and drops stale ones', () => {
    expect(data.nowRequest).toMatchObject({ id: 'r1', title: 'Fix the reconnect bug', itemId: '7', state: 'in-progress', delivery: 'inject', age: '5m' })
    expect(data.requests.map((r) => [r.id, r.state, r.itemId])).toEqual([['r2', 'queued', null]])
  })

  it('merges request, work item and session events newest first', () => {
    expect(data.history.map((e) => [e.text, e.kind])).toEqual([
      ['Moved to in progress', 'state'],
      ['Request failed', 'failed'],
      ['Request started', 'request'],
      ['Session connected', 'session'],
      ['Session connected', 'session'],
      ['Session disconnected', 'session'],
      ['Session connected', 'session'],
    ])
  })

  it('lists live work items with their latest session and an initiative for loose ones', () => {
    expect(data.workItems.map((w) => [w.id, w.initiativeId, w.owner, w.sessionId])).toEqual([
      ['7', '5', 'jan', 'busy'],
      ['8', 'none', '', null],
    ])
    expect(data.initiatives).toEqual([{ id: '5', name: 'Connector' }, { id: 'none', name: 'No initiative' }])
  })

  it('formats ages in the largest whole unit', () => {
    expect([age(at(0.5), NOW), age(at(5), NOW), age(at(180), NOW), age(at(60 * 50), NOW)]).toEqual(['30s', '5m', '3h', '2d'])
  })
})
