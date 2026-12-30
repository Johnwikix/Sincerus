#nullable enable
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage
{
    private long _restoreVersion;

    private void CaptureViewport(DiscoverFrame frame)
    {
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
                if (point.Focus is "section" or "more")
                {
                    var button = MatchingButton(scroll, point);
                    if (button == null || !button.Focus(FocusState.Keyboard)) ResetPosition();
                    else if (point.Focus == "section") FindShelf(button)?.RestoreOffset(point.Horizontal);
                    return;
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
                            FindShelf(row.Repeater)?.RestoreOffset(point.Horizontal);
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
                if (rows != null && FindAnchor(rows, point) is { } element)
                {
                    var y = element.TransformToVisual(scroll).TransformPoint(default).Y;
                    if (Math.Abs(y - point.RelativeTop) > 1)
                        scroll.ChangeView(null, Math.Max(0, scroll.VerticalOffset + y - point.RelativeTop), null, true);
                    if (point.Focus is "primary" or "album")
                        MatchingButton(element, point)?.Focus(FocusState.Keyboard);
                }
                else if (point.ItemId != null) ResetPosition();
                if (point.Focus == "search" && DiscoverSearchBox.IsLoaded)
                    DiscoverSearchBox.Focus(FocusState.Keyboard);

                if (Current()) WatchPaging(scroll, frame);

                void ResetPosition()
                {
                    scroll.ChangeView(null, 0, null, true);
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
            });
        });
    }

    private static DiscoverShelf? FindShelf(DependencyObject child)
    {
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is DiscoverShelf shelf) return shelf;
        return null;
    }

    private static Button? MatchingButton(DependencyObject root, DiscoverViewport point)
    {
        if (root is Button { IsEnabled: true } button)
        {
            bool match = button.CommandParameter switch
            {
                DiscoverItemViewModel item when point.Focus == "album" => ReferenceEquals(button.Command, item.OpenAlbumCommand),
                DiscoverItemViewModel item when point.Focus == "primary" => ReferenceEquals(button.Command, item.PrimaryActionCommand),
                DiscoverSearchGroupViewModel group => point.Focus == "more" && point.SourceId == group.Source.Id,
                DiscoverSectionViewModel section => point.Focus == "section" && point.SourceId == section.Source.Id && point.ItemId == section.Id,
                _ => false
            };
            if (match) return button;
        }
        for (int i = 0, count = VisualTreeHelper.GetChildrenCount(root); i < count; ++i)
            if (MatchingButton(VisualTreeHelper.GetChild(root, i), point) is { } found) return found;
        return null;
    }
}
