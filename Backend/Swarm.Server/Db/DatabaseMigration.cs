
using Microsoft.Data.Sqlite;

namespace Swarm.Server.Db;

public static class DatabaseMigration
{
    public static async Task MigrateOldSchemaAsync(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA table_info(Session);";

        await using var reader = await check.ExecuteReaderAsync();

        bool hasSession = false;
        bool hasNewOwner = false;

        while (await reader.ReadAsync())
        {
            hasSession = true;

            if (reader.GetString(1) == "OwnerUserID")
                hasNewOwner = true;
        }

        await reader.DisposeAsync();

        if (!hasSession || hasNewOwner)
            return;

        await ExecuteAsync(connection, "PRAGMA foreign_keys=OFF;");

        await ExecuteAsync(connection, @"
            ALTER TABLE RequestEvent RENAME TO RequestEvent_Old;
            ALTER TABLE WorkRequest RENAME TO WorkRequest_Old;
            ALTER TABLE Session RENAME TO Session_Old;");

        await ExecuteAsync(connection, Swarm.Server.Classi.Session.CreateTableSql());
        await ExecuteAsync(connection, Swarm.Server.Classi.WorkRequest.CreateTableSql());
        await ExecuteAsync(connection, Swarm.Server.Classi.RequestEvent.CreateTableSql());

        await ExecuteAsync(connection, @"
            INSERT OR IGNORE INTO Session (ID, OwnerUserID, MachineID, HarnessID, SessionName, ProjectId,
                Control, ExternalThreadID, WorkspacePath, Mode, ConnectionState, ActivityState,
                ActivitySummary, ConnectedAt, LastSeenAt, DisconnectedAt)
            SELECT s.ID, m.UserID, s.MachineID, s.HarnessID, '', '', 0, s.ExternalThreadID,
                s.WorkspacePath, s.Mode, s.ConnectionState, s.ActivityState, s.ActivitySummary,
                s.ConnectedAt, s.LastSeenAt, s.DisconnectedAt
            FROM Session_Old s JOIN Member m ON m.ID=s.OwnerMemberID;

            INSERT OR IGNORE INTO WorkRequest (ID, TargetSessionID, RequesterUserID, RequesterSessionID,
                ParentRequestID, ThreadID, WorkItemID, Kind, DeliveryMode, Prompt, Status, Model,
                Reasoning, Error, DeliveredAt, StartedAt, FinishedAt)
            SELECT w.ID, w.TargetSessionID, m.UserID, w.RequesterSessionID, w.ParentRequestID,
                w.ThreadID, w.WorkItemID, w.Kind, w.DeliveryMode, w.Prompt, w.Status, w.Model,
                w.Reasoning, w.Error, w.DeliveredAt, w.StartedAt, w.FinishedAt
            FROM WorkRequest_Old w JOIN Member m ON m.ID=w.RequesterMemberID
            JOIN Session s ON s.ID=w.TargetSessionID;

            INSERT INTO RequestEvent (ID, RequestID, Kind, SummaryMarkdown, DiscordMessageID,
                Output, Error, CreatedAt)
            SELECT e.ID, e.RequestID, e.Kind, e.SummaryMarkdown, e.DiscordMessageID,
                e.Output, e.Error, e.CreatedAt
            FROM RequestEvent_Old e JOIN WorkRequest w ON w.ID=e.RequestID;

            DROP TABLE RequestEvent_Old;
            DROP TABLE WorkRequest_Old;
            DROP TABLE Session_Old;");

        await ExecuteAsync(connection, "PRAGMA foreign_keys=ON;");
    }

    /// <summary>
    /// The tracker moved to Jira, so the old tracker tables go. Children are dropped before parents so
    /// SQLite's implicit DELETE never trips a foreign key. Thread rows they pointed at stay: Questions
    /// may still reference them, and Documents never shared them.
    /// </summary>
    public static Task DropLegacyTrackerAsync(SqliteConnection connection, SqliteTransaction transaction) =>
        DatabaseQueries.ExecuteAsync(connection, transaction, """
            DROP VIEW IF EXISTS WorkItemOverview;
            DROP INDEX IF EXISTS IX_WorkItem_Project;
            DROP INDEX IF EXISTS IX_Initiative_Project;
            DROP TABLE IF EXISTS WorkItemEvent;
            DROP TABLE IF EXISTS WorkItemLink;
            DROP TABLE IF EXISTS WorkItem;
            DROP TABLE IF EXISTS Initiative;
            """, default);

    /// <summary>
    /// The original Question table (RequestID and ThreadID NOT NULL, no session, channel, answer or expiry) was a
    /// schema placeholder that nothing wrote. Ask-and-wait needs questions from local work (no request) and from
    /// channels that are not registered threads, so the table is rebuilt once. Any old rows are carried over: the
    /// session comes from their request, the channel from their thread, and they expire at creation.
    /// </summary>
    public static async Task RebuildQuestionAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        bool exists = false, current = false;
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "PRAGMA table_info(Question);";
            await using var reader = await check.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                exists = true;
                current |= reader.GetString(1) == "SessionID";
            }
        }
        if (!exists || current) return;
        await DatabaseQueries.ExecuteAsync(connection, transaction, """
            ALTER TABLE Question RENAME TO Question_Old;
            CREATE TABLE Question (
                ID INTEGER PRIMARY KEY, SessionID TEXT NOT NULL REFERENCES Session(ID),
                RequestID TEXT REFERENCES WorkRequest(ID), ThreadID INTEGER REFERENCES Thread(ID),
                DiscordChannelID TEXT NOT NULL, DiscordMessageID TEXT UNIQUE,
                Text TEXT NOT NULL, Options TEXT, State TEXT NOT NULL,
                AnsweredByUserID INTEGER REFERENCES "User"(ID), AnsweredByMemberID INTEGER REFERENCES Member(ID),
                Answer TEXT, AnswerReference TEXT, AnswerRequestID TEXT REFERENCES WorkRequest(ID),
                CreatedAt TEXT NOT NULL, ExpiresAt TEXT NOT NULL, AnsweredAt TEXT
            );
            INSERT INTO Question (ID, SessionID, RequestID, ThreadID, DiscordChannelID, DiscordMessageID, Text, State,
                AnsweredByMemberID, AnswerReference, CreatedAt, ExpiresAt, AnsweredAt)
            SELECT q.ID, w.TargetSessionID, q.RequestID, q.ThreadID, COALESCE(t.DiscordThreadID, ''),
                q.DiscordMessageID, q.Text, q.State, q.AnsweredByMemberID, q.AnswerReference, q.CreatedAt,
                q.CreatedAt, q.AnsweredAt
            FROM Question_Old q JOIN WorkRequest w ON w.ID=q.RequestID LEFT JOIN Thread t ON t.ID=q.ThreadID;
            DROP TABLE Question_Old;
            """, default);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
