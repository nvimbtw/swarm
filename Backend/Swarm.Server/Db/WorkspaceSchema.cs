using Microsoft.Data.Sqlite;

namespace Swarm.Server.Db;

<<<<<<< Updated upstream
/// <summary>
/// Additive schema for project work. Initiatives and work items live in Jira; the old Initiative,
/// WorkItem, WorkItemLink and WorkItemEvent tables (and the WorkItemOverview view) are dropped by
/// <see cref="DatabaseMigration.DropLegacyTrackerAsync"/>. IssueThread links a Jira issue to its one
/// Discord thread (a #jira forum post or a thread linked with /track) and the embed that mirrors it.
/// IssueTouch records each Jira issue an agent session created or updated through the MCP tools, and
/// ProjectDigest the last day whose digest was posted to the project's #agents channel.
/// Question holds ask-and-wait questions: the asking session, the request it was handling (if any), where it was
/// posted, and the first answer with who gave it and which request delivered it.
/// </summary>
=======
/// <summary>Additive schema for project work and its Discord references.</summary>
>>>>>>> Stashed changes
public static class WorkspaceSchema
{
    public static async Task InitializeAsync(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        await DatabaseMigration.DropLegacyTrackerAsync(connection, transaction);
        await DatabaseMigration.RebuildQuestionAsync(connection, transaction);
        await DatabaseQueries.ExecuteAsync(connection, transaction, Sql, default);
        await AddColumn("Server", "Name", "TEXT NOT NULL DEFAULT ''");
        await AddColumn("Session", "WorkspaceProjectID", "INTEGER REFERENCES Project(ID)");
        await AddColumn("Session", "OwnerMemberID", "INTEGER REFERENCES Member(ID)");
        await AddColumn("WorkRequest", "RequesterMemberID", "INTEGER REFERENCES Member(ID)");
        await AddColumn("WorkRequest", "CreatedAt", "TEXT NOT NULL DEFAULT ''");
<<<<<<< Updated upstream
        // Each Swarm project maps to one Jira project on the configured site (initiatives/work items).
        await AddColumn("Project", "JiraProjectKey", "TEXT");
        // The Discord channel or thread a request was sent from, so the daily digest can link to it.
        await AddColumn("WorkRequest", "DiscordChannelID", "TEXT");
=======
>>>>>>> Stashed changes
        await AddColumn("DocumentRevision", "PublishClaimedAt", "TEXT");
        transaction.Commit();

        async Task AddColumn(string table, string column, string definition)
        {
            using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = $"PRAGMA table_info({table});";
            bool exists = false;
            await using (var reader = await check.ExecuteReaderAsync())
                while (await reader.ReadAsync()) exists |= reader.GetString(1) == column;
            if (!exists)
                await DatabaseQueries.ExecuteAsync(connection, transaction,
                    $"ALTER TABLE {table} ADD COLUMN {column} {definition};", default);
        }
    }

