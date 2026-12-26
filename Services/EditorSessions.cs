using System;
using System.Collections.Generic;
using System.Threading.Tasks;
namespace WinUIMusicPlayer.Services;

/// <summary>编辑器退出屏障与在线批次互斥。一个批次占用期间新编辑器异步等待，不阻塞 UI。</summary>
public sealed class EditorSessions
{
    private readonly HashSet<Session> _active = [];
    private bool _stopping;
    private readonly object _sync = new();
    private TaskCompletionSource? _writing;

    internal bool IsEditing
    {
        get { lock (_sync) return _stopping || _writing != null || _active.Count != 0; }
    }

    internal Task WaitForBatchAsync()
    {
        lock (_sync) return _writing?.Task ?? Task.CompletedTask;
    }

    internal IDisposable ReserveBatch()
    {
        lock (_sync)
        {
            // 共享歌词可能跨版本，首版有任一编辑会话时均保守拒绝提交。
            if (_stopping || _active.Count != 0 || _writing != null)
                throw new System.IO.InvalidDataException("editor_busy");
            _writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new Reservation(this);
        }
    }

    private sealed class Reservation(EditorSessions owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._sync)
            {
                owner._writing?.TrySetResult();
                owner._writing = null;
            }
        }
    }
    public IDisposable Attach(Func<Task> stop)
    {
        if (_stopping) throw new InvalidOperationException("Editors cannot open during shutdown.");
        var session = new Session(this, stop);
        lock (_sync) _active.Add(session);
        return session;
    }
    public async Task StopAsync()
    {
        if (_stopping) return;
        lock (_sync) _stopping = true;
        var active = new Session[_active.Count];
        _active.CopyTo(active);
        List<Exception>? failures = null;
        foreach (var session in active)
        {
            try { await session.Stop(); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
            finally { session.Dispose(); }
        }
        if (failures is not null) throw new AggregateException(failures);
    }
    private sealed class Session(EditorSessions owner, Func<Task> stop) : IDisposable
    {
        public Task Stop() => stop();
        public void Dispose()
        {
            lock (owner._sync) owner._active.Remove(this);
        }
    }
}
