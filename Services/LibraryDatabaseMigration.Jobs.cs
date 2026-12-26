using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // 新建及 v29 或更早的库。任务和命令回执共用主库事务，文件副作用以 JobId 对账。
    private static void CreateAutomationJobs(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationJob(
                JobId TEXT PRIMARY KEY, InstanceId TEXT NOT NULL, Kind TEXT NOT NULL,
                GrantRevision INTEGER NOT NULL, PolicyRevision INTEGER NOT NULL, Tier INTEGER NOT NULL,
                State TEXT NOT NULL, Version INTEGER NOT NULL, Payload TEXT NOT NULL,
                Created INTEGER NOT NULL, LeaseUntil INTEGER NOT NULL, Heartbeat INTEGER NOT NULL,
                WorkerId TEXT, Executor TEXT, Generation INTEGER NOT NULL DEFAULT 0,
                Stage TEXT NOT NULL, Cursor TEXT, Completed INTEGER NOT NULL DEFAULT 0,
                Failed INTEGER NOT NULL DEFAULT 0, Skipped INTEGER NOT NULL DEFAULT 0,
                Error TEXT)
            """);
        db.Execute("CREATE INDEX IF NOT EXISTS IX_AutomationJob_Created ON AutomationJob(InstanceId,Created DESC,JobId DESC)");
        db.Execute("CREATE INDEX IF NOT EXISTS IX_AutomationJob_State ON AutomationJob(InstanceId,State,LeaseUntil)");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationJobItem(
                JobId TEXT NOT NULL, Sequence INTEGER NOT NULL, SourceVersion INTEGER NOT NULL,
                Fingerprint TEXT NOT NULL, Stage TEXT NOT NULL, Result TEXT NOT NULL,
                PRIMARY KEY(JobId,Sequence))
            """);
    }
}
