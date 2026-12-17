using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using WinUIMusicPlayer.Controls;
using WinUIMusicPlayer.View.Controls;

internal static class ResponsiveLayoutChecks
{
    internal static async Task RunAsync(string output)
    {
        File.WriteAllText(output, string.Empty);

        // 1. TrackListAdaptiveColumns 档位与迟滞防抖检查
        var t1 = TrackListAdaptiveColumns.ComputeTier(960, TrackListColumnTier.Full, hasCurrent: false);
        var t2 = TrackListAdaptiveColumns.ComputeTier(890, t1, hasCurrent: true);
        var t3 = TrackListAdaptiveColumns.ComputeTier(910, t2, hasCurrent: true); // 910 < 920 -> 保持 Medium
        var t4 = TrackListAdaptiveColumns.ComputeTier(925, t3, hasCurrent: true); // >= 920 -> 恢复 Full
        var t5 = TrackListAdaptiveColumns.ComputeTier(550, t4, hasCurrent: true); // Narrow
        var t6 = TrackListAdaptiveColumns.ComputeTier(570, t5, hasCurrent: true); // 570 < 580 -> 保持 Narrow
        var t7 = TrackListAdaptiveColumns.ComputeTier(585, t6, hasCurrent: true); // >= 580 -> Compact
        Check(t1 == TrackListColumnTier.Full && t2 == TrackListColumnTier.Medium && t3 == TrackListColumnTier.Medium
            && t4 == TrackListColumnTier.Full && t5 == TrackListColumnTier.Narrow && t6 == TrackListColumnTier.Narrow
            && t7 == TrackListColumnTier.Compact,
            "TrackListAdaptiveColumns hysteresis prevents boundary oscillation", output);

        // 2. PlaybackBarPanel + AutoHeightUniformPanel 实测视觉布局
        var bar = new PlaybackBarPanel
        {
            Height = 90,
            MinLeftWidth = 250,
            GroupSpacing = 12,
            AsymmetricThreshold = 620,
            VerticalAlignment = VerticalAlignment.Top
        };

        var leftInfo = new Border { MinWidth = 120, Height = 56 };
        PlaybackBarPanel.SetSlot(leftInfo, PlaybackBarSlot.Left);
        PlaybackBarPanel.SetOverflowPriority(leftInfo, 0);
        bar.Children.Add(leftInfo);

        Button SlotBtn(PlaybackBarSlot slot, int pri, PlaybackBarOverflow ov = PlaybackBarOverflow.None)
        {
            var b = new Button { Width = 40, Height = 40, Padding = new Thickness(0), Content = "x" };
            PlaybackBarPanel.SetSlot(b, slot);
            PlaybackBarPanel.SetOverflowPriority(b, pri);
            if (ov != PlaybackBarOverflow.None) PlaybackBarPanel.SetOverflowItem(b, ov);
            bar.Children.Add(b);
            return b;
        }

        var fav = SlotBtn(PlaybackBarSlot.Center, 2, PlaybackBarOverflow.Favourite);
        var skipBack = SlotBtn(PlaybackBarSlot.Center, 1, PlaybackBarOverflow.SkipBackward);
        var prev = SlotBtn(PlaybackBarSlot.Center, 0);
        var play = SlotBtn(PlaybackBarSlot.Center, 0);
        var next = SlotBtn(PlaybackBarSlot.Center, 0);
        var skipFwd = SlotBtn(PlaybackBarSlot.Center, 1, PlaybackBarOverflow.SkipForward);
        var stop = SlotBtn(PlaybackBarSlot.Center, 1, PlaybackBarOverflow.Stop);

        var vol = SlotBtn(PlaybackBarSlot.Right, 0);
        var queue = SlotBtn(PlaybackBarSlot.Right, 3, PlaybackBarOverflow.Queue);
        var lyrics = SlotBtn(PlaybackBarSlot.Right, 2, PlaybackBarOverflow.DesktopLyrics);
        var mode = SlotBtn(PlaybackBarSlot.Right, 2, PlaybackBarOverflow.PlayMode);
        var more = SlotBtn(PlaybackBarSlot.Right, 0);

        var cardsPanel = new AutoHeightUniformPanel
        {
            MinItemWidth = 170,
            MaxColumns = 3,
            ColumnSpacing = 12,
            RowSpacing = 12
        };
        var cards = Enumerable.Range(0, 4).Select(i => new Border { Child = new Border { Height = i == 0 ? 80 : 64 } }).ToArray();
        foreach (var c in cards) cardsPanel.Children.Add(c);

        var root = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) } } };
        root.Children.Add(bar);
        Grid.SetRow(cardsPanel, 1);
        root.Children.Add(cardsPanel);

        var window = new Window { Content = root, Title = "Responsive layout checks" };
        try
        {
            window.Activate();
            await WaitAsync(() => root.XamlRoot is not null && bar.IsLoaded, "responsive check window loaded");
            double scale = root.XamlRoot.RasterizationScale;
            void Resize(double width) => window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(540 * scale)));

            // Wide: 1100 DIP -> 无溢出，Play 居中，3 列卡片
            Resize(1100);
            await WaitAsync(() => Math.Abs(root.ActualWidth - 1100) < 2, "wide 1100 DIP settled");
            root.UpdateLayout();
            Check(bar.ActiveOverflow == PlaybackBarOverflow.None && !bar.IsCompactLeft,
                "1100 DIP shows all playback bar controls without overflow", output);
            double playCenter = Bounds(play, bar).Left + play.ActualWidth * 0.5;
            Check(Math.Abs(playCenter - bar.ActualWidth * 0.5) < 2.0,
                $"1100 DIP keeps Play button visually centered ({playCenter:F1} vs {bar.ActualWidth * 0.5:F1})", output);
            Check(Bounds(cards[2], cardsPanel).Top < 1 && Bounds(cards[3], cardsPanel).Top >= 80,
                "AutoHeightUniformPanel lays out 4 items as 3+1 rows at 1100 DIP", output);

            // Medium: 760 DIP -> 804 DIP > 760，Priority 1 收入溢出菜单，核心+次级仍可见 (684 <= 760)
            Resize(760);
            await WaitAsync(() => Math.Abs(root.ActualWidth - 760) < 2, "medium 760 DIP settled");
            root.UpdateLayout();
            var expectedP1 = PlaybackBarOverflow.SkipBackward | PlaybackBarOverflow.SkipForward | PlaybackBarOverflow.Stop;
            Check((bar.ActiveOverflow & expectedP1) == expectedP1 && skipBack.Visibility == Visibility.Collapsed
                && play.Visibility == Visibility.Visible && more.Visibility == Visibility.Visible,
                $"760 DIP hides Priority 1 buttons cleanly (mask={bar.ActiveOverflow})", output);

            // Narrow: 500 DIP -> 紧凑模式 + 无重叠 + 核心按钮全可见 + AutoHeightUniformPanel 变 2x2
            Resize(500);
            await WaitAsync(() => Math.Abs(root.ActualWidth - 500) < 2, "narrow 500 DIP settled");
            root.UpdateLayout();
            Check(bar.IsCompactLeft && prev.Visibility == Visibility.Visible && play.Visibility == Visibility.Visible
                && next.Visibility == Visibility.Visible && vol.Visibility == Visibility.Visible && more.Visibility == Visibility.Visible,
                $"500 DIP enters compact mode and preserves core transport + volume + more (mask={bar.ActiveOverflow})", output);
            var bLeft = Bounds(leftInfo, bar);
            var bPrev = Bounds(prev, bar);
            var bNext = Bounds(next, bar);
            var bVol = Bounds(vol, bar);
            var bMore = Bounds(more, bar);
            Check(bLeft.Right <= bPrev.Left + 0.5 && bNext.Right <= bVol.Left + 0.5 && bMore.Right <= bar.ActualWidth + 0.5,
                $"500 DIP playback bar slots do not overlap or clip (left={bLeft.Right:F1}, prev={bPrev.Left:F1}, next={bNext.Right:F1}, vol={bVol.Left:F1}, more={bMore.Right:F1}/{bar.ActualWidth:F1})", output);
            Check(Bounds(cards[0], cardsPanel).ActualHeightEquals(80) && Bounds(cards[1], cardsPanel).Top < 1 && Bounds(cards[2], cardsPanel).Top >= 80,
                "AutoHeightUniformPanel adapts to 2x2 equal-row-height cards at 500 DIP", output);
        }
        finally
        {
            window.Close();
        }
    }

    private static bool ActualHeightEquals(this Rect r, double expected) => Math.Abs(r.Height - expected) < 1.0;

    private static Rect Bounds(FrameworkElement child, FrameworkElement parent) =>
        child.TransformToVisual(parent).TransformBounds(new Rect(0, 0, child.ActualWidth, child.ActualHeight));

    private static async Task WaitAsync(Func<bool> ready, string condition)
    {
        long end = Environment.TickCount64 + 5000;
        while (!ready() && Environment.TickCount64 < end) await Task.Delay(30);
        if (!ready()) throw new InvalidOperationException(condition);
    }

    private static void Check(bool condition, string message, string output)
    {
        if (!condition) throw new InvalidOperationException(message);
        File.AppendAllText(output, "PASS " + message + Environment.NewLine);
    }
}
