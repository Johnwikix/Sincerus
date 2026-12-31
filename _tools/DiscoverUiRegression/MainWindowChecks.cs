using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Controls;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;
using WinUIMusicPlayer.ViewModel.Controls;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    // This process has its own library and dispatcher. Do not include the shell's subscriptions
    // or the 10,000 songs in the discovery page's lifetime measurements.
    private async Task CheckMainWindowAsync()
    {
        await CheckFlyoutTemplatesAsync();
        await PopulateLibraryAsync();
        var shutdown = Host.Add(new ShutdownCoordinator(new AppLifecycle(), NullLogger<ShutdownCoordinator>.Instance));
        Host.Add(new DesktopLyricsViewModel(State, Database, shutdown));
        CreateModel<DspSettingsViewModel>();
        CreateModel<FavoriteM3u8TransferViewModel>();
        using var main = CreateModel<MainViewModel>();
        var shell = new MainPage(main);
        // Initialize the compiled bindings without running normal startup navigation or opening devices.
        var bindings = typeof(MainPage).GetField("Bindings", InstanceMembers)!.GetValue(shell)!;
        Invoke(bindings, "Initialize");
        await CheckDiscoveryShellBackAsync(shell);
        await CheckCarouselNavigationAsync();
        var grid = (Grid)shell.Content;
        var notices = (StackPanel)shell.FindName("MusicActionNotices");
        var notice = notices.Children.OfType<InfoBar>().Single(b => b.ActionButton is Button button && button.Command == Actions.RetryCommand);
        grid.Children.Remove(notices);
        var surface = new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Resources["SolidBackgroundFillColorBaseBrush"],
            Child = notices, MaxWidth = 620, MaxHeight = 320, VerticalAlignment = VerticalAlignment.Bottom
        };
        Root.Children.Add(surface);
        try
        {
            Music song = MainModel.SongsSource.First(row => row.IsLocal && !row.IsCueTrack);
            await CheckPlaybackCommandsAsync(shell, song);

            int before = await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic");
            await Actions.AddToPlaylistAsync(Enumerable.Repeat(song, 201).ToArray());
            Check(notice.IsOpen && notice.Message == string.Format(ToolUtils.GetString("MusicActionLimit"), 200) &&
                notice.ActionButton.Visibility == Visibility.Collapsed &&
                await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic") == before,
                "M08 over-limit selection prompts for smaller batches without writing");

            await CheckPickerRetryAsync(song, notice);
            Check(notice.Message == string.Format(ToolUtils.GetString("MusicActionSummary"), 1, 0, 0) &&
                notice.ActionButton.Visibility == Visibility.Collapsed, "M08 shell displays saved count and hides retry");
            await CheckActionRecoveryAsync(song, notice, notices.Children.OfType<Button>().Single());
        }
        finally
        {
            Root.Children.Remove(surface);
            await shutdown.ShutdownAsync();
        }
    }

    private async Task CheckFlyoutTemplatesAsync()
    {
        // Exercise the published implicit styles inside their real flyout presenter.
        MenuFlyoutItem[] items = [new MenuFlyoutItem(), new ToggleMenuFlyoutItem(), new RadioMenuFlyoutItem()];
        var flyout = new MenuFlyout();
        foreach (var item in items)
        {
            item.Text = "Playback";
            item.KeyboardAccelerators.Add(new Microsoft.UI.Xaml.Input.KeyboardAccelerator
            {
                Key = item == items[0] ? Windows.System.VirtualKey.P : Windows.System.VirtualKey.S,
                Modifiers = item == items[0] ? Windows.System.VirtualKeyModifiers.None :
                    Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift
            });
            item.KeyboardAcceleratorTextOverride = item == items[0] ? "P" : "Ctrl+Shift+S";
            flyout.Items.Add(item);
        }
        for (int pass = 0; pass < 2; pass++)
        {
            bool closed = false;
            void OnClosed(object? sender, object args) => closed = true;
            flyout.Closed += OnClosed;
            flyout.ShowAt(Root);
            try
            {
                await UntilAsync(() => items.All(item => item.IsLoaded &&
                    FindAccelerator(item) is { ActualWidth: > 0 }), "flyout items measured");
                await Task.Delay(250);
                double? rightInset = null;
                foreach (var item in items)
                {
                    var label = FindAccelerator(item);
                    var settings = item.TemplateSettings;
                    Log($"{item.GetType().Name} accelerator minimum {label?.MinWidth}, template {settings?.KeyboardAcceleratorTextMinWidth}");
                    // The presenter can leave TemplateSettings null. In that case verify the visible
                    // alignment and the default minimum, including short and long accelerators.
                    Check(label is { IsLoaded: true, Visibility: Visibility.Visible, ActualWidth: > 0 } &&
                        label.Text == item.KeyboardAcceleratorTextOverride &&
                        label.MinWidth == (settings?.KeyboardAcceleratorTextMinWidth ?? 0),
                        $"compiled accelerator binding on {item.GetType().Name} load {pass + 1}");
                    double left = label!.TransformToVisual(item).TransformPoint(new(0, 0)).X;
                    // TextBlock.ActualWidth reports the text's natural width even when MinWidth
                    // reserves the full column. Use the arranged bounds of this right-aligned label.
                    double inset = item.ActualWidth - left - label.RenderSize.Width;
                    Log($"Accelerator width {label.ActualWidth:F2}, arranged {label.RenderSize.Width:F2}, left {left:F2}, item {item.ActualWidth:F2}");
                    rightInset ??= inset;
                    Check(label.TextAlignment == TextAlignment.Right && inset >= 0 && Math.Abs(inset - rightInset.Value) <= 1,
                        $"{item.GetType().Name} accelerator right inset {inset:F2} on load {pass + 1}");
                }
            }
            finally
            {
                flyout.Hide();
                await UntilAsync(() => closed, "flyout closed");
                flyout.Closed -= OnClosed;
            }
            await Task.Delay(100);
        }

        static TextBlock? FindAccelerator(DependencyObject root)
        {
            if (root is TextBlock { Name: "KeyboardAcceleratorTextBlock" } label) return label;
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (FindAccelerator(child) is { } result) return result;
            }
            return null;
        }
    }

    // Load the real carousel and verify its XBF event targets and compiled bindings after trimming.
    private async Task CheckCarouselNavigationAsync()
    {
        var carousel = new FeaturedCarousel
        {
            AutoShuffle = false,
            ItemsSource = new[] { "first", "second" },
            ThumbnailItemsSource = new[] { "one", "two", "three" }
        };
        Root.Children.Add(carousel);
        try
        {
            await UntilAsync(() => carousel.IsLoaded, "home carousel loaded");
            var prev = (Button)carousel.FindName("PreviousButton");
            var next = (Button)carousel.FindName("NextButton");
            foreach (int width in new[] { 780, 530 })
            {
                carousel.Width = width;
                Root.UpdateLayout();
                Invoke(carousel, "Region_PointerEntered", carousel.FindName("SliderGrid"), null);
                Check(prev.IsHitTestVisible && next.IsTabStop, $"home {width} hero activates arrows");
                Invoke(carousel, "Region_PointerEntered", carousel.FindName("ThumbnailGrid"), null);
                Check(!prev.IsHitTestVisible && !next.IsHitTestVisible && !prev.IsTabStop && !next.IsTabStop,
                    $"home {width} thumbnails release both arrows");
            }
        }
        finally { Root.Children.Remove(carousel); }
    }

    private async Task CheckDiscoveryShellBackAsync(MainPage shell)
    {
        // Drive the actual title-bar button without running normal shell startup.
        var bar = (StackPanel)shell.FindName("TitleBarNavButtons");
        var back = (Button)shell.FindName("TitleBarBackButton");
        var frame = (BrowseHost)shell.FindName("MainFrame");
        var route = new DiscoverPage();
        Check(ReferenceEquals(route.ViewModel, Model), "D05 shell and test page share discovery navigation");
        frame.Content = route;
        bar.Children.Remove(back);
        Root.Children.Add(back);
        try
        {
            await (Task)Invoke(Model, "ReloadSourcesAndPinsAsync")!;
            var source = Model.SourceOptions.Single(option => option.SourceId == SourceA.Id);
            SelectOffline(source);
            await VisitDetailAsync(source);
            Check(back.IsEnabled && Model.CanGoBack, "D05 title-bar back enabled in discovery details");
            InvokeNativeButton(back);
            await UntilAsync(() => !Model.IsInDetailMode && !back.IsEnabled, "D05 title-bar back closes discovery details");
            Check(Model.DetailTracks.Count == 0, "D05 title-bar click releases detail rows");
        }
        finally
        {
            Root.Children.Remove(back);
            bar.Children.Insert(0, back);
            frame.Content = null;
        }
    }

    private async Task CheckCloudAlignmentAsync(MainPage shell)
    {
        // Mount the actual bound row without invoking MainPage.Loaded (normal app startup).
        var row = (Grid)shell.FindName("MusicInfoRow");
        var icon = (FontIcon)shell.FindName("RemoteSourceIcon");
        var format = (TextBlock)shell.FindName("MusicInfoTextBlock");
        var prior = State.Presentation.SourceMusicInfo;
        var panel = (Panel)shell.FindName("MusicTextInfoPanel");
        int index = panel.Children.IndexOf(row);
        panel.Children.RemoveAt(index);
        Root.Children.Add(row);
        try
        {
            foreach (string label in new[] { "", "PCM 44.1 kHz", "   " })
            {
                State.Presentation.SourceMusicInfo = label;
                await Task.Delay(70);
                Root.UpdateLayout();
                double left = icon.TransformToVisual(row).TransformPoint(default).X;
                if (string.IsNullOrWhiteSpace(label))
                {
                    if (string.IsNullOrEmpty(State.Presentation.SourceMusicInfo))
                        await CaptureElementAsync(row, "cloud-empty");
                    Check(format.Visibility == Visibility.Collapsed && icon.Visibility == Visibility.Visible &&
                          icon.ActualWidth > 0 && icon.Margin.Left == 0 && Math.Abs(left) <= 0.5 &&
                          Math.Abs(row.ActualWidth - icon.ActualWidth) <= 0.5,
                        $"D05 no audio format: cloud x={left:F1} w={icon.ActualWidth:F1} row={row.ActualWidth:F1}");
                }
                else Check(format.Visibility == Visibility.Visible && icon.Margin.Left == 8 && left >= format.ActualWidth + 8,
                    $"D05 audio format present, cloud x={left:F1} with 8 DIP margin");
            }
        }
        finally
        {
            State.Presentation.SourceMusicInfo = prior;
            Root.Children.Remove(row);
            panel.Children.Insert(index, row);
        }
    }

    private async Task CheckPlaybackCommandsAsync(MainPage shell, Music song)
    {
        var heart = (Button)shell.FindName("PlayBarFavouriteButton");
        var more = (PlaybackMoreButton)shell.FindName("MainPlaybackMoreButton");
        var radio = WinUIMusicPlayer.Services.Online.OnlineTrackProjection.ToEphemeralMusic(SourceA,
            new WinUIMusicPlayer.Services.RemoteSources.OnDemandItem("M08 station", "radio", "M08 radio", "", "", true, IsLiveStream: true));
        var queue = State.Queue;
        queue.Replace([song, song]);
        long first = queue.EntryIdAt(0);
        long second = queue.EntryIdAt(1);
        // In normal startup the playback bar is visible during queue restoration, before Ready.
        var panel = (Panel)shell.FindName("PlaybackBarLayout");
        panel.Children.RemoveAt(panel.Children.IndexOf(heart));
        Root.Children.Add(heart);
        await UntilAsync(() => heart.IsLoaded, "M07 loaded playback button");
        Invoke(Database, "RestoreStartupPlayState", new SavePlayState
        {
            LastPlayedMusicId = song.Id,
            CurrentQueueEntryId = second,
            QueueEntryIds = [first, second],
            QueueOrderIds = [first, second],
            QueueMusicIds = [song.Id, song.Id],
            QueueRequestedVersionIds = [0, 0]
        });
        Check(queue.CurrentEntryId == second && MainModel.CurrentPlayingMusic == song,
            "M07 restore selected the second occurrence before Ready");
        more.OverflowMask = PlaybackBarOverflow.Favourite;
        Invoke(more, "UpdateOverflowMenuItems");
        var compact = (MenuFlyoutItem)typeof(PlaybackMoreButton).GetField("_favouriteItem", InstanceMembers)!.GetValue(more)!;
        try
        {
            await Task.Delay(90);
            Check(heart.IsLoaded && ReferenceEquals(heart.CommandParameter, song) && !heart.IsEnabled &&
                !heart.Command.CanExecute(song) && !compact.IsEnabled, "M07 restored before Ready, both buttons disabled");
            var lifecycle = (AppLifecycle)Host.GetService(typeof(AppLifecycle))!;
            lifecycle.TransitionTo(AppPhase.Ready);
            await Task.Delay(500);
            Check(heart.IsLoaded && heart.Command.CanExecute(song) && heart.IsEnabled && compact.IsEnabled,
                $"M07 Ready enables both buttons without switching songs, full={heart.IsEnabled} compact={compact.IsEnabled}");
            Check(heart.Command == song.UpdateFavouriteCommand && compact.Command == heart.Command &&
                compact.CommandParameter == song && heart.CommandParameter == song && compact.IsEnabled &&
                compact.Text.Contains(song.Title) && AutomationProperties.GetName(heart) == compact.Text,
                "M07 full and compact buttons address the same displayed queue occurrence");
            await ClickAsync(heart);
            await UntilAsync(() => !song.IsFavorite && compact.Text.Contains(ToolUtils.GetString("FlyoutFavorite")),
                "M07 shared favorite state");
            Check(queue.CurrentEntryId == second && compact.Text == AutomationProperties.GetName(heart),
                "M07 regular button changes the compact label without moving the queue");
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)compact.Command).ExecuteAsync(compact.CommandParameter);
            await UntilAsync(() => song.IsFavorite && compact.Text.Contains(ToolUtils.GetString("CancelFavorite")),
                "M07 compact menu restores the existing favorite");

            MainModel.CurrentPlayingMusic = radio;
            await CheckCloudAlignmentAsync(shell);
            await UntilAsync(() => compact.CommandParameter == radio && heart.CommandParameter == radio, "M07 station binding");
            Check(compact.Text.Contains(ToolUtils.GetString("MusicActionPinRadio")) &&
                compact.Text == AutomationProperties.GetName(heart) && !Actions.CanAddToPlaylist(radio),
                "M07 live radio exposes pin instead of playlist membership");
            await ClickAsync(heart);
            await UntilAsync(() => compact.Text.Contains(ToolUtils.GetString("MusicActionUnpinRadio")), "M07 unpin label");
            Check(compact.Text == AutomationProperties.GetName(heart), "M07 station pin updates both labels");
            await ClickAsync(heart);
            await UntilAsync(() => !radio.IsFavorite, "M07 restore station");

            MainModel.CurrentPlayingMusic = new Music { IsMissing = true };
            Check(!compact.IsEnabled && !heart.Command.CanExecute(heart.CommandParameter),
                "M07 missing unpersisted item is not editable from either button");
            MainModel.CurrentPlayingMusic = null;
            Check(!compact.IsEnabled && compact.Command is null && compact.CommandParameter is null && heart.CommandParameter is null,
                "M07 empty queue cursor clears the active target");
        }
        finally
        {
            Root.Children.Remove(heart);
            more.OverflowMask = PlaybackBarOverflow.None;
            Invoke(more, "UpdateOverflowMenuItems");
            MainModel.CurrentPlayingMusic = null;
            queue.Replace(null);
        }
    }
}
