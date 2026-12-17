using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using Windows.Foundation;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.Controls;

/// <summary>
/// 面向播放栏的三段式自适应布局面板：宽窗保持中间控制区视觉居中；
/// 宽度不足时按优先级渐进隐藏非核心按钮并通知外部将其收入溢出菜单，同时在极窄态切换为左宽右紧排布。
/// </summary>
public sealed partial class PlaybackBarPanel : Panel
{
    private enum LayoutMode
    {
        PreferredSymmetric,
        CompactSymmetric,
        ClampedAsymmetric
    }

    private const double RestoreHysteresis = 12d;
    private const double CompactModeThreshold = 580d;
    private const int MaxPriority = 3;

    private readonly Dictionary<UIElement, double> _naturalWidths = new();
    private readonly List<UIElement> _left = new(2);
    private readonly List<UIElement> _center = new(8);
    private readonly List<UIElement> _right = new(6);
    private PlaybackBarOverflow _activeOverflow;
    private int _activeHiddenLevel;
    private bool _isCompactLeft;
    private LayoutMode _layoutMode = LayoutMode.PreferredSymmetric;
    private double _arrangedCenterWidth;
    private double _arrangedRightWidth;
    private double _arrangedLeftFloor;

    public static readonly DependencyProperty SlotProperty = DependencyProperty.RegisterAttached(
        "Slot", typeof(PlaybackBarSlot), typeof(PlaybackBarPanel),
        new PropertyMetadata(PlaybackBarSlot.Left, OnLayoutPropertyChanged));

    public static readonly DependencyProperty OverflowItemProperty = DependencyProperty.RegisterAttached(
        "OverflowItem", typeof(PlaybackBarOverflow), typeof(PlaybackBarPanel),
        new PropertyMetadata(PlaybackBarOverflow.None, OnLayoutPropertyChanged));

