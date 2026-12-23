using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using WinUIMusicPlayer.Model.Stats;

namespace WinUIMusicPlayer.Controls.Charts
{
    /// <summary>
    /// 24 小时活跃度柱状图：复用 24 个柱槽位与标签节点，
    /// 按实际文字尺寸和可用宽度调整 X 轴刻度。
    /// </summary>
    public sealed partial class HourlyBarChartControl : UserControl
    {
        private readonly List<Border> _bars = new(24);
        private readonly List<TextBlock> _labels = new(24);
        private readonly List<ToolTip> _tooltips = new(24);
        private readonly List<HourlyActivityItem> _items = new(24);
        private LinearGradientBrush? _barBrush;
        private Brush? _secondaryBrush;
        private readonly Canvas _axis = new() { Margin = new Thickness(0, 4, 0, 0) };
        private double _lastMaxHeight = -1;

        public HourlyBarChartControl()
        {
            this.InitializeComponent();
            ActualThemeChanged += (_, _) => UpdateThemeBrushes();
        }

        public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
            nameof(ItemsSource), typeof(IEnumerable<HourlyActivityItem>), typeof(HourlyBarChartControl),
            new PropertyMetadata(null, OnItemsSourceChanged));

        public IEnumerable<HourlyActivityItem> ItemsSource
        {
            get => (IEnumerable<HourlyActivityItem>)GetValue(ItemsSourceProperty);
            set => SetValue(ItemsSourceProperty, value);
        }

        private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is HourlyBarChartControl control)
            {
                control.RefreshData();
            }
        }

        private void UserControl_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateLayoutGeometry(e.NewSize.Width, e.NewSize.Height);
        }

        private void RefreshData()
        {
            _items.Clear();
            if (ItemsSource is not null)
                _items.AddRange(ItemsSource);

            if (_items.Count == 0)
            {
                ChartRoot.Visibility = Visibility.Collapsed;
                return;
            }

            ChartRoot.Visibility = Visibility.Visible;
            EnsureSlots(_items.Count);

            for (int i = 0; i < _items.Count; i++)
            {
                _tooltips[i].Content = _items[i];
                _labels[i].Text = _items[i].TimeLabel;
            }

            _lastMaxHeight = -1;
            UpdateLayoutGeometry(ActualWidth, ActualHeight);
        }

        private void UpdateLayoutGeometry(double width, double height)
        {
            if (_items.Count == 0 || _bars.Count < _items.Count)
                return;

            // All HH:00 ticks use tabular digits. The first stays visible so changes to
            // the system text scale are measured even while the other ticks are hidden.
            double tickWidth = Math.Ceiling(_labels[0].ActualWidth);
            double tickHeight = _labels[0].ActualHeight;
            if (tickWidth <= 0 || width <= 0)
                return;

            if (_axis.Height != tickHeight)
                _axis.Height = tickHeight;

            double column = width / _items.Count;
            double firstOffset = Math.Max(0, (tickWidth - column) / 2);
            int stride = Math.Max(1, (int)Math.Ceiling((tickWidth + firstOffset + 4) / column));
            double maxAvailableHeight = Math.Max(0, height - Math.Max(25, tickHeight + 4));
            bool heightChanged = Math.Abs(maxAvailableHeight - _lastMaxHeight) >= 0.5;
            if (heightChanged)
                _lastMaxHeight = maxAvailableHeight;

            for (int i = 0; i < _items.Count; i++)
            {
                if (heightChanged)
                {
                    var item = _items[i];
                    double barHeight = item.HeightPercentage * maxAvailableHeight;
                    if (barHeight < 2 && item.Count > 0) barHeight = 2;
                    _bars[i].Height = barHeight;
                }

                var label = _labels[i];
                var visibility = i % stride == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (label.Visibility != visibility)
                    label.Visibility = visibility;
                if (visibility == Visibility.Visible)
                {
                    double left = Math.Clamp((i + 0.5) * column - tickWidth / 2, 0, Math.Max(0, width - tickWidth));
                    if (Canvas.GetLeft(label) != left)
                        Canvas.SetLeft(label, left);
                }
            }
        }

        private void FirstTick_SizeChanged(object sender, SizeChangedEventArgs e)
            => UpdateLayoutGeometry(ActualWidth, ActualHeight);

        private void EnsureSlots(int count)
        {
            if (_bars.Count == count)
                return;

            if (_labels.Count > 0)
                _labels[0].SizeChanged -= FirstTick_SizeChanged;
            _axis.Children.Clear();
            ChartRoot.Children.Clear();
            ChartRoot.ColumnDefinitions.Clear();
            ChartRoot.RowDefinitions.Clear();
            _bars.Clear();
            _labels.Clear();
            _tooltips.Clear();

            ChartRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            ChartRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            if (_barBrush is null || _secondaryBrush is null)
                UpdateThemeBrushes();

            var tooltipTemplate = (DataTemplate)Resources["TooltipTemplate"];

            for (int i = 0; i < count; i++)
            {
                ChartRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var barContainer = new Grid
                {
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(2, 0, 2, 0)
                };
                Grid.SetColumn(barContainer, i);
                Grid.SetRow(barContainer, 0);

                var bar = new Border
                {
                    Background = _barBrush,
                    CornerRadius = new CornerRadius(4, 4, 0, 0),
                    Height = 0,
                    VerticalAlignment = VerticalAlignment.Bottom
                };
                var tooltip = new ToolTip { ContentTemplate = tooltipTemplate };
                ToolTipService.SetToolTip(bar, tooltip);
                barContainer.Children.Add(bar);
                ChartRoot.Children.Add(barContainer);

                var label = new TextBlock
                {
                    FontSize = 10,
                    Foreground = _secondaryBrush,
                    Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed
                };
                _axis.Children.Add(label);

                _bars.Add(bar);
                _labels.Add(label);
                _tooltips.Add(tooltip);
            }

            _labels[0].SizeChanged += FirstTick_SizeChanged;
            Grid.SetRow(_axis, 1);
            Grid.SetColumnSpan(_axis, count);
            ChartRoot.Children.Add(_axis);
        }

        private void UpdateThemeBrushes()
        {
            var accentBrush = (SolidColorBrush)Application.Current.Resources["AccentFillColorDefaultBrush"];
            Color baseColor = accentBrush.Color;
            var gradient = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0),
                EndPoint = new Point(0.5, 1)
            };
            gradient.GradientStops.Add(new GradientStop { Color = baseColor, Offset = 0.0 });
            gradient.GradientStops.Add(new GradientStop { Color = Color.FromArgb(60, baseColor.R, baseColor.G, baseColor.B), Offset = 1.0 });
            _barBrush = gradient;
            _secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

            foreach (var bar in _bars)
                bar.Background = _barBrush;
            foreach (var label in _labels)
                label.Foreground = _secondaryBrush;
        }
    }
}
