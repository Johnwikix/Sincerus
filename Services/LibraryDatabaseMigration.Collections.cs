using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // v29，适用于新库及 v28 和更早来源。旧批次保留原有摘要、结果和归档规则。
    private static void CreateCollectionReceipts(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationReceipt(
                InstanceId TEXT NOT NULL, RequestId TEXT NOT NULL, Digest TEXT NOT NULL, Result TEXT NOT NULL,
                BatchId TEXT, PRIMARY KEY(InstanceId,RequestId))
            """);
        foreach (var (name, type) in new[] { ("Command", "TEXT"), ("ExpiresAt", "INTEGER"), ("OutputDigest", "TEXT") })
        {
            if (db.ExecuteScalar<int>("SELECT count(*) FROM pragma_table_info('AutomationReceipt') WHERE name=? COLLATE NOCASE", name) == 0)
                db.Execute($"ALTER TABLE AutomationReceipt ADD COLUMN {name} {type}");
        }
        db.Execute("CREATE INDEX IF NOT EXISTS IX_AutomationReceipt_Expiry ON AutomationReceipt(ExpiresAt) WHERE ExpiresAt IS NOT NULL");
    }
}
