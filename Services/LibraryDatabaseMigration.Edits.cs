using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // v25 适用于 v24 及更早来源。旧计划没有审批和文件凭据，不会被推断为已获批准。
    private static void CreateAutomationEdits(SQLiteConnection db)
    {
        static void Add(SQLiteConnection db, string table, string name, string type)
        {
            if (db.ExecuteScalar<int>($"SELECT count(*) FROM pragma_table_info('{table}') WHERE name=? COLLATE NOCASE", name) == 0)
                db.Execute($"ALTER TABLE {table} ADD COLUMN {name} {type}");
        }

        Add(db, "AutomationBatch", "UpdatedUtc", "INTEGER NOT NULL DEFAULT 0");
        Add(db, "AutomationBatch", "Archived", "INTEGER NOT NULL DEFAULT 0");
        Add(db, "AutomationReceipt", "BatchId", "TEXT");
        Add(db, "AutomationItem", "ApprovedDigest", "TEXT");
        Add(db, "AutomationChange", "RestoresChangeId", "INTEGER");
        Add(db, "AutomationFieldState", "FileValue", "TEXT");
        Add(db, "AutomationFieldState", "FileFallback", "INTEGER");
        // 保留旧用户的回执与生效中的标签基线。历史保留期从升级时重新起算。
        db.Execute("UPDATE AutomationBatch SET UpdatedUtc=unixepoch() WHERE UpdatedUtc=0");
        db.Execute("""
            UPDATE AutomationReceipt SET BatchId=json_extract(Result,'$.batch.batchId')
            WHERE BatchId IS NULL AND json_valid(Result)
            """);
        db.Execute("""
            UPDATE AutomationFieldState SET FileValue=(SELECT BeforeValue FROM AutomationChange c
                WHERE c.ChangeId=AutomationFieldState.CurrentChangeId)
            WHERE CurrentChangeId IS NOT NULL AND FileValue IS NULL
            """);

        db.Execute("CREATE INDEX IF NOT EXISTS IX_AutomationBatch_Instance ON AutomationBatch(InstanceId,Archived,UpdatedUtc DESC,BatchId)");
        db.Execute("CREATE INDEX IF NOT EXISTS IX_AutomationReceipt_Batch ON AutomationReceipt(InstanceId,BatchId)");
        db.Execute("CREATE INDEX IF NOT EXISTS IX_AutomationChange_Restored ON AutomationChange(RestoresChangeId,Generation) WHERE RestoresChangeId IS NOT NULL");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationApproval(
                BatchId TEXT NOT NULL, Direction TEXT NOT NULL, InstanceId TEXT NOT NULL, PlanHash TEXT NOT NULL,
                GrantRevision INTEGER NOT NULL, PolicyRevision INTEGER NOT NULL, Expires INTEGER NOT NULL,
                ApprovedUtc INTEGER NOT NULL, PRIMARY KEY(BatchId,Direction))
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationGroupOperation(
                OperationId INTEGER PRIMARY KEY AUTOINCREMENT, BatchId TEXT NOT NULL, Ordinal INTEGER NOT NULL,
                MusicId INTEGER NOT NULL, BeforeState TEXT NOT NULL, AfterDigest TEXT NOT NULL,
                Destination INTEGER NOT NULL, CreatedSong INTEGER NOT NULL, CreatedOverride INTEGER NOT NULL,
                Reversed INTEGER NOT NULL DEFAULT 0, UNIQUE(BatchId,Ordinal))
            """);
        // 只有本事务自己的分组写入可以保留其余标签归属。退出事务前删除，失败时一同回滚。
        db.Execute("CREATE TABLE IF NOT EXISTS AutomationGroupMutation(MusicId INTEGER PRIMARY KEY)");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationFileOperation(
                Ticket TEXT PRIMARY KEY, InstanceId TEXT NOT NULL, BatchId TEXT NOT NULL, Ordinal INTEGER NOT NULL,
                MusicId INTEGER NOT NULL, Intent TEXT NOT NULL, Committed INTEGER NOT NULL DEFAULT 0,
                Reversed INTEGER NOT NULL DEFAULT 0, Cleaned INTEGER NOT NULL DEFAULT 0, UNIQUE(BatchId,Ordinal))
            """);
        db.Execute("""
            CREATE UNIQUE INDEX IF NOT EXISTS IX_AutomationFile_Unfinished ON AutomationFileOperation(InstanceId)
            WHERE Cleaned=0
            """);
        db.Execute("""
            CREATE INDEX IF NOT EXISTS IX_AutomationFile_Track ON AutomationFileOperation(MusicId)
            WHERE Cleaned=0
            """);

        if (!HasTable(db, "Music")) return;
        foreach (var (column, key) in new[] { ("Title","title"), ("Author","artist"), ("Album","album") })
        {
            if (db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('Music') WHERE name=? COLLATE NOCASE", column) == 0)
                continue;
            db.Execute($"""
                CREATE TRIGGER IF NOT EXISTS Automation_{key} AFTER UPDATE OF {column} ON Music
                WHEN OLD.{column} IS NOT NEW.{column}
                BEGIN
                    UPDATE AutomationFieldState SET Generation=Generation+1,CurrentChangeId=NULL,Protected=1
                    WHERE MusicId=OLD.Id AND FieldKey='{key}';
                END
                """);
        }
        InstallRebindGuard(db, preserveFileBaseline: false);
    }

    private static void InstallRebindGuard(SQLiteConnection db, bool preserveFileBaseline)
    {
        if (db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('Music') WHERE name IN ('Path','SongId','SourceId')") != 3)
            return;
        db.Execute("DROP TRIGGER IF EXISTS Automation_Rebind");
        // 人工合并和拆组推进代次，阻止旧撤销。但只要仍是同一文件，就不能让未采纳的补丁泄漏到写回队列。
        string owner = preserveFileBaseline
            ? """
              CASE WHEN NEW.SourceId IS OLD.SourceId AND (NEW.Path IS OLD.Path OR
                EXISTS(SELECT 1 FROM AutomationGroupMutation WHERE MusicId=OLD.Id)) THEN CurrentChangeId END
              """
            : "NULL";
        string lyricsGuard = HasTable(db, "AutomationLyrics")
            ? "\n                UPDATE AutomationLyrics SET Generation=Generation+1,CurrentChangeId=NULL,Lyrics=NULL WHERE MusicId=OLD.Id;"
            : "";
        db.Execute($"""
            CREATE TRIGGER Automation_Rebind AFTER UPDATE OF Path,SongId,SourceId ON Music
            WHEN NEW.Path IS NOT OLD.Path OR NEW.SourceId IS NOT OLD.SourceId OR
                (NEW.SongId IS NOT OLD.SongId AND NOT EXISTS(SELECT 1 FROM AutomationGroupMutation WHERE MusicId=OLD.Id))
            BEGIN
                UPDATE AutomationFieldState SET Generation=Generation+1,CurrentChangeId={owner},Protected=1 WHERE MusicId=OLD.Id;
                UPDATE AutomationTranslation SET Generation=Generation+1,CurrentChangeId=NULL,TranslationLrc=NULL WHERE MusicId=OLD.Id;{lyricsGuard}
                DELETE FROM AutomationGroupMutation WHERE MusicId=OLD.Id AND NEW.Path IS NOT OLD.Path;
            END
            """);
    }
}
