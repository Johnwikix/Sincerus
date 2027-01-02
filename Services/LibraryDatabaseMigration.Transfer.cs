using SQLite;

namespace WinUIMusicPlayer.Services;

internal static partial class LibraryDatabaseMigration
{
    // 新库及 v31 或更早的库。UsbDeviceMusic 仍为设备索引，此表只保存核验发送所需的摘要。
    private static void EnsureTransferLedger(SQLiteConnection connection)
    {
        connection.Execute("""
            CREATE TABLE IF NOT EXISTS AutomationTransferLedger(
                Device TEXT NOT NULL, RelativePath TEXT NOT NULL, SourceDigest TEXT NOT NULL,
                OutputDigest TEXT NOT NULL, PRIMARY KEY(Device,RelativePath))
            """);
    }
}
