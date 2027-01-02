using Microsoft.UI.Dispatching;
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

/// <summary>仅在歌单总览活动时跟踪共享集合。浏览时复用同一份引用投影，手排编辑直接使用源。</summary>
internal sealed class PlaylistOverviewProjection : IDisposable
{
    private readonly BulkObservableCollection<PlayList> _source;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly Action _refreshed;
    private BulkObservableCollection<PlayList>? _sorted;
    private Comparison<PlayList>? _comparison;
    private PlayList? _renamed;
    private bool _trackingNames;
    private bool _byName;
    private bool _rebuild;
    private bool _pending;
    private bool _sourceReset;
    private bool _updating;
    private bool _disposed;

    internal PlaylistOverviewProjection(BulkObservableCollection<PlayList> source, string mode, Action refreshed)
    {
        _source = source;
        _refreshed = refreshed;
        SetSort(mode);
        source.CollectionChanged += OnCollectionChanged;
    }

    internal BulkObservableCollection<PlayList> Items => _sorted ?? _source;
    internal bool IsUpdating => _updating || _sourceReset;

    internal void SetSort(string mode, bool editing = false)
    {
        _pending = false;
        _sourceReset = false;
        _renamed = null;
        _rebuild = false;
        _byName = mode is "NameAsc" or "NameDesc";
        if (!_byName) StopTrackingNames();
        _comparison = mode switch
        {
            "Added" => static (x, y) => x.Id.CompareTo(y.Id),
            "NameAsc" => static (x, y) => CompareName(x, y, descending: false),
            "NameDesc" => static (x, y) => CompareName(x, y, descending: true),
            _ => null
        };
        if (_comparison is null && (editing || _sorted is null))
        {
            _sorted = null;
            return;
        }

        _sorted ??= [];
        Rebuild();
        if (_byName) StartTrackingNames();
    }

    private static int CompareName(PlayList x, PlayList y, bool descending)
    {
        int order = descending ? CjkStringComparer.Compare(y.Name, x.Name) : CjkStringComparer.Compare(x.Name, y.Name);
        return order != 0 ? order : x.Id.CompareTo(y.Id);
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Move && _comparison is not null) return;
        // 手排编辑直接绑定源。WinUI 在 Reset 时清空选择，需等到下一轮按 ID 恢复。
        if (_sorted is null && args.Action == NotifyCollectionChangedAction.Reset) _sourceReset = true;
        // 在替换投影前解除旧实例的监听。合并期间的改名会由最终快照统一读取。
        StopTrackingNames();
        _rebuild = true;
        QueueRefresh();
    }

    private void OnPlaylistChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(PlayList.Name) || sender is not PlayList playlist) return;
        if (_renamed is not null && !ReferenceEquals(_renamed, playlist)) _rebuild = true;
        _renamed = playlist;
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_pending) return;
        _pending = _dispatcher.TryEnqueue(Refresh);
    }

    private void Refresh()
    {
        if (_disposed || !_pending) return;
        _pending = false;
        _sourceReset = false;
        var renamed = _renamed;
        bool rebuild = _rebuild;
        _renamed = null;
        _rebuild = false;
        if (_sorted is not null)
        {
            bool changed = rebuild || renamed is null ? Rebuild() : MoveRenamed(renamed);
            if (_byName) StartTrackingNames();
            if (!changed) return;
        }
        _refreshed();
    }

    private bool Rebuild()
    {
        // 切回手排浏览时沿用之前的投影，避免 WinUI 两侧全部换源；原生拖放前始终切回共享源。
        ReadOnlySpan<PlayList> sorted = _source.AsSpan();
        if (_comparison is not null)
        {
            var copy = sorted.ToArray();
            Array.Sort(copy, _comparison);
            sorted = copy;
        }
        if (_sorted!.AsSpan().SequenceEqual(sorted)) return false;
        _updating = true;
        try { _sorted.FillFrom(sorted); }
        finally { _updating = false; }
        return true;
    }

    private bool MoveRenamed(PlayList playlist)
    {
        var items = _sorted!;
        int index = items.IndexOf(playlist);
        if (index < 0) return false;
        int target = index;
        while (target > 0 && _comparison!(playlist, items[target - 1]) < 0) target--;
        while (target + 1 < items.Count && _comparison!(playlist, items[target + 1]) > 0) target++;
        if (target == index) return false;
        _updating = true;
        try { items.Move(index, target); }
        finally { _updating = false; }
        return true;
    }

    private void StartTrackingNames()
    {
        if (_trackingNames) return;
        foreach (var item in _sorted!.AsSpan()) item.PropertyChanged += OnPlaylistChanged;
        _trackingNames = true;
    }

    private void StopTrackingNames()
    {
        if (!_trackingNames) return;
        foreach (var item in _sorted!.AsSpan()) item.PropertyChanged -= OnPlaylistChanged;
        _trackingNames = false;
    }

    public void Dispose()
    {
        _disposed = true;
        _source.CollectionChanged -= OnCollectionChanged;
        StopTrackingNames();
        _renamed = null;
        _sorted = null;
    }
}
