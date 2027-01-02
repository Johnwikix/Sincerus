#nullable enable
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage
{
    private ScrollViewer? _pagingScroll;
    private double _lastOffset;
    private bool _pagingQueued;
    private bool _approachingEnd;

    // Subscribe only after the active renderer has restored its anchor. Hidden hosts
    // and programmatic jumps during Back must never advance the cursor.
    private void WatchPaging(ScrollViewer scroll, DiscoverFrame frame)
    {
        if (frame.Route == DiscoverRoute.Home || ViewModel.SelectedSource?.Source == null) return;
        _pagingScroll = scroll;
        _lastOffset = scroll.VerticalOffset;
        scroll.ViewChanged += PagingViewChanged;
        scroll.SizeChanged += PagingSizeChanged;
        if (scroll.ScrollableHeight <= 0.5) SchedulePaging(false);
    }

    private void StopPaging()
    {
        if (_pagingScroll is not { } scroll) return;
        scroll.ViewChanged -= PagingViewChanged;
        scroll.SizeChanged -= PagingSizeChanged;
        _pagingScroll = null;
        _pagingQueued = _approachingEnd = false;
    }

    private void PagingViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_pagingScroll is not { } scroll || !ReferenceEquals(sender, scroll)) return;
        double previous = _lastOffset;
        _lastOffset = scroll.VerticalOffset;
        if (_lastOffset > previous && scroll.ScrollableHeight - _lastOffset <= scroll.ViewportHeight)
            SchedulePaging(true);
    }

    private void PagingSizeChanged(object sender, SizeChangedEventArgs args) => SchedulePaging(false);

    private void SchedulePaging(bool approachingEnd)
    {
        if (!_active || _pagingScroll == null || !ViewModel.CanAutoLoad) return;
        _approachingEnd |= approachingEnd;
        if (_pagingQueued) return;
        var version = _restoreVersion;
        _pagingQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (version != _restoreVersion || _pagingScroll is not { } scroll) return;
            _pagingQueued = false;
            bool prefetch = _approachingEnd;
            _approachingEnd = false;
            if (!_active || !scroll.IsLoaded || !ViewModel.CanAutoLoad) return;
            // Recheck after layout. Short pages (including a single empty continuation)
            // need another request only while there is still no way to scroll further.
            scroll.UpdateLayout();
            if (version == _restoreVersion && scroll.ViewportHeight > 0 &&
                scroll.ScrollableHeight - scroll.VerticalOffset <= (prefetch ? scroll.ViewportHeight : 0.5))
                _ = ViewModel.RequestNextPageAsync();
        });
    }
}
