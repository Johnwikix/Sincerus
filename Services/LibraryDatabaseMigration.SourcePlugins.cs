using System.Linq;
using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // 新库及 v32 或更早的库。为远程来源与歌单补充插件提供者标识及权限审核哈希，幂等保留存量列数据。
    private static void UpgradeSourcePluginSchemaV33(SQLiteConnection db)
    {
        if (HasTable(db, "WebDavSource"))
        {
            var sourceColumns = db.GetTableInfo("WebDavSource");
            if (!sourceColumns.Any(static c => c.Name == "ProviderId"))
                db.Execute("ALTER TABLE WebDavSource ADD COLUMN ProviderId TEXT NOT NULL DEFAULT ''");
            if (!sourceColumns.Any(static c => c.Name == "ProviderConfigJson"))
                db.Execute("ALTER TABLE WebDavSource ADD COLUMN ProviderConfigJson TEXT NOT NULL DEFAULT ''");
            if (!sourceColumns.Any(static c => c.Name == "ApprovedPermissionsHash"))
                db.Execute("ALTER TABLE WebDavSource ADD COLUMN ApprovedPermissionsHash TEXT NOT NULL DEFAULT ''");

            db.Execute("""
                UPDATE WebDavSource
                SET ProviderId = CASE COALESCE(Kind, 0)
                    WHEN 0 THEN 'builtin:webdav'
                    WHEN 1 THEN 'builtin:jellyfin'
                    WHEN 2 THEN 'builtin:navidrome'
                    WHEN 3 THEN 'builtin:feiniu'
                    ELSE COALESCE(ProviderId, '')
                END
                WHERE COALESCE(ProviderId, '') = ''
                """);
            db.Execute("CREATE INDEX IF NOT EXISTS IX_WebDavSource_ProviderId ON WebDavSource(ProviderId)");
        }

        if (HasTable(db, "PlayList"))
        {
            var playlistColumns = db.GetTableInfo("PlayList");
            if (!playlistColumns.Any(static c => c.Name == "OriginProviderId"))
                db.Execute("ALTER TABLE PlayList ADD COLUMN OriginProviderId TEXT NOT NULL DEFAULT ''");

            db.Execute("""
                UPDATE PlayList
                SET OriginProviderId = CASE COALESCE(CreationOrigin, 0)
                    WHEN 1 THEN 'builtin:feiniu'
                    WHEN 2 THEN 'builtin:jellyfin'
                    WHEN 3 THEN 'builtin:navidrome'
                    ELSE COALESCE(OriginProviderId, '')
                END
                WHERE COALESCE(OriginProviderId, '') = ''
                """);
        }
    }

    // 新库以及 v34 及以前的库。不根据历史缺失状态推断用户曾主动删除文件。
    private static void UpgradeVersionIdentityV35(SQLiteConnection db)
    {
        if (!HasTable(db, "Music")) return;
        var columns = db.GetTableInfo("Music");
        if (!columns.Any(static c => c.Name == "Isrc"))
            db.Execute("ALTER TABLE Music ADD COLUMN Isrc TEXT");
        if (!columns.Any(static c => c.Name == "IsRetired"))
            db.Execute("ALTER TABLE Music ADD COLUMN IsRetired INTEGER NOT NULL DEFAULT 0");
        db.Execute("CREATE INDEX IF NOT EXISTS IX_Music_Isrc ON Music(Isrc) WHERE Isrc IS NOT NULL");
    }

    // 新库及 v33 或更早的库。为非全量入库在线源新增独立收藏电台表与来源路由偏好列，幂等保留存量数据。
    private static void UpgradeOnDemandSourcesSchemaV34(SQLiteConnection db)
    {
        if (HasTable(db, "WebDavSource"))
        {
            var sourceColumns = db.GetTableInfo("WebDavSource");
            if (!sourceColumns.Any(static c => c.Name == "ShowInHome"))
                db.Execute("ALTER TABLE WebDavSource ADD COLUMN ShowInHome INTEGER NOT NULL DEFAULT 1");
            if (!sourceColumns.Any(static c => c.Name == "IncludeInGlobalSearch"))
                db.Execute("ALTER TABLE WebDavSource ADD COLUMN IncludeInGlobalSearch INTEGER NOT NULL DEFAULT 1");
            if (!sourceColumns.Any(static c => c.Name == "ResolverPriority"))
                db.Execute("ALTER TABLE WebDavSource ADD COLUMN ResolverPriority INTEGER NOT NULL DEFAULT 0");

            // sqlite-net CreateTableAsync<WebDavSource>() 在前置建表时新增列不带 SQL DEFAULT，需在原子迁移内为存量 NULL 行回填默认值。
            db.Execute("UPDATE WebDavSource SET ShowInHome = 1 WHERE ShowInHome IS NULL");
            db.Execute("UPDATE WebDavSource SET IncludeInGlobalSearch = 1 WHERE IncludeInGlobalSearch IS NULL");
            db.Execute("UPDATE WebDavSource SET ResolverPriority = 0 WHERE ResolverPriority IS NULL");
        }

        db.Execute("""
            CREATE TABLE IF NOT EXISTS PinnedRadioStation (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SourceId INTEGER NOT NULL DEFAULT 0,
                ProviderId TEXT NOT NULL DEFAULT '',
                StationId TEXT NOT NULL DEFAULT '',
                Name TEXT NOT NULL DEFAULT '',
                Subtitle TEXT NOT NULL DEFAULT '',
                Tags TEXT NOT NULL DEFAULT '',
                CoverId TEXT NOT NULL DEFAULT '',
                Codec TEXT NOT NULL DEFAULT '',
                BitRate INTEGER NOT NULL DEFAULT 0,
                HomepageUrl TEXT NOT NULL DEFAULT '',
                ExtraMetaJson TEXT NOT NULL DEFAULT '',
                SortOrder INTEGER NOT NULL DEFAULT 0,
                PinnedAtUtcTicks INTEGER NOT NULL DEFAULT 0
            )
            """);
        db.Execute("CREATE UNIQUE INDEX IF NOT EXISTS UX_PinnedRadioStation_SourceStation ON PinnedRadioStation(SourceId, StationId COLLATE BINARY)");
    }
}