    public static readonly DependencyProperty OverflowPriorityProperty = DependencyProperty.RegisterAttached(
        "OverflowPriority", typeof(int), typeof(PlaybackBarPanel),
        new PropertyMetadata(0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty MinLeftWidthProperty = DependencyProperty.Register(
        nameof(MinLeftWidth), typeof(double), typeof(PlaybackBarPanel),
        new PropertyMetadata(240d, OnLayoutPropertyChanged));

    public static readonly DependencyProperty GroupSpacingProperty = DependencyProperty.Register(
        nameof(GroupSpacing), typeof(double), typeof(PlaybackBarPanel),
        new PropertyMetadata(12d, OnLayoutPropertyChanged));

    public static readonly DependencyProperty AsymmetricThresholdProperty = DependencyProperty.Register(
        nameof(AsymmetricThreshold), typeof(double), typeof(PlaybackBarPanel),
        new PropertyMetadata(620d, OnLayoutPropertyChanged));

    public static readonly DependencyProperty CompactMinLeftWidthProperty = DependencyProperty.Register(
        nameof(CompactMinLeftWidth), typeof(double), typeof(PlaybackBarPanel),
        new PropertyMetadata(160d, OnLayoutPropertyChanged));

    public static PlaybackBarSlot GetSlot(DependencyObject obj) => (PlaybackBarSlot)obj.GetValue(SlotProperty);
    public static void SetSlot(DependencyObject obj, PlaybackBarSlot value) => obj.SetValue(SlotProperty, value);

    public static PlaybackBarOverflow GetOverflowItem(DependencyObject obj) => (PlaybackBarOverflow)obj.GetValue(OverflowItemProperty);
    public static void SetOverflowItem(DependencyObject obj, PlaybackBarOverflow value) => obj.SetValue(OverflowItemProperty, value);

    public static int GetOverflowPriority(DependencyObject obj) => (int)obj.GetValue(OverflowPriorityProperty);
    public static void SetOverflowPriority(DependencyObject obj, int value) => obj.SetValue(OverflowPriorityProperty, value);

    public double MinLeftWidth
    {
        get => (double)GetValue(MinLeftWidthProperty);
        set => SetValue(MinLeftWidthProperty, value);
    }

    public double GroupSpacing
    {
        get => (double)GetValue(GroupSpacingProperty);
        set => SetValue(GroupSpacingProperty, value);
    }

    public double AsymmetricThreshold
    {
        get => (double)GetValue(AsymmetricThresholdProperty);
        set => SetValue(AsymmetricThresholdProperty, value);
    }

    public double CompactMinLeftWidth
    {
        get => (double)GetValue(CompactMinLeftWidthProperty);
        set => SetValue(CompactMinLeftWidthProperty, value);
    }

    public PlaybackBarOverflow ActiveOverflow => _activeOverflow;
    public bool IsCompactLeft => _isCompactLeft;

    public event Action<PlaybackBarOverflow>? OverflowChanged;
    public event Action<bool>? CompactModeChanged;

    public PlaybackBarPanel()
    {
        UiLayoutDiagnostics.Track(this);
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PlaybackBarPanel panel)
        {
            panel.InvalidateMeasure();
        }
        else if (d is FrameworkElement element && element.Parent is PlaybackBarPanel parent)
        {
            parent.InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        UiLayoutDiagnostics.Measure(this, availableSize);
        PartitionChildren();

        double availableWidth = availableSize.Width;
        double availableHeight = availableSize.Height;
        bool finiteWidth = double.IsFinite(availableWidth) && availableWidth > 0;

        // 先为尚未缓存自然宽度的可见控件采样固有尺寸，后续隐藏期间沿用缓存而不读 ActualWidth。
        var naturalMeasureSize = new Size(double.PositiveInfinity, availableHeight);
        CacheNaturalWidths(_center, naturalMeasureSize);
        CacheNaturalWidths(_right, naturalMeasureSize);
        if (MinLeftWidth <= 0)
            CacheNaturalWidths(_left, naturalMeasureSize);

        int targetLevel = MaxPriority;
        var mode = LayoutMode.PreferredSymmetric;
        double gap = GroupSpacing;
        double leftFloor = MinLeftWidth > 0 ? MinLeftWidth : 0;

        if (finiteWidth)
        {
            bool allowPreferredSymmetric = _layoutMode == LayoutMode.PreferredSymmetric
                ? availableWidth >= AsymmetricThreshold
                : availableWidth >= AsymmetricThreshold + RestoreHysteresis;

            bool matched = false;
            if (allowPreferredSymmetric)
            {
                for (int level = 0; level <= MaxPriority; level++)
                {
                    double hysteresis = (level < _activeHiddenLevel || _layoutMode != LayoutMode.PreferredSymmetric) ? RestoreHysteresis : 0d;
                    double leftNeed = MinLeftWidth > 0 ? MinLeftWidth : SumWidth(_left, level);
                    double centerNeed = SumWidth(_center, level);
                    double rightNeed = SumWidth(_right, level);
                    double symmetricRequired = Math.Max(leftNeed, rightNeed) * 2 + centerNeed + gap * 2;
                    if (symmetricRequired + hysteresis <= availableWidth)
                    {
                        targetLevel = level;
                        mode = LayoutMode.PreferredSymmetric;
                        leftFloor = leftNeed;
                        matched = true;
                        break;
                    }
                }
            }

            if (!matched && MinLeftWidth > 0)
            {
                double compactLeft = Math.Min(MinLeftWidth, CompactMinLeftWidth);
                for (int level = 0; level <= MaxPriority; level++)
                {
                    double hysteresis = (level < _activeHiddenLevel || _layoutMode == LayoutMode.ClampedAsymmetric) ? RestoreHysteresis : 0d;
                    double centerNeed = SumWidth(_center, level);
                    double rightNeed = SumWidth(_right, level);
                    double symmetricRequired = Math.Max(compactLeft, rightNeed) * 2 + centerNeed + gap * 2;
                    if (symmetricRequired + hysteresis <= availableWidth)
                    {
                        targetLevel = level;
                        mode = LayoutMode.CompactSymmetric;
                        leftFloor = compactLeft;
                        matched = true;
                        break;
                    }
                }
            }

            if (!matched)
            {
                mode = LayoutMode.ClampedAsymmetric;
                double baseLeftFloor = MinLeftWidth > 0 ? Math.Min(MinLeftWidth, CompactMinLeftWidth) : 0;
                for (int level = 0; level <= MaxPriority; level++)
                {
                    double hysteresis = level < _activeHiddenLevel ? RestoreHysteresis : 0d;
                    double leftNeed = MinLeftWidth > 0 ? baseLeftFloor : SumWidth(_left, level);
                    double centerNeed = SumWidth(_center, level);
                    double rightNeed = SumWidth(_right, level);
                    double asymmetricRequired = leftNeed + centerNeed + rightNeed + gap * 2;
                    if (asymmetricRequired + hysteresis <= availableWidth || level == MaxPriority)
                    {
                        targetLevel = level;
                        leftFloor = leftNeed;
                        break;
                    }
                }
            }
        }
        else
        {
            targetLevel = 0;
        }

        _activeHiddenLevel = targetLevel;
        _layoutMode = mode;

        var newOverflow = PlaybackBarOverflow.None;
        UpdateSlotVisibility(_left, targetLevel, ref newOverflow);
        UpdateSlotVisibility(_center, targetLevel, ref newOverflow);
        UpdateSlotVisibility(_right, targetLevel, ref newOverflow);

        if (newOverflow != _activeOverflow)
        {
            _activeOverflow = newOverflow;
            OverflowChanged?.Invoke(newOverflow);
        }

        if (finiteWidth)
        {
            bool nextCompact = _isCompactLeft
                ? availableWidth < CompactModeThreshold + RestoreHysteresis
                : availableWidth < CompactModeThreshold;
            if (nextCompact != _isCompactLeft)
            {
                _isCompactLeft = nextCompact;
                CompactModeChanged?.Invoke(nextCompact);
            }
        }

        double maxHeight = 0;
        double centerWidth = MeasureVisibleGroup(_center, availableHeight, ref maxHeight);
        double rightWidth = MeasureVisibleGroup(_right, availableHeight, ref maxHeight);

        bool asymmetric = mode == LayoutMode.ClampedAsymmetric;
        double leftBudget;
        if (!finiteWidth)
        {
            leftBudget = double.PositiveInfinity;
        }
        else
        {
            double centerStart = ComputeCenterStart(availableWidth, centerWidth, rightWidth, leftFloor, gap, asymmetric);
            leftBudget = Math.Max(0, centerStart - gap);
        }

        double leftWidth = 0;
        foreach (var child in _left)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Size(leftBudget, availableHeight));
            leftWidth += child.DesiredSize.Width;
            maxHeight = Math.Max(maxHeight, child.DesiredSize.Height);
        }

        _arrangedCenterWidth = centerWidth;
        _arrangedRightWidth = rightWidth;
        _arrangedLeftFloor = leftFloor;
        if (finiteWidth)
            return new Size(availableWidth, maxHeight);

        double totalWidth = leftWidth + centerWidth + rightWidth + gap * 2;
        return new Size(totalWidth, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        UiLayoutDiagnostics.Arrange(this, finalSize);
        double height = finalSize.Height;
        double gap = GroupSpacing;

        double centerWidth = _arrangedCenterWidth;
        double rightWidth = _arrangedRightWidth;
        double centerStart = ComputeCenterStart(
            finalSize.Width,
            centerWidth,
            rightWidth,
            _arrangedLeftFloor,
            gap,
            _layoutMode == LayoutMode.ClampedAsymmetric);
        double leftMaxWidth = Math.Max(0, centerStart - gap);

        double leftX = 0;
        foreach (var child in _left)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Arrange(default);
                continue;
            }
            double w = Math.Min(Math.Max(0, leftMaxWidth - leftX), child.DesiredSize.Width);
            double h = child.DesiredSize.Height;
            child.Arrange(new Rect(leftX, (height - h) * 0.5, w, h));
            leftX += w;
        }

