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
        var stop = SlotBtn(PlaybackBarSlot.Center, 2, PlaybackBarOverflow.Stop);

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

            // Medium: 760 DIP -> 仅隐藏 Priority 1 (SkipBackward / SkipForward)，保留对称的 Favourite + Stop 且居中
            Resize(760);
            await WaitAsync(() => Math.Abs(root.ActualWidth - 760) < 2, "medium 760 DIP settled");
            root.UpdateLayout();
            var expectedP1 = PlaybackBarOverflow.SkipBackward | PlaybackBarOverflow.SkipForward;
            double playMediumCenter = Bounds(play, bar).Left + play.ActualWidth * 0.5;
            double favLeftDist = Bounds(play, bar).Left - Bounds(fav, bar).Left;
            double stopRightDist = Bounds(stop, bar).Right - Bounds(play, bar).Right;
            Check(bar.ActiveOverflow == expectedP1 && skipBack.Visibility == Visibility.Collapsed && skipFwd.Visibility == Visibility.Collapsed
                && fav.Visibility == Visibility.Visible && stop.Visibility == Visibility.Visible
                && play.Visibility == Visibility.Visible && more.Visibility == Visibility.Visible
                && Math.Abs(playMediumCenter - bar.ActualWidth * 0.5) < 2.0 && Math.Abs(favLeftDist - stopRightDist) < 1.0,
                $"760 DIP keeps symmetric Favourite + Stop around centered Play (mask={bar.ActiveOverflow}, center={playMediumCenter:F1})", output);

            Benchmark([bar], 760, 90, output);

            // 600 DIP (Screenshot 1): CompactSymmetric keeps Play centered at 300 DIP with zero overlap
            Resize(600);
            await WaitAsync(() => Math.Abs(root.ActualWidth - 600) < 2, "compact 600 DIP settled");
            root.UpdateLayout();
            double play600Center = Bounds(play, bar).Left + play.ActualWidth * 0.5;
            Check(Math.Abs(play600Center - 300.0) < 2.0
                && Bounds(leftInfo, bar).Right <= Bounds(prev, bar).Left + 0.5
                && Bounds(next, bar).Right <= Bounds(vol, bar).Left + 0.5,
                $"600 DIP keeps Play button visually centered ({play600Center:F1} vs 300.0)", output);

            // Narrow: 500 DIP -> 紧凑模式 + 无重叠 + 核心按钮保持居中 + AutoHeightUniformPanel 变 2x2
            Resize(500);
            await WaitAsync(() => Math.Abs(root.ActualWidth - 500) < 2, "narrow 500 DIP settled");
            root.UpdateLayout();
            double play500Center = Bounds(play, bar).Left + play.ActualWidth * 0.5;
            Check(bar.IsCompactLeft && prev.Visibility == Visibility.Visible && play.Visibility == Visibility.Visible
                && next.Visibility == Visibility.Visible && vol.Visibility == Visibility.Visible && more.Visibility == Visibility.Visible
                && Math.Abs(play500Center - 250.0) < 2.0,
                $"500 DIP enters compact mode and keeps Play centered ({play500Center:F1} vs 250.0, mask={bar.ActiveOverflow})", output);
            var bLeft = Bounds(leftInfo, bar);
            var bPrev = Bounds(prev, bar);
            var bNext = Bounds(next, bar);
            var bVol = Bounds(vol, bar);
            var bMore = Bounds(more, bar);
            Check(bLeft.Right <= bPrev.Left + 0.5 && bNext.Right <= bVol.Left + 0.5 && bMore.Right <= bar.ActualWidth + 0.5,
                $"500 DIP playback bar slots do not overlap or clip (left={bLeft.Right:F1}, prev={bPrev.Left:F1}, next={bNext.Right:F1}, vol={bVol.Left:F1}, more={bMore.Right:F1}/{bar.ActualWidth:F1})", output);
            Check(Bounds(cards[0], cardsPanel).ActualHeightEquals(80) && Bounds(cards[1], cardsPanel).Top < 1 && Bounds(cards[2], cardsPanel).Top >= 80,
                "AutoHeightUniformPanel adapts to 2x2 equal-row-height cards at 500 DIP", output);

            var replacement = new Button { Width = 40, Height = 40 };
            PlaybackBarPanel.SetSlot(replacement, PlaybackBarSlot.Center);
            PlaybackBarPanel.SetOverflowPriority(replacement, 1);
            PlaybackBarPanel.SetOverflowItem(replacement, PlaybackBarOverflow.Settings);
            bar.Children[2] = replacement;
            bar.UpdateLayout();
            Check(bar.ActiveOverflow.HasFlag(PlaybackBarOverflow.Settings)
                && !bar.ActiveOverflow.HasFlag(PlaybackBarOverflow.SkipBackward)
                && !bar.ContainsMeasured(skipBack), "same-count playback replacement updates overflow", output);
            PlaybackBarPanel.SetOverflowItem(replacement, PlaybackBarOverflow.SkipBackward);
            PlaybackBarPanel.SetOverflowPriority(replacement, 3);
            Resize(760);
            await WaitAsync(() => Math.Abs(root.ActualWidth - 760) < 2, "changed playback priority");
            bar.UpdateLayout();
            Check(replacement.Visibility == Visibility.Visible && skipFwd.Visibility == Visibility.Collapsed
                && !bar.ActiveOverflow.HasFlag(PlaybackBarOverflow.Settings), "priority changes take effect before full restore", output);
            PlaybackBarPanel.SetSlot(replacement, PlaybackBarSlot.Right);
            Resize(1100);
            await WaitAsync(() => Math.Abs(root.ActualWidth - 1100) < 2, "playback wide restore");
            bar.UpdateLayout();
            Check(replacement.Visibility == Visibility.Visible && bar.ActiveOverflow == PlaybackBarOverflow.None
                && Bounds(replacement, bar).Left > Bounds(next, bar).Right, "playback slot and priority changes restore at wide width", output);
            bool invoked = false;
            replacement.Click += (_, _) => invoked = true;
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(replacement);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer).Invoke();
            await WaitAsync(() => invoked, "restored playback button receives invocation");
            bar.Children.Remove(replacement);
            bar.UpdateLayout();
            Check(!bar.ContainsMeasured(replacement), "removed button leaves playback groups", output);

            // 2b. MainPage 真实尺寸下在 464/500 DIP 仍保留当前播放列表按钮（队列->音量->更多）且不重叠
            bar.CompactMinLeftWidth = 150;
            prev.Width = 48;
            play.Width = 62;
            next.Width = 48;
            queue.Width = 46;
            vol.Width = 46;
            more.Width = 39;
            PlaybackBarPanel.SetOverflowPriority(queue, 0);
            PlaybackBarPanel.SetOverflowItem(queue, PlaybackBarOverflow.None);
            int volIdx = bar.Children.IndexOf(vol);
            bar.Children.Remove(queue);
            bar.Children.Insert(volIdx, queue);

            foreach (double narrowWidth in new[] { 464.0, 500.0 })
            {
                Resize(narrowWidth);
                await WaitAsync(() => Math.Abs(root.ActualWidth - narrowWidth) < 2, $"main bar {narrowWidth} DIP settled");
                root.UpdateLayout();
                var bMainLeft = Bounds(leftInfo, bar);
                var bMainPrev = Bounds(prev, bar);
                var bMainNext = Bounds(next, bar);
                var bMainQueue = Bounds(queue, bar);
                var bMainVol = Bounds(vol, bar);
                var bMainMore = Bounds(more, bar);
                Check(queue.Visibility == Visibility.Visible
                    && !bar.ActiveOverflow.HasFlag(PlaybackBarOverflow.Queue)
                    && bMainLeft.Right <= bMainPrev.Left + 0.5
                    && bMainNext.Right <= bMainQueue.Left + 0.5
                    && bMainQueue.Right <= bMainVol.Left + 0.5
                    && bMainVol.Right <= bMainMore.Left + 0.5
                    && bMainMore.Right <= bar.ActualWidth + 0.5,
                    $"{narrowWidth:F0} DIP keeps Queue->Volume->More without overlap (left={bMainLeft.Right:F1}, prev={bMainPrev.Left:F1}, next={bMainNext.Right:F1}, queue={bMainQueue.Left:F1}-{bMainQueue.Right:F1}, vol={bMainVol.Left:F1}, more={bMainMore.Right:F1}/{bar.ActualWidth:F1})",
                    output);
            }

            // 2c. PlayingDetailBarLayout 在最窄宽度（452/500 DIP）下左右均为 3 个按钮且对称居中
            var detailBar = new PlaybackBarPanel
            {
                Height = 80,
                MinLeftWidth = 0,
                GroupSpacing = 8,
                AsymmetricThreshold = 0,
                VerticalAlignment = VerticalAlignment.Top
            };
            Button DetailBtn(PlaybackBarSlot slot, int pri, double width = 44, PlaybackBarOverflow ov = PlaybackBarOverflow.None)
            {
                var b = new Button { Width = width, Height = 36, Padding = new Thickness(0), Content = "x" };
                PlaybackBarPanel.SetSlot(b, slot);
                PlaybackBarPanel.SetOverflowPriority(b, pri);
                if (ov != PlaybackBarOverflow.None) PlaybackBarPanel.SetOverflowItem(b, ov);
                detailBar.Children.Add(b);
                return b;
            }
            var dSettings = DetailBtn(PlaybackBarSlot.Left, 3, 44, PlaybackBarOverflow.Settings);
            var dOffset = DetailBtn(PlaybackBarSlot.Left, 3, 44, PlaybackBarOverflow.LyricsOffset);
            var dTrans = DetailBtn(PlaybackBarSlot.Left, 3, 44, PlaybackBarOverflow.LyricsTranslation);
            var dPron = DetailBtn(PlaybackBarSlot.Left, 2, 44, PlaybackBarOverflow.LyricsPronunciation);
            _ = DetailBtn(PlaybackBarSlot.Center, 2, 44, PlaybackBarOverflow.Favourite);
            _ = DetailBtn(PlaybackBarSlot.Center, 1, 44, PlaybackBarOverflow.SkipBackward);
            var dPrev = DetailBtn(PlaybackBarSlot.Center, 0, 44);
            var dPlay = DetailBtn(PlaybackBarSlot.Center, 0, 62);
            var dNext = DetailBtn(PlaybackBarSlot.Center, 0, 44);
            _ = DetailBtn(PlaybackBarSlot.Center, 1, 44, PlaybackBarOverflow.SkipForward);
            _ = DetailBtn(PlaybackBarSlot.Center, 2, 44, PlaybackBarOverflow.Stop);
            var dQueue = DetailBtn(PlaybackBarSlot.Right, 0, 44);
            var dVol = DetailBtn(PlaybackBarSlot.Right, 0, 44);
            _ = DetailBtn(PlaybackBarSlot.Right, 2, 44, PlaybackBarOverflow.PlayMode);
            var dMore = DetailBtn(PlaybackBarSlot.Right, 0, 39);

            root.Children[0] = detailBar;
            foreach (double detailWidth in new[] { 452.0, 500.0 })
            {
                Resize(detailWidth);
                await WaitAsync(() => Math.Abs(root.ActualWidth - detailWidth) < 2, $"detail bar {detailWidth} DIP settled");
                root.UpdateLayout();
                double dPlayCenter = Bounds(dPlay, detailBar).Left + dPlay.ActualWidth * 0.5;
                bool leftThreeVisible = dSettings.Visibility == Visibility.Visible
                    && dOffset.Visibility == Visibility.Visible
                    && dTrans.Visibility == Visibility.Visible
                    && dPron.Visibility == Visibility.Collapsed;
                bool rightThreeVisible = dQueue.Visibility == Visibility.Visible
                    && dVol.Visibility == Visibility.Visible
                    && dMore.Visibility == Visibility.Visible;
                Check(leftThreeVisible && rightThreeVisible
                    && Math.Abs(dPlayCenter - detailBar.ActualWidth * 0.5) < 2.0
                    && Bounds(dTrans, detailBar).Right <= Bounds(dPrev, detailBar).Left + 0.5
                    && Bounds(dNext, detailBar).Right <= Bounds(dQueue, detailBar).Left + 0.5
                    && Bounds(dMore, detailBar).Right <= detailBar.ActualWidth + 0.5,
                    $"PlayingDetail {detailWidth:F0} DIP keeps 3 left + 3 right buttons symmetric around centered Play ({dPlayCenter:F1} vs {detailBar.ActualWidth * 0.5:F1})",
                    output);
            }
            root.Children[0] = bar;
            root.UpdateLayout();

            // 3. MusicRowPanel 跨行固定槽位对齐检查（模拟 MP3 无徽标 / CD / DSD / MQA 与不同曲目序号）
            var rowsStack = new StackPanel();
            MusicRowPanel BuildTrackRow(string title, string author, string album, string trackNo, string badgeText, string duration)
            {
                var panel = new MusicRowPanel { Height = 60, ColumnTier = TrackListColumnTier.Full };
                var cover = new Border { Width = 52, Height = 52, Margin = new Thickness(0, 4, 13, 4) };
                MusicRowPanel.SetColumnKind(cover, MusicRowColumnKind.Cover);
                var favBtn = new Border { Width = 34, Height = 34, Margin = new Thickness(0, 6, 6, 6) };
                MusicRowPanel.SetColumnKind(favBtn, MusicRowColumnKind.Favorite);
                var titleBlock = new TextBlock { Text = title, Margin = new Thickness(12, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                MusicRowPanel.SetColumnKind(titleBlock, MusicRowColumnKind.Title);
                var authorBlock = new TextBlock { Text = author, Margin = new Thickness(6), VerticalAlignment = VerticalAlignment.Center };
                MusicRowPanel.SetColumnKind(authorBlock, MusicRowColumnKind.Author);
                var albumBlock = new TextBlock { Text = album, Margin = new Thickness(6), VerticalAlignment = VerticalAlignment.Center };
                MusicRowPanel.SetColumnKind(albumBlock, MusicRowColumnKind.Album);
                var trackBlock = new TextBlock { Text = trackNo, MinWidth = 44, Margin = new Thickness(6), VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
                MusicRowPanel.SetColumnKind(trackBlock, MusicRowColumnKind.TrackNumber);
                var badgeContent = new Border
                {
                    Padding = new Thickness(5, 0, 5, 1.25),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = string.IsNullOrEmpty(badgeText) ? Visibility.Collapsed : Visibility.Visible,
                    Child = new TextBlock { Text = badgeText, FontSize = 10 }
                };
                var badgeSlot = new ContentControl
                {
                    MinWidth = 42,
                    Margin = new Thickness(3, 0, 3, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Content = badgeContent
                };
                MusicRowPanel.SetColumnKind(badgeSlot, MusicRowColumnKind.Badges);
                var durationBlock = new TextBlock { Text = duration, MinWidth = 64, Margin = new Thickness(6, 6, 4, 6), TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                MusicRowPanel.SetColumnKind(durationBlock, MusicRowColumnKind.Duration);
                var queueBtn = new Border { Width = 32, Height = 32, Margin = new Thickness(0, 6, 4, 6) };
                MusicRowPanel.SetColumnKind(queueBtn, MusicRowColumnKind.AddToQueue);
                var openBtn = new Border { Width = 32, Height = 32 };
                MusicRowPanel.SetColumnKind(openBtn, MusicRowColumnKind.OpenSource);
                foreach (UIElement el in new UIElement[] { cover, favBtn, titleBlock, authorBlock, albumBlock, trackBlock, badgeSlot, durationBlock, queueBtn, openBtn })
                    panel.Children.Add(el);
                return panel;
            }

            var trackSamples = new[]
            {
                BuildTrackRow("Song One", "Artist Long Name A", "Album A", "1-5", "", "05:17"),
                BuildTrackRow("Act 2: Danses des petits cygnes", "Anatole Fistoulari", "Swan Lake", "7", "DSD", "01:18"),
                BuildTrackRow("Song Three", "陆轶文", "Album C", "6", "HR", "02:51"),
                BuildTrackRow("Song Four", "トゲナシトゲアリ", "Album D", "1-10", "MQA", "02:35"),
                BuildTrackRow("sine440", "未知艺术家", "Album E", "0", "CD", "00:10")
            };
            foreach (var r in trackSamples) rowsStack.Children.Add(r);

            var alignmentHost = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto } } };
            Grid.SetRow(rowsStack, 0);
            alignmentHost.Children.Add(rowsStack);

            // 4. TitleBar 40 DIP + LeftMinimal NavigationView 布局不重叠 + 紧凑左下播放信息垂直居中
            var titleBar = new Grid { Height = 40, VerticalAlignment = VerticalAlignment.Top, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } } };
            var navBtns = new StackPanel { Orientation = Orientation.Horizontal };
            var paneToggleBtn = new Button { MinWidth = 40, MinHeight = 32, Content = "=", Visibility = Visibility.Collapsed };
            navBtns.Children.Add(new Button { MinWidth = 40, MinHeight = 32, Content = "<" });
            navBtns.Children.Add(paneToggleBtn);
            titleBar.Children.Add(navBtns);
            var navHost = new Grid { Margin = new Thickness(0, 40, 0, 0) };
            var pageHeading = new TextBlock { Text = "Music", Margin = new Thickness(16, 12, 16, 0), VerticalAlignment = VerticalAlignment.Top };
            var nav = new NavigationView
            {
                IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
                IsPaneToggleButtonVisible = true,
                PaneDisplayMode = NavigationViewPaneDisplayMode.Auto,
                Content = pageHeading
            };
            nav.DisplayModeChanged += (s, _) =>
            {
                bool minimal = s.DisplayMode == NavigationViewDisplayMode.Minimal;
                s.IsPaneToggleButtonVisible = !minimal;
                paneToggleBtn.Visibility = minimal ? Visibility.Visible : Visibility.Collapsed;
            };
            navHost.Children.Add(nav);

            var shellPreview = new Grid { Width = 500, Height = 260, HorizontalAlignment = HorizontalAlignment.Left };
            shellPreview.Children.Add(navHost);
            shellPreview.Children.Add(titleBar);

            var infoCover = new Border { Width = 80, Height = 80 };
            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Margin = new Thickness(8, 0, 4, 0) };
            var compactTitle = new TextBlock { Text = "Dead End", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.Bold };
            var compactAlbum = new Border { Child = new TextBlock { Text = "Album Name", FontSize = 12 } };
            var compactAuthor = new TextBlock { Text = "Life Awaits", FontSize = 12 };
            var compactInfo = new TextBlock { Text = "FLAC · 16 bit / 44.1 kHz", FontSize = 10 };
            infoStack.Children.Add(compactTitle);
            infoStack.Children.Add(compactAlbum);
            infoStack.Children.Add(compactAuthor);
            infoStack.Children.Add(compactInfo);
            var infoPreview = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            infoPreview.Children.Add(infoCover);
            infoPreview.Children.Add(infoStack);

            var extraHost = new StackPanel();
            extraHost.Children.Add(shellPreview);
            extraHost.Children.Add(infoPreview);
            Grid.SetRow(extraHost, 1);
            alignmentHost.Children.Add(extraHost);

            window.Content = alignmentHost;
            Resize(980);
            await WaitAsync(() => Math.Abs(alignmentHost.ActualWidth - 980) < 2 && rowsStack.IsLoaded && shellPreview.IsLoaded, "alignment host settled at 980 DIP");
            alignmentHost.UpdateLayout();

            void AssertAlignedColumns(string label)
            {
                int[] checkedColumns = [3, 4, 5, 6, 7];
                foreach (int col in checkedColumns)
                {
                    if (trackSamples[0].Children[col].Visibility == Visibility.Collapsed) continue;
                    double firstLeft = Bounds((FrameworkElement)trackSamples[0].Children[col], rowsStack).Left;
                    for (int r = 1; r < trackSamples.Length; r++)
                    {
                        double rowLeft = Bounds((FrameworkElement)trackSamples[r].Children[col], rowsStack).Left;
                        Check(Math.Abs(rowLeft - firstLeft) < 0.5,
                            $"{label}: row {r} column {col} left ({rowLeft:F1}) matches row 0 ({firstLeft:F1})", output);
                    }
                }
            }
            AssertAlignedColumns("980 DIP Full tier");
            Benchmark(trackSamples, 980, 60, output);

            foreach (var r in trackSamples)
            {
                r.ColumnTier = TrackListColumnTier.Medium;
                r.Children[4].Visibility = Visibility.Collapsed;
            }
            Resize(780);
            await WaitAsync(() => Math.Abs(alignmentHost.ActualWidth - 780) < 2, "alignment host settled at 780 DIP");
            alignmentHost.UpdateLayout();
            AssertAlignedColumns("780 DIP Medium tier");

            Check(bar.GroupsEmpty, "unloaded playback groups released", output);
            var sample = trackSamples[0];
            var oldTitle = sample.Children[2];
            var title = new Border();
            MusicRowPanel.SetColumnKind(title, MusicRowColumnKind.Title);
            sample.Children[2] = title;
            sample.UpdateLayout();
            double initial = title.ActualWidth;
            Check(initial > 100 && !sample.ContainsMeasured(oldTitle), "same-count song title replacement", output);
            var spacer = new Border { Width = 80 };
            sample.Children.Insert(0, spacer);
            sample.UpdateLayout();
            Check(Math.Abs(title.ActualWidth - initial + 50) < 2, "inserted fixed column consumes proportional width", output);
            sample.Children.Remove(spacer);
            MusicRowPanel.SetColumnKind(sample.Children[3], MusicRowColumnKind.Cover);
            sample.UpdateLayout();
            Check(!sample.ContainsMeasured(spacer) && title.ActualWidth > initial, "removed column and changed column kind refresh widths", output);
            double previous = title.ActualWidth;
            sample.InvalidateArrange();
            sample.UpdateLayout();
            Check(title.ActualWidth == previous, "arrange alone reuses measured columns", output);

            Check(nav.DisplayMode == NavigationViewDisplayMode.Minimal && !nav.IsPaneToggleButtonVisible && paneToggleBtn.Visibility == Visibility.Visible,
                "500 DIP Minimal NavigationView moves pane toggle into TitleBar", output);
            shellPreview.Width = 760;
            await WaitAsync(() => nav.DisplayMode == NavigationViewDisplayMode.Compact && nav.IsPaneToggleButtonVisible && paneToggleBtn.Visibility == Visibility.Collapsed,
                "760 DIP Compact NavigationView restores pane toggle to left rail and hides TitleBar toggle");
            shellPreview.Width = 500;
            await WaitAsync(() => nav.DisplayMode == NavigationViewDisplayMode.Minimal, "restored 500 DIP Minimal NavigationView");

            Check(Bounds(pageHeading, shellPreview).Top >= 40,
                $"LeftMinimal NavigationView content starts below 40 DIP TitleBar (top={Bounds(pageHeading, shellPreview).Top:F1})", output);
            nav.IsPaneOpen = true;
            await WaitAsync(() => nav.IsPaneOpen, "NavigationView pane opened from TitleBar toggle");
            shellPreview.UpdateLayout();
            Check(Bounds(navBtns, shellPreview).Top < 1 && Bounds(navBtns, shellPreview).Right <= shellPreview.ActualWidth,
                "TitleBar navigation buttons remain unobstructed when pane opens", output);

            var titleRect = Bounds(compactTitle, infoPreview);
            var albumRect = Bounds(compactAlbum, infoPreview);
            var authorRect = Bounds(compactAuthor, infoPreview);
            var infoRect = Bounds(compactInfo, infoPreview);
            var coverRect = Bounds(infoCover, infoPreview);
            double stackMidY = (titleRect.Top + infoRect.Bottom) * 0.5;
            double coverMidY = (coverRect.Top + coverRect.Bottom) * 0.5;
            Check(compactAlbum.Visibility == Visibility.Visible && compactInfo.Visibility == Visibility.Visible
                && albumRect.Height > 0 && infoRect.Height > 0
                && infoRect.Bottom - titleRect.Top <= 86.0 && Math.Abs(stackMidY - coverMidY) < 2.0,
                $"Compact playback info keeps all 4 rows visible within cover height ({infoRect.Bottom - titleRect.Top:F1} DIP) and centers beside cover ({stackMidY:F1} vs {coverMidY:F1})", output);

            window.Content = new Grid();
            await WaitAsync(() => !sample.IsLoaded && sample.MeasuredEmpty, "song row unloaded");
            Check(trackSamples.All(row => row.MeasuredEmpty), "all unloaded rows released measured elements", output);
            window.Content = alignmentHost;
            await WaitAsync(() => sample.IsLoaded && sample.ContainsMeasured(title), "row measured again on reload");
            Check(title.ActualWidth > 0, "song row reload restores arrangement", output);
            window.Content = root;
            await WaitAsync(() => bar.IsLoaded && bar.ContainsMeasured(play), "playback measured again on reload");
            Check(play.ActualWidth > 0, "playback reload restores arrangement", output);
