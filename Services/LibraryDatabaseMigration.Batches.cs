using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // v24 适用于 v23 及更早的版本。保留 v23 曲库身份，既有登记没有写入期限，不能执行批次。
    private static void CreateAutomationBatches(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationBatch(
                BatchId TEXT PRIMARY KEY, InstanceId TEXT NOT NULL, StateVersion INTEGER NOT NULL, Header TEXT NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationItem(
                BatchId TEXT NOT NULL, Ordinal INTEGER NOT NULL, Target TEXT NOT NULL, Payload TEXT NOT NULL,
                Result TEXT, PRIMARY KEY(BatchId,Ordinal), UNIQUE(BatchId,Target))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationChange(
                ChangeId INTEGER PRIMARY KEY AUTOINCREMENT, BatchId TEXT NOT NULL, Ordinal INTEGER NOT NULL,
                MusicId INTEGER NOT NULL, FieldKey TEXT NOT NULL, BeforeValue TEXT, AfterValue TEXT,
                Generation INTEGER NOT NULL, ReversesChangeId INTEGER UNIQUE, CreatedUtc INTEGER NOT NULL,
                UNIQUE(BatchId,Ordinal,FieldKey))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationFieldState(
                MusicId INTEGER NOT NULL, FieldKey TEXT NOT NULL, Generation INTEGER NOT NULL,
                CurrentChangeId INTEGER, FileKey TEXT, Protected INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(MusicId,FieldKey))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationTranslation(
                MusicId INTEGER NOT NULL, LanguageKey TEXT NOT NULL, Source TEXT NOT NULL,
                TranslationLrc TEXT, CurrentChangeId INTEGER, Generation INTEGER NOT NULL,
                PRIMARY KEY(MusicId,LanguageKey))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationReceipt(
                InstanceId TEXT NOT NULL, RequestId TEXT NOT NULL, Digest TEXT NOT NULL, Result TEXT NOT NULL,
                PRIMARY KEY(InstanceId,RequestId))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationUsage(
                GrantRevision INTEGER PRIMARY KEY, Entries INTEGER NOT NULL, Bytes INTEGER NOT NULL,
                Changes INTEGER NOT NULL, Reversals INTEGER NOT NULL)
            """);

        db.Execute("""
            CREATE INDEX IF NOT EXISTS IX_AutomationTranslation_Active
            ON AutomationTranslation(MusicId) WHERE CurrentChangeId IS NOT NULL
            """);

        // 囊括用户、专辑、扫描及旧版写入口。改走再改回也不能恢复先前归属。
        // 测试或旧导入库可只包含 Music 的部分列。
        if (!HasTable(db, "Music")) return;
        foreach (string field in new[] { "year", "trackNumber", "diskNumber", "albumArtist", "genre", "composer",
            "lyricist", "conductor", "catalogNumber" })
        {
            if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('Music') WHERE name=? COLLATE NOCASE", field) == 0)
                continue;
            db.Execute($"""
                CREATE TRIGGER IF NOT EXISTS Automation_{field} AFTER UPDATE OF {field} ON Music
                WHEN OLD.{field} IS NOT NEW.{field}
                BEGIN
                    UPDATE AutomationFieldState SET Generation=Generation+1,CurrentChangeId=NULL,Protected=1
                    WHERE MusicId=OLD.Id AND FieldKey='{field}';
                END
                """);
        }

        db.Execute("""
            CREATE TRIGGER IF NOT EXISTS Automation_Delete AFTER DELETE ON Music BEGIN
                DELETE FROM AutomationFieldState WHERE MusicId=OLD.Id;
                DELETE FROM AutomationTranslation WHERE MusicId=OLD.Id;
            END
            """);
        if (db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('Music') WHERE name IN ('Path','SongId','SourceId')") != 3)
            return;
        db.Execute("""
            CREATE TRIGGER IF NOT EXISTS Automation_Rebind AFTER UPDATE OF Path,SongId,SourceId ON Music
            WHEN NEW.Path IS NOT OLD.Path OR NEW.SongId IS NOT OLD.SongId OR NEW.SourceId IS NOT OLD.SourceId
            BEGIN
                UPDATE AutomationFieldState SET Generation=Generation+1,CurrentChangeId=NULL,Protected=1 WHERE MusicId=OLD.Id;
                UPDATE AutomationTranslation SET Generation=Generation+1,CurrentChangeId=NULL,TranslationLrc=NULL WHERE MusicId=OLD.Id;
            END
            """);
        foreach (string table in new[] { "SongLyrics", "VersionLyricsOverride" })
        {
            if (!HasTable(db, table)) continue;
            foreach (string action in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string row = action == "DELETE" ? "OLD" : "NEW";
                string predicate = table == "VersionLyricsOverride" ? $"MusicId={row}.MusicId" :
                    $"MusicId IN (SELECT Id FROM Music WHERE SongId={row}.SongId AND NOT EXISTS(SELECT 1 FROM VersionLyricsOverride WHERE MusicId=Music.Id))";
                if (!HasTable(db, "VersionLyricsOverride")) continue;
                db.Execute($"""
                    CREATE TRIGGER IF NOT EXISTS Automation_{table}_{action} AFTER {action} ON {table}
                    WHEN EXISTS(SELECT 1 FROM AutomationTranslation WHERE CurrentChangeId IS NOT NULL LIMIT 1)
                    BEGIN
                        UPDATE AutomationTranslation SET Generation=Generation+1,CurrentChangeId=NULL,TranslationLrc=NULL
                        WHERE {predicate} AND CurrentChangeId IS NOT NULL;
                    END
                    """);
            }
        }
    }
}