        double centerX = Math.Max(leftX + (leftX > 0 ? gap : 0), centerStart);
        foreach (var child in _center)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Arrange(default);
                continue;
            }
            double w = child.DesiredSize.Width;
            double h = child.DesiredSize.Height;
            child.Arrange(new Rect(centerX, (height - h) * 0.5, w, h));
            centerX += w;
        }

        double rightX = Math.Max(centerX + (centerWidth > 0 ? gap : 0), finalSize.Width - rightWidth);
        foreach (var child in _right)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Arrange(default);
                continue;
            }
            double w = child.DesiredSize.Width;
            double h = child.DesiredSize.Height;
            child.Arrange(new Rect(rightX, (height - h) * 0.5, w, h));
            rightX += w;
        }

        return finalSize;
    }

    private void PartitionChildren()
    {
        _left.Clear();
        _center.Clear();
        _right.Clear();
        foreach (var child in Children)
        {
            switch (GetSlot(child))
            {
                case PlaybackBarSlot.Center:
                    _center.Add(child);
                    break;
                case PlaybackBarSlot.Right:
                    _right.Add(child);
                    break;
                default:
                    _left.Add(child);
                    break;
            }
        }
    }

    private void CacheNaturalWidths(List<UIElement> group, Size measureSize)
    {
        foreach (var child in group)
        {
            if (child.Visibility == Visibility.Visible)
            {
                child.Measure(measureSize);
                _naturalWidths[child] = child.DesiredSize.Width;
            }
            else if (!_naturalWidths.ContainsKey(child))
            {
                _naturalWidths[child] = 0;
            }
        }
    }

    private double SumWidth(List<UIElement> group, int hiddenLevel)
    {
        double sum = 0;
        foreach (var child in group)
        {
            int priority = GetOverflowPriority(child);
            if (priority > 0 && priority <= hiddenLevel) continue;
            if (_naturalWidths.TryGetValue(child, out double w)) sum += w;
        }
        return sum;
    }

    private static void UpdateSlotVisibility(List<UIElement> group, int hiddenLevel, ref PlaybackBarOverflow mask)
    {
        foreach (var child in group)
        {
            int priority = GetOverflowPriority(child);
            if (priority <= 0) continue;
            bool hide = priority <= hiddenLevel;
            var targetVis = hide ? Visibility.Collapsed : Visibility.Visible;
            if (child.Visibility != targetVis)
                child.Visibility = targetVis;
            if (hide)
            {
                var item = GetOverflowItem(child);
                if (item != PlaybackBarOverflow.None) mask |= item;
            }
        }
    }

    private static double ComputeCenterStart(
        double totalWidth,
        double centerWidth,
        double rightWidth,
        double leftFloor,
        double gap,
        bool asymmetric)
    {
        double ideal = Math.Max(0, (totalWidth - centerWidth) * 0.5);
        if (!asymmetric) return ideal;
        double maxStart = Math.Max(0, totalWidth - rightWidth - gap - centerWidth);
        double minStart = Math.Min(maxStart, leftFloor + gap);
        return Math.Clamp(ideal, minStart, maxStart);
    }

    private static double MeasureVisibleGroup(List<UIElement> group, double availableHeight, ref double maxHeight)
    {
        double sum = 0;
        var size = new Size(double.PositiveInfinity, availableHeight);
        foreach (var child in group)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(size);
            sum += child.DesiredSize.Width;
            maxHeight = Math.Max(maxHeight, child.DesiredSize.Height);
        }
        return sum;
    }
}
