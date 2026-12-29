#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;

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

    private double? _target;

    public DiscoverShelf() => InitializeComponent();

    internal void Reset()
    {
        _target = null;
        ShelfScroll.ChangeView(0, null, null, true);
    }

    private void ScrollSizeChanged(object sender, SizeChangedEventArgs args) => UpdateButtons();

    private void ScrollChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (!args.IsIntermediate) _target = null;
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
        double count = Math.Max(1, Math.Floor((ShelfScroll.ViewportWidth + layout.Spacing) / stride));
        double start = _target ?? ShelfScroll.HorizontalOffset;
        double offset = Math.Clamp(start + direction * count * stride, 0, ShelfScroll.ScrollableWidth);
        _target = offset;
        if (!ShelfScroll.ChangeView(offset, null, null)) _target = null;
    }
}
