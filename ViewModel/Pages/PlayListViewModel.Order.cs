using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public partial class PlayListViewModel
{
    private long _nextDragToken;
    private long _dragToken;
    private int[]? _originalOrder;
    private Task? _playListOrderPersistenceTask;

    public bool IsReorderingPlayLists
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) NotifyActions();
        }
    }

    // WinUI 在活动拖放期间仍需要 AllowDrop / CanReorderItems 保持开启。
    public bool CanReorderPlayLists => CanUseOverview && IsEditMode && IsCustomSort &&
        (_dragToken != 0 || IsIdle && AppViewModel.AllPlayList.Count > 1);

    public bool CanMovePlayListUp => GetMovableIndex(-1) >= 0;
    public bool CanMovePlayListDown => GetMovableIndex(1) >= 0;

    private int GetMovableIndex(int direction)
    {
        if (direction is not (-1 or 1) || !CanReorderPlayLists || IsReorderingPlayLists || SelectedPlayListsCount != 1)
            return -1;
        var items = AppViewModel.AllPlayList;
        int index = items.IndexOf(SelectedPlayLists[0]);
        return index >= 0 && (uint)(index + direction) < (uint)items.Count ? index : -1;
    }

    public Task MoveSelectedPlayListAsync(int direction)
    {
        int index = GetMovableIndex(direction);
        if (index < 0) return Task.CompletedTask;
        long token = BeginPlayListReorder();
        if (token == 0) return Task.CompletedTask;
        try
        {
            AppViewModel.AllPlayList.Move(index, index + direction);
            return CompletePlayListReorderAsync(token, moved: true);
        }
        catch
        {
            CancelPlayListReorder(token);
            throw;
        }
    }

    public long BeginPlayListReorder()
    {
        if (!CanReorderPlayLists || IsReorderingPlayLists) return 0;
        _originalOrder = CaptureOrder();
        _dragToken = ++_nextDragToken;
        AppViewModel.BeginPlayListReorder();
        IsReorderingPlayLists = true;
        return _dragToken;
    }

    public void CancelPlayListReorder(long token)
    {
        if (token == 0 || token != _dragToken) return;
        try { AppViewModel.RestorePlayListOrder(); }
        finally
        {
            try { EndDrag(); }
            finally { FinishReorder(); }
        }
    }

    public Task CompletePlayListReorderAsync(long token, bool moved)
    {
        if (token != 0 && token == _nextDragToken && _playListOrderPersistenceTask is { } pending)
            return pending;
        if (token == 0 || token != _dragToken) return Task.CompletedTask;
        var original = _originalOrder!;
        var target = CaptureOrder();
        if (!moved || !CanReorderPlayLists || target.AsSpan().SequenceEqual(original) ||
            target.Length != original.Length || !new HashSet<int>(target).SetEquals(original))
        {
            CancelPlayListReorder(token);
            return Task.CompletedTask;
        }

        try { EndDrag(); }
        catch
        {
            FinishReorder();
            throw;
        }
        return PersistPlayListOrderAsync(original, target);
    }

    private int[] CaptureOrder()
    {
        var items = AppViewModel.AllPlayList;
        var ids = new int[items.Count];
        for (int i = 0; i < ids.Length; i++) ids[i] = items[i].Id;
        return ids;
    }

    private void EndDrag()
    {
        _dragToken = 0;
        _originalOrder = null;
        AppViewModel.EndPlayListReorder();
    }

    private void FinishReorder()
    {
        IsReorderingPlayLists = false;
        if (_overview is not null) OnOverviewRefreshed();
    }

    private Task PersistPlayListOrderAsync(int[] original, int[] target)
    {
        if (_tasks.TryRunCommittedAsync(() => CommitOrderAsync(original, target), out var task))
        {
            if (!task.IsCompleted) _playListOrderPersistenceTask = task;
            return task;
        }

        // 退出屏障已关闭，原生控件可能已经完成了内存移动。
        try { AppViewModel.RestorePlayListOrder(); }
        finally { FinishReorder(); }
        return Task.CompletedTask;
    }

    private async Task CommitOrderAsync(int[] original, int[] target)
    {
        IsPlaylistOperationInProgress = true;
        await _playlistOperationGate.WaitAsync();
        try
        {
            bool saved = await MusicDatabaseService.UpdatePlayListOrderBatch(original, target);
            if (!AppViewModel.CanPublishState) return;
            if (!saved)
            {
                PublishPlaylistNotice(ToolUtils.GetString("Error"), ToolUtils.GetString("PlayListOrderChanged"), InfoBarSeverity.Warning);
                return;
            }

            // 等待事务期间可能有更新的外部发布。仅确认与本次提交仍一致的对象。
            var items = AppViewModel.AllPlayList;
            if (items.Count != target.Length) return;
            for (int i = 0; i < target.Length; i++)
                if (items[i].Id != target[i]) return;
            for (int i = 0; i < target.Length; i++)
                items[i].SortOrder = i + 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存播放列表排序失败");
            if (!AppViewModel.CanPublishState) return;
            AppViewModel.RestorePlayListOrder();
            PublishPlaylistNotice(ToolUtils.GetString("Error"), ToolUtils.GetString("PlayListOrderSaveFailed"), InfoBarSeverity.Error);
        }
        finally
        {
            _playListOrderPersistenceTask = null;
            _playlistOperationGate.Release();
            IsPlaylistOperationInProgress = false;
            FinishReorder();
        }
    }
}