#if LIBRARY_COVER_CHECK
            await CheckProductionRowAsync(window, output);
#endif
        }
        finally
        {
            window.Close();
        }
    }

#if LIBRARY_COVER_CHECK
    private static async Task CheckProductionRowAsync(Window window, string output)
    {
        var row = new MusicListRowControl
        {
            ShowTrackNumbers = true,
            Music = new WinUIMusicPlayer.Model.Music { Id = 121, Title = "Test" }
        };
        window.Content = row;
        await WaitAsync(() => row.IsLoaded, "production song row loaded");
        var panel = (MusicRowPanel)row.Content;
        foreach (var tier in new[] { TrackListColumnTier.Narrow, TrackListColumnTier.Compact, TrackListColumnTier.Medium, TrackListColumnTier.Full })
        {
            row.ColumnTier = tier;
            row.UpdateLayout();
            var kinds = panel.Children.Select(child => MusicRowPanel.GetColumnKind(child)).ToArray();
            Check(kinds.Contains(MusicRowColumnKind.Album) == (tier == TrackListColumnTier.Full)
                && kinds.Contains(MusicRowColumnKind.Author) == (tier != TrackListColumnTier.Narrow)
                && kinds.Contains(MusicRowColumnKind.TrackNumber) == (tier is TrackListColumnTier.Full or TrackListColumnTier.Medium)
                && kinds.Contains(MusicRowColumnKind.Badges) == kinds.Contains(MusicRowColumnKind.TrackNumber),
                $"production x:Load follows {tier}", output);
        }

        object? received = null;
        row.RowPlayParameter = new object();
        row.RowPlayCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<object>(parameter => received = parameter);
        var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer((Button)row.FindName("CoverThumbnail"));
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer).Invoke();
        await WaitAsync(() => ReferenceEquals(received, row.RowPlayParameter), "row command after tier changes");
        Check(received is not null, "cover invokes the playlist command with the expected parameter", output);

        var duration = (TextBlock)row.FindName("DurationText");
        double initial = duration.MinWidth;
        duration.FontSize *= 2;
        row.UpdateLayout();
        Check(duration.MinWidth > initial, "duration font change refreshes minimum width", output);
        duration.IsTextScaleFactorEnabled = false;
        Check(row.DurationScalingDisabled, "duration scale opt-out participates in binding", output);
        duration.IsTextScaleFactorEnabled = true;
        row.SimulateStaleScale();
        await WaitAsync(() => row.ScaleCachesCurrent, "all stale scale keys refreshed");
        Check(row.ScaleCachesCurrent, "scale notification refreshes all three minimum widths", output);
    }
