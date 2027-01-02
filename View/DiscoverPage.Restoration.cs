#nullable enable
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Diagnostics;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage
{
    private long _restoreVersion;
    private DiscoverFrame? _returningHome;
    private EventHandler<object>? _homeRendering;

    // Keep the results measurable while the visit revalidates its data. The search tools,
    // progress indicator and shell navigation remain available throughout the return.
    private void BeginHomeReturn(DiscoverFrame frame)
    {
        _returningHome = frame;
        DiscoverResultsHost.Opacity = 0;
        DiscoverResultsHost.IsHitTestVisible = false;
    }

    private void EndHomeReturn()
    {
        if (_returningHome == null) return;
        if (_homeRendering != null) CompositionTarget.Rendering -= _homeRendering;
        _homeRendering = null;
        _returningHome = null;
        DiscoverResultsHost.Opacity = 1;
        DiscoverResultsHost.IsHitTestVisible = true;
    }

    private void RestoreHome(DiscoverFrame frame, long version)
    {
        if (_homeRendering != null) CompositionTarget.Rendering -= _homeRendering;
        var scroll = _layoutView?.Scroller ?? DiscoverResults;
        var point = frame.Viewport;
        scroll.UpdateLayout();
        scroll.ChangeView(null, point.Offset, null, true);
        double extent = scroll.ExtentHeight;
        DiscoverShelf? shelf = null;
        UIElement? anchor = null;
        bool anchored = false;
        long start = Stopwatch.GetTimestamp();
        _homeRendering = OnRendering;
        CompositionTarget.Rendering += OnRendering;

        void OnRendering(object? sender, object args)
        {
            if (!_active || !IsLoaded || version != _restoreVersion || !ReferenceEquals(frame, ViewModel.CurrentFrame))
            {
                EndHomeReturn();
                return;
            }

            // Virtualized sections can revise their extent when the requested rows enter the
            // viewport. Never wait indefinitely for an offset lost to a resize or a shorter response.
            bool lastPass = Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(500);
            if (!anchored)
            {
                double offset = Math.Min(point.Offset, scroll.ScrollableHeight);
                bool moved = Math.Abs(scroll.VerticalOffset - offset) > 1;
                if (moved) scroll.ChangeView(null, offset, null, true);
                if (!lastPass && (moved || scroll.ViewportWidth <= 0 || Math.Abs(scroll.ExtentHeight - extent) > 1))
                {
                    extent = scroll.ExtentHeight;
                    return;
                }
                (shelf, anchor) = RestoreAnchor(scroll, frame, point);
                anchored = true;
                // Allow the focus request and the nested shelf to finish arranging.
                if (!lastPass && point.ItemId != null) return;
            }
            if (!lastPass && (shelf != null && !shelf.FinishRestore(point.Horizontal) || HasPendingShelves())) return;
            // Focus and the nested presenter's initial arrange can both change the card position.
            // Correct against the measured card only after the horizontal operation has completed.
            double target = point.Offset;
            if (anchor is FrameworkElement { IsLoaded: true } row)
                target = scroll.VerticalOffset + row.TransformToVisual(scroll).TransformPoint(default).Y - point.RelativeTop;
            target = Math.Clamp(target, 0, scroll.ScrollableHeight);
            if (Math.Abs(scroll.VerticalOffset - target) > 1)
            {
                scroll.ChangeView(null, target, null, true);
                if (!lastPass) return;
            }
            EndHomeReturn();
        }
    }

    private bool HasPendingShelves()
    {
        if (_layoutView != null) return _layoutView.HasPendingShelves();
        for (int i = 0, count = BrowseGroups.ItemsSourceView?.Count ?? 0; i < count; i++)
            if (BrowseGroups.TryGetElement(i) is DiscoverShelf { Restoring: true }) return true;
        return false;
    }

    private void CaptureViewport(DiscoverFrame frame)
    {
        // A second navigation during restoration must preserve the last visible position.
        if (ReferenceEquals(frame, _returningHome)) return;
        StopPaging();
        ++_restoreVersion;
        var scroll = _layoutView?.Scroller ?? (frame.IsDetail ? DetailScroll : DiscoverResults);
        var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot);
        var button = focused as Button;
        double offset = scroll.VerticalOffset;
        if (button?.CommandParameter is DiscoverSearchGroupViewModel group)
        {
            frame.Viewport = new(offset, group.Source.Id, Focus: "more");
            return;
        }
        if (button?.CommandParameter is DiscoverSectionViewModel section)
        {
            frame.Viewport = new(offset, section.Source.Id, ItemId: section.Id,
                Horizontal: FindShelf(button)?.HorizontalOffset ?? 0, Focus: "section");
            return;
        }

        var viewport = new DiscoverViewport(offset, Focus: DiscoverSearchBox.FocusState != FocusState.Unfocused ? "search" : null);
        double first = double.PositiveInfinity;
        foreach (var (element, row) in _realized)
        {
            if (element is not FrameworkElement { IsLoaded: true } container || ReferenceEquals(row.Group, ViewModel.DetailTracks) != frame.IsDetail)
                continue;
            bool selected = ReferenceEquals(button?.CommandParameter, row.Item);
            var top = container.TransformToVisual(scroll).TransformPoint(default).Y;
            if (top + container.ActualHeight <= 0 || top >= scroll.ActualHeight || !selected && top >= first) continue;
            string? shelfId = null;
            if (frame.Route == DiscoverRoute.Home)
                foreach (var shelf in ViewModel.BrowseSections)
                    if (ReferenceEquals(row.Group, shelf.Items)) { shelfId = shelf.Id; break; }
            double horizontal = shelfId is null ? 0 : FindShelf(row.Repeater)?.HorizontalOffset ?? 0;
            var focus = selected
                ? ReferenceEquals(button!.Command, row.Item.OpenAlbumCommand) ? "album" : "primary"
                : viewport.Focus;
            int index = row.Repeater.GetElementIndex(element);
            if (index < 0) continue;
            viewport = new(offset, row.Item.Source.Id, row.Item.Item.Kind, row.Item.Item.Id,
                Occurrence(row, index), top, horizontal, focus, shelfId);
            if (selected) break;
            first = top;
        }
        frame.Viewport = viewport;
    }

    // The same track can appear more than once. Ignore unrelated rows inserted before it.
    private static int Occurrence(Row row, int index)
    {
        if (row.Group is not System.Collections.Generic.IReadOnlyList<DiscoverItemViewModel> items)
            return -1;
        int ordinal = 0;
        for (int i = 0; i < index && i < items.Count; i++)
            if (items[i].Item.Kind == row.Item.Item.Kind && items[i].Item.Id == row.Item.Item.Id) ordinal++;
        return ordinal;
    }

    private static UIElement? FindAnchor(ItemsRepeater rows, DiscoverViewport point)
    {
        if ((rows.Tag ?? rows.ItemsSource) is not System.Collections.Generic.IReadOnlyList<DiscoverItemViewModel> items)
            return null;
        int ordinal = 0;
        for (int i = 0; i < items.Count; ++i)
        {
            var row = items[i];
            if (row.Source.Id != point.SourceId || row.Item.Kind != point.ItemKind || row.Item.Id != point.ItemId)
                continue;
            if (ordinal++ != point.Occurrence) continue;
            if (rows.TryGetElement(i) is { } visible) return visible;
            // A refreshed list may have shifted the anchor outside the realized range.
            var anchor = rows.GetOrCreateElement(i);
            anchor.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            rows.UpdateLayout();
            return rows.TryGetElement(i);
        }
        return null;
    }

    // Rebuild offsets only after WinUI has measured the restored data. A later navigation
    // or page release invalidates both callbacks, even if it revisits the same frame.
    private void RestoreViewport(DiscoverFrame frame)
    {
        StopPaging();
        var version = ++_restoreVersion;
        bool Current() => _active && IsLoaded && version == _restoreVersion && ReferenceEquals(frame, ViewModel.CurrentFrame);
        bool partial = frame.RestorePages > 0;
        var point = partial ? default : frame.Viewport;
        if (ReferenceEquals(frame, _returningHome))
        {
            RestoreHome(frame, version);
            return;
        }
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!Current()) return;
            var scroll = _layoutView?.Scroller ?? (frame.IsDetail ? DetailScroll : DiscoverResults);
            scroll.UpdateLayout();
            scroll.ChangeView(null, partial ? scroll.ScrollableHeight : point.Offset, null, true);
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!Current()) return;
                scroll.UpdateLayout();
                RestoreAnchor(scroll, frame, point);
                if (Current()) WatchPaging(scroll, frame);
            });
        });
    }

    private (DiscoverShelf? Shelf, UIElement? Anchor) RestoreAnchor(
        ScrollViewer scroll, DiscoverFrame frame, DiscoverViewport point)
    {
        DiscoverShelf? shelf = null;
        if (point.Focus is "section" or "more")
        {
            var button = MatchingButton(scroll, point);
            if (button == null || !button.Focus(FocusState.Keyboard)) ResetPosition();
            else if (point.Focus == "section")
            {
                shelf = FindShelf(button);
                shelf?.RestoreOffset(point.Horizontal);
            }
            return (shelf, null);
        }
        object? expectedGroup = null;
        if (point.Section is { } id)
        {
            foreach (var section in ViewModel.BrowseSections)
            {
                if (section.Source.Id != point.SourceId || section.Id != id) continue;
                expectedGroup = section.Items;
                foreach (var row in _realized.Values)
                {
                    if (!ReferenceEquals(row.Group, section.Items)) continue;
                    shelf = FindShelf(row.Repeater);
                    shelf?.RestoreOffset(point.Horizontal);
                    break;
                }
                break;
            }
            scroll.UpdateLayout();
        }
        ItemsRepeater? rows = null;
        foreach (var row in _realized.Values)
        {
            if (ReferenceEquals(row.Group, ViewModel.DetailTracks) != frame.IsDetail ||
                point.Section != null && !ReferenceEquals(row.Group, expectedGroup)) continue;
            if (row.Item.Source.Id != point.SourceId) continue;
            rows = row.Repeater;
            break;
        }
        var element = rows == null ? null : FindAnchor(rows, point);
        if (element != null)
        {
            if (!ReferenceEquals(frame, _returningHome))
            {
                var y = element.TransformToVisual(scroll).TransformPoint(default).Y;
                if (Math.Abs(y - point.RelativeTop) > 1)
                    scroll.ChangeView(null, Math.Max(0, scroll.VerticalOffset + y - point.RelativeTop), null, true);
            }
            if (point.Focus is "primary" or "album")
                MatchingButton(element, point)?.Focus(FocusState.Keyboard);
        }
        else if (point.ItemId != null) ResetPosition();
        if (point.Focus == "search" && DiscoverSearchBox.IsLoaded)
            DiscoverSearchBox.Focus(FocusState.Keyboard);

        return (shelf, element);

        void ResetPosition()
        {
            // A recycled or removed home card does not invalidate a usable scroll offset.
            if (frame.Route != DiscoverRoute.Home) scroll.ChangeView(null, 0, null, true);
            if (point.Focus != null && point.Focus != "search")
            {
                var title = frame.IsDetail ? _layoutView?.HeadingElement ?? DefaultEntity.HeadingElement : DiscoverTitle;
                if (title.IsLoaded)
                {
                    title.IsTabStop = true;
                    if (title.Focus(FocusState.Keyboard)) return;
                }
                if (frame.IsDetail) DiscoverSourceBox.Focus(FocusState.Keyboard);
            }
        }
    }

    private static DiscoverShelf? FindShelf(DependencyObject child)
    {
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is DiscoverShelf shelf) return shelf;
        return null;
    }

    private Button? MatchingButton(DependencyObject root, DiscoverViewport point)
    {
        if (root is Button { IsEnabled: true } button)
        {
            bool match = button.CommandParameter switch
            {
                DiscoverItemViewModel item when point.Focus == "album" => ReferenceEquals(button.Command, item.OpenAlbumCommand),
                DiscoverItemViewModel item when point.Focus == "primary" => ReferenceEquals(button.Command, item.PrimaryActionCommand),
                // A recycled template can remain loaded off-screen with the same source and id.
                // Focusing it scrolls the current viewport back to the origin.
                DiscoverSearchGroupViewModel group => point.Focus == "more" && point.SourceId == group.Source.Id &&
                    ViewModel.SearchGroups.Contains(group),
                DiscoverSectionViewModel section => point.Focus == "section" && point.SourceId == section.Source.Id &&
                    point.ItemId == section.Id && ViewModel.BrowseSections.Contains(section),
                _ => false
            };
            if (match) return button;
        }
        for (int i = 0, count = VisualTreeHelper.GetChildrenCount(root); i < count; ++i)
            if (MatchingButton(VisualTreeHelper.GetChild(root, i), point) is { } found) return found;
        return null;
    }
}
