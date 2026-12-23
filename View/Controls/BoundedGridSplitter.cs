using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>
/// 在 <see cref="GridSplitter"/> 基础上通过显式依赖属性限制相邻星形列的最小宽度，
/// 避免在 <see cref="ColumnDefinition"/> 上设置 <c>MinWidth</c> 触发 WinUI 3 Grid 布局溢出。
/// </summary>
public sealed partial class BoundedGridSplitter : GridSplitter
{
    public static readonly DependencyProperty MinPreviousWidthProperty = DependencyProperty.Register(
        nameof(MinPreviousWidth),
        typeof(double),
        typeof(BoundedGridSplitter),
        new PropertyMetadata(0d));

    public static readonly DependencyProperty MinNextWidthProperty = DependencyProperty.Register(
        nameof(MinNextWidth),
        typeof(double),
        typeof(BoundedGridSplitter),
        new PropertyMetadata(0d));

    public double MinPreviousWidth
    {
        get => (double)GetValue(MinPreviousWidthProperty);
        set => SetValue(MinPreviousWidthProperty, value);
    }

    public double MinNextWidth
    {
        get => (double)GetValue(MinNextWidthProperty);
        set => SetValue(MinNextWidthProperty, value);
    }

    public event EventHandler? ColumnsResized;

    private double _startPreviousWidth;
    private double _startNextWidth;
    private bool _hasDragBaseline;

    protected override void OnDragStarting()
    {
        base.OnDragStarting();
        _hasDragBaseline = false;
        if (Parent is not Grid grid)
            return;

        int column = Grid.GetColumn(this);
        if (column > 0 && column + 1 < grid.ColumnDefinitions.Count)
        {
            _startPreviousWidth = grid.ColumnDefinitions[column - 1].ActualWidth;
            _startNextWidth = grid.ColumnDefinitions[column + 1].ActualWidth;
            _hasDragBaseline = true;
        }
    }

    protected override bool OnDragHorizontal(double horizontalChange)
    {
        if (_hasDragBaseline)
        {
            double minPrevious = double.IsFinite(MinPreviousWidth) ? Math.Max(0d, MinPreviousWidth) : 0d;
            double minNext = double.IsFinite(MinNextWidth) ? Math.Max(0d, MinNextWidth) : 0d;
            double nextPrevious = _startPreviousWidth + horizontalChange;
            double nextNext = _startNextWidth - horizontalChange;
            if (nextPrevious < minPrevious || nextNext < minNext)
                return false;
        }

        bool resized = base.OnDragHorizontal(horizontalChange);
        if (resized)
            ColumnsResized?.Invoke(this, EventArgs.Empty);
        return resized;
    }
}
