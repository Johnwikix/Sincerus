#nullable enable
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Linq;
using Windows.Foundation;
using PointerDeviceType = Microsoft.UI.Input.PointerDeviceType;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View;

public sealed partial class DiscoverPage
{
    private DispatcherQueueTimer _previewTimer = null!;
    private FrameworkElement? _previewTarget;
    private Button? _previewButton;
    private ScrollViewer? _previewScroll;
    private ScrollView? _previewShelf;
    private DependencyObject? _previewHit;
    private bool _previewClosing;

    private void InitializePreview()
    {
        _previewTimer = DispatcherQueue.CreateTimer();
        _previewTimer.IsRepeating = false;
        AddHandler(PointerMovedEvent, new PointerEventHandler(PreviewMoved), true);
        AddHandler(PointerPressedEvent, new PointerEventHandler(PreviewPressed), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler(PreviewLeft), true);
        PointerExited += PreviewLeft;
        PreviewKeyDown += PreviewKey;
    }

    private void PreviewPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_previewTarget != null && !InsidePreview(args.OriginalSource)) DismissPreview();
    }

    private void PreviewMoved(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch || args.Pointer.IsInContact) return;
        UpdatePreviewPointer(args.OriginalSource as DependencyObject, args.IsGenerated);
    }

    // 只跟踪真实移动。滚动、模板复用与合成动画产生的命中变化不能打开下一张卡片。
    private void UpdatePreviewPointer(DependencyObject? hit, bool generated)
    {
        if (!_active || generated || ViewModel.IsLoading || ReferenceEquals(hit, _previewHit)) return;
        _previewHit = hit;
        Button? button = null;
        for (var node = hit; node != null && node != this; node = VisualTreeHelper.GetParent(node))
        {
            if (node == SongPreview)
            {
                _previewTimer.Stop();
                if (_previewClosing) SongPreview.Restore();
                _previewClosing = false;
                return;
            }
            if (node is Button action) button = action;
            if (node is not Panel surface || !DiscoverItemInput.GetIsSurface(surface)) continue;
            if (surface.Children[0] is not Button { IsEnabled: true, CommandParameter: DiscoverItemViewModel item } primary ||
                !DiscoverPreviewRow.CanPlay(item) || (button != null && button != primary)) break;

            // 横排和网格卡片包括标题；长列表仅在封面上展开，避免遮挡文字双击和行内按钮。
            if (surface is not StackPanel && button != primary) break;
            var target = surface is StackPanel ? surface : surface.Parent as Panel;
            if (target is null || !_realized.TryGetValue(target, out var row) || !ReferenceEquals(item, row.Item)) break;
            if (_previewTarget == target) return;
            DismissPreview();
            _previewHit = hit;
            _previewTarget = target;
            _previewButton = primary;
            _previewScroll = _layoutView?.Scroller ?? (ViewModel.IsInDetailMode ? DetailScroll : DiscoverResults);
            _previewScroll.ViewChanged += PreviewScrolled;
            _previewScroll.SizeChanged += PreviewLayer_SizeChanged;
            for (var parent = VisualTreeHelper.GetParent(target); parent != null && parent != _previewScroll;
                parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not ScrollView shelf) continue;
                _previewShelf = shelf;
                shelf.ViewChanged += PreviewShelfScrolled;
                break;
            }
            _previewTimer.Interval = TimeSpan.FromMilliseconds(400);
            _previewTimer.Start();
            return;
        }
        LeavePreview();
    }

    private void PreviewLeft(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        _previewHit = null;
        LeavePreview();
    }

    private void LeavePreview()
    {
        if (_previewTarget is null)
        {
            _previewHit = null;
            return;
        }
        if (SongPreview.Visibility == Visibility.Collapsed) DismissPreview();
        else if (!_previewTimer.IsRunning && !_previewClosing)
        {
            _previewTimer.Interval = TimeSpan.FromMilliseconds(160);
            _previewTimer.Start();
        }
    }

    private void PreviewTimerTick(DispatcherQueueTimer timer, object args)
    {
        if (SongPreview.Visibility == Visibility.Visible)
        {
            _previewClosing = true;
            _previewHit = null;
            SongPreview.CollapseToCover();
            return;
        }
        if (!OpenPreview()) DismissPreview();
    }

    private bool OpenPreview()
    {
        if (!_active || !IsLoaded || _previewTarget is not { IsLoaded: true } target ||
            _previewButton is not { IsLoaded: true, IsEnabled: true, CommandParameter: DiscoverItemViewModel item } button ||
            !_realized.TryGetValue(target, out var row) || !ReferenceEquals(item, row.Item) ||
            _previewScroll is not { IsLoaded: true } scroll || PreviewLayer.ActualWidth < 270 || PreviewLayer.ActualHeight < 350)
            return false;

        int index = row.Repeater.GetElementIndex(target);
        if (index < 0 || row.Repeater.ItemsSourceView is not { } items || index >= items.Count) return false;
        var source = items.GetAt(index);
        var entry = source as DiscoverPreviewRow;
        if (!ReferenceEquals(entry?.Item ?? source, item)) return false;
        var artwork = button.Content switch
        {
            MusicCoverControl cover => cover,
            Grid grid => grid.Children[0] as MusicCoverControl,
            _ => null
        };
        if (artwork is not { ActualWidth: > 0, ActualHeight: > 0 } || artwork.Music != item.PreviewMusic) return false;
        var point = artwork.TransformToVisual(scroll).TransformPoint(default);
        if (point.Y + artwork.ActualHeight <= 0 || point.Y >= scroll.ViewportHeight ||
            point.X + artwork.ActualWidth <= 0 || point.X >= scroll.ViewportWidth) return false;

        entry ??= new DiscoverPreviewRow(item, (int)artwork.ActualWidth, ["queueNext", "openAlbum"]);
        var caption = string.Join(" · ", new[] { item.SourceName, item.DurationText, item.BadgeText }
            .Where(static part => !string.IsNullOrWhiteSpace(part)));
        SongPreview.SetCustomItem(item.PreviewMusic, caption, (DataTemplate)Resources["DiscoverPreviewActions"], entry);
        var origin = artwork.TransformToVisual(PreviewLayer).TransformPoint(default);
        var viewport = new Rect(0, 0, PreviewLayer.ActualWidth, PreviewLayer.ActualHeight);
        var title = target is StackPanel card ? card.Children[1] as TextBlock : null;
        var bounds = SongPreview.Prepare(viewport, artwork, target, title);
        Canvas.SetLeft(SongPreview, bounds.Left);
        Canvas.SetTop(SongPreview, bounds.Top);
        SongPreview.Visibility = Visibility.Visible;
        SongPreview.UpdateLayout();
        if (_previewTarget != target || !target.IsLoaded || button.CommandParameter != item ||
            SongPreview.ActualWidth <= 0 || SongPreview.ActualHeight > bounds.Height + 1) return false;

        double scale = XamlRoot.RasterizationScale;
        double Position(double value, double min, double max) =>
            Math.Round(Math.Clamp(value, min, Math.Max(min, max)) * scale) / scale;
        var destination = new Point(
            Position(origin.X + (artwork.ActualWidth - SongPreview.ActualWidth) / 2, bounds.Left, bounds.Right - SongPreview.ActualWidth),
            Position(origin.Y - 20, bounds.Top, bounds.Bottom - SongPreview.ActualHeight));
        Canvas.SetLeft(SongPreview, destination.X);
        Canvas.SetTop(SongPreview, destination.Y);
        var anchor = target is StackPanel ? target : button;
        anchor.Opacity = 0;
        anchor.IsHitTestVisible = false;
        SongPreview.Reveal(new Rect(origin, new Size(artwork.ActualWidth, artwork.ActualHeight)), destination);
        return true;
    }

    private void PreviewClosed(object? sender, EventArgs args) => DismissPreview();
    private void PreviewLayer_SizeChanged(object sender, SizeChangedEventArgs args) => DismissPreview();
    private void PreviewScrolled(object? sender, ScrollViewerViewChangedEventArgs args) => DismissPreview();
    private void PreviewShelfScrolled(ScrollView sender, object args) => DismissPreview();
    private void PreviewBringIntoView(UIElement sender, BringIntoViewRequestedEventArgs args) => args.Handled = true;

    private void PreviewWheel(object sender, PointerRoutedEventArgs args)
    {
        if (_previewScroll is not { } scroll) return;
        var wheel = args.GetCurrentPoint(SongPreview).Properties;
        DismissPreview();
        if (wheel.IsHorizontalMouseWheel || scroll.ScrollableHeight <= 0) return;
        // 覆盖层位于滚动容器外，转交触发关闭的第一格滚轮。
        double offset = scroll.VerticalOffset - wheel.MouseWheelDelta * .4;
        scroll.ChangeView(null, Math.Clamp(offset, 0, scroll.ScrollableHeight), null);
        args.Handled = true;
    }

    private void PreviewKey(object sender, KeyRoutedEventArgs args)
    {
        if (_previewTarget is null) return;
        if (args.Key == Windows.System.VirtualKey.Escape && SongPreview.Visibility == Visibility.Visible)
        {
            var button = _previewButton;
            DismissPreview();
            button?.Focus(FocusState.Keyboard);
            args.Handled = true;
        }
        else if (!InsidePreview(args.OriginalSource)) DismissPreview();
    }

    private bool InsidePreview(object? source)
    {
        for (var node = source as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
            if (node == SongPreview) return true;
        return false;
    }

    private void PreviewTapped(object sender, TappedRoutedEventArgs args) => PreviewGesture(args.OriginalSource, false);
    private void PreviewDoubleTapped(object sender, DoubleTappedRoutedEventArgs args) => PreviewGesture(args.OriginalSource, true);

    private void PreviewGesture(object source, bool twice)
    {
        for (var node = source as DependencyObject; node != null && node != SongPreview; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button) return;
            if (node is not MusicCoverControl) continue;
            if (!twice) SongPreview.Invoke();
            return;
        }
        if (twice) SongPreview.Invoke();
    }

    private void PreviewInvoked(object? sender, EventArgs args)
    {
        if (_previewButton is { IsEnabled: true, Command: { } command, CommandParameter: DiscoverItemViewModel item } &&
            command.CanExecute(item)) command.Execute(item);
    }

    private void DismissPreview()
    {
        _previewHit = null;
        if (_previewTarget is not { } target) return;
        _previewTarget = null;
        _previewTimer.Stop();
        if (_previewScroll != null)
        {
            _previewScroll.ViewChanged -= PreviewScrolled;
            _previewScroll.SizeChanged -= PreviewLayer_SizeChanged;
        }
        if (_previewShelf != null) _previewShelf.ViewChanged -= PreviewShelfScrolled;
        if (SongPreview.Visibility == Visibility.Visible)
        {
            var anchor = target is StackPanel ? target : _previewButton!;
            anchor.ClearValue(OpacityProperty);
            anchor.ClearValue(IsHitTestVisibleProperty);
            if (XamlRoot != null && InsidePreview(FocusManager.GetFocusedElement(XamlRoot)))
                _previewScroll?.Focus(FocusState.Programmatic);
            SongPreview.Hide();
        }
        _previewClosing = false;
        _previewButton = null;
        _previewScroll = null;
        _previewShelf = null;
    }
}
