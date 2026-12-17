using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>歌曲列表行在不同列表宽度下的自适应列档位。</summary>
public enum TrackListColumnTier
{
    Full,
    Medium,
    Compact,
    Narrow
}

/// <summary>由列表行模板控件实现，以零 INPC 广播的方式接收当前可视列档位。</summary>
public interface IAdaptiveTrackRow
{
    TrackListColumnTier ColumnTier { get; set; }
}

/// <summary>
/// 附加于 ListViewBase 的轻量级列自适应控制器：每个列表仅挂接单个 SizeChanged 与容器回收事件，
/// 通过直接同步当前已实现行控件的 ColumnTier 消除广播通知开销，并在档位阈值处加入迟滞防抖。
/// </summary>
public static class TrackListAdaptiveColumns
{
    private const double Hysteresis = 20d;
    private const double FullThreshold = 900d;
    private const double MediumThreshold = 720d;
    private const double CompactThreshold = 560d;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(TrackListAdaptiveColumns),
        new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty TrackerProperty = DependencyProperty.RegisterAttached(
        "Tracker",
        typeof(ListViewTracker),
        typeof(TrackListAdaptiveColumns),
        new PropertyMetadata(null));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    public static TrackListColumnTier ComputeTier(double width, TrackListColumnTier current, bool hasCurrent)
    {
        if (!double.IsFinite(width) || width <= 0)
            return hasCurrent ? current : TrackListColumnTier.Full;

        if (!hasCurrent)
        {
            return width < CompactThreshold ? TrackListColumnTier.Narrow
                : width < MediumThreshold ? TrackListColumnTier.Compact
                : width < FullThreshold ? TrackListColumnTier.Medium
                : TrackListColumnTier.Full;
        }

        return current switch
        {
            TrackListColumnTier.Full => width < CompactThreshold ? TrackListColumnTier.Narrow
                : width < MediumThreshold ? TrackListColumnTier.Compact
                : width < FullThreshold ? TrackListColumnTier.Medium
                : TrackListColumnTier.Full,
            TrackListColumnTier.Medium => width >= FullThreshold + Hysteresis ? TrackListColumnTier.Full
                : width < CompactThreshold ? TrackListColumnTier.Narrow
                : width < MediumThreshold ? TrackListColumnTier.Compact
                : TrackListColumnTier.Medium,
            TrackListColumnTier.Compact => width >= FullThreshold + Hysteresis ? TrackListColumnTier.Full
                : width >= MediumThreshold + Hysteresis ? TrackListColumnTier.Medium
                : width < CompactThreshold ? TrackListColumnTier.Narrow
                : TrackListColumnTier.Compact,
            _ => width >= FullThreshold + Hysteresis ? TrackListColumnTier.Full
                : width >= MediumThreshold + Hysteresis ? TrackListColumnTier.Medium
                : width >= CompactThreshold + Hysteresis ? TrackListColumnTier.Compact
                : TrackListColumnTier.Narrow
        };
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListViewBase listView)
            return;

        if (listView.GetValue(TrackerProperty) is ListViewTracker existing)
        {
            existing.Detach();
            listView.ClearValue(TrackerProperty);
        }

        if (e.NewValue is true)
        {
            var tracker = new ListViewTracker(listView);
            listView.SetValue(TrackerProperty, tracker);
            tracker.Attach();
        }
    }

    private static IAdaptiveTrackRow? FindAdaptiveRow(UIElement? root)
    {
        if (root is null)
            return null;

        if (root is IAdaptiveTrackRow direct)
            return direct;

        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is IAdaptiveTrackRow row)
                    return row;
            }
        }

        return null;
    }

    private sealed class ListViewTracker
    {
        private readonly ListViewBase _listView;
        private TrackListColumnTier _currentTier = TrackListColumnTier.Full;
        private bool _hasTier;
        private bool _attached;

        public ListViewTracker(ListViewBase listView)
        {
            _listView = listView;
        }

        public void Attach()
        {
            if (_attached)
                return;

            _attached = true;
            _listView.Loaded += OnLoaded;
            _listView.Unloaded += OnUnloaded;
            _listView.SizeChanged += OnSizeChanged;
            _listView.ContainerContentChanging += OnContainerContentChanging;
            UpdateTier(_listView.ActualWidth, forceApply: true);
        }

        public void Detach()
        {
            if (!_attached)
                return;

            _attached = false;
            _listView.Loaded -= OnLoaded;
            _listView.Unloaded -= OnUnloaded;
            _listView.SizeChanged -= OnSizeChanged;
            _listView.ContainerContentChanging -= OnContainerContentChanging;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _listView.SizeChanged -= OnSizeChanged;
            _listView.ContainerContentChanging -= OnContainerContentChanging;
            _listView.SizeChanged += OnSizeChanged;
            _listView.ContainerContentChanging += OnContainerContentChanging;
            UpdateTier(_listView.ActualWidth, forceApply: true);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _listView.SizeChanged -= OnSizeChanged;
            _listView.ContainerContentChanging -= OnContainerContentChanging;
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateTier(e.NewSize.Width, forceApply: false);
        }

        private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue)
                return;

            if (FindAdaptiveRow(args.ItemContainer?.ContentTemplateRoot) is { } row && row.ColumnTier != _currentTier)
                row.ColumnTier = _currentTier;
        }

        private void UpdateTier(double width, bool forceApply)
        {
            var next = ComputeTier(width, _currentTier, _hasTier);
            if (_hasTier && next == _currentTier && !forceApply)
                return;

            _currentTier = next;
            _hasTier = true;

            if (_listView.ItemsPanelRoot is not { } panel)
                return;

            foreach (var child in panel.Children)
            {
                if (child is SelectorItem item && FindAdaptiveRow(item.ContentTemplateRoot) is { } row && row.ColumnTier != next)
                    row.ColumnTier = next;
            }
        }
    }
}