#endif

    private static void Benchmark(Panel[] panels, int width, int height, string output)
    {
        // One warm-up and five recorded rounds. Each pass invalidates just one loaded panel.
        const int passes = 1000;
        foreach (var panel in panels)
            Check(Math.Abs(panel.ActualWidth - width) < 2 && Math.Abs(panel.ActualHeight - height) < 2,
                $"layout benchmark panel dimensions {width}x{height}", output);
        for (int round = 0; round <= 5; round++)
        {
            LayoutCounters.Reset();
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < passes; i++)
            {
                Panel panel = panels[i % panels.Length];
                LayoutCounters.Target = panel;
                panel.InvalidateMeasure();
                panel.InvalidateArrange();
                panel.UpdateLayout();
            }
            LayoutCounters.Target = null;
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (LayoutCounters.Measures != passes || LayoutCounters.Arranges != passes)
                throw new InvalidOperationException($"Expected {passes} layouts, saw {LayoutCounters.Measures} measures and {LayoutCounters.Arranges} arranges.");
            if (round > 0)
                File.AppendAllText(output, $"PERF {panels[0].GetType().Name} {panels.Length} panels {passes} layouts {width}x{height} DIP round {round}: {bytes} B {elapsed.TotalMilliseconds:F3} ms{Environment.NewLine}");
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
