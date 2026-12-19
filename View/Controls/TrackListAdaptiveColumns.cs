using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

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
/// 按列表宽度切换已实现行的列档位。窗口恢复时单独校验，滚动和同档缩放不扫描行。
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

    private static readonly ConditionalWeakTable<XamlRoot, WindowState> Windows = new();

    internal static void OnWindowActivationChanged(XamlRoot? root, bool active)
    {
        if (root is not null && Windows.TryGetValue(root, out var window))
            window.OnActivationChanged(active);
    }

    internal static void OnWindowPresentationChanged(XamlRoot? root, bool visible)
    {
        if (root is not null && Windows.TryGetValue(root, out var window))
            window.OnPresentationChanged(visible);
    }

    internal static void OnWindowClosed(XamlRoot? root)
    {
        if (root is not null && Windows.Remove(root, out var window))
            window.Close();
    }

    // 复用主窗口已有的通知。同一次恢复的激活、托盘显示和还原只等一个布局帧。
    private sealed class WindowState(XamlRoot root)
    {
        private enum Phase { Foreground, Background, WaitingForHost, WaitingForFrame }
        private Phase _phase;
        private bool _visible = true;
        private readonly List<ListViewTracker> _lists = new(1);

        public void Add(ListViewTracker tracker) => _lists.Add(tracker);

        public void Remove(ListViewTracker tracker)
        {
            _lists.Remove(tracker);
            if (_lists.Count == 0) CancelWait();
        }

        public void Close()
        {
            CancelWait();
            foreach (var list in _lists) list.CancelRestore();
            _lists.Clear();
        }

        public void OnPresentationChanged(bool visible)
        {
            if (_visible == visible) return;
            _visible = visible;
            // Show(false) 和 Restore(false) 不一定伴随激活。
            OnActivationChanged(visible);
        }

        public void OnActivationChanged(bool active)
        {
            if (_lists.Count == 0) return;
            if (!active)
            {
                if (_phase == Phase.Foreground)
                {
                    foreach (var list in _lists) list.RememberLayout();
                }
                CancelWait();
                _phase = Phase.Background;
            }
            else if (_visible && _phase == Phase.Background)
            {
                WaitForLayout();
            }
        }

        private void OnHostChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            if (_phase != Phase.WaitingForHost || !sender.IsHostVisible) return;
            root.Changed -= OnHostChanged;
            WaitForLayout();
        }

        private void WaitForLayout()
        {
            if (!root.IsHostVisible)
            {
                _phase = Phase.WaitingForHost;
                root.Changed += OnHostChanged;
                return;
            }
            _phase = Phase.WaitingForFrame;
            CompositionTarget.Rendering += OnRendering;
        }

        private void OnRendering(object? sender, object args)
        {
            if (_phase != Phase.WaitingForFrame) return;
            CancelWait();
            if (!root.IsHostVisible)
            {
                WaitForLayout();
                return;
            }
            // 改动 x:Load 可能重入加载或卸载，多列表时先固定此次校验范围。
            if (_lists.Count == 1)
                _lists[0].ValidateRestoredLayout();
            else
            {
                foreach (var list in _lists.ToArray()) list.ValidateRestoredLayout();
            }
        }

        private void CancelWait()
        {
            if (_phase == Phase.WaitingForHost) root.Changed -= OnHostChanged;
            if (_phase == Phase.WaitingForFrame) CompositionTarget.Rendering -= OnRendering;
            _phase = Phase.Foreground;
        }
    }

    private sealed class ListViewTracker
    {
        private readonly ListViewBase _listView;
        private TrackListColumnTier _currentTier = TrackListColumnTier.Full;
        private bool _hasTier;
        private bool _attached;
        private WindowState? _window;
        private (double Width, TrackListColumnTier Tier)? _beforeBackground;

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
            StartTracking();
        }

        private void StartTracking()
        {
            if (_listView.IsLoaded && _listView.XamlRoot is { } root)
            {
                _window = Windows.GetValue(root, static key => new WindowState(key));
                _window.Add(this);
            }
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
            StopTracking();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!_attached) return;
            StopTracking();
            StartTracking();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            // 快速切换页签时，前一次 Unloaded 可能晚于新的 Loaded。
            if (!_listView.IsLoaded) StopTracking();
        }

        private void StopTracking()
        {
            _window?.Remove(this);
            _window = null;
            CancelRestore();
            _listView.SizeChanged -= OnSizeChanged;
            _listView.ContainerContentChanging -= OnContainerContentChanging;
        }

        public void CancelRestore()
        {
            _beforeBackground = null;
            _listView.SizeChanged -= OnWidthAvailable;
        }

        public void RememberLayout()
        {
            // 首个可用宽度到达前再次退到后台时，继续保留上次可见布局。
            if (_beforeBackground.HasValue) _listView.SizeChanged -= OnWidthAvailable;
            if (_listView.Visibility == Visibility.Collapsed) return;
            _beforeBackground ??= (_listView.ActualWidth, _currentTier);
        }

        public void ValidateRestoredLayout()
        {
            if (_beforeBackground is not { } previous || !_listView.IsLoaded) return;
            if (_listView.Visibility == Visibility.Collapsed)
            {
                CancelRestore();
                return;
            }
            double width = _listView.ActualWidth;
            if (!double.IsFinite(width) || width <= 0)
            {
                _listView.SizeChanged += OnWidthAvailable;
                return;
            }

            _beforeBackground = null;
            // 同宽恢复沿用离开时的迟滞方向，避免后台临时放宽改变 560–580 等重叠区的档位。
            var baseline = width == previous.Width ? previous.Tier : _currentTier;
            ApplyTier(ComputeTier(width, baseline, _hasTier));
        }

        private void OnWidthAvailable(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width <= 0) return;
            _listView.SizeChanged -= OnWidthAvailable;
            ValidateRestoredLayout();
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

            ApplyTier(next);
        }

        private void ApplyTier(TrackListColumnTier next)
        {
            if (!_hasTier || _currentTier != next)
            {
                _currentTier = next;
                _hasTier = true;
            }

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
