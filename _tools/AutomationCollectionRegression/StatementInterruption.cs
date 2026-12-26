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
        db.Tracer = text =>
        {
            if (!text.Contains(sql, StringComparison.Ordinal)) return;
            raw.sqlite3_progress_handler(db.Handle, 4096, _ =>
            {
                if (Triggered) return 0;
                Triggered = true;
                if (cancel == null) return 1;
                cancel.Cancel();
                return 0;
            }, this);
        };
        db.Trace = true;
    }

    public void Dispose()
    {
        raw.sqlite3_progress_handler(_db.Handle, 0, null, null);
        _db.Trace = false;
        _db.Tracer = null;
    }
}
