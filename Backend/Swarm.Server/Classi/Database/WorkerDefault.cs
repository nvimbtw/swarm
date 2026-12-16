namespace Swarm.Server.Classi;

/// <summary>
/// A user's default session for <c>@swarm</c> mentions: one per channel or thread (a thread ID is its own channel ID)
/// and one personal default (<see cref="DiscordChannelID"/> NULL) that applies everywhere else.
/// </summary>
public class WorkerDefault
{
    public long ID { get; set; }
    public long UserID { get; set; }
    public string? DiscordChannelID { get; set; }
    public Guid SessionID { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    // Session rows are kept across reconnects (stable IDs), so a default only disappears with its session.
    public static string CreateTableSql() => @"
        CREATE TABLE IF NOT EXISTS WorkerDefault (
            ID INTEGER PRIMARY KEY AUTOINCREMENT,
            UserID INTEGER NOT NULL,
            DiscordChannelID TEXT,
            SessionID TEXT NOT NULL,
            CreatedAt TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL,
            FOREIGN KEY (UserID) REFERENCES ""User""(ID) ON DELETE CASCADE,
            FOREIGN KEY (SessionID) REFERENCES Session(ID) ON DELETE CASCADE
        );";

    // SQLite treats NULLs as distinct in UNIQUE, so each scope gets its own partial unique index.
    public static string CreateIndexSql() => @"
        CREATE UNIQUE INDEX IF NOT EXISTS IX_WorkerDefault_Channel
        ON WorkerDefault(UserID, DiscordChannelID) WHERE DiscordChannelID IS NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS IX_WorkerDefault_Personal
        ON WorkerDefault(UserID) WHERE DiscordChannelID IS NULL;
        CREATE INDEX IF NOT EXISTS IX_WorkerDefault_Session ON WorkerDefault(SessionID);";
}
