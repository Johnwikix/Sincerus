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
        InstallTranslationGuards(db, sourceAware: false);
    }

    // v26 适用于 v25 及更早来源。惰性建立库内歌词不会改变同名歌词文件的归属。
    private static void UpgradeAutomationGuards(SQLiteConnection db)
    {
        if (HasTable(db, "Song") &&
            db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('Song') WHERE name='MergedIntoSongId' COLLATE NOCASE") == 1)
            db.Execute("""
                CREATE INDEX IF NOT EXISTS IX_Song_MergedInto ON Song(MergedIntoSongId)
                WHERE MergedIntoSongId IS NOT NULL
                """);
        if (db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('AutomationFileOperation') WHERE name='CleanupAttempts'") == 0)
            db.Execute("ALTER TABLE AutomationFileOperation ADD COLUMN CleanupAttempts INTEGER NOT NULL DEFAULT 0");
        db.Execute("""
            CREATE INDEX IF NOT EXISTS IX_AutomationFile_Cleanup ON AutomationFileOperation(InstanceId,CleanupAttempts)
            WHERE Cleaned=2
            """);
        // 初始化回调可能已按新模型建列。对老队列冻结升级时仍有归属的列，后续仅存库接管不能改变待写范围。
        if (HasTable(db, "PendingMetadataWrite") &&
            db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('PendingMetadataWrite') WHERE name='MusicId' COLLATE NOCASE") != 0)
        {
            if (db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('PendingMetadataWrite') WHERE name='PreserveFileFields' COLLATE NOCASE") == 0)
                db.Execute("ALTER TABLE PendingMetadataWrite ADD COLUMN PreserveFileFields TEXT");
            db.Execute("""
                UPDATE PendingMetadataWrite SET PreserveFileFields=(SELECT group_concat(FieldKey)
                    FROM AutomationFieldState WHERE MusicId=PendingMetadataWrite.MusicId AND CurrentChangeId IS NOT NULL)
                WHERE PreserveFileFields IS NULL
                """);
        }
        if (!HasTable(db, "Music")) return;
        InstallTranslationGuards(db, sourceAware: true);
        InstallRebindGuard(db, preserveFileBaseline: true);
    }

    // v27 适用于 v26 及更早来源。新增按版本隔离的 CLI 生成原词表，支持数据库回退与 .lrc 文件归属追踪。
    private static void CreateAutomationLyrics(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationLyrics(
                MusicId INTEGER PRIMARY KEY, Source TEXT NOT NULL,
                Lyrics TEXT, LyricsFormat INTEGER NOT NULL DEFAULT 0,
                CurrentChangeId INTEGER, Generation INTEGER NOT NULL)
            """);
        db.Execute("""
            CREATE INDEX IF NOT EXISTS IX_AutomationLyrics_Active
            ON AutomationLyrics(MusicId) WHERE CurrentChangeId IS NOT NULL
            """);
        if (!HasTable(db, "Music")) return;
        db.Execute("DROP TRIGGER IF EXISTS Automation_Delete");
        db.Execute("""
            CREATE TRIGGER Automation_Delete AFTER DELETE ON Music BEGIN
                DELETE FROM AutomationFieldState WHERE MusicId=OLD.Id;
                DELETE FROM AutomationTranslation WHERE MusicId=OLD.Id;
                DELETE FROM AutomationLyrics WHERE MusicId=OLD.Id;
            END
            """);
        InstallRebindGuard(db, preserveFileBaseline: true);
        InstallLyricsGuards(db);
    }

    private static void InstallLyricsGuards(SQLiteConnection db)
    {
        if (HasTable(db, "VersionLyricsOverride"))
        {
            foreach (string table in new[] { "SongLyrics", "VersionLyricsOverride" })
            {
                if (!HasTable(db, table)) continue;
                foreach (string action in new[] { "INSERT", "UPDATE", "DELETE" })
                {
                    string row = action == "DELETE" ? "OLD" : "NEW";
                    string predicate = table == "VersionLyricsOverride" ? $"MusicId={row}.MusicId" :
                        $"MusicId IN (SELECT Id FROM Music WHERE SongId={row}.SongId AND NOT EXISTS(SELECT 1 FROM VersionLyricsOverride WHERE MusicId=Music.Id))";
                    predicate += " AND CASE WHEN json_valid(Source) THEN json_extract(Source,'$.storage') IS NOT 'file' ELSE 1 END";
                    db.Execute($"DROP TRIGGER IF EXISTS AutomationLyrics_{table}_{action}");
                    db.Execute($"""
                        CREATE TRIGGER AutomationLyrics_{table}_{action} AFTER {action} ON {table}
                        WHEN EXISTS(SELECT 1 FROM AutomationLyrics WHERE CurrentChangeId IS NOT NULL LIMIT 1)
                        BEGIN
                            UPDATE AutomationLyrics SET Generation=Generation+1,CurrentChangeId=NULL,Lyrics=NULL
                            WHERE {predicate} AND CurrentChangeId IS NOT NULL;
                        END
                        """);
                }
            }
        }
        if (!HasTable(db, "AutomationTranslation")) return;
        db.Execute("DROP TRIGGER IF EXISTS AutomationLyrics_Translation_UPDATE");
        db.Execute("""
            CREATE TRIGGER AutomationLyrics_Translation_UPDATE AFTER UPDATE ON AutomationLyrics
            WHEN OLD.Lyrics IS NOT NEW.Lyrics OR OLD.CurrentChangeId IS NOT NEW.CurrentChangeId
            BEGIN
                UPDATE AutomationTranslation SET Generation=Generation+1,CurrentChangeId=NULL,TranslationLrc=NULL
                WHERE MusicId=OLD.MusicId AND CurrentChangeId IS NOT NULL
                    AND json_valid(Source) AND json_extract(Source,'$.source')='automation';
            END
            """);
        db.Execute("DROP TRIGGER IF EXISTS AutomationLyrics_Translation_DELETE");
        db.Execute("""
            CREATE TRIGGER AutomationLyrics_Translation_DELETE AFTER DELETE ON AutomationLyrics
            BEGIN
                UPDATE AutomationTranslation SET Generation=Generation+1,CurrentChangeId=NULL,TranslationLrc=NULL
                WHERE MusicId=OLD.MusicId AND CurrentChangeId IS NOT NULL
                    AND json_valid(Source) AND json_extract(Source,'$.source')='automation';
            END
            """);
    }

    private static void InstallTranslationGuards(SQLiteConnection db, bool sourceAware)
    {
        if (!HasTable(db, "VersionLyricsOverride")) return;
        foreach (string table in new[] { "SongLyrics", "VersionLyricsOverride" })
        {
            if (!HasTable(db, table)) continue;
            foreach (string action in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string row = action == "DELETE" ? "OLD" : "NEW";
                string predicate = table == "VersionLyricsOverride" ? $"MusicId={row}.MusicId" :
                    $"MusicId IN (SELECT Id FROM Music WHERE SongId={row}.SongId AND NOT EXISTS(SELECT 1 FROM VersionLyricsOverride WHERE MusicId=Music.Id))";
                if (sourceAware)
                {
                    db.Execute($"DROP TRIGGER IF EXISTS Automation_{table}_{action}");
                    predicate += " AND CASE WHEN json_valid(Source) THEN json_extract(Source,'$.source') IS NOT 'file' ELSE 1 END";
                }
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
