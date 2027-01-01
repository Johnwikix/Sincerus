#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Diagnostics;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>默认分区和插件横排共享翻页交互。保留内层列表及其滚动位置，供返回时定位。</summary>
public sealed partial class DiscoverShelf : UserControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(UIElement), typeof(DiscoverShelf), new PropertyMetadata(null));
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(
        nameof(Rows), typeof(ItemsRepeater), typeof(DiscoverShelf), new PropertyMetadata(null));

    public UIElement? Header { get => (UIElement?)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public ItemsRepeater? Rows { get => (ItemsRepeater?)GetValue(RowsProperty); set => SetValue(RowsProperty, value); }
    public double CardWidth { get; set; } = 160;

    internal double HorizontalOffset => ShelfScroll.HorizontalOffset;

    private double? _pageTarget;
    private DiscoverFrame? _frame;
    private (int Source, string Id) _section;
    private double _pendingOffset;
    private long _restoreStarted;

    public DiscoverShelf()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            _pageTarget = null;
            StopRestore();
        };
        Loaded += (_, _) => BeginRestore();
    }

    internal void BindSection(DiscoverFrame? frame, DiscoverSectionViewModel? section)
    {
        StopRestore();
        _frame = null;
        RestoreOffset(0);
        if (frame?.Route != DiscoverRoute.Home || section == null) return;
        _frame = frame;
        _section = (section.Source.Id, section.Id);
        if (IsLoaded) BeginRestore();
    }

    private void BeginRestore()
    {
        StopRestore();
        _pendingOffset = _frame?.ShelfOffset(_section.Source, _section.Id) ?? 0;
        if (_pendingOffset <= 0) return;
        _restoreStarted = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += RestoreAfterMeasure;
    }

    internal bool Restoring => _pendingOffset > 0;

    private void RestoreAfterMeasure(object? sender, object args)
    {
        if (!IsLoaded || FinishRestore(_pendingOffset) ||
            Stopwatch.GetElapsedTime(_restoreStarted) >= TimeSpan.FromMilliseconds(500))
            StopRestore();
    }

    private void StopRestore()
    {
        if (!Restoring) return;
        CompositionTarget.Rendering -= RestoreAfterMeasure;
        _pendingOffset = 0;
    }

    // ChangeView uses the measured extent immediately. A new ScrollView's composition
    // tracker could still clamp ScrollTo to the bounds of a previous (or empty) shelf.
    internal void RestoreOffset(double offset)
    {
        _pageTarget = null;
        ShelfScroll.ChangeView(offset, null, null, true);
    }

    internal bool FinishRestore(double offset)
    {
        if (offset > 0 && ShelfScroll.ScrollableWidth <= 0) return false;
        double target = Math.Clamp(offset, 0, ShelfScroll.ScrollableWidth);
        if (Math.Abs(HorizontalOffset - target) <= 1) return true;
        RestoreOffset(target);
        return false;
    }

    private void ScrollSizeChanged(object sender, SizeChangedEventArgs args) => UpdateButtons();

    private void ScrollChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (!args.IsIntermediate)
        {
            _pageTarget = null;
            if (IsLoaded && !Restoring && ShelfScroll.ScrollableWidth > 0)
                _frame?.RememberShelf(_section.Source, _section.Id, HorizontalOffset);
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        double max = ShelfScroll.ScrollableWidth;
        Pager.Visibility = max > .5 ? Visibility.Visible : Visibility.Collapsed;
        PreviousButton.IsEnabled = ShelfScroll.HorizontalOffset > .5;
        NextButton.IsEnabled = ShelfScroll.HorizontalOffset < max - .5;
    }

    private void Previous_Click(object sender, RoutedEventArgs args) => Move(-1);
    private void Next_Click(object sender, RoutedEventArgs args) => Move(1);

    private void Move(int direction)
    {
        if (Rows?.Layout is not StackLayout layout || ShelfScroll.ScrollableWidth <= .5) return;
        double stride = CardWidth + layout.Spacing;
        double count = Math.Max(1, Math.Floor((ActualWidth + layout.Spacing) / stride));
        double start = _pageTarget ?? ShelfScroll.HorizontalOffset;
        double target = Math.Clamp(start + direction * count * stride, 0, ShelfScroll.ScrollableWidth);
        _pageTarget = target;
        if (!ShelfScroll.ChangeView(target, null, null, false)) _pageTarget = null;
    }
}
