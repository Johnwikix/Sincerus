using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // v29. Offline processes only see an opaque owner stamp, never Last.fm credentials.
    private static void CreateCollectionSyncTables(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationFavoriteOwner(
                Id INTEGER PRIMARY KEY CHECK(Id=1), OwnerHash TEXT NOT NULL,
                Generation INTEGER NOT NULL, Enabled INTEGER NOT NULL)
            """);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationFavoriteIntent(
                SongId INTEGER PRIMARY KEY, SongRevision INTEGER NOT NULL, MusicId INTEGER NOT NULL,
                Loved INTEGER NOT NULL, Generation INTEGER NOT NULL, EditRevision INTEGER NOT NULL,
                TrackKey TEXT NOT NULL, UNIQUE(Generation,TrackKey))
            """);
        // A source ID of zero marks the edit as scoped even when no source was enabled.
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationFavoriteScope(
                SongId INTEGER NOT NULL, SourceId INTEGER NOT NULL, EditRevision INTEGER NOT NULL,
                MusicId INTEGER NOT NULL, AccountKey TEXT, ConfigurationRevision INTEGER,
                PRIMARY KEY(SongId,SourceId))
            """);
        if (!HasTable(db, "RemoteSyncSource")) return;
        // Revoking favorites or changing accounts invalidates authorizations, never the guard.
        // Playlist/playback changes use the same source revision and must not affect favorites.
        db.Execute("""
            CREATE TRIGGER IF NOT EXISTS AutomationFavorite_Revoke
            AFTER UPDATE OF AccountKey,FavoritesEnabled ON RemoteSyncSource
            WHEN OLD.AccountKey IS NOT NEW.AccountKey OR OLD.FavoritesEnabled IS NOT NEW.FavoritesEnabled
            BEGIN
                DELETE FROM AutomationFavoriteScope WHERE SourceId=OLD.SourceId AND SourceId>0;
            END
            """);
        // A move may copy the original favorite even when the edited version stays behind.
        // Keep the original guard and quarantine the destination until a newer explicit edit.
        if (!HasTable(db, "Music") || !HasTable(db, "RemoteSyncConfiguration")) return;
        db.Execute("""
            CREATE TRIGGER IF NOT EXISTS AutomationFavorite_Rebind AFTER UPDATE OF SongId ON Music
            WHEN OLD.SongId>0 AND NEW.SongId>0 AND OLD.SongId<>NEW.SongId AND EXISTS(
                SELECT 1 FROM AutomationFavoriteScope WHERE SongId IN (OLD.SongId,NEW.SongId) AND SourceId=0)
            BEGIN
                DELETE FROM AutomationFavoriteScope WHERE SongId=NEW.SongId;
                INSERT INTO AutomationFavoriteScope(SongId,SourceId,EditRevision,MusicId)
                SELECT NEW.SongId,0,LibraryRevision,0 FROM RemoteSyncConfiguration WHERE Id=1;
            END
            """);
    }
}
