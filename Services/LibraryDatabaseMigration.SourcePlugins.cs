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
}
