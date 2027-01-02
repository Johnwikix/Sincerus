#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging;

namespace WinUIMusicPlayer.Services;

/// <summary>监听插件内容及父目录中的同名目录项，在插件根目录被替换后重新连接。</summary>
internal sealed class PluginDirectoryWatchers(
    string rootDirectory,
    ILogger logger,
    int maxDirtyFolders,
    Action<bool> changed) : IDisposable
{
    private readonly object _gate = new();
    private FileSystemWatcher? _contents;
    private FileSystemWatcher? _parent;
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private bool _rescanAll;
    private long _sequence;
    private bool _disposed;

    // File length and mtime may survive an overwrite. Only bypass the cache for
    // directories identified by events, unless an overflow or root swap occurred.
    internal IReadOnlySet<string>? TakeChanges(bool bypassCache, out long sequence)
    {
        lock (_gate)
        {
            sequence = _sequence;
            var dirty = bypassCache || _rescanAll ? null : new HashSet<string>(_dirty, StringComparer.OrdinalIgnoreCase);
            _dirty.Clear();
            _rescanAll = false;
            return dirty;
        }
    }

    internal bool IsStable(long sequence, bool retryNeeded)
    {
        lock (_gate)
        {
            if (sequence != _sequence || retryNeeded) _rescanAll = true;
            return sequence == _sequence;
        }
    }

    private void MarkDirty(string? relative)
    {
        if (_rescanAll) return;
        if (relative is not null && _dirty.Count < maxDirtyFolders)
        {
            int slash = relative.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (relative.Length > 0 && !Path.IsPathRooted(relative) && !relative.StartsWith("..", StringComparison.Ordinal))
            {
                _dirty.Add(Path.Combine(rootDirectory, slash < 0 ? relative : relative[..slash]));
                return;
            }
        }
        _rescanAll = true;
    }

    internal void EnsureActive()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Ensure(ref _parent, parent: true);
            Ensure(ref _contents, parent: false);
        }
    }

    private void Ensure(ref FileSystemWatcher? active, bool parent)
    {
        if (active is not null) return;
        string? directory = parent ? Path.GetDirectoryName(rootDirectory) : rootDirectory;
        if (directory is null || !Directory.Exists(directory)) return;
        try
        {
            active = new FileSystemWatcher(directory);
            active.IncludeSubdirectories = !parent;
            if (!parent)
            {
                active.InternalBufferSize = 65536;
                active.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
            }
            else
            {
                active.Filter = Path.GetFileName(rootDirectory);
                active.NotifyFilter = NotifyFilters.DirectoryName;
            }
            active.Changed += OnEvent;
            active.Created += OnEvent;
            active.Deleted += OnEvent;
            active.Renamed += OnEvent;
            active.Error += OnError;
            active.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            Stop(ref active);
            logger.LogWarning(ex, "启动插件目录监听失败: {Path}", directory);
        }
    }

    private void OnEvent(object sender, FileSystemEventArgs e)
    {
        string? previous = (e as RenamedEventArgs)?.OldName;
        if (IsState(e.Name) && (previous is null || IsState(previous))) return;
        lock (_gate)
        {
            if (_disposed) return;
            // A renamed directory handle follows the old object, even if another
            // directory immediately replaces it at the same path.
            if (ReferenceEquals(sender, _parent))
            {
                Stop(ref _contents);
                _rescanAll = true;
            }
            else if (ReferenceEquals(sender, _contents))
            {
                if (previous is not null) MarkDirty(previous);
                MarkDirty(e.Name);
            }
            else return;
            _sequence++;
        }
        changed(false);
    }

    private static bool IsState(string? name) =>
        name is not null && (name.Equals(".state", StringComparison.OrdinalIgnoreCase) ||
            PluginDirectories.Contains(".state", name));

    private void OnError(object sender, ErrorEventArgs e)
    {
        string path = ((FileSystemWatcher)sender).Path;
        lock (_gate)
        {
            if (ReferenceEquals(sender, _parent)) Stop(ref _parent);
            else if (!ReferenceEquals(sender, _contents)) return;
            // An overflow in the parent can hide a replacement of the watched directory.
            Stop(ref _contents);
            _sequence++;
            _rescanAll = true;
        }
        logger.LogWarning(e.GetException(), "插件目录监听出现错误，将重建监听器: {Path}", path);
        changed(true);
    }

    private void Stop(ref FileSystemWatcher? watcher)
    {
        if (watcher is null) return;
        var previous = watcher;
        watcher = null;
        previous.Changed -= OnEvent;
        previous.Created -= OnEvent;
        previous.Deleted -= OnEvent;
        previous.Renamed -= OnEvent;
        previous.Error -= OnError;
        try { previous.Dispose(); }
        catch (Exception ex) { logger.LogWarning(ex, "停止插件目录监听失败: {Path}", previous.Path); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Stop(ref _parent);
            Stop(ref _contents);
        }
    }
}
