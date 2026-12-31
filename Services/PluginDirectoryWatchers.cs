#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging;

namespace WinUIMusicPlayer.Services;

/// <summary>每个根目录独立重建监听。旧目录不存在时只监听父目录中的同名目录，不创建旧目录。</summary>
internal sealed class PluginDirectoryWatchers(
    PluginSearchRoots roots,
    ILogger logger,
    int maxDirtyFolders,
    Action<bool> changed) : IDisposable
{
    private readonly object _gate = new();
    private FileSystemWatcher? _primary;
    private FileSystemWatcher? _legacy;
    private FileSystemWatcher? _primaryParent;
    private FileSystemWatcher? _legacyParent;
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

    private void MarkDirty(string root, string? relative)
    {
        if (_rescanAll) return;
        if (relative is not null && _dirty.Count < maxDirtyFolders)
        {
            int slash = relative.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (relative.Length > 0 && !Path.IsPathRooted(relative) && !relative.StartsWith("..", StringComparison.Ordinal))
            {
                _dirty.Add(Path.Combine(root, slash < 0 ? relative : relative[..slash]));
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
            Ensure(ref _primaryParent, roots.Primary, parent: true);
            Ensure(ref _primary, roots.Primary);
            if (roots.Legacy is { } legacy)
            {
                Ensure(ref _legacyParent, legacy, parent: true);
                Ensure(ref _legacy, legacy);
            }
        }
    }

    private void Ensure(ref FileSystemWatcher? active, string root, bool parent = false)
    {
        if (active is not null) return;
        string? directory = parent ? Path.GetDirectoryName(root) : root;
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
                active.Filter = Path.GetFileName(root);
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
            logger.LogWarning(ex, "启动插件目录监听失败: {Path}", root);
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
            if (ReferenceEquals(sender, _primaryParent)) Stop(ref _primary);
            else if (ReferenceEquals(sender, _legacyParent)) Stop(ref _legacy);
            else if (!ReferenceEquals(sender, _primary) && !ReferenceEquals(sender, _legacy)) return;
            _sequence++;
            var watcher = (FileSystemWatcher)sender;
            if (!watcher.IncludeSubdirectories) _rescanAll = true;
            var root = watcher.Path;
            if (previous is not null) MarkDirty(root, previous);
            MarkDirty(root, e.Name);
        }
        changed(false);
    }

    private static bool IsState(string? name) =>
        name is not null && (name.Equals(".state", StringComparison.OrdinalIgnoreCase) ||
            PluginSearchRoots.Contains(".state", name));

    private void OnError(object sender, ErrorEventArgs e)
    {
        string path = ((FileSystemWatcher)sender).Path;
        lock (_gate)
        {
            if (ReferenceEquals(sender, _primary)) Stop(ref _primary);
            else if (ReferenceEquals(sender, _legacy)) Stop(ref _legacy);
            else if (ReferenceEquals(sender, _primaryParent)) Stop(ref _primaryParent);
            else if (ReferenceEquals(sender, _legacyParent)) Stop(ref _legacyParent);
            else return;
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
            Stop(ref _primaryParent);
            Stop(ref _legacyParent);
            Stop(ref _primary);
            Stop(ref _legacy);
        }
    }
}
