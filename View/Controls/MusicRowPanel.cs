using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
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

    // Rebuilt on every measure, including same-count replacements and x:Load changes.
    private readonly List<UIElement> _measuredChildren = new(10);
    private UIElement? _titleChild;
    private UIElement? _authorChild;
    private UIElement? _albumChild;
    private double _fixedWidth;
    private double _titleWeight;
    private double _authorWeight;
    private double _albumWeight;
    private double _titleWidth;
    private double _authorWidth;
    private double _albumWidth;

    public MusicRowPanel()
    {
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (IsLoaded) return;
        ResetChildren();
        InvalidateMeasure();
    }

    private void ResetChildren()
    {
        _measuredChildren.Clear();
        _titleChild = null;
        _authorChild = null;
        _albumChild = null;
    }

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

    partial void CountMeasure();
    partial void CountArrange();

    protected override Size MeasureOverride(Size availableSize)
    {
        CountMeasure();
        ResetChildren();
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
            _measuredChildren.Add(child);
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
                    var desired = child.DesiredSize;
                    fixedWidth += desired.Width;
                    maxHeight = Math.Max(maxHeight, desired.Height);
                    break;
            }
        }

        var tier = ColumnTier;
        double titleWeight = GetColumnWeight(MusicRowColumnKind.Title, tier);
        double authorWeight = _authorChild is not null ? GetColumnWeight(MusicRowColumnKind.Author, tier) : 0;
        double albumWeight = _albumChild is not null ? GetColumnWeight(MusicRowColumnKind.Album, tier) : 0;
        if (_titleChild is null)
            titleWeight = 0;

        _fixedWidth = fixedWidth;
        _titleWeight = titleWeight;
        _authorWeight = authorWeight;
        _albumWeight = albumWeight;

        if (!finiteWidth)
        {
            _titleWidth = MeasureStarChild(_titleChild, double.PositiveInfinity, availableHeight, ref maxHeight);
            _authorWidth = MeasureStarChild(_authorChild, double.PositiveInfinity, availableHeight, ref maxHeight);
            _albumWidth = MeasureStarChild(_albumChild, double.PositiveInfinity, availableHeight, ref maxHeight);
            return new Size(fixedWidth + _titleWidth + _authorWidth + _albumWidth, maxHeight);
        }

        ComputeStarWidths(Math.Max(0, availableWidth - fixedWidth), out _titleWidth, out _authorWidth, out _albumWidth);

        MeasureStarChild(_titleChild, _titleWidth, availableHeight, ref maxHeight);
        MeasureStarChild(_authorChild, _authorWidth, availableHeight, ref maxHeight);
        MeasureStarChild(_albumChild, _albumWidth, availableHeight, ref maxHeight);

        return new Size(availableWidth, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        CountArrange();
        double titleWidth = _titleWidth;
        double authorWidth = _authorWidth;
        double albumWidth = _albumWidth;
        if (double.IsFinite(finalSize.Width))
            ComputeStarWidths(Math.Max(0, finalSize.Width - _fixedWidth), out titleWidth, out authorWidth, out albumWidth);

        double x = 0;
        double height = finalSize.Height;

        foreach (var child in _measuredChildren)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Arrange(default);
                continue;
            }

            double width = ReferenceEquals(child, _titleChild) ? titleWidth
                : ReferenceEquals(child, _authorChild) ? authorWidth
                : ReferenceEquals(child, _albumChild) ? albumWidth
                : child.DesiredSize.Width;

            width = Math.Max(0, Math.Min(width, Math.Max(0, finalSize.Width - x)));
            child.Arrange(new Rect(x, 0, width, height));
            x += width;
        }

        return finalSize;
    }

    private void ComputeStarWidths(double remaining, out double titleWidth, out double authorWidth, out double albumWidth)
    {
        double totalWeight = _titleWeight + _authorWeight + _albumWeight;
        if (totalWeight <= 0)
        {
            titleWidth = 0;
            authorWidth = 0;
            albumWidth = 0;
            return;
        }

        titleWidth = _titleWeight > 0 ? remaining * (_titleWeight / totalWeight) : 0;
        authorWidth = _authorWeight > 0 ? remaining * (_authorWeight / totalWeight) : 0;
        albumWidth = _albumWeight > 0 ? Math.Max(0, remaining - titleWidth - authorWidth) : 0;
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
        var desired = child.DesiredSize;
        maxHeight = Math.Max(maxHeight, desired.Height);
        return desired.Width;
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
