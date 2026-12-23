using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // v23 仅初始化身份，旧库及新库均默认关闭。与 user_version 同事务提交。
    private static void CreateAutomationLibrary(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationLibrary (
                Id INTEGER PRIMARY KEY CHECK(Id=1),
                LibraryId TEXT NOT NULL, InstanceId TEXT NOT NULL,
                Access INTEGER NOT NULL DEFAULT 0 CHECK(Access BETWEEN 0 AND 2),
                GrantRevision INTEGER NOT NULL DEFAULT 0, PolicyRevision INTEGER NOT NULL DEFAULT 0,
                PackageFamily TEXT NOT NULL DEFAULT '', PhysicalKey TEXT NOT NULL DEFAULT '',
                Policy TEXT NOT NULL DEFAULT '')
            """);
        db.Execute("""
            INSERT OR IGNORE INTO AutomationLibrary(Id, LibraryId, InstanceId)
            VALUES(1,lower(hex(randomblob(16))),lower(hex(randomblob(16))))
            """);
    }
}
