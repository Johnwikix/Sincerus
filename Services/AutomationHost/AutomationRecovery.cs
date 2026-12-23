using System;
using System.IO;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Services.Automation;

namespace WinUIMusicPlayer.Services;

internal sealed partial class PlayerLibrarySession
{
    static partial void RecoverAutomation(SQLiteAsyncConnection database, ref Task? recovery) =>
        recovery = RecoverAsync(database);

    private static async Task RecoverAsync(SQLiteAsyncConnection database)
    {
        // 迁移提交、SQLite 热日志恢复完成，扫描、播放器发布及管道尚未启动。
        string? justRecovered = null;
        await database.RunInTransactionAsync(db =>
        {
            justRecovered = db.ExecuteScalar<string>("SELECT Ticket FROM AutomationFileOperation WHERE Cleaned=0 LIMIT 1");
            if (justRecovered == null) return;
            var grant = LibraryReader.RegistrationFrom(db.Handle);
            if (grant.PhysicalKey != AutomationIdentity.Key(database.DatabasePath) || grant.PackageFamily != AutomationIdentity.Family ||
                db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM AutomationFileOperation WHERE Cleaned=0 AND InstanceId<>?)",
                    grant.InstanceId) != 0)
                throw new InvalidDataException("recovery_required");
            AutomationFiles.Recover(db.Handle, grant.InstanceId);
        }).ConfigureAwait(false);

        // 已提交撤销仅余清理。只在原曲库中重试，临时文件失效、库迁移等都不影响启动。
        try
        {
            await database.RunInTransactionAsync(db =>
            {
                if (db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM AutomationFileOperation WHERE Cleaned=2)") == 0) return;
                var grant = LibraryReader.RegistrationFrom(db.Handle);
                if (grant.PhysicalKey == AutomationIdentity.Key(database.DatabasePath) && grant.PackageFamily == AutomationIdentity.Family)
                    AutomationFiles.RetryCleanup(db.Handle, grant.InstanceId, justRecovered);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SQLiteException
            or System.Text.Json.JsonException) { }

        // 每次启动最多归档四个批次，每个独立提交。归档失败不影响已经恢复的数据。
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (int i = 0; i < 4; i++)
        {
            bool archived = false;
            try { await database.RunInTransactionAsync(db => archived = ArchiveOne(db, now)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SQLiteException or InvalidDataException) { return; }
            if (!archived) return;
        }
    }

    private static bool ArchiveOne(SQLiteConnection db, long now) =>
        LibraryCompact.ArchiveExpired(db.Handle, now, maxCount: 1) > 0;
}
