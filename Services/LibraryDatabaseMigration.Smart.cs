using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // 新库和 v30 及更早版本。触发器只标记已启用的规则，离线期间的改动留给下次启动。
    private static void CreateSmartPlaylistRules(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS SmartPlaylistRule(
                PlaylistId INTEGER PRIMARY KEY, RuleVersion INTEGER NOT NULL, RuleJson TEXT NOT NULL,
                MaterializedHash TEXT NOT NULL, LastRun INTEGER NOT NULL, PauseReason TEXT,
                Schedule TEXT NOT NULL, GrantRevision INTEGER NOT NULL, SourceIds TEXT NOT NULL,
                Dirty INTEGER NOT NULL DEFAULT 0)
            """);
        db.Execute("CREATE INDEX IF NOT EXISTS IX_SmartPlaylistRule_Due ON SmartPlaylistRule(Schedule,Dirty,LastRun)");
        if (HasTable(db, "PlayList"))
            db.Execute("""
                CREATE TRIGGER IF NOT EXISTS SmartPlaylistRule_Delete AFTER DELETE ON PlayList BEGIN
                    DELETE FROM SmartPlaylistRule WHERE PlaylistId=OLD.Id;
                END
                """);
        foreach (var (table, columns) in new[]
        {
            ("Music", "SongId,Title,Author,Year,Genre,Extension,BitDepth,SourceId,IsMissing,IsDetached,IsCueContainer,CueTrackNo,CueMappingActive"),
            ("Song", "IsFavorite,PreferredMusicId,MergedIntoSongId"),
            ("WebDavSource", "Enabled"),
            ("PlaybackHistory", "MusicId,StartedAt")
        })
        {
            if (!HasTable(db, table)) continue;
            foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string of = operation == "UPDATE" ? " OF " + columns : "";
                db.Execute($"""
                    CREATE TRIGGER IF NOT EXISTS SmartPlaylistRule_{table}_{operation} AFTER {operation}{of} ON {table}
                    WHEN EXISTS (SELECT 1 FROM SmartPlaylistRule WHERE Schedule='on-library-change' AND Dirty=0)
                    BEGIN
                        UPDATE SmartPlaylistRule SET Dirty=1 WHERE Schedule='on-library-change' AND Dirty=0;
                    END
                    """);
            }
        }
    }
}
