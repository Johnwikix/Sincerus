using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>A drag can report a move or temporarily remove and reinsert the same playlist.</summary>
internal sealed class PlaylistCollectionChanges(Action refreshSummaries, Action refreshMenus)
{
    private Dictionary<PlayList, int>? _membershipChanges;
    private bool _reordering, _changed, _reset, _restoringOrder;

    private static readonly IComparer<PlayList> CommittedOrder = Comparer<PlayList>.Create(static (x, y) =>
    {
        int order = x.SortOrder.CompareTo(y.SortOrder);
        return order != 0 ? order : x.Id.CompareTo(y.Id);
    });

    internal void RestoreOrder(BulkObservableCollection<PlayList> items)
    {
        // 提交前不改 SortOrder，直接排列当前对象，保留同步期间增删、替换的歌单。
        for (int i = 1; i < items.Count; i++)
        {
            if (CommittedOrder.Compare(items[i - 1], items[i]) <= 0) continue;
            // SortInPlace 不改变成员且禁止重入。仅将它同步发出的 Reset 视作纯移动。
            _restoringOrder = true;
            try { items.SortInPlace(CommittedOrder); }
            finally { _restoringOrder = false; }
            return;
        }
    }

    internal void BeginReorder() => _reordering = true;

    internal void Changed(NotifyCollectionChangedEventArgs args)
    {
        bool move = args.Action == NotifyCollectionChangedAction.Move ||
            (_restoringOrder && args.Action == NotifyCollectionChangedAction.Reset);
        if (!_reordering)
        {
            if (!move) refreshSummaries();
            refreshMenus();
            return;
        }

        _changed = true;
        if (_reset || move) return;
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            _reset = true;
            return;
        }
        TrackMembership(args.OldItems, -1);
        TrackMembership(args.NewItems, 1);
    }

    internal void EndReorder()
    {
        if (!_reordering) return;
        bool summariesChanged = _reset || _membershipChanges is { Count: > 0 };
        bool menusChanged = _changed;
        _reordering = _changed = _reset = false;
        _membershipChanges?.Clear();
        if (summariesChanged) refreshSummaries();
        if (menusChanged) refreshMenus();
    }

    private void TrackMembership(IList? items, int delta)
    {
        if (items is null) return;
        var changes = _membershipChanges ??= new(ReferenceEqualityComparer.Instance);
        foreach (PlayList item in items)
        {
            int net = changes.GetValueOrDefault(item) + delta;
            if (net == 0) changes.Remove(item);
            else changes[item] = net;
        }
    }
}
