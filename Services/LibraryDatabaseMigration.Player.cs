using System;
using System.Threading;
using System.Threading.Tasks;
using SQLite;

namespace WinUIMusicPlayer.Services;

/// <summary>播放器持有曲库的完整周期。退出必须等实际打开操作完成，不能只取消调用方的等待。</summary>
internal sealed partial class PlayerLibrarySession
{
    private readonly Lock _sync = new();
    private Task<SQLiteAsyncConnection>? _opening;
    private Task? _closing;
    private LibraryOwnership? _ownership;

    // 保留可选 afterOpen 参数在末尾，兼容现有 6 参数调用方与发布探针的反射调用。
    internal Task<SQLiteAsyncConnection> OpenAsync(LibraryLocation location,
        Func<SQLiteAsyncConnection, LibraryDatabaseMigration.DatabaseVersion, Task> initializeSchema,
        Action<string> backupReady, Action<Exception> cleanupWarning, Action<Exception> compactionWarning,
        CancellationToken token,
        Func<SQLiteAsyncConnection, CancellationToken, Task>? afterOpen = null)
    {
        lock (_sync)
        {
            if (_closing is not null) throw new OperationCanceledException("Library is closing.", token);
            return _opening ??= OpenCoreAsync(location, initializeSchema, backupReady, cleanupWarning, compactionWarning, afterOpen, token);
        }
    }

    private async Task<SQLiteAsyncConnection> OpenCoreAsync(LibraryLocation location,
        Func<SQLiteAsyncConnection, LibraryDatabaseMigration.DatabaseVersion, Task> initializeSchema,
        Action<string> backupReady, Action<Exception> cleanupWarning, Action<Exception> compactionWarning,
        Func<SQLiteAsyncConnection, CancellationToken, Task>? afterOpen,
        CancellationToken token)
    {
        _ownership = await LibraryOwnership.AcquirePlayerAsync(location, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // 统一入口在锁内重新定位。迁移一旦开始必须等它提交或失败关闭连接。
        var database = await LibraryDatabaseMigration.OpenAsync(location.Documents, location.Local, backupReady,
            initializeSchema, cleanupWarning, compactionWarning, _ownership.ActivePath).ConfigureAwait(false);
        try
        {
            Task? recovery = null;
            RecoverAutomation(database, ref recovery);
            if (recovery != null) await recovery.ConfigureAwait(false);
            if (afterOpen != null) await afterOpen(database, token).ConfigureAwait(false);
            return database;
        }
        catch (Exception opening)
        {
            try { await database.CloseAsync().ConfigureAwait(false); }
            catch (Exception closing) { throw new LibraryDatabaseMigration.CloseFailure(opening, closing); }
            throw;
        }
    }

    static partial void RecoverAutomation(SQLiteAsyncConnection database, ref Task? recovery);

    internal Task CloseAsync(bool drained)
    {
        lock (_sync) return _closing ??= CloseCoreAsync(drained);
    }

    private async Task CloseCoreAsync(bool drained)
    {
        if (_opening is null) return;
        SQLiteAsyncConnection database;
        try { database = await _opening.ConfigureAwait(false); }
        catch (LibraryDatabaseMigration.CloseFailure) { throw; }
        catch
        {
            // 打开异常由启动方报告。统一入口已关闭连接，或尚未打开。
            _ownership?.Dispose();
            return;
        }
        // 清理异常时无法保证所有生产者都已退出，不能把库交给另一进程。
        if (!drained) return;
        await database.CloseAsync().ConfigureAwait(false);
        _ownership!.Dispose();
    }
}
