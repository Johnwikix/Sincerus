using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using Windows.Foundation;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>
/// 多列等宽自适应网格面板：按可用宽度与 MinItemWidth 计算列数，
/// 同行卡片等高对齐、不同行按各自内容紧凑自适应高度，适用于窄窗与多语言重排。
/// </summary>
public sealed partial class AutoHeightUniformPanel : Panel
{
    public static readonly DependencyProperty MinItemWidthProperty = DependencyProperty.Register(
        nameof(MinItemWidth),
        typeof(double),
        typeof(AutoHeightUniformPanel),
        new PropertyMetadata(180d, OnLayoutChanged));

    public static readonly DependencyProperty MaxColumnsProperty = DependencyProperty.Register(
        nameof(MaxColumns),
        typeof(int),
        typeof(AutoHeightUniformPanel),
        new PropertyMetadata(4, OnLayoutChanged));

    public static readonly DependencyProperty ColumnSpacingProperty = DependencyProperty.Register(
        nameof(ColumnSpacing),
        typeof(double),
        typeof(AutoHeightUniformPanel),
        new PropertyMetadata(12d, OnLayoutChanged));

    public static readonly DependencyProperty RowSpacingProperty = DependencyProperty.Register(
        nameof(RowSpacing),
        typeof(double),
        typeof(AutoHeightUniformPanel),
        new PropertyMetadata(12d, OnLayoutChanged));

    public double MinItemWidth
    {
        get => (double)GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    public int MaxColumns
    {
        get => (int)GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    public double ColumnSpacing
    {
        get => (double)GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => (double)GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    private readonly List<double> _rowHeights = new();
    private int _columns = 1;

    private static void OnLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AutoHeightUniformPanel panel)
            panel.InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _rowHeights.Clear();

        int visibleCount = 0;
        foreach (var child in Children)
        {
            if (child.Visibility != Visibility.Collapsed)
                visibleCount++;
        }

        if (visibleCount == 0)
        {
            _columns = 1;
            return new Size(0, 0);
        }

        double minWidth = Math.Max(1d, MinItemWidth);
        double colGap = Math.Max(0d, ColumnSpacing);
        double rowGap = Math.Max(0d, RowSpacing);
        int maxCols = Math.Max(1, MaxColumns);

        bool finiteWidth = double.IsFinite(availableSize.Width) && availableSize.Width > 0;
        int cols = finiteWidth
            ? (int)Math.Floor((availableSize.Width + colGap) / (minWidth + colGap))
            : maxCols;
        cols = Math.Clamp(cols, 1, Math.Min(maxCols, visibleCount));
        _columns = cols;

        double itemWidth = finiteWidth
            ? Math.Max(0d, (availableSize.Width - colGap * (cols - 1)) / cols)
            : minWidth;

        var childConstraint = new Size(itemWidth, double.PositiveInfinity);
        int rowCount = (visibleCount + cols - 1) / cols;
        for (int r = 0; r < rowCount; r++)
            _rowHeights.Add(0d);

        int visibleIndex = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
                continue;

            child.Measure(childConstraint);
            int row = visibleIndex / cols;
            if (child.DesiredSize.Height > _rowHeights[row])
                _rowHeights[row] = child.DesiredSize.Height;
            visibleIndex++;
        }

        double totalHeight = rowGap * Math.Max(0, rowCount - 1);
        foreach (double h in _rowHeights)
            totalHeight += h;

        double totalWidth = finiteWidth
            ? availableSize.Width
            : itemWidth * cols + colGap * (cols - 1);

        return new Size(totalWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int cols = Math.Max(1, _columns);
        double colGap = Math.Max(0d, ColumnSpacing);
        double rowGap = Math.Max(0d, RowSpacing);
        double itemWidth = Math.Max(0d, (finalSize.Width - colGap * (cols - 1)) / cols);

        int visibleIndex = 0;
        double y = 0;
        int currentRow = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Arrange(default);
                continue;
            }

            int row = visibleIndex / cols;
            int col = visibleIndex % cols;
            while (currentRow < row)
            {
                y += (currentRow < _rowHeights.Count ? _rowHeights[currentRow] : 0d) + rowGap;
                currentRow++;
            }

            double rowHeight = row < _rowHeights.Count ? _rowHeights[row] : child.DesiredSize.Height;
            double x = col * (itemWidth + colGap);
            child.Arrange(new Rect(x, y, itemWidth, rowHeight));
            visibleIndex++;
        }

        return finalSize;
    }
}