    public const string Sql = """
        CREATE TABLE IF NOT EXISTS Project (
            ID INTEGER PRIMARY KEY, ServerID INTEGER NOT NULL REFERENCES Server(ID),
            Key TEXT NOT NULL UNIQUE, DiscordCategoryID TEXT UNIQUE, Name TEXT NOT NULL, RepositoryURL TEXT,
            JiraProjectKey TEXT
        );
        CREATE TABLE IF NOT EXISTS Channel (
            ID INTEGER PRIMARY KEY, ProjectID INTEGER NOT NULL REFERENCES Project(ID),
            DiscordChannelID TEXT UNIQUE, Name TEXT NOT NULL, Type TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS Thread (
            ID INTEGER PRIMARY KEY, ChannelID INTEGER NOT NULL REFERENCES Channel(ID),
            DiscordThreadID TEXT UNIQUE, Title TEXT NOT NULL, CreatedAt TEXT NOT NULL, DeletedAt TEXT
        );
        CREATE TABLE IF NOT EXISTS Document (
            ID INTEGER PRIMARY KEY, ProjectID INTEGER NOT NULL REFERENCES Project(ID),
            ThreadID INTEGER UNIQUE REFERENCES Thread(ID), Title TEXT NOT NULL, CreatedAt TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL, DeletedAt TEXT, Version INTEGER NOT NULL DEFAULT 1
        );
        CREATE TABLE IF NOT EXISTS DocumentRevision (
            DocumentID INTEGER NOT NULL REFERENCES Document(ID), RevisionNo INTEGER NOT NULL,
            Markdown TEXT NOT NULL, AuthorMemberID INTEGER NOT NULL REFERENCES Member(ID),
            AuthorSessionID TEXT REFERENCES Session(ID), PublishState TEXT NOT NULL DEFAULT 'pending',
            CreatedAt TEXT NOT NULL, PRIMARY KEY(DocumentID, RevisionNo)
        );
        CREATE TABLE IF NOT EXISTS DocumentMessage (
            DocumentID INTEGER NOT NULL, RevisionNo INTEGER NOT NULL, PartIndex INTEGER NOT NULL,
            DiscordMessageID TEXT NOT NULL, PublishedAt TEXT NOT NULL,
            PRIMARY KEY(DocumentID, RevisionNo, PartIndex),
            FOREIGN KEY(DocumentID, RevisionNo) REFERENCES DocumentRevision(DocumentID, RevisionNo)
        );
        CREATE TABLE IF NOT EXISTS Question (
            ID INTEGER PRIMARY KEY, SessionID TEXT NOT NULL REFERENCES Session(ID),
            RequestID TEXT REFERENCES WorkRequest(ID), ThreadID INTEGER REFERENCES Thread(ID),
            DiscordChannelID TEXT NOT NULL, DiscordMessageID TEXT UNIQUE,
            Text TEXT NOT NULL, Options TEXT, State TEXT NOT NULL,
            AnsweredByUserID INTEGER REFERENCES "User"(ID), AnsweredByMemberID INTEGER REFERENCES Member(ID),
            Answer TEXT, AnswerReference TEXT, AnswerRequestID TEXT REFERENCES WorkRequest(ID),
            CreatedAt TEXT NOT NULL, ExpiresAt TEXT NOT NULL, AnsweredAt TEXT
        );
        CREATE TABLE IF NOT EXISTS IssueThread (
            ProjectID INTEGER NOT NULL REFERENCES Project(ID), JiraIssueKey TEXT NOT NULL, JiraIssueID TEXT,
            ThreadID INTEGER NOT NULL UNIQUE REFERENCES Thread(ID), EmbedMessageID TEXT,
            CreatedAt TEXT NOT NULL, DeletedInJiraAt TEXT, PRIMARY KEY(ProjectID, JiraIssueKey)
        );
        CREATE TABLE IF NOT EXISTS IssueTouch (
            ID INTEGER PRIMARY KEY, ProjectID INTEGER NOT NULL REFERENCES Project(ID),
            SessionID TEXT NOT NULL REFERENCES Session(ID), JiraIssueKey TEXT NOT NULL, Summary TEXT NOT NULL,
            URL TEXT, Action TEXT NOT NULL, CreatedAt TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS ProjectDigest (
            ProjectID INTEGER PRIMARY KEY REFERENCES Project(ID), LastDigestDate TEXT NOT NULL,
            PostedAt TEXT NOT NULL, DiscordMessageID TEXT
        );
        CREATE INDEX IF NOT EXISTS IX_IssueTouch_Project ON IssueTouch(ProjectID, CreatedAt);
        CREATE INDEX IF NOT EXISTS IX_Document_Project ON Document(ProjectID, DeletedAt, ID);
        CREATE INDEX IF NOT EXISTS IX_IssueThread_JiraIssue ON IssueThread(JiraIssueID);
        CREATE INDEX IF NOT EXISTS IX_WorkRequest_Thread ON WorkRequest(ThreadID);
        CREATE INDEX IF NOT EXISTS IX_Question_Session ON Question(SessionID, State);
        CREATE INDEX IF NOT EXISTS IX_Question_Open ON Question(State, ExpiresAt);
        """;
}
