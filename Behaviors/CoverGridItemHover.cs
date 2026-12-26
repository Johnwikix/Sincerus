using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace WinUIMusicPlayer.Behaviors;

/// <summary>跟踪封面网格中当前的悬停容器。模板回收由 GridView 管理。</summary>
public static class CoverGridItemHover
{
    private static readonly ConditionalWeakTable<GridView, Tracker> Trackers = new();
    private static readonly PointerEventHandler PointerEntered = OnPointerEntered;
    private static readonly PointerEventHandler PointerLeft = OnPointerLeft;
    private static readonly PointerEventHandler PointerCaptureLost = OnPointerCaptureLost;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(CoverGridItemHover), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    internal static Tracker For(GridView grid) => Trackers.GetValue(grid, static grid => new(grid));

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        bool enabled = (bool)args.NewValue;
        if (element is GridView grid)
        {
            if (enabled)
            {
                grid.Loaded += OnGridLoaded;
                grid.ContainerContentChanging += OnContainerContentChanging;
                if (grid.IsLoaded) For(grid).Load();
                grid.Unloaded += OnGridUnloaded;
            }
            else
            {
                grid.Loaded -= OnGridLoaded;
                grid.ContainerContentChanging -= OnContainerContentChanging;
                grid.Unloaded -= OnGridUnloaded;
                if (Trackers.TryGetValue(grid, out var tracker)) tracker.Unload();
            }
        }
        else if (element is GridViewItem item)
        {
            if (enabled)
            {
                item.AddHandler(UIElement.PointerEnteredEvent, PointerEntered, true);
                item.AddHandler(UIElement.PointerExitedEvent, PointerLeft, true);
                item.AddHandler(UIElement.PointerCanceledEvent, PointerLeft, true);
                item.AddHandler(UIElement.PointerCaptureLostEvent, PointerCaptureLost, true);
            }
            else
            {
                item.RemoveHandler(UIElement.PointerEnteredEvent, PointerEntered);
                item.RemoveHandler(UIElement.PointerExitedEvent, PointerLeft);
                item.RemoveHandler(UIElement.PointerCanceledEvent, PointerLeft);
                item.RemoveHandler(UIElement.PointerCaptureLostEvent, PointerCaptureLost);
                FindTracker(item)?.Leave(item);
            }
        }
    }

    private static void OnPointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch && sender is GridViewItem { IsLoaded: true } item)
            FindTracker(item)?.Enter(item);
    }

    private static void OnPointerLeft(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch && sender is GridViewItem item)
            FindTracker(item)?.Leave(item);
    }

    private static void OnPointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch || sender is not GridViewItem item) return;

        var point = args.GetCurrentPoint(item).Position;
        if (point.X < 0 || point.Y < 0 || point.X >= item.ActualWidth || point.Y >= item.ActualHeight)
            FindTracker(item)?.Leave(item);
    }

    private static Tracker? FindTracker(GridViewItem item)
        => ItemsControl.ItemsControlFromItemContainer(item) is GridView grid && GetIsEnabled(grid) ? For(grid) : null;

    private static void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (sender is not GridView grid || !Trackers.TryGetValue(grid, out var tracker)) return;
        if (args.InRecycleQueue && args.ItemContainer is GridViewItem item)
            tracker.Recycle(item);
        else if (tracker.AwaitingItems) tracker.QueueEntrance();
    }

    private static void OnGridLoaded(object sender, RoutedEventArgs args) => For((GridView)sender).Load();

    private static void OnGridUnloaded(object sender, RoutedEventArgs args)
    {
        var grid = (GridView)sender;
        if (!Trackers.TryGetValue(grid, out var tracker)) return;

        // 快速重新挂入时，旧 Unloaded 可能晚于新 Loaded。
        if (!grid.IsLoaded) tracker.Unload();
        else grid.DispatcherQueue.TryEnqueue(tracker.CheckUnloaded);
    }

    internal sealed class Tracker(GridView grid)
    {
        internal CoverGridMotion Motion { get; } = new();
        internal bool AwaitingItems { get; private set; }
        private bool _queued;
        private bool _loaded;
        private GridViewItem? _container;
        internal Grid? Card { get; private set; }
        internal event Action<Grid>? HoverChanged;
        internal event Action<Grid>? CardRecycled;

        internal void Load()
        {
            if (_loaded) return;
            _loaded = true;
            AwaitingItems = !Motion.TryEnter(grid);
            if (AwaitingItems && grid.Items.Count > 0) QueueEntrance();
        }

        // 分组可能晚于 Loaded 才发布。仅在首次容器就绪后等待一次布局，空库不驻留帧回调。
        internal void QueueEntrance()
        {
            if (_queued) return;
            _queued = true;
            grid.LayoutUpdated += OnFirstLayout;
        }

        private void OnFirstLayout(object? sender, object args)
        {
            grid.LayoutUpdated -= OnFirstLayout;
            _queued = false;
            if (_loaded && grid.IsLoaded) AwaitingItems = !Motion.TryEnter(grid);
        }

        internal void CheckUnloaded()
        {
            if (!grid.IsLoaded) Unload();
        }

        internal void Unload()
        {
            _loaded = false;
            AwaitingItems = false;
            if (_queued) grid.LayoutUpdated -= OnFirstLayout;
            _queued = false;
            Reset();
            Motion.Unload();
        }

        internal void Enter(GridViewItem container)
        {
            if (container.ContentTemplateRoot is not Grid card || ReferenceEquals(card, Card)) return;

            Reset();
            Motion.FinishEntrance(card);
            _container = container;
            Card = card;
            SetHover(card, true);
        }

        internal void Leave(GridViewItem container)
        {
            if (ReferenceEquals(container, _container)) Reset();
        }

        internal void Recycle(GridViewItem container)
        {
            Leave(container);
            if (container.ContentTemplateRoot is not Grid card) return;
            Motion.FinishEntrance(card);
            CardRecycled?.Invoke(card);
        }

        internal void Reset()
        {
            var card = Card;
            _container = null;
            Card = null;
            if (card is not null) SetHover(card, false);
        }

        private void SetHover(Grid card, bool isHovered)
        {
            if (card.FindName("CoverGridHoverBackground") is Border background)
                background.Opacity = isHovered ? 1 : 0;
            HoverChanged?.Invoke(card);
        }
    }
}
