using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using Windows.Foundation;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>歌曲列表行内各元素的语义列槽位。</summary>
public enum MusicRowColumnKind
{
    Cover,
    Favorite,
    Title,
    Author,
    Album,
    TrackNumber,
    Badges,
    Duration,
    AddToQueue,
    OpenSource
}

/// <summary>
/// 歌曲列表行专用单遍线性面板：跳过已折叠节点并为可伸缩列（标题/歌手/专辑）
/// 根据当前 ColumnTier 分配星形权重，避免常规 Grid 在虚拟化滚动时的多列定义与星形求解开销。
/// </summary>
public sealed partial class MusicRowPanel : Panel
{
    public static readonly DependencyProperty ColumnKindProperty = DependencyProperty.RegisterAttached(
        "ColumnKind",
        typeof(MusicRowColumnKind),
        typeof(MusicRowPanel),
        new PropertyMetadata(MusicRowColumnKind.Cover, OnColumnPropertyChanged));

    public static readonly DependencyProperty ColumnTierProperty = DependencyProperty.Register(
        nameof(ColumnTier),
        typeof(TrackListColumnTier),
        typeof(MusicRowPanel),
        new PropertyMetadata(TrackListColumnTier.Full, OnPanelPropertyChanged));

    public static MusicRowColumnKind GetColumnKind(DependencyObject obj) => (MusicRowColumnKind)obj.GetValue(ColumnKindProperty);
    public static void SetColumnKind(DependencyObject obj, MusicRowColumnKind value) => obj.SetValue(ColumnKindProperty, value);

    public TrackListColumnTier ColumnTier
    {
        get => (TrackListColumnTier)GetValue(ColumnTierProperty);
        set => SetValue(ColumnTierProperty, value);
    }

    private UIElement? _titleChild;
    private UIElement? _authorChild;
    private UIElement? _albumChild;
    private double _titleWidth;
    private double _authorWidth;
    private double _albumWidth;

    private static void OnColumnPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element && element.Parent is MusicRowPanel panel)
            panel.InvalidateMeasure();
    }

    private static void OnPanelPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MusicRowPanel panel)
            panel.InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _titleChild = null;
        _authorChild = null;
        _albumChild = null;
        _titleWidth = 0;
        _authorWidth = 0;
        _albumWidth = 0;

        double availableWidth = availableSize.Width;
        double availableHeight = availableSize.Height;
        bool finiteWidth = double.IsFinite(availableWidth);

        double fixedWidth = 0;
        double maxHeight = 0;
        var autoSize = new Size(double.PositiveInfinity, availableHeight);

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
                continue;

            var kind = GetColumnKind(child);
            switch (kind)
            {
                case MusicRowColumnKind.Title:
                    _titleChild = child;
                    break;
                case MusicRowColumnKind.Author:
                    _authorChild = child;
                    break;
                case MusicRowColumnKind.Album:
                    _albumChild = child;
                    break;
                default:
                    child.Measure(autoSize);
                    fixedWidth += child.DesiredSize.Width;
                    maxHeight = Math.Max(maxHeight, child.DesiredSize.Height);
                    break;
            }
        }

        double titleWeight = GetColumnWeight(MusicRowColumnKind.Title, ColumnTier);
        double authorWeight = _authorChild is not null ? GetColumnWeight(MusicRowColumnKind.Author, ColumnTier) : 0;
        double albumWeight = _albumChild is not null ? GetColumnWeight(MusicRowColumnKind.Album, ColumnTier) : 0;
        if (_titleChild is null)
            titleWeight = 0;

        double totalWeight = titleWeight + authorWeight + albumWeight;

        if (!finiteWidth)
        {
            _titleWidth = MeasureStarChild(_titleChild, double.PositiveInfinity, availableHeight, ref maxHeight);
            _authorWidth = MeasureStarChild(_authorChild, double.PositiveInfinity, availableHeight, ref maxHeight);
            _albumWidth = MeasureStarChild(_albumChild, double.PositiveInfinity, availableHeight, ref maxHeight);
            return new Size(fixedWidth + _titleWidth + _authorWidth + _albumWidth, maxHeight);
        }

        double remaining = Math.Max(0, availableWidth - fixedWidth);
        if (totalWeight > 0)
        {
            _titleWidth = titleWeight > 0 ? remaining * (titleWeight / totalWeight) : 0;
            _authorWidth = authorWeight > 0 ? remaining * (authorWeight / totalWeight) : 0;
            _albumWidth = albumWeight > 0 ? Math.Max(0, remaining - _titleWidth - _authorWidth) : 0;
        }

        MeasureStarChild(_titleChild, _titleWidth, availableHeight, ref maxHeight);
        MeasureStarChild(_authorChild, _authorWidth, availableHeight, ref maxHeight);
        MeasureStarChild(_albumChild, _albumWidth, availableHeight, ref maxHeight);

        return new Size(availableWidth, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        double height = finalSize.Height;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Arrange(default);
                continue;
            }

            double width = ReferenceEquals(child, _titleChild) ? _titleWidth
                : ReferenceEquals(child, _authorChild) ? _authorWidth
                : ReferenceEquals(child, _albumChild) ? _albumWidth
                : child.DesiredSize.Width;

            width = Math.Max(0, Math.Min(width, Math.Max(0, finalSize.Width - x)));
            child.Arrange(new Rect(x, 0, width, height));
            x += width;
        }

        return finalSize;
    }

    private static double MeasureStarChild(
        UIElement? child,
        double width,
        double availableHeight,
        ref double maxHeight)
    {
        if (child is null)
            return 0;

        child.Measure(new Size(width, availableHeight));
        maxHeight = Math.Max(maxHeight, child.DesiredSize.Height);
        return child.DesiredSize.Width;
    }

    private static double GetColumnWeight(MusicRowColumnKind kind, TrackListColumnTier tier) => (kind, tier) switch
    {
        (MusicRowColumnKind.Title, TrackListColumnTier.Full) => 3.0,
        (MusicRowColumnKind.Author, TrackListColumnTier.Full) => 1.5,
        (MusicRowColumnKind.Album, TrackListColumnTier.Full) => 3.0,
        (MusicRowColumnKind.Title, TrackListColumnTier.Medium) => 5.0,
        (MusicRowColumnKind.Author, TrackListColumnTier.Medium) => 3.0,
        (MusicRowColumnKind.Title, TrackListColumnTier.Compact) => 5.0,
        (MusicRowColumnKind.Author, TrackListColumnTier.Compact) => 3.0,
        (MusicRowColumnKind.Title, TrackListColumnTier.Narrow) => 1.0,
        _ => 0.0
    };
}
