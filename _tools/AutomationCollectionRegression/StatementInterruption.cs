using SQLite;
using SQLitePCL;

// Use only on the isolated test connection. Arm the progress callback for the selected
// statement so transaction setup and the other reads are unaffected.
internal sealed class StatementInterruption : IDisposable
{
    private readonly SQLiteConnection _db;
    internal bool Triggered { get; private set; }

    internal StatementInterruption(SQLiteConnection db, string sql, CancellationTokenSource? cancel = null)
    {
        _db = db;
        // SQLite 可在触发 trace 前缓存当前步的进度回调，需提前注册，避免错过一次 step 就完成的 COUNT。
        bool active = false;
        raw.sqlite3_progress_handler(db.Handle, 4096, _ =>
        {
            if (!active || Triggered) return 0;
            Triggered = true;
            if (cancel == null) return 1;
            cancel.Cancel();
            return 0;
        }, this);
        raw.sqlite3_trace(db.Handle, (object _, string text) =>
        {
            active = text.Contains(sql, StringComparison.Ordinal);
            // 发布版写事务有自己的进度处理器，在语句开始时触发取消以验证实际回滚和文件保护。
            if (active && cancel != null && !Triggered)
            {
                Triggered = true;
                cancel.Cancel();
            }
        }, this);
    }

    public void Dispose()
    {
        raw.sqlite3_progress_handler(_db.Handle, 0, null, null);
        raw.sqlite3_trace(_db.Handle, (strdelegate_trace?)null, null);
    }
}
